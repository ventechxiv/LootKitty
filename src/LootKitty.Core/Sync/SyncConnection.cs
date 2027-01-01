using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using LootKitty.Core.Diagnostics;

namespace LootKitty.Core.Sync;

/// <summary>One WebSocket connection. Text frames only.</summary>
public interface ITransport : IAsyncDisposable
{
    Task ConnectAsync(Uri uri, CancellationToken ct);
    Task SendAsync(string text, CancellationToken ct);
    /// <summary>The next text frame, or null when the connection closed.</summary>
    Task<string?> ReceiveAsync(CancellationToken ct);
}

public sealed class WebSocketTransport : ITransport
{
    // Only a guard against a broken server. A relay from before 2026-12-31 sends a session's whole log in one frame (up to
    // 10,000 events, a few MB); newer ones split it.
    private const int MaxFrame = 16 * 1024 * 1024;
    private readonly ClientWebSocket socket = new();

    public Task ConnectAsync(Uri uri, CancellationToken ct) => socket.ConnectAsync(uri, ct);

    public Task SendAsync(string text, CancellationToken ct) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);

    public async Task<string?> ReceiveAsync(CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, r.Count);
            if (ms.Length > MaxFrame) throw new WebSocketException("Frame too large");
            if (r.EndOfMessage) return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (socket.State == WebSocketState.Open)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
        socket.Dispose();
    }
}

/// <summary>
/// Keeps a <see cref="SyncSession"/> connected: connects, reconnects with backoff (1 s doubling to 30 s), pings every
/// 30 s and reconnects if nothing at all arrives for 75 s (a dead link otherwise looks connected). Network I/O runs in the background; everything that touches the session is queued and run by <see cref="Pump"/>,
/// which the plugin calls on the framework thread.
/// </summary>
public sealed class SyncConnection : IDisposable
{
    public static readonly TimeSpan DefaultPingInterval = TimeSpan.FromSeconds(30);
    /// <summary>Two missed answers and some slack.</summary>
    public static readonly TimeSpan DefaultSilenceLimit = TimeSpan.FromSeconds(75);
    private static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private readonly SyncSession session;
    private readonly Uri uri;
    private readonly Func<ITransport> transportFactory;
    private readonly DebugLog log;
    private readonly TimeSpan pingInterval;
    private readonly TimeSpan silenceLimit;
    private readonly CancellationTokenSource stop = new();
    private readonly ConcurrentQueue<Action> inbound = new();
    private volatile Channel<string>? outbox;
    private volatile bool closed;
    private Task? loop;

    public SyncConnection(SyncSession session, Uri uri, Func<ITransport> transportFactory, DebugLog log, TimeSpan? pingInterval = null, TimeSpan? silenceLimit = null)
    {
        this.pingInterval = pingInterval ?? DefaultPingInterval;
        this.silenceLimit = silenceLimit ?? DefaultSilenceLimit;
        this.session = session;
        this.uri = uri;
        this.transportFactory = transportFactory;
        this.log = log;
        session.Outgoing = text => outbox?.Writer.TryWrite(text);
    }

    public SyncSession Session => session;

    public void Start() => loop ??= Task.Run(RunAsync);

    /// <summary>Runs queued network events against the session. Call from the framework thread.</summary>
    public void Pump()
    {
        while (inbound.TryDequeue(out var action)) action();
        session.Tick();
        if (session.Status == SyncStatus.Closed) closed = true;
    }

    /// <summary>Sends what is queued (e.g. a leave) and closes. Safe to call more than once.</summary>
    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        closed = true;
        outbox?.Writer.TryComplete();
        stop.CancelAfter(TimeSpan.FromSeconds(2));
        session.Outgoing = null;
    }

    private async Task RunAsync()
    {
        var backoff = FirstBackoff;
        while (!stop.IsCancellationRequested && !closed)
        {
            var channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
            var transport = transportFactory();
            var connected = false;
            try
            {
                using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                connectTimeout.CancelAfter(TimeSpan.FromSeconds(15));
                await transport.ConnectAsync(uri, connectTimeout.Token).ConfigureAwait(false);
                connected = true;
                inbound.Enqueue(() =>
                {
                    // Only now: a command sent before the session knows it has a new connection would overtake the hello.
                    outbox = channel;
                    session.OnConnected();
                });

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                var sender = SendLoopAsync(transport, channel.Reader, linked);
                while (true)
                {
                    linked.CancelAfter(silenceLimit); // restarted by every frame, including the answer to a ping
                    var text = await transport.ReceiveAsync(linked.Token).ConfigureAwait(false);
                    if (text is null) break;
                    // Only a relay that lets us in counts as working; connecting and being dropped again must back off.
                    if (backoff > FirstBackoff && text.Contains("\"type\":\"welcome\"", StringComparison.Ordinal)) backoff = FirstBackoff;
                    var arrived = System.Diagnostics.Stopwatch.GetTimestamp(); // the game can hang on a loading screen before Pump gets to it
                    inbound.Enqueue(() => session.OnMessage(text, System.Diagnostics.Stopwatch.GetElapsedTime(arrived)));
                }
                linked.Cancel();
                await sender.ConfigureAwait(false);
                Disconnected("The relay closed the connection");
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException or HttpRequestException or ChannelClosedException)
            {
                Disconnected(connected ? ex is OperationCanceledException ? "The connection stopped answering" : ex.Message : "Could not reach the relay: " + ex.Message);
            }
            catch (Exception ex)
            {
                // Anything else must not end reconnecting without a word.
                log.Add(DebugCategory.Sync, $"Unexpected connection error: {ex.GetType().Name}: {ex.Message}");
                Disconnected("Unexpected error: " + ex.Message);
            }
            finally
            {
                outbox = null;
                channel.Writer.TryComplete();
                try
                {
                    await transport.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    log.Add(DebugCategory.Sync, "Closing the connection failed: " + ex.Message);
                }
            }

            if (stop.IsCancellationRequested || closed) break;
            try
            {
                await Task.Delay(backoff, stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    private void Disconnected(string reason) => inbound.Enqueue(() => session.OnDisconnected(reason));

    /// <summary>Sends queued frames and the pings. A failed send cancels <paramref name="link"/>, so the connection is made again.</summary>
    private async Task SendLoopAsync(ITransport transport, ChannelReader<string> reader, CancellationTokenSource link)
    {
        var ct = link.Token;
        try
        {
            var nextPing = Environment.TickCount64 + (long)pingInterval.TotalMilliseconds;
            while (true)
            {
                // On a fixed beat, also while sending: other frames get no answer, so only pings show the link is alive.
                var untilPing = nextPing - Environment.TickCount64;
                if (untilPing <= 0)
                {
                    await transport.SendAsync("ping", ct).ConfigureAwait(false);
                    nextPing = Environment.TickCount64 + (long)pingInterval.TotalMilliseconds;
                    continue;
                }
                using var ping = new CancellationTokenSource(TimeSpan.FromMilliseconds(untilPing));
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, ping.Token);
                bool more;
                try
                {
                    more = await reader.WaitToReadAsync(wait.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    continue; // time to ping
                }
                if (!more) return; // completed: Dispose after flushing
                while (reader.TryRead(out var text)) await transport.SendAsync(text, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            log.Add(DebugCategory.Sync, "Send stopped: " + ex.Message);
            try
            {
                link.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The connection ended already.
            }
        }
    }
}

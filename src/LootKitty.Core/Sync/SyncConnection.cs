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
    private const int MaxFrame = 256 * 1024;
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
/// 30 s. Network I/O runs in the background; everything that touches the session is queued and run by <see cref="Pump"/>,
/// which the plugin calls on the framework thread.
/// </summary>
public sealed class SyncConnection : IDisposable
{
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    private readonly SyncSession session;
    private readonly Uri uri;
    private readonly Func<ITransport> transportFactory;
    private readonly DebugLog log;
    private readonly CancellationTokenSource stop = new();
    private readonly ConcurrentQueue<Action> inbound = new();
    private volatile Channel<string>? outbox;
    private volatile bool closed;
    private Task? loop;

    public SyncConnection(SyncSession session, Uri uri, Func<ITransport> transportFactory, DebugLog log)
    {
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
        var backoff = TimeSpan.FromSeconds(1);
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
                backoff = TimeSpan.FromSeconds(1);
                outbox = channel;
                inbound.Enqueue(session.OnConnected);

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                var sender = SendLoopAsync(transport, channel.Reader, linked.Token);
                while (true)
                {
                    var text = await transport.ReceiveAsync(linked.Token).ConfigureAwait(false);
                    if (text is null) break;
                    inbound.Enqueue(() => session.OnMessage(text));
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
                Disconnected(connected ? ex.Message : "Could not reach the relay: " + ex.Message);
            }
            finally
            {
                outbox = null;
                channel.Writer.TryComplete();
                await transport.DisposeAsync().ConfigureAwait(false);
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

    private async Task SendLoopAsync(ITransport transport, ChannelReader<string> reader, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                using var ping = new CancellationTokenSource(PingInterval);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, ping.Token);
                bool more;
                try
                {
                    more = await reader.WaitToReadAsync(wait.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await transport.SendAsync("ping", ct).ConfigureAwait(false);
                    continue;
                }
                if (!more) return; // completed: Dispose after flushing
                while (reader.TryRead(out var text)) await transport.SendAsync(text, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException or ObjectDisposedException)
        {
            log.Add(DebugCategory.Sync, "Send stopped: " + ex.Message);
        }
    }
}

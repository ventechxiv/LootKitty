using System.Collections.Concurrent;
using LootKitty.Core.Diagnostics;
using LootKitty.Core.Persistence;
using LootKitty.Core.Sessions;
using LootKitty.Core.Settings;
using LootKitty.Core.Sync;
using Dalamud.Plugin.Services;

namespace LootKitty.Plugin;

/// <summary>
/// Owns the one active session and keeps it on disk: saved after every change, restored on load, archived to history
/// when it ends. A session is either local (changes apply at once) or multiplayer (changes go through the relay, see
/// <see cref="SyncSession"/>); the rest of the plugin uses <see cref="Engine"/> to read and <see cref="Actions"/> to change.
/// </summary>
internal sealed class SessionController : IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    private readonly SessionRepository repository;
    private readonly IPlayerState playerState;
    private readonly IFramework framework;
    private readonly IPluginLog pluginLog;
    private readonly LootKittySettings settings;
    private readonly DebugLog log;
    private readonly string origin = $"local-{Guid.NewGuid():N}";
    private readonly ConcurrentQueue<Action> onFramework = new();
    private SessionEngine? localEngine;
    private SyncConnection? connection;
    /// <summary>Connect as soon as a character is logged in (restored sessions load before login).</summary>
    private bool wantConnection;

    public SessionController(SessionRepository repository, IPlayerState playerState, IFramework framework, LootKittySettings settings, IPluginLog pluginLog, DebugLog log)
    {
        this.repository = repository;
        this.playerState = playerState;
        this.framework = framework;
        this.settings = settings;
        this.pluginLog = pluginLog;
        this.log = log;
        Restore();
        framework.Update += OnUpdate;
    }

    /// <summary>The live session (read it; change it through <see cref="Actions"/>).</summary>
    public SessionEngine? Engine => Sync?.Engine ?? localEngine;
    public SyncSession? Sync { get; private set; }
    public ISessionActions? Actions { get; private set; }
    public bool IsMultiplayer => Sync is not null;
    /// <summary>A create/join request is on its way.</summary>
    public bool Busy { get; private set; }
    public string? LastMessage { get; set; }

    /// <summary>"Name@World" of the local player, or a placeholder before login.</summary>
    public string LocalKey => playerState.IsLoaded ? $"{playerState.CharacterName}@{WorldName}" : "You";
    public string LocalName => playerState.IsLoaded ? playerState.CharacterName : "You";
    private string WorldName => playerState.HomeWorld.ValueNullable?.Name.ExtractText() ?? "";

    /// <summary>The relay to use: the player's own setting, else the built-in one (none until it is deployed).</summary>
    public string RelayUrl => string.IsNullOrWhiteSpace(settings.RelayUrl) ? RelayDefaults.Url : settings.RelayUrl.Trim();

    public void Dispose()
    {
        framework.Update -= OnUpdate;
        if (saveDueUtc is not null) Save();
        connection?.Dispose();
    }

    private void OnUpdate(IFramework f) => Guard.Run(log, "SessionController update", () => OnUpdateCore(f));

    private void OnUpdateCore(IFramework _)
    {
        while (onFramework.TryDequeue(out var a)) a();
        CheckCharacter();
        if (wantConnection && connection is null && Sync is not null && playerState.IsLoaded) Connect();
        connection?.Pump();
        if (saveDueUtc is { } due && DateTime.UtcNow >= due) Save();
        if (Sync is null) return;
        if (Sync.Data.State == SessionState.SessionCompleted) FinishMultiplayer("The host ended the session.");
        else if (Sync.Status == SyncStatus.Closed) FinishMultiplayer(Sync.CloseReason ?? "Left the multiplayer session.");
    }

    private string checkedCharacter = "";

    /// <summary>
    /// A multiplayer session belongs to the character that joined it: with another one logged in, it is set aside (not
    /// continued under the wrong name) and comes back when its character does.
    /// </summary>
    private void CheckCharacter()
    {
        if (!playerState.IsLoaded || WorldName.Length == 0 || LocalName.Length == 0) return;
        if (Sync is { OwnerKey: { } owner, Status: not SyncStatus.Closed } sync && owner != LocalKey)
        {
            sync.Changed -= SaveSoon;
            wantConnection = false;
            connection?.Dispose();
            connection = null;
            saveDueUtc = null;
            Sync = null;
            Actions = null;
            try
            {
                repository.Park(sync.Data, owner);
                LastMessage = $"The running session belongs to {owner}. It's kept for when you log in as them again.";
            }
            catch (IOException ex)
            {
                pluginLog.Error(ex, "Could not set the session aside");
                LastMessage = "Could not set the other character's session aside: " + ex.Message;
            }
            log.Add(DebugCategory.Sync, LastMessage);
        }
        if (checkedCharacter == LocalKey) return;
        if (Sync is not null || localEngine is { IsActive: true } || Busy) return; // looked at again once that ends
        checkedCharacter = LocalKey;
        try
        {
            if (repository.TakeParked(LocalKey) is { Sync: not null } parked)
            {
                AttachSync(new SyncSession(parked, LocalName, WorldName, TimeProvider.System, log), connect: settings.MultiplayerConsent);
                if (settings.MultiplayerConsent) LastMessage = "Welcome back: reconnecting to your session.";
                else ContinueLocally();
            }
        }
        catch (IOException ex)
        {
            pluginLog.Error(ex, "Could not restore the session set aside");
        }
    }

    private readonly HashSet<string> goneCodes = [];

    /// <summary>That session is known to be over, so its code is no use (the party directory may still list it for a while).</summary>
    public bool IsGone(string code) => goneCodes.Contains(code);

    /// <summary>Gives up joining before the host shared the session.</summary>
    public void CancelJoin()
    {
        if (Sync is not { Data.Imported: false } sync) return;
        sync.StopSharing();
        FinishMultiplayer("Stopped joining.");
    }

    // ---- Local ---------------------------------------------------------------------------------------------------

    private void Restore()
    {
        var r = repository.LoadCurrent();
        if (r.Status is LoadStatus.Corrupt or LoadStatus.TooNew)
        {
            pluginLog.Warning("Active session not restored: {Message}", r.Message);
            log.Add(DebugCategory.Persistence, $"Active session not restored: {r.Message}");
            LastMessage = r.Message;
        }
        if (r.Value is null) return;
        if (r.Value.Sync is not null)
        {
            // Connected by the first update, once it is clear that the session belongs to this character.
            AttachSync(new SyncSession(r.Value, LocalName, WorldName, TimeProvider.System, log), connect: false);
            wantConnection = settings.MultiplayerConsent;
            if (!settings.MultiplayerConsent)
            {
                // Sharing was turned off: go on locally.
                ContinueLocally();
                return;
            }
        }
        else
        {
            AttachLocal(new SessionEngine(r.Value, origin, TimeProvider.System, log));
        }
        log.Add(DebugCategory.Persistence, $"Restored session {r.Value.Name} ({SessionStateRules.Label(r.Value.State)}, {r.Value.Queue.Count} maps{(r.Value.Sync is null ? "" : ", multiplayer")})");
    }

    public void Start(string name, bool simulated)
    {
        if (Engine is { IsActive: true } || Sync is not null) return;
        var me = new Participant { Name = LocalName, World = WorldName };
        AttachLocal(SessionEngine.StartNew(string.IsNullOrWhiteSpace(name) ? "Map night" : name.Trim(), me, simulated, origin, TimeProvider.System, log));
        Save();
    }

    /// <summary>Local session: ends it. Multiplayer: the host ends it for everyone, others leave.</summary>
    public void End()
    {
        if (Sync is not null)
        {
            Show(Actions!.End());
            return;
        }
        if (localEngine is null) return;
        localEngine.End(LocalKey);
        Archive(localEngine.Data);
        localEngine.Changed -= Save;
        localEngine = null;
        Actions = null;
        repository.ClearCurrent();
    }

    /// <summary>Multiplayer, host: leave without ending it; the earliest-joined player becomes host.</summary>
    public void Leave()
    {
        if (Sync is null) return;
        Show(Sync.Send(Ops.MemberLeave, new System.Text.Json.Nodes.JsonObject { ["memberId"] = Sync.MemberId }));
    }

    private void AttachLocal(SessionEngine engine)
    {
        localEngine = engine;
        engine.Changed += Save;
        Actions = new LocalSessionActions(engine, () => LocalKey);
    }

    // ---- Multiplayer ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Creates a multiplayer session on the relay. The current local session (if any) becomes its starting point:
    /// queue, order, mode and hand-added players are shared; history stays on this PC.
    /// </summary>
    public void CreateMultiplayer(string name)
    {
        if (!CanGoOnline(out var baseUri)) return;
        var sessionName = localEngine is { IsActive: true } running ? running.Data.Name : string.IsNullOrWhiteSpace(name) ? "Map night" : name.Trim();
        Busy = true;
        LastMessage = "Creating multiplayer session…";
        Task.Run(async () =>
        {
            try
            {
                var created = await RelayApi.CreateSessionAsync(Http, baseUri, sessionName, CancellationToken.None).ConfigureAwait(false);
                onFramework.Enqueue(() => OnCreated(created, sessionName));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
            {
                onFramework.Enqueue(() =>
                {
                    Busy = false;
                    LastMessage = "Couldn't create a multiplayer session: " + ex.Message;
                    log.Add(DebugCategory.Sync, LastMessage);
                });
            }
        });
    }

    private void OnCreated(CreatedSession created, string name)
    {
        Busy = false;
        if (Sync is not null) return;
        // Taken now, not when Create was pressed: anything added meanwhile (e.g. the held map, detected within a second) is shared too.
        var snapshot = localEngine is { IsActive: true } local ? SessionSnapshot.From(local.Data) : null;
        snapshot ??= SessionSnapshot.From(new SessionData
        {
            Name = name, StartedUtc = DateTimeOffset.UtcNow, State = SessionState.Preparing,
            Participants = [new Participant { Name = LocalName, World = WorldName }],
        });
        var localLoot = localEngine is { IsActive: true } running ? running.Data : null;
        if (localEngine is not null)
        {
            // The local session continues as the shared one; its history file is replaced by the multiplayer copy.
            localEngine.Changed -= Save;
            localEngine = null;
        }
        var data = SyncSession.NewData(RelayUrl, created.Code);
        data.Name = name;
        if (localLoot is { } carried)
        {
            // Loot and costs so far stay on this PC; with "Share my loot" on they are sent one by one (EconomyService).
            data.PrivateLoot = carried.Loot.Concat(carried.PrivateLoot).ToList();
            data.PrivateExpenses = carried.Expenses.Concat(carried.PrivateExpenses).ToList();
            data.UnrankedKeys = carried.UnrankedKeys;
        }
        AttachSync(new SyncSession(data, LocalName, WorldName, TimeProvider.System, log, snapshot), connect: true);
        LastMessage = $"Multiplayer session created. Share the code {FormatCode(created.Code)} with your party.";
        Save();
    }

    public void JoinMultiplayer(string codeInput)
    {
        if (!CanGoOnline(out _)) return;
        if (localEngine is { IsActive: true })
        {
            LastMessage = "End your local session first (or share it with Create instead).";
            return;
        }
        if (RelayApi.NormalizeCode(codeInput) is not { } code)
        {
            LastMessage = "A session code is 8 letters and numbers, like K7QX-2MPA.";
            return;
        }
        AttachSync(new SyncSession(SyncSession.NewData(RelayUrl, code), LocalName, WorldName, TimeProvider.System, log), connect: true);
        LastMessage = $"Joining {FormatCode(code)}…";
        Save();
    }

    /// <summary>Starts the connection when multiplayer is allowed; when it is turned off, the session goes on on this PC only.</summary>
    public void OnConsentChanged()
    {
        if (Sync is null) return;
        if (settings.MultiplayerConsent && connection is null) Connect();
        else if (!settings.MultiplayerConsent) ContinueLocally();
    }

    /// <summary>Leaves the relay session and turns this PC's copy into a normal local session.</summary>
    private void ContinueLocally()
    {
        var sync = Sync!;
        sync.Changed -= SaveSoon;
        var data = sync.StopSharing();
        wantConnection = false;
        connection?.Dispose(); // sends the leave first
        connection = null;
        saveDueUtc = null;
        Sync = null;
        Actions = null;
        if (data is null)
        {
            repository.ClearCurrent();
            LastMessage = "Multiplayer is off. The session hadn't been shared with you yet, so there is nothing to continue.";
            return;
        }
        if (data.State == SessionState.SessionCompleted)
        {
            Archive(data);
            repository.ClearCurrent();
            LastMessage = "Multiplayer is off and the session is ended.";
            return;
        }
        AttachLocal(new SessionEngine(data, origin, TimeProvider.System, log));
        Save();
        LastMessage = "Multiplayer is off. Your session continues on this PC only; to rejoin the party, end it and join with the code.";
    }

    private bool CanGoOnline(out Uri baseUri)
    {
        baseUri = null!;
        if (!settings.MultiplayerConsent)
        {
            LastMessage = "Allow multiplayer sessions first (it's off until you agree).";
            return false;
        }
        if (!playerState.IsLoaded)
        {
            LastMessage = "Log in to a character first.";
            return false;
        }
        if (Sync is not null || Busy)
        {
            LastMessage = "Already in a multiplayer session.";
            return false;
        }
        if (RelayApi.BaseUri(RelayUrl) is not { } u)
        {
            LastMessage = RelayUrl.Length == 0 ? "No relay is configured in this build yet. Set a relay address in Settings." : "The relay address in Settings isn't a valid http(s) address.";
            return false;
        }
        baseUri = u;
        return true;
    }

    private void AttachSync(SyncSession sync, bool connect)
    {
        Sync = sync;
        Actions = new SyncedSessionActions(sync);
        sync.Changed += SaveSoon;
        sync.Notice += m => LastMessage = m;
        if (connect) Connect();
    }

    private void Connect()
    {
        wantConnection = true;
        if (Sync is null || !playerState.IsLoaded || RelayApi.BaseUri(Sync.Info.RelayUrl) is not { } baseUri) return;
        Sync.Name = LocalName;
        Sync.World = WorldName;
        connection = new SyncConnection(Sync, RelayApi.WebSocketUri(baseUri, Sync.Info.Code), () => new WebSocketTransport(), log);
        connection.Start();
    }

    private void FinishMultiplayer(string reason)
    {
        var sync = Sync!;
        wantConnection = false;
        connection?.Dispose();
        connection = null;
        sync.Changed -= SaveSoon;
        saveDueUtc = null;
        Sync = null;
        Actions = null;
        if (sync.Gone || sync.Data.State == SessionState.SessionCompleted) goneCodes.Add(sync.Info.Code);
        if (sync.Data.Sync is { } info) info.Token = null; // the reconnect secret has no use in history
        if (sync.Data.Imported)
        {
            sync.Engine.End(LocalKey);
            Archive(sync.Data);
        }
        repository.ClearCurrent();
        LastMessage = reason;
    }

    public static string FormatCode(string code) => code.Length == 8 ? $"{code[..4]}-{code[4..]}" : code;

    // ---- Persistence ---------------------------------------------------------------------------------------------

    private void Archive(SessionData data)
    {
        try
        {
            var path = repository.Archive(data);
            log.Add(DebugCategory.Persistence, $"Session archived to {Path.GetFileName(path)}");
        }
        catch (IOException ex)
        {
            pluginLog.Error(ex, "Could not archive session");
            LastMessage = "Could not save the session to history: " + ex.Message;
        }
    }

    private DateTime? saveDueUtc;

    /// <summary>
    /// Relay events can arrive by the hundred (joining a long session), so they are saved together, at most once a second.
    /// Anything lost in a crash comes again from the relay.
    /// </summary>
    private void SaveSoon() => saveDueUtc ??= DateTime.UtcNow + TimeSpan.FromSeconds(1);

    private void Save()
    {
        saveDueUtc = null;
        if (Engine is null) return;
        try
        {
            repository.SaveCurrent(Engine.Data);
        }
        catch (IOException ex)
        {
            pluginLog.Error(ex, "Could not save session");
            log.Add(DebugCategory.Persistence, "Save failed: " + ex.Message);
        }
    }

    public void Show(OperationResult r)
    {
        LastMessage = r.Ok ? (string.IsNullOrEmpty(r.Message) ? null : r.Message) : r.Message;
    }
}

/// <summary>Built-in relay address (deployed 2026-12-06, docs/relay-deploy.md); players can set their own in Settings.</summary>
internal static class RelayDefaults
{
    public const string Url = "https://lootkitty-relay.lootkitty.workers.dev";
}

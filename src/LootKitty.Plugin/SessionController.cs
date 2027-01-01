using System.Collections.Concurrent;
using LootKitty.Core.Diagnostics;
using LootKitty.Core.Economy;
using LootKitty.Core.Persistence;
using LootKitty.Core.Queue;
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
    private readonly Action saveSettings;
    private readonly IClientState clientState;
    private readonly IObjectTable objects;
    private readonly LoginSettle login = new();
    private readonly string origin = $"local-{Guid.NewGuid():N}";
    private readonly ConcurrentQueue<Action> onFramework = new();
    private SessionEngine? localEngine;
    private SyncConnection? connection;
    /// <summary>Connect as soon as a character is logged in (restored sessions load before login).</summary>
    private bool wantConnection;

    public SessionController(SessionRepository repository, IPlayerState playerState, IFramework framework, LootKittySettings settings, Action saveSettings, IClientState clientState, IObjectTable objects, IPluginLog pluginLog, DebugLog log)
    {
        this.repository = repository;
        this.playerState = playerState;
        this.framework = framework;
        this.settings = settings;
        this.saveSettings = saveSettings;
        this.clientState = clientState;
        this.objects = objects;
        this.pluginLog = pluginLog;
        this.log = log;
        onFramework.Enqueue(Restore); // the constructor may run on another thread, and this reads the character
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
    /// <summary>The time votes and maps are measured by: the relay's in a multiplayer session, else this PC's.</summary>
    public DateTimeOffset Now => Sync?.ServerNow ?? Steady.Clock.GetUtcNow();
    /// <summary>Changes whenever finished sessions were added or deleted, so lists made from them know to reload.</summary>
    public int HistoryVersion { get; private set; }
    public void HistoryChanged() => HistoryVersion++;
    private string WorldName => playerState.HomeWorld.ValueNullable?.Name.ExtractText() ?? "";

    /// <summary>The relay to use: the player's own setting, else the built-in one (none until it is deployed).</summary>
    public string RelayUrl => string.IsNullOrWhiteSpace(settings.RelayUrl) ? RelayDefaults.Url : settings.RelayUrl.Trim();

    public void Dispose()
    {
        framework.Update -= OnUpdate;
        RetryArchive(now: true);
        Save();
        connection?.Dispose();
    }

    private void OnUpdate(IFramework f) => Guard.Run(log, "SessionController update", () => OnUpdateCore(f));

    /// <summary>The session with this PC's changes that are still on their way: what recording goes by. See <see cref="SyncSession.Expected"/>.</summary>
    public SessionEngine? Expected => Sync?.Expected() ?? Engine;

    /// <summary>The running session is this character's. A local session stays open on an alt, whose maps, loot and travel aren't the main's.</summary>
    public bool IsMine => Engine?.Data.Participants.FirstOrDefault(p => p.IsLocalPlayer) is not { World.Length: > 0 } me || me.Key == LocalKey;

    /// <summary>The same character has been in the world for a while: what the game shows is theirs and complete.</summary>
    public bool Settled => login.Settled;

    private void OnUpdateCore(IFramework _)
    {
        login.Update(new DateTimeOffset(Steady.Now), clientState.IsLoggedIn && playerState.IsLoaded ? LocalKey : "", objects.LocalPlayer is not null);
        while (onFramework.TryDequeue(out var a)) a();
        CheckCharacter();
        CheckLogout();
        if (wantConnection && connection is null && Sync is not null && clientState.IsLoggedIn && playerState.IsLoaded) Connect();
        connection?.Pump();
        if (saveDueUtc is { } due && Steady.Now >= due) Save();
        RetryArchive(now: false);
        if (Sync is null) return;
        if (Sync.Data.State == SessionState.SessionCompleted) FinishMultiplayer("The host ended the session.");
        else if (Sync.Status == SyncStatus.Closed) FinishMultiplayer(Sync.CloseReason ?? "Left the multiplayer session.");
    }

    private DateTime? loggedOut;

    /// <summary>
    /// At the title screen (logged out, kicked for being idle) the player isn't there: without this they stayed connected,
    /// and as host the party couldn't move on. Connected again after logging in; hosting passes on after a minute.
    /// </summary>
    private void CheckLogout()
    {
        if (clientState.IsLoggedIn || connection is null) loggedOut = null;
        else if (Steady.Now - (loggedOut ??= Steady.Now) >= TimeSpan.FromSeconds(5))
        {
            connection.Dispose();
            connection = null;
            wantConnection = true;
            Sync?.OnDisconnected("Logged out");
        }
    }

    private string checkedCharacter = "";
    private DateTime nextPark;

    /// <summary>
    /// A multiplayer session belongs to the character that joined it: with another one logged in, it is set aside (not
    /// continued under the wrong name) and comes back when its character does.
    /// </summary>
    private void CheckCharacter()
    {
        if (!playerState.IsLoaded || WorldName.Length == 0 || LocalName.Length == 0) return;
        if (Sync is { OwnerKey: { } owner, Status: not SyncStatus.Closed } sync && owner != LocalKey)
        {
            wantConnection = false;
            if (connection is not null)
            {
                connection.Dispose();
                connection = null;
                sync.OnDisconnected("Another character logged in");
            }
            if (Steady.Now < nextPark) return;
            try
            {
                repository.Park(sync.Data, owner);
                sync.Changed -= SaveSoon;
                saveDueUtc = null;
                Sync = null;
                Actions = null;
                LastMessage = $"The running session belongs to {owner}. It's kept for when you log in as them again.";
            }
            catch (IOException ex)
            {
                // Kept as it is, without a connection, and tried again: letting go of it here would lose it.
                nextPark = Steady.Now + TimeSpan.FromSeconds(10);
                pluginLog.Error(ex, "Could not set the session aside");
                LastMessage = "Could not set the other character's session aside: " + ex.Message;
            }
            log.Add(DebugCategory.Sync, LastMessage);
            if (Sync is not null) return;
        }
        if (checkedCharacter == LocalKey) return;
        if (Sync is not null || localEngine is { IsActive: true } || Busy) return; // looked at again once that ends
        checkedCharacter = LocalKey;
        try
        {
            if (repository.TakeParked(LocalKey) is { Sync: not null } parked)
            {
                AttachSync(new SyncSession(parked, LocalName, WorldName, Steady.Clock, log), connect: settings.MultiplayerConsent);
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

    private void RememberLeft(string character, string code)
    {
        var now = Steady.Now;
        foreach (var (key, until) in settings.LeftSessions.ToList())
            if (until < now) settings.LeftSessions.Remove(key);
        settings.LeftSessions[$"{character} {code}"] = now + TimeSpan.FromDays(1); // the relay deletes idle sessions after 12 h
        saveSettings();
    }

    /// <summary>The player left that session (or stopped sharing it): only they can decide to go back, not the automatic join. Per character: an alt may still join.</summary>
    public bool HasLeft(string code) => settings.LeftSessions.TryGetValue($"{LocalKey} {code}", out var until) && Steady.Now < until;

    /// <summary>Gives up joining before the host shared the session.</summary>
    public void CancelJoin()
    {
        if (Sync is not { Data.Imported: false } sync) return;
        if (sync.HasUnsharedSession) ContinueLocally("Stopped sharing. Your session continues on this PC only.");
        else
        {
            sync.StopSharing();
            FinishMultiplayer("Stopped joining.");
        }
    }

    // ---- Local ---------------------------------------------------------------------------------------------------

    private void Restore()
    {
        var r = repository.LoadCurrent();
        if (r.Status is LoadStatus.Corrupt or LoadStatus.TooNew or LoadStatus.Busy)
        {
            pluginLog.Warning("Active session not restored: {Message}", r.Message);
            log.Add(DebugCategory.Persistence, $"Active session not restored: {r.Message}");
            LastMessage = r.Message;
        }
        if (r.Value is null) return;
        if (r.Value.State == SessionState.SessionCompleted)
        {
            // It ended, but couldn't be moved to history then.
            Archive(r.Value);
            return;
        }
        if (r.Value.Sync is not null)
        {
            // Connected by the first update, once it is clear that the session belongs to this character.
            AttachSync(new SyncSession(r.Value, LocalName, WorldName, Steady.Clock, log), connect: false);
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
            AttachLocal(new SessionEngine(r.Value, origin, Steady.Clock, log));
        }
        log.Add(DebugCategory.Persistence, $"Restored session {r.Value.Name} ({SessionStateRules.Label(r.Value.State)}, {r.Value.Queue.Count} maps{(r.Value.Sync is null ? "" : ", multiplayer")})");
    }

    public void Start(string name, bool simulated)
    {
        if (Engine is { IsActive: true } || Sync is not null) return;
        var me = new Participant { Name = LocalName, World = WorldName };
        AttachLocal(SessionEngine.StartNew(string.IsNullOrWhiteSpace(name) ? "Map night" : name.Trim(), me, simulated, origin, Steady.Clock, log));
        Save();
    }

    /// <summary>Local session: ends it. Multiplayer: the host ends it for everyone, others leave.</summary>
    /// <param name="lastMapDone">The map the party was on is finished too.</param>
    public void End(bool lastMapDone)
    {
        if (lastMapDone && Actions is { CanHost: true } actions && Expected is { } engine && QueueFollowUp.LastMap(engine.Data) is { } last)
            actions.SetMapStatus(last.Id, MapStatus.Completed);
        if (Sync is not null)
        {
            Show(Actions!.End());
            return;
        }
        if (localEngine is null) return;
        var ended = localEngine;
        ended.Changed -= Save;
        ended.End(LocalActor(ended));
        localEngine = null;
        Actions = null;
        Archive(ended.Data);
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
        Actions = new LocalSessionActions(engine, () => LocalActor(engine));
    }

    /// <summary>The player this PC's session was started as. Another character may be logged in by now, or nobody was at the start.</summary>
    private string LocalActor(SessionEngine engine) => engine.Data.Participants.FirstOrDefault(p => p.IsLocalPlayer)?.Key ?? LocalKey;

    // ---- Multiplayer ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Creates a multiplayer session on the relay. The current local session (if any) becomes its starting point:
    /// queue, order, mode and hand-added players are shared; history stays on this PC.
    /// </summary>
    public void CreateMultiplayer(string name)
    {
        if (!CanGoOnline(out var baseUri)) return;
        if (localEngine is { IsActive: true, Data.IsSimulated: true })
        {
            LastMessage = "A simulated session can't be shared. End it and start a real one.";
            return;
        }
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
            catch (Exception ex) // anything: Busy must never stay on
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
        if (!settings.MultiplayerConsent)
        {
            LastMessage = "Multiplayer was turned off meanwhile, so nothing was shared.";
            return;
        }
        // Taken now, not when Create was pressed: anything added meanwhile (e.g. the held map, detected within a second) is shared too.
        var snapshot = localEngine is { IsActive: true } local ? SessionSnapshot.From(local.Data) : null;
        snapshot ??= SessionSnapshot.From(new SessionData
        {
            Name = name, StartedUtc = Steady.Clock.GetUtcNow(), State = SessionState.Preparing,
            Participants = [new Participant { Name = LocalName, World = WorldName }],
        });
        var localLoot = localEngine is { IsActive: true } running ? running.Data : null;
        if (localEngine is not null)
        {
            // The local session continues as the shared one. What isn't shared (doors, wrong turns) waits in this PC's
            // history and is joined with the rest when the shared session ends.
            var before = localEngine;
            before.Changed -= Save;
            localEngine = null;
            Actions = null;
            if (localLoot is not null) before.End(LocalActor(before));
            Archive(before.Data);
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
        AttachSync(new SyncSession(data, LocalName, WorldName, Steady.Clock, log, snapshot), connect: true);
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
        AttachSync(new SyncSession(SyncSession.NewData(RelayUrl, code), LocalName, WorldName, Steady.Clock, log), connect: true);
        LastMessage = $"Joining {FormatCode(code)}…";
        Save();
    }

    /// <summary>Starts the connection when multiplayer is allowed; when it is turned off, the session goes on on this PC only.</summary>
    public void OnConsentChanged()
    {
        // Turned off by hand: that is an answer, so the offer doesn't come straight back.
        if (!settings.MultiplayerConsent) settings.PartyOfferDeclined = true;
        if (Sync is null) return;
        if (settings.MultiplayerConsent && connection is null) Connect();
        else if (!settings.MultiplayerConsent) ContinueLocally();
    }

    /// <summary>Leaves the relay session and turns this PC's copy into a normal local session.</summary>
    private void ContinueLocally(string? message = null)
    {
        var sync = Sync!;
        RememberLeft(sync.OwnerKey ?? LocalKey, sync.Info.Code);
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
            ClearCurrent();
            LastMessage = "Multiplayer is off. The session hadn't been shared with you yet, so there is nothing to continue.";
            return;
        }
        if (data.State == SessionState.SessionCompleted)
        {
            LastMessage = message ?? "Multiplayer is off and the session is ended.";
            Archive(data);
            return;
        }
        AttachLocal(new SessionEngine(data, origin, Steady.Clock, log));
        Save();
        LastMessage = message ?? "Multiplayer is off. Your session continues on this PC only; to rejoin the party, end it and join with the code.";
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
        if (Sync is null || !settings.MultiplayerConsent || !playerState.IsLoaded || RelayApi.BaseUri(Sync.Info.RelayUrl) is not { } baseUri) return;
        Sync.Name = LocalName;
        Sync.World = WorldName;
        connection = new SyncConnection(Sync, RelayApi.WebSocketUri(baseUri, Sync.Info.Code), () => new WebSocketTransport(), log);
        connection.Start();
    }

    private void FinishMultiplayer(string reason)
    {
        var sync = Sync!;
        var me = sync.OwnerKey ?? LocalKey; // at the title screen there is no LocalKey
        RememberLeft(me, sync.Info.Code);
        if (sync.Gone || sync.Data.State == SessionState.SessionCompleted) goneCodes.Add(sync.Info.Code);
        if (sync.HasUnsharedSession)
        {
            // The relay never got the session (e.g. it refused us first): what is here is the only copy.
            ContinueLocally(reason + " Your session continues on this PC only.");
            return;
        }
        wantConnection = false;
        connection?.Dispose();
        connection = null;
        sync.Changed -= SaveSoon;
        saveDueUtc = null;
        Sync = null;
        Actions = null;
        if (sync.Data.Sync is { } info)
        {
            info.Token = null; // the reconnect secret has no use in history
        }
        LastMessage = reason;
        if (sync.Data.Imported)
        {
            sync.KeepUnsentRecords();
            sync.EndCopy(me);
            sync.Data.OwnerKeys.Add(me); // after leaving, the player isn't a participant any more
            if (sync.Data.Sync is { } left) (left.Pending, left.Import) = ([], null);
            Archive(sync.Data);
        }
        else
        {
            ClearCurrent();
        }
    }

    public static string FormatCode(string code) => code.Length == 8 ? $"{code[..4]}-{code[4..]}" : code;

    // ---- Persistence ---------------------------------------------------------------------------------------------

    /// <summary>Finished sessions that couldn't be written to history yet (disk full, file held by another program).</summary>
    private readonly List<SessionData> unarchived = [];
    private DateTime nextArchive;

    /// <summary>Moves a finished session to history. If that fails it is kept and tried again, never dropped.</summary>
    private void Archive(SessionData data)
    {
        if (TryArchive(data)) return;
        unarchived.Add(data);
        nextArchive = Steady.Now + TimeSpan.FromSeconds(30);
    }

    private void RetryArchive(bool now)
    {
        if (unarchived.Count == 0 || (!now && Steady.Now < nextArchive)) return;
        nextArchive = Steady.Now + TimeSpan.FromSeconds(30);
        unarchived.RemoveAll(TryArchive);
        if (unarchived.Count == 0 && !now) LastMessage = "The finished session is in history now.";
    }

    private void ClearCurrent()
    {
        try
        {
            repository.ClearCurrent();
        }
        catch (IOException ex)
        {
            pluginLog.Error(ex, "Could not clear the active session file");
        }
    }

    private bool TryArchive(SessionData data)
    {
        try
        {
            // The part from before sharing has the same id as the session still running: its file must stay.
            var path = repository.Archive(data, keepCurrent: Engine is { } running && running.Data.SessionId == data.SessionId);
            HistoryVersion++;
            log.Add(DebugCategory.Persistence, $"Session archived to {Path.GetFileName(path)}");
            return true;
        }
        catch (IOException ex)
        {
            pluginLog.Error(ex, "Could not archive session");
            LastMessage = "Could not save the session to history yet, trying again: " + ex.Message;
            return false;
        }
    }

    private DateTime? saveDueUtc;

    /// <summary>
    /// Relay events can arrive by the hundred (joining a long session), so they are saved together, at most once a second.
    /// Anything lost in a crash comes again from the relay.
    /// </summary>
    private void SaveSoon() => saveDueUtc ??= Steady.Now + TimeSpan.FromSeconds(1);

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

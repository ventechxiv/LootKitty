using LootKitty.Core.Diagnostics;
using LootKitty.Core.Settings;
using LootKitty.Core.Sync;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;

namespace LootKitty.Plugin;

/// <summary>
/// Party sessions without codes. In a party, starting a session joins the party's session if it has one and otherwise
/// creates a multiplayer session; the host registers it with the relay's party directory (party key = hash of the
/// leader's name and world, roster = hashes of the members); party members without a session look it up and join.
/// The first time any of this would use the relay, the one-time notice asks first.
///
/// Party data: Dalamud <c>IPartyList</c> (Length, PartyLeaderIndex, member Name/World; checked in Dalamud.xml of the
/// installed build), verified in game for same-world parties. A cross-world party leaves <c>IPartyList</c> empty (seen in
/// game 2026-12-06), so then the party comes from FFXIVClientStructs <c>InfoProxyCrossRealm</c> (fields checked by
/// reflection on the installed assembly 2026-12-06: <c>IsCrossRealmParty()</c>, <c>LocalPlayerGroupIndex</c>,
/// <c>CrossRealmGroups[].GroupMembers[]</c> with <c>NameString</c>, <c>HomeWorld</c> (World row id), <c>IsPartyLeader</c>).
/// </summary>
internal sealed class PartySessionService : IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private readonly IFramework framework;
    private readonly IPartyList party;
    private readonly IPlayerState playerState;
    private readonly IDataManager data;
    private readonly ICondition condition;
    private readonly SessionController sessions;
    private readonly LootKittySettings settings;
    private readonly DebugLog log;
    private readonly HashSet<string> handledCodes = [];
    /// <summary>Per character: an alt in the same party still joins by itself.</summary>
    private string Handled(string code) => sessions.LocalKey + code;
    private DateTime nextTick;
    private string partySignature = "";
    private DateTime partyChangedUtc = Steady.Now;
    private DateTime nextLookupUtc;
    private bool lookupInFlight;
    private readonly PartyRegistration registration = new();
    private string conflictToldFor = "";
    private bool registerInFlight;

    public PartySessionService(IFramework framework, IPartyList party, IPlayerState playerState, IDataManager data, ICondition condition, SessionController sessions, LootKittySettings settings, DebugLog log)
    {
        this.data = data;
        this.condition = condition;
        this.framework = framework;
        this.party = party;
        this.playerState = playerState;
        this.sessions = sessions;
        this.settings = settings;
        this.log = log;
        framework.Update += OnUpdate;
    }

    /// <summary>The party as last read (null when not in a party of 2+).</summary>
    public PartyInfo? Party { get; private set; }

    /// <summary>For the debug window.</summary>
    public string Status { get; private set; } = "";

    /// <summary>Set when the one-time notice should be shown; the notice window runs it on "OK".</summary>
    public Action? PendingAfterConsent { get; private set; }
    public Action? PendingIfDeclined { get; private set; }
    public string PendingText { get; private set; } = "";

    private volatile bool disposed;

    public void Dispose()
    {
        disposed = true;
        framework.Update -= OnUpdate;
    }

    /// <summary>Finishes a background request on the framework thread, unless the plugin was unloaded meanwhile.</summary>
    private Task OnFramework(Action action) => disposed
        ? Task.CompletedTask
        : framework.RunOnFrameworkThread(() =>
        {
            if (!disposed) Guard.Run(log, "PartySessionService answer", action);
        });

    // ---- Starting a session ------------------------------------------------------------------------------------------

    /// <summary>The Dashboard's Start button.</summary>
    public void StartSession(string name)
    {
        if (Party is not { IsParty: true } p || !settings.AutoPartySessions)
        {
            sessions.Start(name, simulated: false);
            return;
        }
        if (!settings.MultiplayerConsent)
        {
            AskConsent("You're in a party, so this session will be shared with party members who have LootKitty.",
                () => StartShared(name, p), () => sessions.Start(name, simulated: false));
            return;
        }
        StartShared(name, p);
    }

    /// <summary>Joins the party's session if there is one, otherwise starts a session and shares it.</summary>
    private void StartShared(string name, PartyInfo p)
    {
        if (!TryBaseUri(out var baseUri) || MyHash(p) is not { } me)
        {
            sessions.Start(name, simulated: false);
            return;
        }
        lookupInFlight = true;
        sessions.LastMessage = "Looking for your party's session…";
        Task.Run(async () =>
        {
            string? code = null;
            var answered = false;
            for (var attempt = 0; attempt < 2 && !answered; attempt++)
            {
                try
                {
                    if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    code = await RelayApi.LookupPartyAsync(Http, baseUri, p.Key, me, CancellationToken.None).ConfigureAwait(false);
                    answered = true;
                }
                catch (Exception ex) // anything: the answer below must always come
                {
                    log.Add(DebugCategory.Sync, "Party lookup failed: " + ex.Message);
                }
            }
            await OnFramework(() =>
            {
                lookupInFlight = false;
                if (sessions.Engine is { IsActive: true } || sessions.IsMultiplayer) return;
                // Start is a clear wish to be in the party's session, also after leaving or dropping out of it.
                if (code is not null && !sessions.IsGone(code))
                {
                    handledCodes.Add(Handled(code));
                    sessions.JoinMultiplayer(code);
                    return;
                }
                sessions.Start(name, simulated: false);
                if (!answered)
                {
                    // Sharing now could make a second session next to the party's own.
                    sessions.LastMessage = "Couldn't check whether your party already has a session, so this one is on your PC only. If nobody else started one, share it with the button below.";
                    return;
                }
                sessions.CreateMultiplayer(name);
            }).ConfigureAwait(false);
        });
    }

    // ---- Every second --------------------------------------------------------------------------------------------

    private void OnUpdate(IFramework f) => Guard.Run(log, "PartySessionService update", () => OnUpdateCore(f));

    private void OnUpdateCore(IFramework _)
    {
        var now = Steady.Now;
        if (now < nextTick) return;
        nextTick = now + TimeSpan.FromSeconds(1);

        // Duty Finder fills the party with strangers: in such a duty the party from before it still counts.
        if (!InOtherDuty) Party = ReadParty();
        var signature = Party?.Signature ?? "";
        if (signature != partySignature)
        {
            partySignature = signature;
            partyChangedUtc = now;
            nextLookupUtc = now;
            if (Party is not null) log.Add(DebugCategory.PartyLocation, $"Party changed: {Party.Members.Count} members, leader {Party.LeaderName}");
        }
        if (PendingAfterConsent is { } accept && settings.MultiplayerConsent)
        {
            // Allowed on the Dashboard or in Settings while the notice was open: the question is answered.
            ClearConsent();
            accept();
        }
        UpdateRegistration(now); // also when automatic sessions are off: then it takes the session out of the directory
        if (!settings.AutoPartySessions || !playerState.IsLoaded)
        {
            Status = settings.AutoPartySessions ? "Not logged in" : "Automatic party sessions are off";
            return;
        }

        LookForPartySession(now);
    }

    /// <summary>Set once the dungeon list is known. A treasure dungeon is always entered with one's own party.</summary>
    public Func<bool> InTreasureDungeon { get; set; } = () => false;

    private bool InDuty => condition[ConditionFlag.BoundByDuty] || condition[ConditionFlag.BoundByDuty56] || condition[ConditionFlag.BoundByDuty95];
    private bool InOtherDuty => condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51] || (InDuty && !InTreasureDungeon());

    private PartyInfo? ReadParty()
    {
        if (party.Length < 2) return ReadCrossWorldParty();
        var members = new List<(string, string)>();
        for (var i = 0; i < party.Length; i++)
        {
            if (party[i] is not { } m) continue;
            members.Add((m.Name.TextValue, m.World.ValueNullable?.Name.ExtractText() ?? ""));
        }
        var leaderIndex = (int)party.PartyLeaderIndex;
        if (members.Count < 2 || leaderIndex < 0 || leaderIndex >= members.Count) return null;
        return new PartyInfo(members[leaderIndex].Item1, members[leaderIndex].Item2, members);
    }

    /// <summary>Cross-world party (Party Finder across worlds): the local player's group from the game's cross-realm data.</summary>
    private unsafe PartyInfo? ReadCrossWorldParty()
    {
        if (!FFXIVClientStructs.FFXIV.Client.UI.Info.InfoProxyCrossRealm.IsCrossRealmParty()) return null;
        var proxy = FFXIVClientStructs.FFXIV.Client.UI.Info.InfoProxyCrossRealm.Instance();
        if (proxy == null) return null;
        var groupIndex = proxy->LocalPlayerGroupIndex;
        var groups = proxy->CrossRealmGroups;
        if (groupIndex >= groups.Length) return null;
        var group = groups[groupIndex];
        var members = new List<(string, string)>();
        var leader = -1;
        var worlds = data.GetExcelSheet<Lumina.Excel.Sheets.World>();
        for (var i = 0; i < group.GroupMemberCount && i < group.GroupMembers.Length; i++)
        {
            var m = group.GroupMembers[i];
            var name = m.NameString;
            if (string.IsNullOrEmpty(name)) continue;
            var world = m.HomeWorld > 0 && worlds.TryGetRow((uint)m.HomeWorld, out var w) ? w.Name.ExtractText() : "";
            if (m.IsPartyLeader) leader = members.Count;
            members.Add((name, world));
        }
        if (members.Count < 2 || leader < 0) return null;
        return new PartyInfo(members[leader].Item1, members[leader].Item2, members);
    }

    /// <summary>My roster hash, from my own entry in the party list (the same source the host uses).</summary>
    private string? MyHash(PartyInfo p)
    {
        var mine = p.Members.FirstOrDefault(m => m.Name == playerState.CharacterName);
        return mine.Name is null ? null : PartyDiscovery.MemberHash(mine.Name, mine.World);
    }

    private bool TryBaseUri(out Uri baseUri)
    {
        baseUri = RelayApi.BaseUri(sessions.RelayUrl)!;
        return baseUri is not null;
    }

    /// <summary>Host in a party: keep the session registered for the party, with the current roster.</summary>
    private void UpdateRegistration(DateTime now)
    {
        if (registerInFlight) return;
        var sync = sessions.Sync;
        var hosting = sync is { IsHost: true, Status: SyncStatus.Online } && sync.Data.Imported && settings.MultiplayerConsent && settings.AutoPartySessions;

        // Stop advertising: session over, no longer host, left the party, or the leader changed (new key).
        if (Party is null && offering) ClearConsent(); // nothing to look for any more
        if (registration.Active is { } old && (!hosting || Party is null || Party.Key != old.Key || sync!.Info.Code != old.Code))
        {
            registration.Clear();
            if (lastRelay is { } b && lastToken is { } t)
                Fire(() => RelayApi.UnregisterPartyAsync(Http, b, old.Key, old.Code, t, CancellationToken.None), "unregister");
        }
        if (!hosting || Party is not { IsParty: true } p || RelayApi.BaseUri(sync!.Info.RelayUrl) is not { } baseUri) return;
        lastRelay = baseUri; // the session's own relay; the address in Settings may have changed since
        lastToken = sync.Info.Token;
        if (!registration.ShouldRegister(sync.Info.Code, p.Signature, now)) return;

        var code = sync.Info.Code;
        var token = sync.Info.Token!;
        registerInFlight = true;
        registration.Started(code, p.Signature, now);
        Task.Run(async () =>
        {
            System.Net.HttpStatusCode? answer = null;
            try
            {
                answer = await RelayApi.RegisterPartyStatusAsync(Http, baseUri, p.Key, code, token, p.Roster, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) // anything: the answer below must always come
            {
                log.Add(DebugCategory.Sync, "Party registration failed: " + ex.Message);
            }
            await OnFramework(() =>
            {
                registerInFlight = false;
                if (answer is { } a && (int)a is >= 200 and < 300)
                {
                    registration.Succeeded(p.Key, code, Steady.Now);
                    Status = $"Session shared with the party ({p.Members.Count} members)";
                    return;
                }
                registration.Failed(Steady.Now);
                var conflict = answer == System.Net.HttpStatusCode.Conflict;
                Status = conflict ? "Your party already has another LootKitty session" : "Couldn't share the session with the party; trying again in a minute";
                if (!conflict || conflictToldFor == code) return;
                conflictToldFor = code;
                sessions.LastMessage = "Your party already has another LootKitty session, so members won't join this one by themselves. End this one and press Start to join theirs, or give them this session's code.";
            }).ConfigureAwait(false);
        });
    }

    /// <summary>Of the session registered last, which may not be the current one any more.</summary>
    private string? lastToken;
    private Uri? lastRelay;

    /// <summary>Party member without a session: look for the party's session and join it.</summary>
    private void LookForPartySession(DateTime now)
    {
        if (lookupInFlight || PendingAfterConsent is not null || now < nextLookupUtc) return;
        if (Party is not { IsParty: true } p || sessions.IsMultiplayer || sessions.Busy || sessions.Engine is { IsActive: true }) return;
        if (!TryBaseUri(out var baseUri) || MyHash(p) is not { } me) return;
        if (!settings.MultiplayerConsent)
        {
            // Nothing is sent before the player agrees, not even this question. Asked once, and not in the middle of a duty.
            if (settings.PartyOfferDeclined) Status = "In a party; multiplayer isn't allowed yet (Settings)";
            else if (!InDuty)
            {
                AskConsent("You're in a party. LootKitty can look for your party's treasure map session and join it by itself.",
                    () => nextLookupUtc = Steady.Now, () => settings.PartyOfferDeclined = true);
                offering = true;
            }
            return;
        }
        nextLookupUtc = now + PartyDiscovery.LookupDelay(now - partyChangedUtc);
        lookupInFlight = true;
        Task.Run(async () =>
        {
            string? code = null;
            try
            {
                code = await RelayApi.LookupPartyAsync(Http, baseUri, p.Key, me, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) // anything: the answer below must always come
            {
                log.Add(DebugCategory.Sync, "Party lookup failed: " + ex.Message);
            }
            await OnFramework(() =>
            {
                lookupInFlight = false;
                Status = code is null ? "In a party; no party session yet" : $"Party session found ({SessionController.FormatCode(code)})";
                if (code is null || handledCodes.Contains(Handled(code)) || sessions.HasLeft(code)) return;
                if (sessions.IsMultiplayer || sessions.Busy || sessions.Engine is { IsActive: true } || !settings.MultiplayerConsent) return;
                handledCodes.Add(Handled(code));
                sessions.JoinMultiplayer(code);
            }).ConfigureAwait(false);
        });
    }

    // ---- One-time notice -----------------------------------------------------------------------------------------

    private void AskConsent(string text, Action accept, Action decline)
    {
        PendingText = text;
        PendingAfterConsent = accept;
        PendingIfDeclined = decline;
        offering = false;
    }

    /// <summary>The open question is only the offer to look for a session (not the answer to a Start press).</summary>
    private bool offering;

    private void ClearConsent()
    {
        PendingAfterConsent = null;
        PendingIfDeclined = null;
        offering = false;
    }

    /// <summary>Called by the notice window.</summary>
    public void AnswerConsent(bool accepted, Action saveSettings)
    {
        var accept = PendingAfterConsent;
        var decline = PendingIfDeclined;
        ClearConsent();
        if (accepted)
        {
            settings.MultiplayerConsent = true;
            saveSettings();
            sessions.OnConsentChanged();
            accept?.Invoke();
        }
        else
        {
            decline?.Invoke();
            saveSettings();
        }
    }

    private void Fire(Func<Task> call, string what) => Task.Run(async () =>
    {
        try
        {
            await call().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.Add(DebugCategory.Sync, $"Party {what} failed: " + ex.Message);
        }
    });
}

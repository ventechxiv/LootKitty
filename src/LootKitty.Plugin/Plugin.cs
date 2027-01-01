using LootKitty.Core.Diagnostics;
using LootKitty.Core.Persistence;
using LootKitty.Core.Settings;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace LootKitty.Plugin;

public sealed class Plugin : IDalamudPlugin
{
    private const string LongCommand = "/lootkitty";
    private const string ShortCommand = "/lk";

    private readonly IDalamudPluginInterface pi;
    private readonly ICommandManager commands;
    private readonly IChatGui chat;
    private readonly IClientState clientState;
    private readonly SettingsStore settingsStore;
    private readonly LootKittySettings settings;
    private readonly CapabilityProbe probe;
    private readonly WindowSystem windows = new("LootKitty");
    private readonly MainWindow mainWindow;
    private readonly DebugWindow debugWindow;
    private readonly WhatsNewWindow whatsNew;
    private readonly MapDetectionService detection;
    private readonly KittyExpressService express;
    private readonly SessionController sessions;
    private readonly PartySessionService partySessions;
    private readonly LostKittyService lostKitty;
    private readonly DungeonService dungeon;
    private readonly EconomyService economy;
    private readonly OverlayWindow overlay;
    private readonly Notifier notices;

    public Plugin(IDalamudPluginInterface pi, ICommandManager commands, IChatGui chat, IDataManager data, IClientState clientState,
        IPlayerState playerState, IPartyList party, IAetheryteList aetherytes, IObjectTable objects, ICondition condition, IFramework framework, IGameInventory inventory, IPluginLog log)
    {
        this.pi = pi;
        this.commands = commands;
        this.chat = chat;
        this.clientState = clientState;
        var config = pi.ConfigDirectory.FullName;
        var debugLog = new DebugLog(Steady.Clock);

        settingsStore = new SettingsStore(Path.Combine(config, "settings.json"));
        var loaded = settingsStore.Load();
        settings = loaded.Value;
        if (loaded.Message.Length > 0)
        {
            log.Warning("Settings: {Message}", loaded.Message);
            debugLog.Add(DebugCategory.Persistence, "Settings: " + loaded.Message);
        }

        var catalog = LuminaTreasureSource.Load(data, log);
        debugLog.Add(DebugCategory.Capability, $"Treasure catalog: {catalog.RankCount} map types, {catalog.SpotCount} spots, {catalog.Problems.Count} problems");

        var repository = new SessionRepository(config);
        var sessions = new SessionController(repository, playerState, framework, settings, SaveSettings, clientState, objects, log, debugLog);
        this.sessions = sessions;
        partySessions = new PartySessionService(framework, party, playerState, data, condition, sessions, settings, debugLog);
        probe = new CapabilityProbe(catalog, clientState, playerState, party, aetherytes, objects, condition, debugLog, log, Path.Combine(config, "probe-log.txt"));

        notices = new Notifier(chat, framework, settings, debugLog);
        detection = new MapDetectionService(framework, clientState, condition, notices, sessions, catalog, settings, debugLog);
        var (aetheryteData, zoneFallback) = LuminaAetheryteSource.Load(data, catalog, log);
        debugLog.Add(DebugCategory.Capability, $"Aetherytes: {aetheryteData.Count} with positions, {zoneFallback.Count} zone fallbacks");
        express = new KittyExpressService(sessions, catalog, aetheryteData, zoneFallback, settings, SaveSettings, framework, clientState, condition, aetherytes, party, notices, debugLog);
        lostKitty = new LostKittyService(sessions, settings, framework, clientState, objects, condition, party, notices, data, debugLog);
        partySessions.InTreasureDungeon = () => dungeon?.InTreasureDungeon == true;
        dungeon = new DungeonService(sessions, settings, framework, clientState, chat, notices, data, debugLog);
        economy = new EconomyService(sessions, settings, dungeon, express, inventory, framework, clientState, playerState, objects, data, notices, debugLog);
        mainWindow = new MainWindow(sessions, catalog, repository, settings, SaveSettings, party, detection, express, partySessions, lostKitty, dungeon, economy, ShowOverlay);
        overlay = new OverlayWindow(sessions, settings, SaveSettings, express, lostKitty, dungeon, economy, condition, tab => mainWindow.Open(tab));
        debugWindow = new DebugWindow(sessions, debugLog, probe, catalog) { IsOpen = settings.ShowDebugWindowOnStart };
        windows.AddWindow(mainWindow);
        windows.AddWindow(debugWindow);
        windows.AddWindow(overlay);
        whatsNew = new WhatsNewWindow(settings, SaveSettings);
        windows.AddWindow(whatsNew);
        whatsNew.ShowIfUpdated(typeof(Plugin).Assembly.GetName().Version ?? new Version(0, 0));
        windows.AddWindow(new MultiplayerNoticeWindow(partySessions, SaveSettings));
        pi.UiBuilder.Draw += windows.Draw;
        pi.UiBuilder.OpenMainUi += ToggleMain;
        pi.UiBuilder.OpenConfigUi += OpenSettings;
        clientState.Login += OnLogin;

        commands.AddHandler(LongCommand, new CommandInfo(OnCommand)
        {
            HelpMessage = "Open LootKitty. Also: express · lost · queue · vote · profit · ranks · overlay · flag · recap · changelog · debug · probe",
        });
        commands.AddHandler(ShortCommand, new CommandInfo(OnCommand) { HelpMessage = "Short for /lootkitty." });
    }

    public void Dispose()
    {
        commands.RemoveHandler(LongCommand);
        commands.RemoveHandler(ShortCommand);
        clientState.Login -= OnLogin;
        pi.UiBuilder.Draw -= windows.Draw;
        pi.UiBuilder.OpenMainUi -= ToggleMain;
        pi.UiBuilder.OpenConfigUi -= OpenSettings;
        windows.RemoveAllWindows();
        detection.Dispose();
        economy.Dispose();
        dungeon.Dispose();
        lostKitty.Dispose();
        express.Dispose();
        partySessions.Dispose();
        sessions.Dispose();
        notices.Dispose();
    }

    private void ToggleMain() => mainWindow.Toggle();

    private void ShowOverlay(bool show)
    {
        overlay.IsOpen = show;
        settings.ShowOverlay = show;
        SaveSettings();
    }

    private void OpenSettings() => mainWindow.Open(MainTab.Settings);

    private void OnLogin()
    {
        if (settings.OpenOnLogin) mainWindow.Open(MainTab.Dashboard);
    }

    private void SaveSettings()
    {
        try
        {
            settingsStore.Save(settings);
        }
        catch (IOException ex)
        {
            chat.PrintError("[LootKitty] Could not save settings: " + ex.Message);
        }
    }

    /// <summary>/lk flag: flags the current destination (the player typed the command, so this is their explicit action).</summary>
    private void PlaceFlagCommand()
    {
        if (express.Destination?.Location is not { } loc)
        {
            chat.Print("[LootKitty] No destination with a known location yet.");
            return;
        }
        var error = express.PlaceFlag(loc);
        chat.Print(error.Length == 0 ? $"[LootKitty] Flag placed: {loc.ZoneName} {loc.CoordinateText}" : "[LootKitty] " + error);
    }

    private void OnCommand(string command, string args)
    {
        switch (args.Trim().ToLowerInvariant())
        {
            case "":
                ToggleMain();
                break;
            case "express":
                mainWindow.Open(MainTab.KittyExpress);
                break;
            case "lost":
                mainWindow.Open(MainTab.Party);
                break;
            case "queue":
                mainWindow.Open(MainTab.MapQueue);
                break;
            case "vote":
                mainWindow.Open(MainTab.DoorDemocracy);
                break;
            case "profit":
                mainWindow.Open(MainTab.Profit);
                break;
            case "ranks":
                mainWindow.Open(MainTab.Leaderboards);
                break;
            case "recap":
                // The running session's recap (with its copy button) is on the Profit Tracker; finished ones are in history.
                mainWindow.Open(sessions.Engine is { IsActive: true } ? MainTab.Profit : MainTab.History);
                break;
            case "overlay":
                ShowOverlay(!overlay.IsOpen);
                break;
            case "flag":
                PlaceFlagCommand();
                break;
            case "changelog":
                whatsNew.ShowAll();
                break;
            case "debug":
                debugWindow.Toggle();
                break;
            case "probe":
                debugWindow.IsOpen = true;
                probe.Run();
                break;
            default:
                chat.Print("[LootKitty] /lk opens the window. Also: express · lost · queue · vote · profit · ranks · overlay · flag · recap · changelog · debug · probe");
                break;
        }
    }
}

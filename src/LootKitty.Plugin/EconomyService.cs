using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using LootKitty.Core.Diagnostics;
using LootKitty.Core.Economy;
using LootKitty.Core.Notifications;
using LootKitty.Core.Sessions;
using LootKitty.Core.Settings;
using LootKitty.Core.Sync;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Game.Inventory;
using Dalamud.Game.Inventory.InventoryEventArgTypes;
using Dalamud.Plugin.Services;
using Item = Lumina.Excel.Sheets.Item;

namespace LootKitty.Plugin;

/// <summary>
/// Loot, gil and teleport costs from the player's own inventory, and market prices from Universalis.
///
/// Verified 2026-12-07 against the installed Dalamud.dll (reflection): <c>IGameInventory.InventoryChanged</c> gives each
/// frame's <c>InventoryEventArgs</c>; <c>InventoryItemAddedArgs</c> / <c>InventoryItemRemovedArgs</c> /
/// <c>InventoryItemChangedArgs</c> (with <c>OldItemState</c>) carry a <c>GameInventoryItem</c> (<c>BaseItemId</c>,
/// <c>Quantity</c>, <c>IsHq</c>, <c>ContainerType</c>); moves, splits and merges are separate event types and are ignored.
/// Game data: <c>Item</c> row 1 is "Gil"; <c>Item.IsUntradable</c>; <c>Item.ItemSearchCategory</c> 0 = not on the market board.
/// Whether gil changes in the <c>Currency</c> container raise these events is an in-game check: every batch at a
/// treasure map is written to the debug log (Loot).
/// </summary>
internal sealed class EconomyService : IDisposable
{
    private const float AtTreasureDistance = 40f;
    private static readonly HttpClient Http = CreateHttp();

    private readonly SessionController sessions;
    private readonly LootKittySettings settings;
    private readonly DungeonService dungeon;
    private readonly KittyExpressService express;
    private readonly IGameInventory inventory;
    private readonly IFramework framework;
    private readonly Notifier notices;
    private readonly HashSet<Guid> summarized = [];
    private readonly IClientState clientState;
    private readonly IPlayerState playerState;
    private readonly IObjectTable objects;
    private readonly IDataManager data;
    private readonly DebugLog log;
    private readonly TreasureContextTracker context = new(TreasureContextTracker.DefaultGrace);
    private readonly LootDetector detector = new();
    private readonly ConcurrentQueue<Action> onFramework = new();
    private readonly HashSet<uint> wanted = [];
    private TreasureContext current = TreasureContext.None;
    private DateTime nextTick;
    private DateTime nextPublish;
    private DateTime nextFetch;
    private int priceFailures;
    private volatile bool fetching;

    public EconomyService(SessionController sessions, LootKittySettings settings, DungeonService dungeon, KittyExpressService express,
        IGameInventory inventory, IFramework framework, IClientState clientState, IPlayerState playerState, IObjectTable objects, IDataManager data, Notifier notices, DebugLog log)
    {
        this.sessions = sessions;
        this.settings = settings;
        this.dungeon = dungeon;
        this.express = express;
        this.inventory = inventory;
        this.framework = framework;
        this.notices = notices;
        this.clientState = clientState;
        this.playerState = playerState;
        this.objects = objects;
        this.data = data;
        this.log = log;
        Prices = new PriceBook(TimeProvider.System);
        inventory.InventoryChanged += OnInventoryChanged;
        express.TeleportStarted += OnTeleportStarted;
        framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        inventory.InventoryChanged -= OnInventoryChanged;
        express.TeleportStarted -= OnTeleportStarted;
        framework.Update -= OnUpdate;
    }

    public PriceBook Prices { get; }
    public TreasureContext Context => current;
    public string LastPriceMessage { get; private set; } = "";

    private (DateTime At, SessionData Data, ProfitReport Report)? cachedReport;

    /// <summary>The session's profit report, rebuilt at most once a second (the windows draw every frame).</summary>
    public ProfitReport Report(SessionEngine engine)
    {
        var now = DateTime.UtcNow;
        if (cachedReport is { } c && c.Data == engine.Data && now - c.At < TimeSpan.FromSeconds(1)) return c.Report;
        var report = ProfitCalculator.Build(engine.Data, engine.AllLoot, engine.AllExpenses, Price, DateTimeOffset.UtcNow);
        cachedReport = (now, engine.Data, report);
        return report;
    }

    /// <summary>Unit price of an item with the player's pricing settings.</summary>
    public PriceQuote? Price(uint itemId, bool hq) =>
        Prices.Quote(itemId, hq, settings.PriceMethod, settings.ManualPrices);

    /// <summary>Short note for estimates: which prices they use.</summary>
    public string PriceNote => settings.PriceMethod == PriceMethod.Manual || !settings.UseUniversalis
        ? "your own prices"
        : $"Universalis, {PriceBook.Label(settings.PriceMethod).ToLowerInvariant()}{(Prices.Market.Length > 0 ? ", " + Prices.Market : "")}";

    /// <summary>Items whose prices a view needs (e.g. leaderboards over history). Fetched with the session's own items.</summary>
    public void Want(IEnumerable<uint> itemIds)
    {
        foreach (var id in itemIds) wanted.Add(id);
    }

    // ---- Items -----------------------------------------------------------------------------------------------------

    public (string Name, ItemTrade Trade) Describe(uint itemId)
    {
        if (itemId == LootRecord.GilItemId) return ("Gil", ItemTrade.Gil);
        if (!data.GetExcelSheet<Item>().TryGetRow(itemId, out var item)) return ($"Item {itemId}", ItemTrade.NotMarketable);
        var trade = item.IsUntradable ? ItemTrade.Untradable : item.ItemSearchCategory.RowId == 0 ? ItemTrade.NotMarketable : ItemTrade.Marketable;
        return (item.Name.ExtractText(), trade);
    }

    /// <summary>Items whose name contains <paramref name="text"/> (for adding loot by hand).</summary>
    private (string Text, IReadOnlyList<(uint Id, string Name)> Results) lastSearch = ("", []);

    public IReadOnlyList<(uint Id, string Name)> Search(string text, int max = 12)
    {
        if (text.Trim().Length < 2) return [];
        if (lastSearch.Text == text) return lastSearch.Results;
        var results = new List<(uint, string)>();
        foreach (var item in data.GetExcelSheet<Item>())
        {
            var name = item.Name.ExtractText();
            if (name.Length == 0 || !name.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            results.Add((item.RowId, name));
            if (results.Count >= max) break;
        }
        lastSearch = (text, results);
        return results;
    }

    // ---- Detection ---------------------------------------------------------------------------------------------------

    private static bool Counted(GameInventoryType t) =>
        t is GameInventoryType.Inventory1 or GameInventoryType.Inventory2 or GameInventoryType.Inventory3 or GameInventoryType.Inventory4
            or GameInventoryType.Currency or GameInventoryType.Crystals
        || (t >= GameInventoryType.ArmoryOffHand && t <= GameInventoryType.ArmoryMainHand);

    private void OnInventoryChanged(IReadOnlyCollection<InventoryEventArgs> events) => Guard.Run(log, "EconomyService inventory", () => OnInventoryChangedCore(events));

    private void OnInventoryChangedCore(IReadOnlyCollection<InventoryEventArgs> events)
    {
        if (!settings.TrackLoot || sessions.Engine is not { IsActive: true } engine || sessions.Actions is null) return;
        var batch = new List<InventoryChange>();
        foreach (var e in events)
        {
            switch (e)
            {
                case InventoryItemAddedArgs a when Counted(a.Inventory):
                    batch.Add(new InventoryChange(a.Item.BaseItemId, a.Item.IsHq, a.Item.Quantity));
                    break;
                case InventoryItemRemovedArgs r when Counted(r.Inventory):
                    batch.Add(new InventoryChange(r.Item.BaseItemId, r.Item.IsHq, -r.Item.Quantity));
                    break;
                case InventoryItemChangedArgs c when Counted(c.Inventory):
                    if (c.OldItemState.BaseItemId == c.Item.BaseItemId && c.OldItemState.IsHq == c.Item.IsHq)
                    {
                        if (c.Item.Quantity != c.OldItemState.Quantity)
                            batch.Add(new InventoryChange(c.Item.BaseItemId, c.Item.IsHq, (long)c.Item.Quantity - c.OldItemState.Quantity));
                    }
                    else
                    {
                        if (!c.OldItemState.IsEmpty) batch.Add(new InventoryChange(c.OldItemState.BaseItemId, c.OldItemState.IsHq, -c.OldItemState.Quantity));
                        if (!c.Item.IsEmpty) batch.Add(new InventoryChange(c.Item.BaseItemId, c.Item.IsHq, c.Item.Quantity));
                    }
                    break;
            }
        }
        batch.RemoveAll(b => b.ItemId == 0 || b.Delta == 0);
        if (batch.Count == 0) return;

        var now = DateTimeOffset.UtcNow;
        var result = detector.Classify(batch, current, now);
        if (current.Active || result.TeleportCost is not null)
            log.Add(DebugCategory.Loot, $"Inventory: {string.Join(", ", batch.Select(b => $"{b.ItemId}{(b.Hq ? "HQ" : "")} {b.Delta:+#;-#}"))}"
                + (result.Ignored is { } why ? $" → ignored ({why})" : result.Loot.Count > 0 ? $" → {result.Loot.Count} loot" : ""));

        var me = engine.Data.Participants.FirstOrDefault(p => p.IsLocalPlayer)?.Key ?? sessions.LocalKey;
        var actions = sessions.Actions;
        foreach (var l in result.Loot)
        {
            var (name, trade) = Describe(l.ItemId);
            var r = actions.RecordLoot(new LootRecord
            {
                Id = Guid.NewGuid(), PlayerKey = me, MapId = l.MapId, ItemId = l.ItemId, ItemName = name, Quantity = l.Quantity, Hq = l.Hq,
                Trade = trade, InDungeon = l.InDungeon, Source = EconomySource.Detected, Utc = now,
            }, settings.ShareLoot);
            log.Add(DebugCategory.Loot, $"Loot: {l.Quantity} × {name}{(l.Hq ? " (HQ)" : "")}{(r.Ok ? "" : ": " + r.Message)}");
        }
        if (result.TeleportCost is { } cost && settings.TrackTeleportCosts)
        {
            var r = actions.RecordExpense(new ExpenseRecord
            {
                Id = Guid.NewGuid(), PlayerKey = me, MapId = result.TeleportMapId, Kind = ExpenseKind.Teleport, Amount = cost,
                Source = EconomySource.Detected, Utc = now, Note = "Kitty Express",
            }, settings.ShareLoot);
            log.Add(DebugCategory.Profit, $"Teleport cost {cost:N0} gil{(r.Ok ? "" : ": " + r.Message)}");
        }
    }

    private void OnTeleportStarted(long listedCost, Guid? mapId)
    {
        if (!settings.TrackTeleportCosts) return;
        detector.ArmTeleport(DateTimeOffset.UtcNow, listedCost, mapId);
        log.Add(DebugCategory.Profit, $"Kitty Express teleport, listed fee {listedCost:N0} gil: watching for the gil change");
    }

    // ---- Every second ----------------------------------------------------------------------------------------------

    private void OnUpdate(IFramework f) => Guard.Run(log, "EconomyService update", () => OnUpdateCore(f));

    private void OnUpdateCore(IFramework _)
    {
        while (onFramework.TryDequeue(out var a)) a();
        var now = DateTime.UtcNow;
        if (now < nextTick) return;
        nextTick = now + TimeSpan.FromSeconds(1);
        if (sessions.Engine is not { IsActive: true } engine)
        {
            current = TreasureContext.None;
            return;
        }

        current = context.Update(DateTimeOffset.UtcNow, engine.CurrentEntry?.Id, dungeon.InTreasureDungeon, AtTreasure(engine),
            SessionStateRules.IsInsideTreasureContent(engine.State) || engine.State == SessionState.RecordingRewards);

        RememberUnranked(engine);
        SummarizeFinishedMap(engine);
        if (settings.ShareLoot && sessions.Actions is SyncedSessionActions synced && now >= nextPublish)
        {
            nextPublish = now + TimeSpan.FromSeconds(2);
            synced.PublishOnePrivate();
        }
        if (settings.UseUniversalis && settings.PriceMethod != PriceMethod.Manual && !fetching && now >= nextFetch) FetchPrices(engine);
    }

    /// <summary>
    /// Once per finished map, a local chat line with what this PC recorded from it (yours, plus the party's if they
    /// share). Waits a little after the map is marked done so the coffer's items have arrived.
    /// </summary>
    private void SummarizeFinishedMap(SessionEngine engine)
    {
        if (!settings.LootNotices || !settings.TrackLoot) return;
        var utc = DateTimeOffset.UtcNow;
        if (Core.Overlay.OverlayModes.LastFinished(engine.Data, utc) is not { CompletedUtc: { } done } map || utc - done < LootSummaryDelay || !summarized.Add(map.Id)) return;
        var loot = engine.AllLoot.Where(r => r.MapId == map.Id && !r.Removed).ToList();
        if (loot.Count == 0) return;
        var line = ProfitCalculator.Line("map", "", loot, [], Price);
        notices.Post("loot:" + map.Id, TrainMessages.LootSummary(settings.PlayfulMessages, ProfitCalculator.MapLabel(map), line.DirectGil, loot.Count(r => !r.IsGil), line.EstimatedValue));
    }

    private static readonly TimeSpan LootSummaryDelay = TimeSpan.FromSeconds(20);

    private bool AtTreasure(SessionEngine engine)
    {
        if (engine.CurrentEntry?.Location is not { WorldX: { } x, WorldZ: { } z } loc || clientState.TerritoryType != loc.TerritoryId) return false;
        if (objects.LocalPlayer is not IBattleChara me) return false;
        var dx = me.Position.X - x;
        var dz = me.Position.Z - z;
        return MathF.Sqrt(dx * dx + dz * dz) <= AtTreasureDistance;
    }

    private void RememberUnranked(SessionEngine engine)
    {
        foreach (var p in engine.Data.Participants)
        {
            if (p.IsLocalPlayer) engine.SetUnranked(p.Key, settings.ExcludeMeFromRankings);
            else if (p.MemberId is { } id && sessions.Sync?.Statuses.TryGetValue(id, out var s) == true) engine.SetUnranked(p.Key, !s.Report.Ranked);
        }
    }

    // ---- Universalis ---------------------------------------------------------------------------------------------

    private static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var version = typeof(EconomyService).Assembly.GetName().Version?.ToString() ?? "dev";
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"LootKitty/{version}");
        return http;
    }

    private string Market()
    {
        if (!playerState.IsLoaded || playerState.HomeWorld.ValueNullable is not { } world) return "";
        return settings.PriceScope == PriceScope.World ? world.Name.ExtractText() : world.DataCenter.ValueNullable?.Name.ExtractText() ?? "";
    }

/// <summary>Waits longer after each failure (and at least as long as Universalis asks), so a busy or down service isn't hammered.</summary>
    private void PriceFailed(string why, TimeSpan? retryAfter)
    {
        priceFailures++;
        var wait = RetryDelay.After(priceFailures, retryAfter);
        nextFetch = DateTime.UtcNow + wait;
        LastPriceMessage = $"{why}; trying again in {(wait.TotalMinutes >= 1 ? $"{wait.TotalMinutes:0} min" : $"{wait.TotalSeconds:0} s")}.";
        log.Add(DebugCategory.Profit, LastPriceMessage);
    }

    private void FetchPrices(SessionEngine engine)
    {
        var market = Market();
        if (market.Length == 0) return;
        Prices.SetMarket(market);
        var ids = engine.AllLoot.Where(r => !r.Removed && r.SoldFor is null && r.Trade == ItemTrade.Marketable).Select(r => r.ItemId).Concat(wanted);
        var batch = Prices.TakeStale(ids);
        if (batch.Count == 0) return;
        // Far below Universalis' limit (25 requests/s): one request at a time, at least 3 s apart.
        nextFetch = DateTime.UtcNow + TimeSpan.FromSeconds(3);
        fetching = true;
        var url = $"https://universalis.app/api/v2/{Uri.EscapeDataString(market)}/{string.Join(',', batch)}?listings=1&entries=20";
        Task.Run(async () =>
        {
            try
            {
                using var response = await Http.GetAsync(url).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    var retryAfter = response.Headers.RetryAfter?.Delta;
                    onFramework.Enqueue(() => PriceFailed($"Universalis answered {(int)response.StatusCode}", retryAfter));
                    return;
                }
                var json = JsonNode.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
                var items = UniversalisParser.Parse(json, DateTimeOffset.UtcNow);
                onFramework.Enqueue(() =>
                {
                    priceFailures = 0;
                    if (Prices.Market != market) return;
                    Prices.Store(items.Values);
                    LastPriceMessage = $"Prices updated from Universalis ({market}, {items.Count} items).";
                    log.Add(DebugCategory.Profit, LastPriceMessage);
                });
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException)
            {
                onFramework.Enqueue(() => PriceFailed("Couldn't reach Universalis: " + ex.Message, null));
            }
            finally
            {
                fetching = false;
            }
        });
    }
}

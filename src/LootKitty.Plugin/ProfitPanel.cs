using System.Numerics;
using LootKitty.Core.Economy;
using LootKitty.Core.Queue;
using LootKitty.Core.Sessions;
using LootKitty.Core.Settings;
using Dalamud.Bindings.ImGui;

namespace LootKitty.Plugin;

/// <summary>
/// Profit Tracker tab: what was received (automatically from the player's inventory, or typed), its estimated market value,
/// costs, and profit per player, map, map type and dungeon. Realized gil and estimates are always shown apart.
/// </summary>
internal sealed class ProfitPanel(SessionController sessions, EconomyService economy, LootKittySettings settings, Action saveSettings)
{
    private string message = "";
    private string itemSearch = "";
    private uint addItemId;
    private string addItemName = "";
    private int addQuantity = 1;
    private bool addHq;
    private int addPlayer;
    private int addCostKind;
    private int addCostAmount;
    private string addCostNote = "";
    private readonly Dictionary<Guid, int> mapCosts = [];
    private Guid? editing;
    private int editQuantity;
    private int editSold;
    private bool editHasSale;
    private int editPrice;

    public void Draw()
    {
        DrawOptions();
        ImGui.Separator();
        if (sessions.Engine is not { } engine || sessions.Actions is not { } actions)
        {
            Theme.Hint("Start a session on the Dashboard; loot you receive at treasure maps then appears here.");
            return;
        }
        var report = ProfitCalculator.Build(engine.Data, engine.AllLoot, engine.AllExpenses, economy.Price, DateTimeOffset.UtcNow);
        DrawSummary(report);
        if (message.Length > 0) ImGui.TextColored(Theme.Pink, message);
        ImGui.Separator();
        if (ImGui.CollapsingHeader("By player", ImGuiTreeNodeFlags.DefaultOpen)) DrawLines("##byplayer", report.Players);
        if (ImGui.CollapsingHeader("By map")) DrawLines("##bymap", report.Maps);
        if (ImGui.CollapsingHeader("By map type")) DrawLines("##bytype", report.MapTypes);
        if (ImGui.CollapsingHeader("Treasure dungeons (loot found inside)")) DrawLines("##bydungeon", report.Dungeons);
        if (ImGui.CollapsingHeader("Loot", ImGuiTreeNodeFlags.DefaultOpen)) DrawLoot(engine, actions);
        if (ImGui.CollapsingHeader("Costs")) DrawCosts(engine, actions);
        if (ImGui.CollapsingHeader("Add loot by hand")) DrawAddLoot(engine, actions);
        ImGui.Separator();
        if (ImGui.Button("Copy recap for Discord"))
        {
            ImGui.SetClipboardText(RecapText(engine.Data, report));
            message = "Recap copied. Paste it into Discord.";
        }
    }

    public string RecapText(SessionData d, ProfitReport report) =>
        Recap.Build(d, report, DoorDemocracyPanel.ExcludedKeys(sessions, settings),
            new RecapOptions(settings.TeasingTitles, settings.RecapJokes && settings.PlayfulMessages, settings.LostKittyEnabled && settings.TrackLostKittyStats, economy.PriceNote),
            DateTimeOffset.Now);

    // ---- Options ---------------------------------------------------------------------------------------------------

    private void DrawOptions()
    {
        var changed = false;
        var track = settings.TrackLoot;
        if (ImGui.Checkbox("Record my loot at treasure maps", ref track))
        {
            settings.TrackLoot = track;
            changed = true;
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Items and gil that arrive in your own inventory at a treasure map or in its dungeon (and up to 3 minutes after, for loot rolls). Purchases and vendor sales are ignored. Items you only saw in the loot list are never counted.");
        if (sessions.IsMultiplayer)
        {
            ImGui.SameLine();
            var share = settings.ShareLoot;
            if (ImGui.Checkbox("Share my loot with the party", ref share))
            {
                settings.ShareLoot = share;
                changed = true;
            }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Sends your loot, gil and costs to the session so everyone sees party-wide profit. Off: they stay on this PC.");
        }
        var universalis = settings.UseUniversalis;
        if (ImGui.Checkbox("Get market prices from Universalis", ref universalis))
        {
            settings.UseUniversalis = universalis;
            changed = true;
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Asks universalis.app for the prices of your loot. Sends item ids and your world or data center name; never your character name.");
        if (settings.UseUniversalis)
        {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(170);
            var method = (int)settings.PriceMethod;
            if (ImGui.Combo("##pricemethod", ref method, Enum.GetValues<PriceMethod>().Select(PriceBook.Label).ToArray(), 4))
            {
                settings.PriceMethod = (PriceMethod)method;
                changed = true;
            }
            ImGui.SameLine();
            ImGui.SetNextItemWidth(110);
            var scope = (int)settings.PriceScope;
            if (ImGui.Combo("##pricescope", ref scope, ["My world", "My data center"], 2))
            {
                settings.PriceScope = (PriceScope)scope;
                changed = true;
            }
            if (economy.LastPriceMessage.Length > 0) ImGui.TextColored(Theme.Dim, economy.LastPriceMessage + " Market data: Universalis (universalis.app).");
        }
        if (changed) saveSettings();
    }

    // ---- Summary ---------------------------------------------------------------------------------------------------

    private void DrawSummary(ProfitReport r)
    {
        var t = r.Total;
        Theme.Heading("This session");
        if (!ImGui.BeginTable("##profitsummary", 2, ImGuiTableFlags.SizingStretchProp)) return;
        void Row(string label, string value, Vector4? color = null, string? tip = null)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextColored(Theme.Dim, label);
            if (tip is not null && ImGui.IsItemHovered()) ImGui.SetTooltip(tip);
            ImGui.TableNextColumn();
            ImGui.TextColored(color ?? Theme.Text, value);
        }
        Row("Direct gil (received)", ProfitCalculator.Gil(t.DirectGil));
        Row("Recorded sales", ProfitCalculator.Gil(t.Sales));
        Row("Estimated loot value", ProfitCalculator.Gil(t.EstimatedValue), Theme.Yellow, $"Unsold marketable items × market price ({economy.PriceNote}). An estimate, not gil in your pocket.");
        Row("Costs", $"{ProfitCalculator.Gil(t.Costs)} (maps {t.MapCosts:N0} · teleports {t.TeleportCosts:N0} · other {t.OtherCosts:N0})");
        Row("Realized profit", ProfitCalculator.Gil(t.Realized), t.Realized >= 0 ? Theme.Green : Theme.Red, "Gil actually received (direct gil and recorded sales) minus costs.");
        Row("Estimated net profit", ProfitCalculator.Gil(t.EstimatedNet), Theme.Gold, "Realized profit plus the estimated value of unsold loot.");
        Row("Per map / per hour", $"{(r.EstimatedPerMap is { } m ? ProfitCalculator.Gil(m) : "–")} / {(r.EstimatedPerHour is { } h ? ProfitCalculator.Gil(h) : "– (after 10 min)")}");
        if (t.Unpriced > 0 || t.NotValued > 0)
            Row("Not valued", $"{t.Unpriced} without a price yet · {t.NotValued} untradable or not on the market board");
        ImGui.EndTable();
    }

    private static void DrawLines(string id, IReadOnlyList<ProfitLine> lines)
    {
        if (lines.Count == 0)
        {
            Theme.Hint("Nothing recorded yet.");
            return;
        }
        if (!ImGui.BeginTable(id, 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp)) return;
        foreach (var h in new[] { "", "Direct gil", "Sales", "Est. value", "Costs", "Est. net" }) ImGui.TableSetupColumn(h);
        ImGui.TableHeadersRow();
        foreach (var l in lines)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(l.Label);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{l.DirectGil:N0}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{l.Sales:N0}");
            ImGui.TableNextColumn();
            ImGui.TextColored(Theme.Yellow, $"{l.EstimatedValue:N0}{(l.Unpriced > 0 ? $" (+{l.Unpriced} unpriced)" : "")}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{l.Costs:N0}");
            ImGui.TableNextColumn();
            ImGui.TextColored(Theme.Gold, $"{l.EstimatedNet:N0}");
        }
        ImGui.EndTable();
    }

    // ---- Loot list -------------------------------------------------------------------------------------------------

    private string? MyKey(SessionEngine engine) => engine.Data.Participants.FirstOrDefault(p => p.IsLocalPlayer)?.Key;

    private bool MayEdit(SessionEngine engine, ISessionActions actions, string playerKey, bool isPrivate) =>
        isPrivate || playerKey == MyKey(engine) || actions.CanHost;

    private void DrawLoot(SessionEngine engine, ISessionActions actions)
    {
        var all = engine.Data.Loot.Select(r => (r, Private: false)).Concat(engine.Data.PrivateLoot.Select(r => (r, Private: true)))
            .OrderByDescending(x => x.r.Utc).ToList();
        if (all.Count == 0)
        {
            Theme.Hint("No loot yet. It is recorded when items or gil arrive in your inventory at a treasure map.");
            return;
        }
        if (engine.Data.PrivateLoot.Count > 0)
            ImGui.TextColored(Theme.Dim, $"{engine.Data.PrivateLoot.Count} record(s) only on this PC{(settings.ShareLoot ? " (being shared)" : "")}.");
        if (!ImGui.BeginTable("##loot", 6, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp)) return;
        foreach (var h in new[] { "Item", "Qty", "Player", "Map", "Value", "" }) ImGui.TableSetupColumn(h);
        ImGui.TableHeadersRow();
        foreach (var (r, isPrivate) in all.Take(200))
        {
            ImGui.PushID(r.Id.ToString());
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            var color = r.Removed ? Theme.Gray : r.Trade == ItemTrade.Untradable ? Theme.Dim : Theme.Text;
            ImGui.TextColored(color, $"{r.ItemName}{(r.Hq ? " (HQ)" : "")}{(r.Removed ? " [removed]" : "")}{(isPrivate ? " · this PC" : "")}");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{(r.Source == EconomySource.Detected ? "Recorded from your inventory" : "Entered or corrected by hand")} · {r.Utc.ToLocalTime():HH:mm}{(r.InDungeon ? " · in the dungeon" : "")}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{r.Quantity:N0}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(r.PlayerKey.Split('@')[0]);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(r.MapId is { } m ? engine.Data.Queue.FirstOrDefault(e => e.Id == m)?.MapType ?? "?" : "–");
            ImGui.TableNextColumn();
            var (value, basis) = ProfitCalculator.Value(r, economy.Price);
            ImGui.TextColored(r.IsGil || r.SoldFor is not null ? Theme.Green : Theme.Yellow, value is { } v ? $"{v:N0}" : "–");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(basis);
            ImGui.TableNextColumn();
            if (MayEdit(engine, actions, r.PlayerKey, isPrivate))
            {
                if (ImGui.SmallButton(editing == r.Id ? "Close" : "Edit"))
                {
                    editing = editing == r.Id ? null : r.Id;
                    editQuantity = (int)Math.Min(int.MaxValue, r.Quantity);
                    editHasSale = r.SoldFor is not null;
                    editSold = (int)Math.Min(int.MaxValue, r.SoldFor ?? 0);
                    editPrice = (int)Math.Min(int.MaxValue, settings.ManualPrices.GetValueOrDefault(r.ItemId));
                }
                ImGui.SameLine();
                if (ImGui.SmallButton(r.Removed ? "Restore" : "Remove")) Show(actions.CorrectLoot(r.Id, r.Quantity, r.SoldFor, !r.Removed, r.MapId));
            }
            ImGui.PopID();
            if (editing == r.Id) DrawLootEditor(engine, actions, r);
        }
        ImGui.EndTable();
    }

    private void DrawLootEditor(SessionEngine engine, ISessionActions actions, LootRecord r)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.PushID("edit" + r.Id);
        ImGui.SetNextItemWidth(90);
        ImGui.InputInt("Qty", ref editQuantity);
        if (!r.IsGil)
        {
            ImGui.Checkbox("Sold", ref editHasSale);
            if (editHasSale)
            {
                ImGui.SetNextItemWidth(110);
                ImGui.InputInt("for (gil, total)", ref editSold, 1000);
            }
            if (r.Trade == ItemTrade.Marketable)
            {
                ImGui.SetNextItemWidth(110);
                ImGui.InputInt("My price per item (0 = market)", ref editPrice, 1000);
            }
        }
        if (ImGui.SmallButton("Save"))
        {
            Show(actions.CorrectLoot(r.Id, Math.Max(1, editQuantity), editHasSale ? Math.Max(0, editSold) : null, r.Removed, r.MapId));
            if (!r.IsGil && r.Trade == ItemTrade.Marketable)
            {
                if (editPrice > 0) settings.ManualPrices[r.ItemId] = editPrice;
                else settings.ManualPrices.Remove(r.ItemId);
                saveSettings();
            }
            editing = null;
        }
        ImGui.PopID();
        for (var i = 1; i < 6; i++) ImGui.TableNextColumn();
    }

    // ---- Costs -----------------------------------------------------------------------------------------------------

    private void DrawCosts(SessionEngine engine, ISessionActions actions)
    {
        var me = MyKey(engine);
        var all = engine.Data.Expenses.Select(r => (r, Private: false)).Concat(engine.Data.PrivateExpenses.Select(r => (r, Private: true)))
            .OrderByDescending(x => x.r.Utc).ToList();
        if (all.Count > 0 && ImGui.BeginTable("##costs", 5, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            foreach (var h in new[] { "Cost", "Amount", "Player", "Map", "" }) ImGui.TableSetupColumn(h);
            ImGui.TableHeadersRow();
            foreach (var (r, isPrivate) in all.Take(200))
            {
                ImGui.PushID(r.Id.ToString());
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextColored(r.Removed ? Theme.Gray : Theme.Text, $"{Kind(r.Kind)}{(r.Note.Length > 0 ? " · " + r.Note : "")}{(r.Removed ? " [removed]" : "")}{(isPrivate ? " · this PC" : "")}");
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(r.Source == EconomySource.Detected ? "The gil actually spent, read from your inventory" : "Entered by hand");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{r.Amount:N0}");
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(r.PlayerKey.Split('@')[0]);
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(r.MapId is { } m ? ProfitCalculator.MapLabel(engine.Data.Queue.FirstOrDefault(e => e.Id == m)) : "–");
                ImGui.TableNextColumn();
                if (MayEdit(engine, actions, r.PlayerKey, isPrivate) && ImGui.SmallButton(r.Removed ? "Restore" : "Remove"))
                    Show(actions.CorrectExpense(r.Id, r.Amount, r.Note, !r.Removed));
                ImGui.PopID();
            }
            ImGui.EndTable();
        }

        // What I paid for my maps.
        var myName = engine.Data.Participants.FirstOrDefault(p => p.IsLocalPlayer)?.Name;
        var unpriced = engine.Data.Queue.Where(e => e.Owner == myName && engine.AllExpenses.All(x => x.MapId != e.Id || x.Kind != ExpenseKind.MapPurchase || x.Removed)).ToList();
        if (me is not null && unpriced.Count > 0)
        {
            ImGui.Spacing();
            ImGui.TextColored(Theme.Dim, "What did you pay for your maps? (0 if you gathered them yourself)");
            foreach (var e in unpriced.Take(10))
            {
                ImGui.PushID("mapcost" + e.Id);
                ImGui.TextUnformatted(e.MapType);
                ImGui.SameLine();
                ImGui.SetNextItemWidth(110);
                var paid = mapCosts.GetValueOrDefault(e.Id);
                if (ImGui.InputInt("gil", ref paid, 1000)) mapCosts[e.Id] = Math.Max(0, paid);
                ImGui.SameLine();
                if (ImGui.SmallButton("Save"))
                {
                    Show(actions.RecordExpense(new ExpenseRecord
                    {
                        Id = Guid.NewGuid(), PlayerKey = me, MapId = e.Id, Kind = ExpenseKind.MapPurchase, Amount = paid,
                        Source = EconomySource.Manual, Note = "map",
                    }, settings.ShareLoot));
                    mapCosts.Remove(e.Id);
                }
                ImGui.PopID();
            }
        }

        ImGui.Spacing();
        ImGui.TextColored(Theme.Dim, "Other cost");
        ImGui.SetNextItemWidth(120);
        ImGui.Combo("##costkind", ref addCostKind, ["Map purchase", "Teleport", "Other"], 3);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(110);
        ImGui.InputInt("gil##costamount", ref addCostAmount, 1000);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(140);
        ImGui.InputTextWithHint("##costnote", "note", ref addCostNote, EconomyLimits.MaxNoteLength);
        ImGui.SameLine();
        ImGui.BeginDisabled(me is null || addCostAmount <= 0);
        if (ImGui.SmallButton("Add cost"))
        {
            Show(actions.RecordExpense(new ExpenseRecord
            {
                Id = Guid.NewGuid(), PlayerKey = me!, MapId = engine.CurrentEntry?.Id, Kind = (ExpenseKind)addCostKind, Amount = addCostAmount,
                Note = addCostNote.Trim(), Source = EconomySource.Manual,
            }, settings.ShareLoot));
            addCostAmount = 0;
            addCostNote = "";
        }
        ImGui.EndDisabled();
    }

    private static string Kind(ExpenseKind k) => k switch
    {
        ExpenseKind.MapPurchase => "Map purchase",
        ExpenseKind.Teleport => "Teleport",
        _ => "Other",
    };

    // ---- Add by hand -----------------------------------------------------------------------------------------------

    private void DrawAddLoot(SessionEngine engine, ISessionActions actions)
    {
        Theme.Hint("For loot LootKitty missed, or for players without LootKitty (host).");
        ImGui.SetNextItemWidth(220);
        ImGui.InputTextWithHint("##itemsearch", "Search items (or type gil)", ref itemSearch, 64);
        var isGil = itemSearch.Trim().Equals("gil", StringComparison.OrdinalIgnoreCase);
        if (isGil)
        {
            addItemId = LootRecord.GilItemId;
            addItemName = "Gil";
        }
        else
        {
            foreach (var (id, name) in economy.Search(itemSearch))
                if (ImGui.Selectable($"{name}##item{id}", addItemId == id))
                {
                    addItemId = id;
                    addItemName = name;
                }
        }
        if (addItemId == 0) return;
        ImGui.TextColored(Theme.Gold, addItemName);
        ImGui.SetNextItemWidth(110);
        ImGui.InputInt(addItemId == LootRecord.GilItemId ? "gil" : "quantity", ref addQuantity, 1);
        if (addItemId != LootRecord.GilItemId)
        {
            ImGui.SameLine();
            ImGui.Checkbox("HQ", ref addHq);
        }
        var players = actions.CanHost ? engine.Data.Participants : engine.Data.Participants.Where(p => p.IsLocalPlayer).ToList();
        if (players.Count == 0) return;
        addPlayer = Math.Clamp(addPlayer, 0, players.Count - 1);
        ImGui.SetNextItemWidth(160);
        ImGui.Combo("Player##lootplayer", ref addPlayer, players.Select(p => p.Name).ToArray(), players.Count);
        ImGui.BeginDisabled(addQuantity < 1);
        if (ImGui.Button("Add loot"))
        {
            var (name, trade) = economy.Describe(addItemId);
            var current = engine.CurrentEntry;
            Show(actions.RecordLoot(new LootRecord
            {
                Id = Guid.NewGuid(), PlayerKey = players[addPlayer].Key, MapId = current?.Id, ItemId = addItemId, ItemName = name,
                Quantity = addQuantity, Hq = addHq && addItemId != LootRecord.GilItemId, Trade = trade, Source = EconomySource.Manual,
                InDungeon = engine.State is SessionState.InsideTreasureDungeon or SessionState.DungeonDecision,
            }, settings.ShareLoot || !players[addPlayer].IsLocalPlayer));
            addQuantity = 1;
            addHq = false;
        }
        ImGui.EndDisabled();
        if (engine.CurrentEntry is { } cur) ImGui.TextColored(Theme.Dim, $"Counted for the current map: {ProfitCalculator.MapLabel(cur)}");
    }

    private void Show(OperationResult r) => message = r.Ok ? "" : r.Message;
}

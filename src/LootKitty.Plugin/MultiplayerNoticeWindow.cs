using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace LootKitty.Plugin;

/// <summary>
/// The one-time notice before LootKitty first uses the relay. Shown only while a party session is waiting on it; after
/// "OK" the consent setting is on and multiplayer is automatic from then on (it can be turned off in Settings).
/// </summary>
internal sealed class MultiplayerNoticeWindow : Window
{
    private readonly PartySessionService party;
    private readonly Action saveSettings;

    public MultiplayerNoticeWindow(PartySessionService party, Action saveSettings)
        : base("LootKitty · Play together###LootKittyNotice", ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoCollapse)
    {
        this.party = party;
        this.saveSettings = saveSettings;
        IsOpen = true;
        RespectCloseHotkey = false;
        ShowCloseButton = false;
    }

    public override bool DrawConditions() => party.PendingAfterConsent is not null;

    public override void PreDraw() => Theme.Push();

    public override void PostDraw() => Theme.Pop();

    public override void Draw()
    {
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + 420);
        ImGui.TextColored(Theme.Gold, party.PendingText);
        ImGui.Spacing();
        ImGui.TextUnformatted("To play together, LootKitty sends this to the LootKitty relay (a server on Cloudflare) while you're in a session:");
        ImGui.BulletText("your character name and world");
        ImGui.BulletText("what you do in the session: maps, queue, state");
        ImGui.BulletText("hashed names of your party, so only they can find the session");
        ImGui.BulletText("for Lost Kitty: your zone and instance and whether you're loading, teleporting or busy (Settings: \"Share my zone\"); a rough distance to the treasure only if you turn on \"Share my distance\". Never your position.");
        ImGui.TextUnformatted("Nothing else, and nothing when you're not in a session. You'll only be asked once; turn it off any time in Settings.");
        ImGui.PopTextWrapPos();
        ImGui.Spacing();
        if (ImGui.Button("OK, play together", new Vector2(180, 0))) party.AnswerConsent(true, saveSettings);
        ImGui.SameLine();
        if (ImGui.Button("Not now (keep it on this PC)", new Vector2(220, 0))) party.AnswerConsent(false, saveSettings);
    }
}

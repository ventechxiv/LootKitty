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

    /// <summary>BulletText doesn't wrap, which made this window as wide as its longest line.</summary>
    private static void Bullet(string text)
    {
        ImGui.Bullet();
        ImGui.SameLine();
        ImGui.TextWrapped(text);
    }

    public override void Draw()
    {
        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + 420);
        ImGui.TextColored(Theme.Gold, party.PendingText);
        ImGui.Spacing();
        ImGui.TextUnformatted("To play together, LootKitty sends this to the LootKitty relay (a server on Cloudflare) while you're in a session:");
        Bullet("your character name and world");
        Bullet("what you do in the session: maps, queue, state, votes");
        Bullet("as host: name and world of players you add by hand");
        Bullet("hashed names of your party, so only they can find the session");
        Bullet("for Lost Kitty: your zone and instance and whether you're loading, teleporting or busy (Settings: \"Share my zone\"); a rough distance to the treasure only if you turn on \"Share my distance\". Never your position.");
        ImGui.TextUnformatted("In a party without a session, it only asks the relay whether your party has one, with hashed names. Nothing else is sent. After OK you won't be asked again; turn it off any time in Settings.");
        ImGui.PopTextWrapPos();
        ImGui.Spacing();
        if (ImGui.Button("OK, play together", new Vector2(180, 0))) party.AnswerConsent(true, saveSettings);
        ImGui.SameLine();
        if (ImGui.Button("Not now (keep it on this PC)", new Vector2(220, 0))) party.AnswerConsent(false, saveSettings);
    }
}

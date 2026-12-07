using LootKitty.Core.Diagnostics;
using LootKitty.Core.Notifications;
using LootKitty.Core.Settings;
using Dalamud.Plugin.Services;

namespace LootKitty.Plugin;

/// <summary>
/// Every LootKitty chat notice goes through here: local chat only (nothing is sent anywhere), off with
/// Settings → Chat notices, one key at most once per its cooldown, and at most one line every two seconds so a
/// loading screen doesn't flood the log. Replies to the player's own commands print directly instead.
/// </summary>
internal sealed class Notifier : IDisposable
{
    private readonly IChatGui chat;
    private readonly IFramework framework;
    private readonly LootKittySettings settings;
    private readonly DebugLog log;
    private readonly NoticeQueue queue = new(TimeProvider.System, TimeSpan.FromSeconds(2));

    public Notifier(IChatGui chat, IFramework framework, LootKittySettings settings, DebugLog log)
    {
        this.chat = chat;
        this.framework = framework;
        this.settings = settings;
        this.log = log;
        framework.Update += OnUpdate;
    }

    public void Dispose() => framework.Update -= OnUpdate;

    /// <summary>Queues a notice. <paramref name="always"/>: shown even with chat notices off (someone asked for you).</summary>
    public void Post(string key, string text, TimeSpan? cooldown = null, bool always = false)
    {
        if (!always && !settings.ChatNotifications) return;
        queue.Enqueue(key, text, cooldown);
    }

    private void OnUpdate(IFramework _)
    {
        if (queue.Waiting == 0) return;
        try
        {
            if (queue.Next() is { } text) chat.Print("[LootKitty] " + text);
        }
        catch (Exception ex)
        {
            log.Add(DebugCategory.Capability, "Notice failed: " + ex.Message);
        }
    }
}

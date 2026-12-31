namespace LootKitty.Core.Sync;

/// <summary>
/// When the host (re)registers its session for the party: at once when the session or the party changes, every
/// <see cref="PartyDiscovery.RegisterRefresh"/> while it works, and a minute after a failure (another session may hold the
/// party's entry; asking every second would only use up the relay's free quota).
/// </summary>
public sealed class PartyRegistration
{
    public static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(1);

    private (string Code, string Signature)? attempted;
    private DateTime next = DateTime.MinValue;

    /// <summary>The registration in place, to be removed when hosting ends.</summary>
    public (string Key, string Code)? Active { get; private set; }

    public bool ShouldRegister(string code, string signature, DateTime now) => attempted != (code, signature) || now >= next;

    public void Started(string code, string signature, DateTime now)
    {
        attempted = (code, signature);
        next = now + RetryAfterFailure;
    }

    public void Succeeded(string partyKey, string code, DateTime now)
    {
        Active = (partyKey, code);
        next = now + PartyDiscovery.RegisterRefresh;
    }

    public void Failed(DateTime now) => next = now + RetryAfterFailure;

    /// <summary>Hosting ended or the party changed: forget it, so the next session registers at once.</summary>
    public void Clear()
    {
        Active = null;
        attempted = null;
    }
}

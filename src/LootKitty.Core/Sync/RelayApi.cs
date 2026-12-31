using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace LootKitty.Core.Sync;

public sealed record CreatedSession(string Code, Guid SessionId);

/// <summary>HTTP part of the protocol: creating a session, and building the WebSocket address.</summary>
public static class RelayApi
{
    public const string CodeAlphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    /// <summary>Upper-cases, drops spaces and dashes; null if it can't be a session code.</summary>
    public static string? NormalizeCode(string input)
    {
        var code = new string(input.Where(c => !char.IsWhiteSpace(c) && c != '-').Select(char.ToUpperInvariant).ToArray());
        return code.Length == 8 && code.All(c => CodeAlphabet.Contains(c)) ? code : null;
    }

    /// <summary>http(s) base address of the relay, or null if it isn't one.</summary>
    public static Uri? BaseUri(string relayUrl)
    {
        if (!Uri.TryCreate(relayUrl.Trim().TrimEnd('/'), UriKind.Absolute, out var u)) return null;
        return u.Scheme is "http" or "https" ? u : null;
    }

    public static Uri WebSocketUri(Uri baseUri, string code)
    {
        var b = new UriBuilder(baseUri) { Scheme = baseUri.Scheme == "https" ? "wss" : "ws" };
        b.Path = b.Path.TrimEnd('/') + $"/v1/sessions/{code}/ws";
        return b.Uri;
    }

    public static async Task<bool> RegisterPartyAsync(HttpClient http, Uri baseUri, string partyKey, string code, string token, IReadOnlyList<string> roster, CancellationToken ct) =>
        (int)await RegisterPartyStatusAsync(http, baseUri, partyKey, code, token, roster, ct).ConfigureAwait(false) is >= 200 and < 300;

    /// <summary>Conflict: another live session is registered for this party.</summary>
    public static async Task<System.Net.HttpStatusCode> RegisterPartyStatusAsync(HttpClient http, Uri baseUri, string partyKey, string code, string token, IReadOnlyList<string> roster, CancellationToken ct)
    {
        using var r = await http.PostAsJsonAsync(Endpoint(baseUri, $"/v1/party/{partyKey}/register"), new { code, token, roster }, ct).ConfigureAwait(false);
        return r.StatusCode;
    }

    public static async Task UnregisterPartyAsync(HttpClient http, Uri baseUri, string partyKey, string code, string token, CancellationToken ct)
    {
        using var r = await http.PostAsJsonAsync(Endpoint(baseUri, $"/v1/party/{partyKey}/unregister"), new { code, token }, ct).ConfigureAwait(false);
    }

    /// <summary>The party's session code, or null if it has none (or this player isn't on its roster).</summary>
    public static async Task<string?> LookupPartyAsync(HttpClient http, Uri baseUri, string partyKey, string memberHash, CancellationToken ct)
    {
        using var r = await http.PostAsJsonAsync(Endpoint(baseUri, $"/v1/party/{partyKey}/lookup"), new { member = memberHash }, ct).ConfigureAwait(false);
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        r.EnsureSuccessStatusCode();
        var body = JsonNode.Parse(await r.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return NormalizeCode(body?["code"]?.GetValue<string>() ?? "");
    }

    private static Uri Endpoint(Uri baseUri, string path)
    {
        var b = new UriBuilder(baseUri);
        b.Path = b.Path.TrimEnd('/') + path;
        return b.Uri;
    }

    public static async Task<CreatedSession> CreateSessionAsync(HttpClient http, Uri baseUri, string name, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(Endpoint(baseUri, "/v1/sessions"), new { name }, ct).ConfigureAwait(false);
        if ((int)response.StatusCode is 429 or 503)
            throw new HttpRequestException("The free relay is busy or over today's limit. Try again later, or play in local mode.");
        response.EnsureSuccessStatusCode();
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return new CreatedSession(body!["code"]!.GetValue<string>(), Guid.Parse(body["sessionId"]!.GetValue<string>()));
    }
}

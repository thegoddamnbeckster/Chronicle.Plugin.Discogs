using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Chronicle.Plugins;
using Serilog;

namespace Chronicle.Plugin.Discogs;

/// <summary>What the owner entered. A personal token wins over a key and secret (it can also read the owner's account).</summary>
internal sealed record Credentials(string? Key, string? Secret, string? Token)
{
    public static readonly Credentials None = new(null, null, null);
    public bool HasToken => !string.IsNullOrEmpty(Token);
    public bool HasKeyAndSecret => !string.IsNullOrEmpty(Key) && !string.IsNullOrEmpty(Secret);
    public bool Any => HasToken || HasKeyAndSecret;

    /// <summary>The Authorization header value. Never logged, never put in an address.</summary>
    public string? Header => HasToken ? $"Discogs token={Token}" : HasKeyAndSecret ? $"Discogs key={Key}, secret={Secret}" : null;

    /// <summary>A short, non-reversible tag that tells two credential sets apart (for the rejected-credential latch).</summary>
    public string Fingerprint
    {
        get
        {
            var text = $"{Key}|{Secret}|{Token}";
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text));
            return Convert.ToHexString(hash, 0, 6);
        }
    }
}

/// <summary>
/// HTTP wrapper for the Discogs API (https://api.discogs.com).
///
/// Pace: Discogs allows 60 requests a minute to an authenticated client (measured; a burst was refused with 429 at about the 20th request
/// after steady use). Requests are spaced <see cref="Interval"/> apart, one limiter per plugin so every caller shares the allowance. A caller
/// that would have to wait longer than <see cref="MaxWait"/> is refused with the rate-limit form (HTTP 429 and <c>Data["RetryAfter"]</c>), which
/// Chronicle reads as "leave the item pending", never as "not found". The plugin never sleeps past a call's deadline.
///
/// Failures are told to Chronicle by their kind: 401 is <see cref="PluginAuthException"/> (and latches, so a wrong credential costs one request,
/// not one per item); 404 is "no such record" (null); 429 and 5xx and an unreadable answer are pauses; a 403 is one record or call that this
/// account may not read, thrown with its status so the caller can note it without treating the credential as bad.
/// </summary>
internal sealed class DiscogsClient : IDisposable
{
    public const string BaseUrl = "https://api.discogs.com";
    public const string PluginId = "chronicle.plugin.discogs";
    public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(1100);
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(6);
    public static readonly TimeSpan LatchFor = TimeSpan.FromMinutes(15);
    public const int PerPage = 100;

    private readonly HttpClient _http;
    private readonly ILogger _log;
    private readonly TimeSpan _interval;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTimeOffset> _now;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _next = DateTimeOffset.MinValue;
    private DateTimeOffset _coolUntil = DateTimeOffset.MinValue;
    private Credentials _credentials;
    private string? _latchedFingerprint;
    private DateTimeOffset _latchedUntil = DateTimeOffset.MinValue;

    /// <summary>Requests sent so far (the tests check each call's budget against this).</summary>
    public int Requests { get; private set; }

    public DiscogsClient(HttpClient http, Credentials credentials, TimeSpan? interval = null, ILogger? log = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Func<DateTimeOffset>? now = null)
    {
        _http = http;
        _credentials = credentials;
        _interval = interval ?? Interval;
        _log = log ?? Serilog.Core.Logger.None;
        _delay = delay ?? Task.Delay;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public static string UserAgent(string version) => $"Chronicle.Plugin.Discogs/{version}";

    public Credentials Credentials => _credentials;

    /// <summary>New credentials clear the rejected-credential latch.</summary>
    public void SetCredentials(Credentials credentials)
    {
        _credentials = credentials;
        _latchedFingerprint = null;
        _latchedUntil = DateTimeOffset.MinValue;
    }

    // ── records ───────────────────────────────────────────────────────────────

    public Task<JsonElement?> GetArtistAsync(long id, CancellationToken ct) => GetAsync($"/artists/{id}", ct);
    public Task<JsonElement?> GetMasterAsync(long id, CancellationToken ct) => GetAsync($"/masters/{id}", ct);
    public Task<JsonElement?> GetReleaseAsync(long id, CancellationToken ct) => GetAsync($"/releases/{id}", ct);
    public Task<JsonElement?> GetLabelAsync(long id, CancellationToken ct) => GetAsync($"/labels/{id}", ct);

    /// <summary>One page of an artist's releases (Discogs answers at most 100 a page, and appears to stop at 1000 in all).</summary>
    public Task<JsonElement?> ArtistReleasesPageAsync(long id, int page, CancellationToken ct) =>
        GetAsync($"/artists/{id}/releases?per_page={PerPage}&page={page}&sort=year&sort_order=asc", ct);

    /// <summary>One page of a master's pressings.</summary>
    public Task<JsonElement?> MasterVersionsPageAsync(long id, int page, CancellationToken ct) =>
        GetAsync($"/masters/{id}/versions?per_page={PerPage}&page={page}", ct);

    public Task<JsonElement?> SearchAsync(string type, string? query, string? artist, string? title, int perPage, CancellationToken ct)
    {
        var q = new List<string> { $"type={Uri.EscapeDataString(type)}", $"per_page={perPage}" };
        if (!string.IsNullOrWhiteSpace(query)) q.Add($"q={Uri.EscapeDataString(TextRules.QueryText(query))}");
        if (!string.IsNullOrWhiteSpace(artist)) q.Add($"artist={Uri.EscapeDataString(TextRules.QueryText(artist))}");
        if (!string.IsNullOrWhiteSpace(title)) q.Add($"release_title={Uri.EscapeDataString(TextRules.QueryText(title))}");
        return GetAsync("/database/search?" + string.Join('&', q), ct);
    }

    /// <summary>Any path under the API (the account's own pages: a user, their collection, wantlist, lists). Same pacing, same failures.</summary>
    public Task<JsonElement?> GetPathAsync(string pathAndQuery, CancellationToken ct) => GetAsync(pathAndQuery, ct);

    /// <summary>"Signed in as ..." for a token, null when no token is set or Discogs does not know it.</summary>
    public Task<JsonElement?> IdentityAsync(CancellationToken ct) => GetAsync("/oauth/identity", ct);

    // ── transport ─────────────────────────────────────────────────────────────

    private async Task<JsonElement?> GetAsync(string pathAndQuery, CancellationToken ct)
    {
        if (!_credentials.Any)
            throw new PluginAuthException(PluginId, "Discogs needs a Consumer Key and Secret, or a personal access token, in the plugin's settings.");
        if (_latchedFingerprint == _credentials.Fingerprint && _now() < _latchedUntil)
            throw new PluginAuthException(PluginId, "Discogs rejected these credentials a moment ago. Check the Consumer Key and Secret (or the token) in the plugin's settings.");

        using var response = await SendAsync(pathAndQuery, ct).ConfigureAwait(false);

        switch (response.StatusCode)
        {
            case HttpStatusCode.NotFound:
                return null;
            case HttpStatusCode.Unauthorized:
                _latchedFingerprint = _credentials.Fingerprint;
                _latchedUntil = _now() + LatchFor;
                throw new PluginAuthException(PluginId, "Discogs rejected the credentials (HTTP 401). Check the Consumer Key and Secret, or the token, in the plugin's settings.");
            case HttpStatusCode.TooManyRequests:
            {
                var wait = RetryAfter(response);
                _coolUntil = _now() + wait;
                throw RateLimited(wait);
            }
        }

        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Discogs answered {(int)response.StatusCode} {response.ReasonPhrase}", null, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (body.TrimStart().StartsWith('<'))
            throw new HttpRequestException("Discogs answered with a web page instead of data (a block page or an outage).", null, HttpStatusCode.ServiceUnavailable);
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new HttpRequestException("Discogs returned an answer this plugin could not read.", ex, HttpStatusCode.BadGateway);
        }
    }

    private static HttpRequestException RateLimited(TimeSpan wait) =>
        new($"Discogs is rate limiting requests (retry in about {wait.TotalSeconds:0}s)", null, HttpStatusCode.TooManyRequests)
        { Data = { ["RetryAfter"] = wait } };

    private static TimeSpan RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        if (header?.Delta is { } delta && delta > TimeSpan.Zero) return delta;
        return TimeSpan.FromSeconds(60);   // Discogs sends no Retry-After; its window is a moving minute
    }

    private async Task<HttpResponseMessage> SendAsync(string pathAndQuery, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = _now();
            if (_coolUntil > now)
                throw RateLimited(_coolUntil - now);

            var slot = _next > now ? _next : now;
            var wait = slot - now;
            if (wait > MaxWait) throw RateLimited(wait);
            if (wait > TimeSpan.Zero) await _delay(wait, ct).ConfigureAwait(false);

            using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + pathAndQuery);
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.TryAddWithoutValidation("Authorization", _credentials.Header);
            Requests++;
            _next = slot + _interval;
            var response = await _http.SendAsync(request, ct).ConfigureAwait(false);

            // Discogs says how many requests are left in the minute; near the end, back off before the next one rather than be refused.
            if (response.Headers.TryGetValues("X-Discogs-Ratelimit-Remaining", out var values)
                && int.TryParse(values.FirstOrDefault(), out var remaining) && remaining <= 2)
                _next = _now() + TimeSpan.FromSeconds(5);
            return response;
        }
        finally { _gate.Release(); }
    }

    public void Dispose() => _gate.Dispose();
}

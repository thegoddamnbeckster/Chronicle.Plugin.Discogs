using Serilog;

namespace Chronicle.Plugin.Discogs;

/// <summary>
/// The plugin's one <see cref="DiscogsClient"/>. The metadata provider, the record job and the account import all go through it, because the
/// 60 requests a minute Discogs allows is for the account, not for each caller.
/// </summary>
internal static class DiscogsHub
{
    private static readonly object Gate = new();
    private static DiscogsClient? _client;
    private static HttpClient? _http;

    public static DiscogsClient Configure(Credentials credentials, string version, ILogger log)
    {
        lock (Gate)
        {
            if (_client is not null) { _client.SetCredentials(credentials); return _client; }
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            _http.DefaultRequestHeaders.UserAgent.TryParseAdd(DiscogsClient.UserAgent(version));
            _client = new DiscogsClient(_http, credentials, log: log);
            return _client;
        }
    }

    /// <summary>The shared client, or null before anything has configured it.</summary>
    public static DiscogsClient? Current { get { lock (Gate) return _client; } }
}

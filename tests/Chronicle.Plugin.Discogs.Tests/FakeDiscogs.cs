using System.Net;
using System.Text;
using System.Text.Json;
using Chronicle.Plugin.Discogs;

namespace Chronicle.Plugin.Discogs.Tests;

/// <summary>A stand-in for api.discogs.com that answers from real recorded responses, records every request, and can fail on demand.</summary>
internal sealed class FakeDiscogs : HttpMessageHandler
{
    public static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name), Encoding.UTF8).TrimStart('﻿');

    public static JsonElement Json(string fixture) => JsonDocument.Parse(Fixture(fixture)).RootElement.Clone();

    private readonly List<(Func<string, bool> Match, Func<string> Body)> _routes = [];

    /// <summary>Every request, as the unescaped path and query.</summary>
    public List<string> Urls { get; } = [];
    /// <summary>The Authorization header of every request.</summary>
    public List<string?> Authorizations { get; } = [];
    public int Requests => Urls.Count;

    public HttpStatusCode? FailWith { get; set; }
    public int FailTimes { get; set; } = int.MaxValue;
    public string? Body200 { get; set; }
    public Dictionary<string, string> Headers { get; } = [];

    public List<TimeSpan> Delays { get; } = [];

    /// <summary>The client's clock. A wait moves it forward by the wait, as a real one would.</summary>
    public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-12-05T12:00:00Z");

    public FakeDiscogs Route(Func<string, bool> match, string fixture) { _routes.Add((match, () => Fixture(fixture))); return this; }
    public FakeDiscogs RouteBody(Func<string, bool> match, string body) { _routes.Add((match, () => body)); return this; }

    public static readonly Credentials KeyAndSecret = new("test-key", "test-secret", null);
    public static readonly Credentials Token = new(null, null, "test-token");

    /// <summary>A client with no real waiting (the waits are recorded in <see cref="Delays"/>) and a clock that never moves, so the pacing is exact.</summary>
    public DiscogsClient Client(Credentials? credentials = null, TimeSpan? interval = null) =>
        new(new HttpClient(this), credentials ?? KeyAndSecret, interval ?? TimeSpan.Zero,
            delay: (span, _) => { Delays.Add(span); Now += span; return Task.CompletedTask; }, now: () => Now);

    public DiscogsMetadataProvider Provider(Credentials? credentials = null) => new(Client(credentials));

    public const string EmptySearch = "{\"pagination\":{\"page\":1,\"pages\":0,\"per_page\":10,\"items\":0,\"urls\":{}},\"results\":[]}";

    /// <summary>The recorded answers: 3 Doors Down, The Better Life (master 89116, main release 501684), Tool's Fear Inoculum box set (release).</summary>
    public static FakeDiscogs Catalogue() => new FakeDiscogs()
        .Route(u => u.StartsWith("/artists/166483/releases"), "artist_releases.json")
        .Route(u => u.StartsWith("/artists/166483"), "artist.json")
        .Route(u => u.StartsWith("/masters/89116/versions"), "master_versions.json")
        .Route(u => u.StartsWith("/masters/89116"), "master.json")
        .Route(u => u.StartsWith("/releases/501684"), "release.json")
        .Route(u => u.StartsWith("/releases/22253038"), "release.json")
        .Route(u => u.StartsWith("/database/search?type=master"), "search.json")
        .Route(u => u.StartsWith("/database/search?type=artist"), "search.json");

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = Uri.UnescapeDataString(request.RequestUri!.PathAndQuery);
        Urls.Add(url);
        Authorizations.Add(request.Headers.TryGetValues("Authorization", out var values) ? values.FirstOrDefault() : null);
        cancellationToken.ThrowIfCancellationRequested();

        if (FailWith is { } status && FailTimes-- > 0)
        {
            var failure = new HttpResponseMessage(status) { Content = new StringContent("{\"message\":\"failed\"}", Encoding.UTF8, "application/json") };
            return Task.FromResult(failure);
        }

        if (Body200 is { } body200)
            return Task.FromResult(Ok(body200));

        foreach (var (match, body) in _routes)
            if (match(url)) return Task.FromResult(Ok(body()));

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("{\"message\":\"The requested resource was not found.\"}", Encoding.UTF8, "application/json"),
        });
    }

    private HttpResponseMessage Ok(string body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        foreach (var (k, v) in Headers) response.Headers.TryAddWithoutValidation(k, v);
        return response;
    }
}

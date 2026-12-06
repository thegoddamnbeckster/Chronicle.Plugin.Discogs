using System.Net;
using System.Text.Json;
using Chronicle.Plugin.Discogs;
using Chronicle.Plugins;
using Chronicle.Plugins.Models;

namespace Chronicle.Plugin.Discogs.Tests;

public class ProviderTests
{
    private static string ArtistSearch(params (long Id, string Title)[] artists) =>
        JsonSerializer.Serialize(new
        {
            pagination = new { page = 1, pages = 1, per_page = 10, items = artists.Length },
            results = artists.Select(a => new { id = a.Id, type = "artist", title = a.Title, uri = $"/artist/{a.Id}", cover_image = "https://i.discogs.com/x.jpg" }),
        });

    private static MediaSearchContext Album(string title = "The Better Life", string? artist = "3 Doors Down", int? year = 2000, string type = "music") =>
        new(title, year, artist, HierarchyLevel: 1, MediaTypeName: type, IsRealHierarchyPosition: true);

    // ── search ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnAlbum_IsFoundByArtistAndTitle_AsAMaster()
    {
        var fake = FakeDiscogs.Catalogue();
        var found = await fake.Provider().SearchAsync(Album());

        var best = found[0];
        Assert.Equal("discogs:master:89116", best.Metadata.ExternalId);
        Assert.True(best.Score >= 90, $"score {best.Score}");
        Assert.StartsWith("/database/search?type=master", fake.Urls[0]);
        Assert.Contains("artist=3 Doors Down", fake.Urls[0]);
        Assert.Contains("release_title=The Better Life", fake.Urls[0]);
        Assert.Equal(1, fake.Requests);   // a confident master is the whole search
    }

    [Fact]
    public async Task AnAlbumNotAMaster_FallsBackToReleases()
    {
        var fake = new FakeDiscogs()
            .RouteBody(u => u.StartsWith("/database/search?type=master"), FakeDiscogs.EmptySearch)
            .Route(u => u.StartsWith("/database/search?type=release"), "search.json");
        var found = await fake.Provider().SearchAsync(Album());

        Assert.Equal(2, fake.Requests);
        Assert.Contains("type=release", fake.Urls[1]);
        Assert.NotEmpty(found);
    }

    [Fact]
    public async Task AWrongArtist_DoesNotReachTheGate()
    {
        var found = await FakeDiscogs.Catalogue().Provider().SearchAsync(Album(artist: "Somebody Else"));
        Assert.All(found, c => Assert.True(c.Score < Matchers.Gate, $"{c.Metadata.Title} scored {c.Score}"));
    }

    [Fact]
    public async Task TwoAlbumsOfOneName_AreBothHeldBelowTheGate()
    {
        var twin = """
            {"results":[
              {"id":1,"type":"master","title":"Band - Greatest Hits","year":"1990","uri":"/master/1-x"},
              {"id":2,"type":"master","title":"Band - Greatest Hits","year":"1990","uri":"/master/2-x"}]}
            """;
        var fake = new FakeDiscogs().RouteBody(u => u.StartsWith("/database/search"), twin);
        var found = await fake.Provider().SearchAsync(Album("Greatest Hits", "Band", 1990));

        Assert.Equal(2, found.Count);
        Assert.All(found, c => Assert.True(c.Score < Matchers.Gate));
        Assert.All(found, c => Assert.Equal("two albums of that name", c.ScoreReason));
    }

    [Fact]
    public async Task AKnownId_IsTheSureMatch_AndAskingByIdCostsNoSearch()
    {
        var fake = FakeDiscogs.Catalogue();
        var ctx = Album() with { KnownExternalIds = new Dictionary<string, string> { ["discogs"] = "discogs:master:89116" } };
        var found = await fake.Provider().SearchAsync(ctx);

        var only = Assert.Single(found);
        Assert.Equal(100, only.Score);
        Assert.True(only.IdentifierMatch);
        Assert.DoesNotContain(fake.Urls, u => u.StartsWith("/database/search"));
    }

    [Fact]
    public async Task AnIdOfTheWrongKind_IsNotUsed()
    {
        var fake = FakeDiscogs.Catalogue();
        var ctx = Album() with { KnownExternalIds = new Dictionary<string, string> { ["discogs"] = "discogs:artist:166483" } };
        var found = await fake.Provider().SearchAsync(ctx);

        Assert.DoesNotContain(fake.Urls, u => u.StartsWith("/artists/"));
        Assert.NotEmpty(found);
    }

    [Fact]
    public async Task AStoredIdThatNoLongerExists_FallsBackToTheNameSearch()
    {
        var fake = FakeDiscogs.Catalogue();
        var ctx = Album() with { KnownExternalIds = new Dictionary<string, string> { ["discogs"] = "discogs:master:999" } };
        var found = await fake.Provider().SearchAsync(ctx);

        Assert.Equal("discogs:master:89116", found[0].Metadata.ExternalId);
    }

    [Fact]
    public async Task AnArtist_IsFoundByName_AndTheExactNameBeatsTheNumberedNamesake()
    {
        var fake = new FakeDiscogs().RouteBody(u => u.StartsWith("/database/search"), ArtistSearch((2, "Nirvana (2)"), (1, "Nirvana")));
        var ctx = new MediaSearchContext("Nirvana", HierarchyLevel: 0, MediaTypeName: "music", IsRealHierarchyPosition: true);
        var found = await fake.Provider().SearchAsync(ctx);

        Assert.Equal("discogs:artist:1", found[0].Metadata.ExternalId);
        Assert.Equal(92, found[0].Score);
        Assert.True(found[0].Score - found[1].Score > 5);
    }

    [Fact]
    public async Task TwoArtistsTheLibraryCannotTellApart_AreBothHeldBelowTheGate()
    {
        var fake = new FakeDiscogs().RouteBody(u => u.StartsWith("/database/search"), ArtistSearch((11, "Tool (2)"), (12, "Tool (3)")));
        var ctx = new MediaSearchContext("Tool", HierarchyLevel: 0, MediaTypeName: "music", IsRealHierarchyPosition: true);
        var found = await fake.Provider().SearchAsync(ctx);

        Assert.Equal(2, found.Count);
        Assert.All(found, c => Assert.True(c.Score < Matchers.Gate));
    }

    [Fact]
    public async Task TheLibrarysOwnAlbums_TellTwoSameNamedArtistsApart()
    {
        var fake = new FakeDiscogs()
            .RouteBody(u => u.StartsWith("/database/search"), ArtistSearch((11, "Tool (2)"), (166483, "Tool (3)")))
            .Route(u => u.StartsWith("/artists/166483/releases"), "artist_releases.json")
            .RouteBody(u => u.StartsWith("/artists/11/releases"), """{"pagination":{"pages":1},"releases":[{"id":1,"type":"master","title":"Something Else","role":"Main"}]}""");
        var ctx = new MediaSearchContext("Tool", HierarchyLevel: 0, MediaTypeName: "music", IsRealHierarchyPosition: true,
            ChildNames: ["The Better Life", "Away from the Sun"]);
        var found = await fake.Provider().SearchAsync(ctx);

        Assert.Equal("discogs:artist:166483", found[0].Metadata.ExternalId);
        Assert.True(found[0].Score >= Matchers.Gate);
    }

    [Fact]
    public async Task ATrack_IsFoundInsideItsAlbum()
    {
        var fake = FakeDiscogs.Catalogue();
        var ctx = new MediaSearchContext("Loser", 2000, "The Better Life", "3 Doors Down", ItemNumber: 2, HierarchyLevel: 2,
            MediaTypeName: "music", IsRealHierarchyPosition: true);
        var found = await fake.Provider().SearchAsync(ctx);

        Assert.Equal("discogs:track:master:89116:2", found[0].Metadata.ExternalId);
        Assert.True(found[0].Score >= Matchers.Gate);
    }

    [Fact]
    public async Task EveryTrackOfAnAlbum_CostsOneAlbumLookup()
    {
        var fake = FakeDiscogs.Catalogue();
        var provider = fake.Provider();
        foreach (var (title, n) in new[] { ("Kryptonite", 1), ("Loser", 2), ("Duck and Run", 3) })
            await provider.SearchAsync(new MediaSearchContext(title, 2000, "The Better Life", "3 Doors Down", ItemNumber: n, HierarchyLevel: 2,
                MediaTypeName: "music", IsRealHierarchyPosition: true));

        Assert.Equal(1, fake.Urls.Count(u => u.StartsWith("/database/search")));
        Assert.Equal(1, fake.Urls.Count(u => u.StartsWith("/masters/89116")));
    }

    [Fact]
    public async Task ATrackOfAnAlbumThatCannotBeFound_IsNotFound_AndTheAlbumIsNotSearchedForAgain()
    {
        var fake = new FakeDiscogs().RouteBody(u => u.StartsWith("/database/search"), FakeDiscogs.EmptySearch);
        var provider = fake.Provider();
        var ctx = new MediaSearchContext("Song", null, "Unknown Album", "Nobody", HierarchyLevel: 2, MediaTypeName: "music", IsRealHierarchyPosition: true);

        Assert.Empty(await provider.SearchAsync(ctx));
        var requests = fake.Requests;
        Assert.Empty(await provider.SearchAsync(ctx with { Name = "Another" }));

        Assert.Equal(requests, fake.Requests);
    }

    [Fact]
    public async Task APerson_IsFoundOnlyById_NeverByName()
    {
        var fake = FakeDiscogs.Catalogue();
        var byName = new MediaSearchContext("3 Doors Down", HierarchyLevel: 0, MediaTypeName: "people", IsRealHierarchyPosition: true);
        Assert.Empty(await fake.Provider().SearchAsync(byName));
        Assert.Equal(0, fake.Requests);

        var byId = byName with { KnownExternalIds = new Dictionary<string, string> { ["discogs"] = "discogs:artist:166483" } };
        var found = Assert.Single(await fake.Provider().SearchAsync(byId));
        Assert.Equal(100, found.Score);
        Assert.Equal("discogs:artist:166483", found.Metadata.ExternalId);
    }

    [Fact]
    public async Task AnotherMediaType_IsNotSearched()
    {
        var fake = FakeDiscogs.Catalogue();
        Assert.Empty(await fake.Provider().SearchAsync(Album(type: "movies")));
        Assert.Equal(0, fake.Requests);
    }

    [Fact]
    public async Task FreeText_ListsMastersFirstThenArtists()
    {
        var fake = FakeDiscogs.Catalogue()
            .RouteBody(u => u.StartsWith("/database/search?type=artist"), ArtistSearch((166483, "3 Doors Down")));
        // route order: the catalogue's artist route returns the master fixture; the later body above is not reached, so build the fake directly
        fake = new FakeDiscogs()
            .Route(u => u.StartsWith("/database/search?type=master"), "search.json")
            .RouteBody(u => u.StartsWith("/database/search?type=artist"), ArtistSearch((166483, "3 Doors Down")));
        var ctx = new MediaSearchContext("3 Doors Down");   // typed into Add Media: level 0, no parent, not a real position
        var found = await fake.Provider().SearchAsync(ctx);

        Assert.Contains(found, c => c.Metadata.ExternalId == "discogs:master:89116");
        Assert.Contains(found, c => c.Metadata.ExternalId == "discogs:artist:166483");
        Assert.Equal(2, fake.Requests);
    }

    // ── fetch by id ───────────────────────────────────────────────────────────

    [Fact]
    public async Task AMaster_IsFetchedWithItsMainRelease_AndItsPressings()
    {
        var fake = FakeDiscogs.Catalogue();
        var m = await fake.Provider().GetByIdAsync("discogs:master:89116");

        Assert.Equal("The Better Life", m.Title);
        Assert.Contains("/masters/89116", fake.Urls);
        Assert.Contains("/releases/501684", fake.Urls);
        Assert.Contains(fake.Urls, u => u.StartsWith("/masters/89116/versions?per_page=100&page=1"));
        Assert.Equal(75, m.ExtendedData!.Value.GetProperty("versions").GetArrayLength());   // the recorded page of 25, served for each of its 3 pages
    }

    [Fact]
    public async Task APressingListLongerThanTheBudget_IsMarkedIncomplete_NotSilentlyCut()
    {
        var page = JsonSerializer.Serialize(new
        {
            pagination = new { page = 1, pages = 9, per_page = 100, items = 850 },
            versions = new[] { new { id = 1, title = "x" } },
        });
        var fake = new FakeDiscogs()
            .RouteBody(u => u.StartsWith("/masters/89116/versions"), page)
            .Route(u => u.StartsWith("/masters/89116"), "master.json");
        var m = await fake.Provider().GetByIdAsync("discogs:master:89116");

        Assert.Equal(DiscogsMetadataProvider.MaxVersionPages, fake.Urls.Count(u => u.Contains("/versions")));
        Assert.False(m.ExtendedData!.Value.GetProperty("versions_complete").GetBoolean());
        Assert.Equal(850, m.ExtendedData.Value.GetProperty("versions_total").GetInt32());
    }

    [Fact]
    public async Task AMissingRecord_IsKeyNotFound_SoTheHostClearsTheId()
    {
        var provider = new FakeDiscogs().Provider();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => provider.GetByIdAsync("discogs:master:1"));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => provider.GetByIdAsync("discogs:release:1"));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => provider.GetByIdAsync("discogs:artist:1"));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => provider.GetByIdAsync("discogs:track:master:1:1"));
    }

    [Fact]
    public async Task ATrackThatIsNotOnItsAlbum_IsKeyNotFound()
    {
        var provider = FakeDiscogs.Catalogue().Provider();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => provider.GetByIdAsync("discogs:track:master:89116:Z9"));
    }

    [Fact]
    public async Task AnIdNobodyCanRead_ReturnsAnEmptyRecord_NotACrash()
    {
        var m = await FakeDiscogs.Catalogue().Provider().GetByIdAsync("tmdb:550");
        Assert.Equal("", m.Title);
    }

    [Fact]
    public async Task ATrack_IsFetchedFromItsAlbumsList_WithoutThePressings()
    {
        var fake = FakeDiscogs.Catalogue();
        var m = await fake.Provider().GetByIdAsync("discogs:track:master:89116:2");

        Assert.Equal("Loser", m.Title);
        Assert.Equal(1, fake.Requests);
        Assert.DoesNotContain(fake.Urls, u => u.Contains("/versions"));
    }

    [Fact]
    public async Task AnAlbumFetchedForItsTracks_IsFetchedInFullWhenAskedForItself()
    {
        var fake = FakeDiscogs.Catalogue();
        var provider = fake.Provider();
        await provider.GetByIdAsync("discogs:track:master:89116:1");
        var m = await provider.GetByIdAsync("discogs:master:89116");

        Assert.Equal(75, m.ExtendedData!.Value.GetProperty("versions").GetArrayLength());
        Assert.Contains("/releases/501684", fake.Urls);
    }

    [Fact]
    public async Task AnArtist_IsFetched()
    {
        var m = await FakeDiscogs.Catalogue().Provider().GetByIdAsync("artist:166483");
        Assert.Equal("discogs:artist:166483", m.ExternalId);
    }

    // ── children ──────────────────────────────────────────────────────────────

    /// <summary>The albums the record job gets from an artist's list of releases.</summary>
    private static async Task<IReadOnlyList<ProviderChild>> ListedAlbums(FakeDiscogs fake, long artistId)
    {
        var fetched = await fake.Provider().FetchRecordAsync(new RecordRef(RecordKeys.ArtistReleasesKey(artistId), RecordKeys.ArtistReleases), default);
        return fetched.Children.Select(c => c.Child).ToList();
    }

    [Fact]
    public async Task AnArtistsOwnChildren_AreNotListedByTheCall_ButByTheRecordJob()
    {
        var provider = FakeDiscogs.Catalogue().Provider();
        Assert.Empty(await provider.GetChildrenAsync("discogs:artist:166483", 0));
        var m = await provider.GetByIdAsync("artist:166483");
        Assert.Contains(m.RecordRefs!, r => r.Key == "discogs:artist-releases:166483" && r.SkipForPeople);
    }

    [Fact]
    public async Task AnArtistsChildren_AreItsOwnAlbums_Only()
    {
        var fake = FakeDiscogs.Catalogue();
        var children = await ListedAlbums(fake, 166483);

        Assert.NotEmpty(children);
        Assert.All(children, c => Assert.Matches(@"^discogs:(master|release):\d+$", c.ExternalId!));
        Assert.Contains(children, c => c.ExternalId == "discogs:master:89116");
        Assert.Contains(children, c => c.ExternalId == "discogs:release:10901840");       // the self-titled album, a release with no master
        Assert.DoesNotContain(children, c => c.ExternalId == "discogs:release:9552325");  // "Pearl Jam / 3 Doors Down": a split, someone else's record
        Assert.DoesNotContain(children, c => c.ExternalId == "discogs:release:32300345"); // "3 Doors Down / Eels": likewise
        var years = children.Select(c => c.Year ?? int.MaxValue).ToList();
        Assert.Equal(years.OrderBy(y => y), years);
    }

    [Fact]
    public async Task AppearancesAndRemixes_AreOtherArtistsAlbums()
    {
        var body = """
            {"pagination":{"pages":1},"releases":[
              {"id":1,"type":"master","title":"Mine","role":"Main","year":2001},
              {"id":2,"type":"master","title":"Guest Spot","role":"Appearance","year":2002},
              {"id":3,"type":"release","title":"Their Remix","role":"Remix","year":2003},
              {"id":4,"type":"release","title":"Mine","role":"Main","year":2001},
              {"id":5,"type":"release","title":"Standalone","role":"Main","year":2004},
              {"id":6,"type":"release","title":"Split Single","role":"Main","artist":"Other Band / Mine Band","year":2005}]}
            """;
        var fake = new FakeDiscogs().RouteBody(u => u.StartsWith("/artists/7/releases"), body);
        var children = await ListedAlbums(fake, 7);

        Assert.Equal(["discogs:master:1", "discogs:release:5"], children.Select(c => c.ExternalId));   // the pressing of "Mine" is not another album
    }

    [Fact]
    public async Task AnAnswerThatNeverEndsItsPages_IsStoppedAtTheCap()
    {
        var body = """{"pagination":{"page":1,"pages":1000000},"releases":[{"id":1,"type":"master","title":"Album","role":"Main","year":2001}]}""";
        var fake = new FakeDiscogs().RouteBody(u => u.StartsWith("/artists/7/releases"), body);
        await ListedAlbums(fake, 7);

        Assert.Equal(DiscogsMetadataProvider.MaxArtistPages, fake.Requests);
    }

    [Fact]
    public async Task EveryPageOfAnArtistsReleases_IsRead()
    {
        var page = (int n) => $$"""{"pagination":{"page":{{n}},"pages":3},"releases":[{"id":{{n}},"type":"master","title":"Album {{n}}","role":"Main","year":{{2000 + n}}}]}""";
        var fake = new FakeDiscogs()
            .RouteBody(u => u.Contains("page=1"), page(1)).RouteBody(u => u.Contains("page=2"), page(2)).RouteBody(u => u.Contains("page=3"), page(3));
        var children = await ListedAlbums(fake, 7);

        Assert.Equal(3, children.Count);
        Assert.Equal(3, fake.Requests);
    }

    [Fact]
    public async Task VariousArtists_HasNoList_AndAsksNothing()
    {
        var fake = FakeDiscogs.Catalogue();
        Assert.Empty(await ListedAlbums(fake, 194));
        Assert.Equal(0, fake.Requests);
    }

    [Fact]
    public async Task AnAlbumsChildren_AreItsTracks_InOrder()
    {
        var children = await FakeDiscogs.Catalogue().Provider().GetChildrenAsync("discogs:master:89116", 1);

        Assert.Equal(11, children.Count);
        Assert.Equal("Kryptonite", children[0].Title);
        Assert.Equal(1, children[0].Number);
        Assert.Equal(Enumerable.Range(1, 11), children.Select(c => c.Number!.Value));
        Assert.All(children, c => Assert.StartsWith("discogs:track:master:89116:", c.ExternalId));
    }

    [Theory]
    [InlineData("discogs:artist:166483", 1)]   // an artist asked about at the album level
    [InlineData("discogs:master:89116", 0)]    // an album asked about at the artist level
    [InlineData("discogs:track:master:89116:1", 2)]
    [InlineData("nonsense", 0)]
    public async Task AWrongLevel_HasNoChildren(string id, int level) =>
        Assert.Empty(await FakeDiscogs.Catalogue().Provider().GetChildrenAsync(id, level));

    // ── declarations, settings, health ────────────────────────────────────────

    [Fact]
    public void TheIdentity_IsTheManifests()
    {
        var provider = new DiscogsMetadataProvider();
        var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "manifest.json"))).RootElement;

        Assert.Equal(manifest.GetProperty("plugin_id").GetString(), provider.PluginId);
        Assert.Equal(manifest.GetProperty("name").GetString(), provider.Name);
        Assert.Equal(manifest.GetProperty("version").GetString(), provider.Version);
        Assert.Equal(manifest.GetProperty("entry_type").GetString(), typeof(DiscogsMetadataProvider).FullName);
    }

    [Fact]
    public void MusicIsDeclaredAsTheOtherMusicPluginsDeclareIt_AndPeopleWithoutADisplayName()
    {
        var types = new DiscogsMetadataProvider().GetSupportedMediaTypes();
        var music = types.Single(t => t.MediaTypeName == "music");
        var people = types.Single(t => t.MediaTypeName == "people");

        Assert.Equal("Music", music.DisplayName);
        Assert.Equal(3, music.HierarchyLevels);
        Assert.Equal(["Artist", "Album", "Track"], music.HierarchyLabels);
        Assert.Equal("listened", music.InteractionVerb);
        Assert.Equal("", people.DisplayName);
        Assert.Equal(1, people.HierarchyLevels);
        Assert.Equal("viewed", people.InteractionVerb);
        Assert.Equal("percent", people.ProgressUnit);
        Assert.False(music.EnrichOnly);
    }

    [Theory]
    [InlineData("discogs:artist:166483", 0, true)]
    [InlineData("discogs:artist:166483", 1, false)]
    [InlineData("discogs:master:89116", 1, true)]
    [InlineData("discogs:release:22253038", 1, true)]
    [InlineData("discogs:master:89116", 0, false)]
    [InlineData("discogs:track:master:89116:A1#2", 2, true)]
    [InlineData("discogs:track:release:5:i3", 2, true)]
    [InlineData("discogs:track:master:89116:1", 1, false)]
    [InlineData("discogs:label:5", 0, false)]
    public void TheIdPolicy_SaysWhichIdBelongsWhere(string id, int depth, bool valid)
    {
        var policy = new DiscogsMetadataProvider().GetExternalIdPolicy();
        var shape = policy.IdShapes.FirstOrDefault(s => System.Text.RegularExpressions.Regex.IsMatch(id, s.Pattern));

        Assert.Equal(valid, shape is not null && shape.Depths.Contains(depth));
        Assert.Equal("discogs", policy.Source);
    }

    [Fact]
    public void AlbumAndTrackIds_DoNotEmbedTheirParents()
    {
        var shapes = new DiscogsMetadataProvider().GetExternalIdPolicy().IdShapes;
        Assert.All(shapes.Where(s => s.Depths.Any(d => d > 0)), s => Assert.False(s.EmbedsParentId));
    }

    [Fact]
    public void TheSettings_AreTheKeySecretAndToken_AllSecret_NoneRequired()
    {
        var settings = new DiscogsMetadataProvider().GetSettingsSchema().Settings;
        var inputs = settings.Where(s => s.Type != SettingType.Notice).ToList();

        Assert.Equal(["consumer_key", "consumer_secret", "personal_token"], inputs.Select(s => s.Key));
        Assert.All(inputs, s => Assert.Equal(SettingType.Password, s.Type));
        Assert.Contains(settings, s => s.Type == SettingType.Notice && s.Description!.Contains("not affiliated with, sponsored or endorsed by Discogs"));
        Assert.Contains(settings, s => s.Type == SettingType.Notice && s.Description!.Contains("trademark of Zink Media"));
    }

    [Fact]
    public void Configure_ToleratesNothing_Whitespace_AndMissingKeys()
    {
        var provider = new DiscogsMetadataProvider();
        provider.Configure(new Dictionary<string, string>());
        provider.Configure(new Dictionary<string, string> { ["consumer_key"] = "   ", ["unknown"] = "x" });
        provider.Dispose();
    }

    [Fact]
    public async Task Configure_TrimsWhatWasPasted()
    {
        var fake = FakeDiscogs.Catalogue();
        var provider = fake.Provider();
        provider.Configure(new Dictionary<string, string> { ["personal_token"] = "  abc123 \n" });
        await provider.GetByIdAsync("discogs:artist:166483");

        Assert.Equal("Discogs token=abc123", fake.Authorizations.Single());
    }

    [Fact]
    public async Task TheHealthCheck_IsFalseWhenNotConfigured_AndSendsNothing()
    {
        var fake = new FakeDiscogs();
        var provider = fake.Provider(Credentials.None);

        Assert.False(await provider.HealthCheckAsync());
        Assert.Equal(0, fake.Requests);
        Assert.False(await new DiscogsMetadataProvider().HealthCheckAsync());
    }

    [Fact]
    public async Task TheHealthCheck_IsTrueWhenDiscogsAnswers_AndFalseWhenItRejectsTheCredentials()
    {
        var ok = new FakeDiscogs().RouteBody(u => u.StartsWith("/artists/1"), """{"id":1,"name":"The Persuader"}""");
        Assert.True(await ok.Provider().HealthCheckAsync());

        var rejected = new FakeDiscogs { FailWith = HttpStatusCode.Unauthorized };
        Assert.False(await rejected.Provider().HealthCheckAsync());

        var down = new FakeDiscogs { FailWith = HttpStatusCode.BadGateway };
        Assert.False(await down.Provider().HealthCheckAsync());
    }

    [Fact]
    public async Task TheHealthCheckWithAToken_AsksWhoItIs()
    {
        var fake = new FakeDiscogs().RouteBody(u => u.StartsWith("/oauth/identity"), """{"id":9,"username":"someone"}""");
        Assert.True(await fake.Provider(FakeDiscogs.Token).HealthCheckAsync());
        Assert.Equal("/oauth/identity", fake.Urls.Single());
    }

    [Fact]
    public async Task ImageBytes_AreNotServedByThePlugin() =>
        await Assert.ThrowsAsync<NotSupportedException>(() => new FakeDiscogs().Provider().GetImageAsync("https://i.discogs.com/x.jpg"));

    [Fact]
    public async Task AnUnconfiguredPlugin_SaysSo()
    {
        var provider = new DiscogsMetadataProvider();
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetByIdAsync("discogs:artist:1"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.SearchAsync(new MediaSearchContext("x")));
    }

    [Fact]
    public async Task ARateLimit_ReachesTheHostAsAPause_NotAsNotFound()
    {
        var fake = new FakeDiscogs { FailWith = HttpStatusCode.TooManyRequests };
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => fake.Provider().GetByIdAsync("discogs:master:89116"));
        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
    }

    [Fact]
    public async Task ARejectedCredential_ReachesTheHostAsAnAuthFailure()
    {
        var fake = new FakeDiscogs { FailWith = HttpStatusCode.Unauthorized };
        await Assert.ThrowsAsync<PluginAuthException>(() => fake.Provider().SearchAsync(Album()));
    }
}

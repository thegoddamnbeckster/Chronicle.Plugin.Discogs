using System.Text.Json;
using Chronicle.Plugin.Discogs;
using Chronicle.Plugins;

namespace Chronicle.Plugin.Discogs.Tests;

public class ImportTests
{
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string Item(long release, long instance, string title = "The Better Life", long master = 89116, int rating = 0, string added = "2024-01-02T03:04:05-08:00", long folder = 1,
        string artist = "3 Doors Down", long artistId = 166483, string notes = "[]")
    {
        var item = new Dictionary<string, object?>
        {
            ["id"] = release, ["folder_id"] = folder, ["rating"] = rating, ["date_added"] = added,
            ["notes"] = JsonDocument.Parse(notes).RootElement,
            ["basic_information"] = new Dictionary<string, object?>
            {
                ["id"] = release, ["master_id"] = master, ["title"] = title, ["year"] = 2000,
                ["artists"] = new[] { new { name = artist, id = artistId } },
                ["formats"] = new[] { new { name = "Vinyl", descriptions = new[] { "LP", "Album" } } },
            },
        };
        if (instance > 0) item["instance_id"] = instance;
        return JsonSerializer.Serialize(item);
    }

    private static readonly IReadOnlyDictionary<long, string> Folders = new Dictionary<long, string> { [1] = "Uncategorized", [2] = "Signed" };
    private static readonly IReadOnlyDictionary<long, string> Fields = new Dictionary<long, string> { [1] = "Media Condition", [3] = "Notes" };

    [Fact]
    public void ACopy_NamesItsAlbum_ItsCopy_ItsFolderAndItsNotes()
    {
        var e = DiscogsLibrary.Copy(J(Item(501684, 77, folder: 2, notes: """[{"field_id":1,"value":"Mint (M)"},{"field_id":3,"value":"signed on the sleeve"}]""")), Folders, Fields, null)!;

        Assert.Equal("discogs:master:89116", e.ExternalId);
        Assert.Equal("release:501684#77", e.OwnershipKey);
        Assert.Equal(1, e.Level);
        Assert.Equal("Vinyl", e.Platform);
        Assert.Equal("The Better Life", e.Title);
        Assert.Equal(2000, e.Year);
        Assert.False(e.IsWishlist);
        var lineage = Assert.Single(e.Lineage!);
        Assert.Equal(("3 Doors Down", "discogs:artist:166483"), (lineage.Name, lineage.ExternalId));
        var details = JsonDocument.Parse(e.Details!).RootElement;
        Assert.Equal("Signed", details.GetProperty("folder").GetString());
        Assert.Equal("Mint (M)", details.GetProperty("notes").GetProperty("Media Condition").GetString());
        Assert.Contains("\"id\":501684", e.RawJson);
    }

    [Fact]
    public void AReleaseWithNoMaster_IsItsOwnAlbum()
    {
        var e = DiscogsLibrary.Copy(J(Item(9, 1, master: 0)), Folders, Fields, null)!;
        Assert.Equal("discogs:release:9", e.ExternalId);
    }

    [Fact]
    public void TwoCopiesOfOneAlbum_AreTwoEntriesOnOneAlbum_AndOneCopyCarriesTheRating()
    {
        var older = J(Item(1, 10, rating: 3, added: "2023-01-01T00:00:00Z"));
        var newer = J(Item(2, 11, rating: 5, added: "2024-06-01T00:00:00Z"));
        var unrated = J(Item(3, 12, rating: 0, added: "2025-01-01T00:00:00Z"));

        var carriers = DiscogsLibrary.RatingCarriers([older, newer, unrated]);

        Assert.Equal(10, Assert.Single(carriers).Value);                // five stars, doubled
        Assert.Equal("release:2#11", Assert.Single(carriers).Key);      // the most recently added rated copy
    }

    [Fact]
    public void AWish_IsAWish_WithNoCopyKey()
    {
        var w = DiscogsLibrary.Wish(J(Item(501684, 0, rating: 4)), Fields)!;
        Assert.True(w.IsWishlist);
        Assert.Equal("release:501684#want", w.OwnershipKey);
    }

    [Fact]
    public void AnEntryWithNoTitle_IsNotInvented()
    {
        Assert.Null(DiscogsLibrary.Copy(J("""{"id":5,"instance_id":1,"basic_information":{"title":""}}"""), Folders, Fields, null));
    }

    // ── the whole read ────────────────────────────────────────────────────────

    private static FakeDiscogs Account(int collectionPages = 2)
    {
        string Page(int n) => "{\"pagination\":{\"page\":" + n + ",\"pages\":" + collectionPages + "},\"releases\":[" + Item(100 + n, 10 + n, title: "Album " + n, master: 1000 + n) + "]}";
        var fake = new FakeDiscogs()
            .RouteBody(u => u.StartsWith("/oauth/identity"), """{"id":1,"username":"me","resource_url":"x"}""")
            .RouteBody(u => u.StartsWith("/users/me/collection/folders/0/releases?page=1"), Page(1))
            .RouteBody(u => u.StartsWith("/users/me/collection/folders/0/releases?page=2"), Page(2))
            .RouteBody(u => u.StartsWith("/users/me/collection/folders") && !u.Contains("/releases"), """{"folders":[{"id":1,"name":"Uncategorized","count":2}]}""")
            .RouteBody(u => u.StartsWith("/users/me/collection/fields"), """{"fields":[{"id":1,"name":"Media Condition"}]}""")
            .RouteBody(u => u.StartsWith("/users/me/wants"), "{\"pagination\":{\"page\":1,\"pages\":1},\"wants\":[" + Item(555, 0, title: "Wanted", master: 0) + "]}");
        return fake;
    }

    [Fact]
    public async Task TheLibrary_IsEveryCopyOnEveryPage_AndTheWantlist()
    {
        var fake = Account();
        var entries = await new DiscogsImportProvider(fake.Client(FakeDiscogs.Token)).GetLibraryAsync();

        Assert.Equal(3, entries.Count);
        Assert.Equal(2, entries.Count(e => !e.IsWishlist));
        Assert.Contains(entries, e => e.IsWishlist && e.ExternalId == "discogs:release:555");
        Assert.All(entries, e => Assert.Equal("discogs", e.StoreSource));
    }

    [Fact]
    public async Task ALibraryThatLosesAPage_IsAnError_NeverAShorterLibrary()
    {
        var fake = new FakeDiscogs()
            .RouteBody(u => u.StartsWith("/oauth/identity"), """{"username":"me"}""")
            .RouteBody(u => u.StartsWith("/users/me/collection/folders/0/releases?page=1"), """{"pagination":{"page":1,"pages":2},"releases":[]}""")
            .RouteBody(u => u.StartsWith("/users/me/collection/folders") && !u.Contains("/releases"), """{"folders":[]}""")
            .RouteBody(u => u.StartsWith("/users/me/collection/fields"), """{"fields":[]}""");
        await Assert.ThrowsAsync<InvalidOperationException>(() => new DiscogsImportProvider(fake.Client(FakeDiscogs.Token)).GetLibraryAsync());
    }

    [Fact]
    public async Task AKeyAndSecret_CannotImportAnAccount()
    {
        var provider = new DiscogsImportProvider(new FakeDiscogs().Client(FakeDiscogs.KeyAndSecret));
        await Assert.ThrowsAsync<PluginAuthException>(() => provider.GetLibraryAsync());
        Assert.False(await provider.IsAuthenticatedAsync());
    }

    [Fact]
    public async Task TheAccount_IsKeptInSections_AndNothingForOrdersOrMessagesIsAsked()
    {
        var fake = new FakeDiscogs()
            .RouteBody(u => u.StartsWith("/oauth/identity"), """{"username":"me"}""")
            .RouteBody(u => u == "/users/me", """{"username":"me","num_collection":2}""")
            .RouteBody(u => u.StartsWith("/users/me/collection/folders"), """{"folders":[{"id":1}]}""")
            .RouteBody(u => u.StartsWith("/users/me/collection/fields"), """{"fields":[]}""")
            .RouteBody(u => u.StartsWith("/users/me/collection/value"), """{"minimum":"$1","median":"$2","maximum":"$3"}""")
            .RouteBody(u => u.StartsWith("/users/me/lists"), """{"lists":[{"id":7,"name":"Faves"}]}""")
            .RouteBody(u => u.StartsWith("/lists/7"), """{"id":7,"name":"Faves","items":[{"id":1}]}""")
            .RouteBody(u => u.StartsWith("/users/me/inventory"), """{"pagination":{"page":1,"pages":1},"listings":[]}""")
            .RouteBody(u => u.StartsWith("/users/me/submissions"), """{"pagination":{"page":1,"pages":1},"submissions":{}}""")
            .RouteBody(u => u.StartsWith("/users/me/contributions"), """{"pagination":{"page":1,"pages":1},"contributions":[]}""");
        var info = await new DiscogsImportProvider(fake.Client(FakeDiscogs.Token)).GetAccountInfoAsync();

        Assert.Equal("me", info!.DisplayName);
        var names = info.Sections!.Select(s => s.Name).ToList();
        Assert.Contains("profile", names);
        Assert.Contains("lists", names);
        Assert.Contains("collection_value", names);
        Assert.Contains("\"items\"", info.Sections!.Single(s => s.Name == "lists").RawJson);
        Assert.DoesNotContain(fake.Urls, u => u.Contains("order", StringComparison.OrdinalIgnoreCase) || u.Contains("message", StringComparison.OrdinalIgnoreCase));
    }
}

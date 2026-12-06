using System.Net;
using System.Text.Json;
using Chronicle.Plugin.Discogs;
using Chronicle.Plugins;

namespace Chronicle.Plugin.Discogs.Tests;

public class RecordsTests
{
    private sealed class Held(IEnumerable<HeldRecord> records, params string[] missing) : IHeldRecords
    {
        private readonly List<HeldRecord> _records = records.ToList();
        public IReadOnlyList<string> Missing { get; } = missing;
        public Task<HeldRecord?> GetAsync(string key, CancellationToken ct) => Task.FromResult(_records.FirstOrDefault(r => r.Key == key));
        public async IAsyncEnumerable<HeldRecord> BySubjectAsync(string subjectKey, string kind, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var r in _records.Where(r => r.SubjectKey == subjectKey && r.Kind == kind)) { await Task.Yield(); yield return r; }
        }
    }

    private static HeldRecord Pressing(long id, string albumKey, double? average, long count, string? json = null)
    {
        var raw = json ?? $$"""{"id":{{id}},"title":"Album","country":"US","released":"2000","genres":["Rock"],"styles":["Post-Grunge"],"labels":[{"id":7,"name":"Label","catno":"C-{{id}}"}],"formats":[{"name":"CD","descriptions":["Album"]}],"tracklist":[{"position":"1","title":"One","type_":"track"}]}""";
        return new HeldRecord($"discogs:release:{id}", "release", raw) { SubjectKey = albumKey };
    }

    private static HeldRecord Figures(long id, double average, long count) =>
        new($"discogs:release-figures:{id}", "release-figures",
            JsonSerializer.Serialize(new { id, community = new { rating = new { average, count } } }));

    private static async Task<RecordFetch> Fetch(FakeDiscogs fake, string key, string kind, string? subject = null, string? group = null) =>
        await fake.Provider().FetchRecordAsync(new RecordRef(key, kind) { SubjectKey = subject, GroupKey = group }, default);

    [Fact]
    public void SplitFigures_MovesWhatChangesDaily_IntoTheFiguresRecord()
    {
        var release = FakeDiscogs.Json("release.json");
        var (stable, figures) = DiscogsMetadataProvider.SplitFigures(release);

        Assert.DoesNotContain("num_for_sale", stable);
        Assert.DoesNotContain("\"community\"", stable);
        Assert.Contains("\"title\":\"Fear Inoculum\"", stable);
        var f = JsonDocument.Parse(figures).RootElement;
        Assert.Equal(22253038, f.GetProperty("id").GetInt64());
        Assert.Equal(991, f.GetProperty("community").GetProperty("rating").GetProperty("count").GetInt32());
        Assert.Equal(148, f.GetProperty("num_for_sale").GetInt32());
    }

    [Fact]
    public async Task AReleaseFetch_GivesAStableRecordAndFigures_AndLeadsToItsLabelsAndCompanies()
    {
        var fake = FakeDiscogs.Catalogue();
        var fetched = await Fetch(fake, "discogs:release:22253038", "release", "discogs:master:1598307", "discogs:master:1598307");

        Assert.Equal(["discogs:release:22253038", "discogs:release-figures:22253038"], fetched.Records.Select(r => r.Key));
        Assert.All(fetched.Records, r => Assert.Equal("discogs:master:1598307", r.SubjectKey));
        Assert.Contains(fetched.Further, r => r.Key == "discogs:label:132607" && r.Kind == "label" && r.GroupKey == "discogs:master:1598307");
        Assert.Contains(fetched.Further, r => r.Key == "discogs:label:277708");   // a company is a record too
        Assert.Equal(fetched.Further.Count, fetched.Further.Select(r => r.Key).Distinct().Count());
    }

    [Fact]
    public async Task ALabelFetch_KeepsTheLabel_AsItCame()
    {
        var fake = new FakeDiscogs().RouteBody(u => u.StartsWith("/labels/895"), """{"id":895,"name":"RCA","uri":"https://www.discogs.com/label/895-RCA","parent_label":{"id":1,"name":"Sony"}}""");
        var fetched = await Fetch(fake, "discogs:label:895", "label");

        var record = Assert.Single(fetched.Records);
        Assert.Equal("RCA", record.Title);
        Assert.Contains("\"parent_label\"", record.RawJson);
        Assert.Contains(record.Summary, d => d.Label == "Parent label" && d.Value == "Sony");
    }

    [Fact]
    public async Task AVersionsPage_LeadsToEachPressingOnIt()
    {
        var fake = new FakeDiscogs().RouteBody(u => u.StartsWith("/masters/9/versions"), """{"pagination":{"page":4,"pages":9},"versions":[{"id":11},{"id":12},{"id":11}]}""");
        var fetched = await Fetch(fake, "discogs:versions:9:4", "versions-page", "discogs:master:9");

        Assert.Equal(["discogs:release:11", "discogs:release:12"], fetched.Further.Select(r => r.Key));
        Assert.All(fetched.Further, r => Assert.Equal("discogs:master:9", r.GroupKey));
    }

    [Fact]
    public async Task AnArtistsList_IsOneRecord_AndItsOwnAlbumsAreTheChildren()
    {
        var fake = FakeDiscogs.Catalogue();
        var fetched = await Fetch(fake, "discogs:artist-releases:166483", "artist-releases");

        var record = Assert.Single(fetched.Records);
        Assert.Equal("discogs:artist:166483", record.SubjectKey);
        Assert.NotEmpty(fetched.Children);
        Assert.All(fetched.Children, c => Assert.Equal("discogs:artist:166483", c.ParentKey));
        Assert.Contains(fetched.Children, c => c.Child.ExternalId == "discogs:master:89116");
    }

    [Fact]
    public async Task AForbiddenRecord_IsNotPermitted_NotAnError()
    {
        var fake = new FakeDiscogs { FailWith = HttpStatusCode.Forbidden };
        var fetched = await Fetch(fake, "discogs:release:5", "release");

        Assert.True(fetched.Unavailable!.NotPermitted);
        Assert.Empty(fetched.Records);
    }

    [Fact]
    public async Task AReleaseThatIsGone_IsKeyNotFound()
    {
        await Assert.ThrowsAsync<KeyNotFoundException>(() => Fetch(new FakeDiscogs(), "discogs:release:404", "release"));
    }

    [Fact]
    public async Task AnAlbumCall_HandsOverItsRecords_AndRefsToEveryPressing()
    {
        var m = await FakeDiscogs.Catalogue().Provider().GetByIdAsync("discogs:master:89116");

        Assert.Contains(m.Records!, r => r.Key == "discogs:master:89116");
        Assert.Contains(m.RecordRefs!, r => r.Key == "discogs:release:501684" || r.Kind == "release");
        Assert.All(m.RecordRefs!.Where(r => r.Kind == "release"), r => Assert.Equal("discogs:master:89116", r.SubjectKey));
    }

    [Fact]
    public async Task Compose_UnitesWhatThePressingsHave_AndScoresOnlyWhenNothingIsMissing()
    {
        const string album = "discogs:master:1";
        var records = new[] { Pressing(1, album, null, 0), Pressing(2, album, null, 0), Figures(1, 4.0, 100), Figures(2, 5.0, 300) };

        var whole = await new FakeDiscogs().Provider().ComposeAsync(album, new Held(records), default);
        var partial = whole.Items.Single(i => i.Key == album).Partial;
        Assert.Equal(4.75, partial.Rating);
        Assert.Contains("Post-Grunge", partial.Tags!);
        Assert.Contains("Rock", partial.Genres!);
        Assert.Equal(["discogs:label:7"], whole.SharedKeys);
        Assert.Equal(2, partial.ExtendedData!.Value.GetProperty("pressing_count").GetInt32());

        var missing = await new FakeDiscogs().Provider().ComposeAsync(album, new Held(records, "discogs:release:3"), default);
        Assert.Null(missing.Items.Single(i => i.Key == album).Partial.Rating);

        var noFigures = await new FakeDiscogs().Provider().ComposeAsync(album, new Held(records.Take(3)), default);
        Assert.Null(noFigures.Items.Single(i => i.Key == album).Partial.Rating);   // pressing 2's figures are not held: no score from some
    }

    [Fact]
    public async Task Compose_OfSomethingThatIsNotAnAlbum_IsEmpty()
    {
        var result = await new FakeDiscogs().Provider().ComposeAsync("discogs:artist:5", new Held([]), default);
        Assert.Empty(result.Items);
    }
}

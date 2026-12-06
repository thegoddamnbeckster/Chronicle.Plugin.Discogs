using System.Text.Json;
using Chronicle.Plugin.Discogs;
using Chronicle.Plugins.Models;

namespace Chronicle.Plugin.Discogs.Tests;

public class MapperTests
{
    private static JsonElement ParseObject(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static AlbumDoc Master(bool withMain = true) => new()
    {
        Kind = DiscogsKind.Master, Id = 89116, Record = FakeDiscogs.Json("master.json"),
        MainRelease = withMain ? FakeDiscogs.Json("release.json") : null, HasDetail = withMain,
        Versions = FakeDiscogs.Json("master_versions.json").Objs("versions").ToList(), VersionsTotal = 55, VersionsComplete = true,
    };

    // ── artists ───────────────────────────────────────────────────────────────

    [Fact]
    public void AnArtist_IsMappedWithItsId_Name_Profile_AndPicture()
    {
        var m = DiscogsMapper.Artist(FakeDiscogs.Json("artist.json"));

        Assert.Equal("discogs:artist:166483", m.ExternalId);
        Assert.Equal("discogs", m.Source);
        Assert.Equal("3 Doors Down", m.Title);
        Assert.Contains("Escatawpa", m.Overview);
        Assert.False(string.IsNullOrEmpty(m.PosterUrl));
        Assert.Equal("https://www.discogs.com/artist/166483-3-Doors-Down", m.SourceUrl);
    }

    [Fact]
    public void AnArtistsMembers_AreCast_WithTheirIds_AndFormerMembersSaySo()
    {
        var m = DiscogsMapper.Artist(FakeDiscogs.Json("artist.json"));

        var upchurch = Assert.Single(m.Cast, c => c.ExternalPersonId == "discogs:artist:382305");
        Assert.Equal("Member", upchurch.Role);
        var roberts = Assert.Single(m.Cast, c => c.ExternalPersonId == "discogs:artist:516566");
        Assert.Equal("Matt Roberts", roberts.Name);          // the disambiguation number is not part of the name
        Assert.Equal("Former member", roberts.Role);
    }

    [Fact]
    public void NameVariations_AreAlternateNames_AndTheNamesTheArtistGoesBy_AreNotRepeated()
    {
        var m = DiscogsMapper.Artist(FakeDiscogs.Json("artist.json"));

        Assert.Contains("3 DOORSdown", m.AlternateNames);
        Assert.DoesNotContain("3 Doors Down", m.AlternateNames);
        Assert.Equal(m.AlternateNames.Count, m.AlternateNames.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void TheWholeArtistRecord_IsKept()
    {
        var m = DiscogsMapper.Artist(FakeDiscogs.Json("artist.json"));
        var kept = m.ExtendedData!.Value.GetProperty("artist");

        Assert.Equal("Needs Vote", kept.GetProperty("data_quality").GetString());
        Assert.True(kept.GetProperty("urls").GetArrayLength() > 0);
        Assert.Equal("artist", m.ExtendedData.Value.GetProperty("kind").GetString());
    }

    [Fact]
    public void ANamesakeArtist_KeepsItsListedNameAndShowsTheCleanOne()
    {
        var m = DiscogsMapper.Artist(ParseObject("""{"id":87016,"name":"Tool (2)","profile":"Rock band."}"""));

        Assert.Equal("Tool", m.Title);
        Assert.Equal("Tool (2)", m.ExtendedData!.Value.GetProperty("name_as_listed").GetString());
    }

    // ── albums ────────────────────────────────────────────────────────────────

    [Fact]
    public void AMaster_IsAnAlbum_WithItsFields()
    {
        var m = DiscogsMapper.Album(Master());

        Assert.Equal("discogs:master:89116", m.ExternalId);
        Assert.Equal("The Better Life", m.Title);
        Assert.Equal(2000, m.Year);
        Assert.Equal(["Rock"], m.Genres);
        Assert.Equal(["Alternative Rock", "Pop Rock"], m.Tags);   // styles are tags
        Assert.False(string.IsNullOrEmpty(m.PosterUrl));
        Assert.Null(m.Rating);                                      // an album with a master has no score until every pressing is held
    }

    [Fact]
    public void AnAlbum_IsFiledUnderItsFirstArtist_ById()
    {
        var m = DiscogsMapper.Album(Master());

        var ancestor = Assert.Single(m.Lineage);
        Assert.Equal("3 Doors Down", ancestor.Name);
        Assert.Equal("discogs:artist:166483", ancestor.ExternalId);
    }

    [Fact]
    public void TheCreditedArtists_AreCast_AndOtherCreditsSplitIntoPerformersAndCrew()
    {
        var m = DiscogsMapper.Album(Master());

        Assert.Contains(m.Cast, c => c.Name == "3 Doors Down" && c.Role == "Main" && c.ExternalPersonId == "discogs:artist:166483");
        Assert.All(m.Cast, c => Assert.False(string.IsNullOrWhiteSpace(c.Name)));
        Assert.All(m.Crew, c => Assert.False(string.IsNullOrWhiteSpace(c.Job)));
        Assert.True(m.Cast.Count + m.Crew.Count > 1, "the people credited on the album and its tracks are listed");
    }

    [Fact]
    public void EveryPersonIsKeyedByTheirDiscogsId_WhenTheyHaveOne()
    {
        var m = DiscogsMapper.Album(Master());
        var ids = m.Cast.Select(c => c.ExternalPersonId).Concat(m.Crew.Select(c => c.ExternalPersonId)).Where(i => i is not null).ToList();

        Assert.NotEmpty(ids);
        Assert.All(ids, id => Assert.Matches(@"^discogs:artist:\d+$", id!));
    }

    [Fact]
    public void AMastersMainRelease_SuppliesTheLabel_AndIsKeptWhole()
    {
        var m = DiscogsMapper.Album(Master());
        var data = m.ExtendedData!.Value;

        Assert.False(string.IsNullOrEmpty(data.GetProperty("label").GetString()));
        Assert.Equal(JsonValueKind.Object, data.GetProperty("main_release").ValueKind);
        Assert.Equal(JsonValueKind.Object, data.GetProperty("master").ValueKind);
        Assert.True(data.GetProperty("main_release").GetProperty("companies").GetArrayLength() > 0);
        Assert.True(data.GetProperty("main_release").GetProperty("identifiers").GetArrayLength() > 0);
    }

    [Fact]
    public void EveryPressingListed_IsKept_WithHowManyThereAre()
    {
        var data = DiscogsMapper.Album(Master()).ExtendedData!.Value;

        Assert.Equal(25, data.GetProperty("versions").GetArrayLength());   // the fixture is the first page of 25
        Assert.Equal(55, data.GetProperty("versions_total").GetInt32());
        Assert.True(data.GetProperty("versions_complete").GetBoolean());
        Assert.Equal(501684, data.GetProperty("main_release_id").GetInt64());
    }

    [Fact]
    public void AMastersVideosAndImages_AreInTheKeptRecord_AndTheExtraImagesAreAdditionalImages()
    {
        var m = DiscogsMapper.Album(Master());

        Assert.Equal(10, m.ExtendedData!.Value.GetProperty("master").GetProperty("videos").GetArrayLength());
        Assert.Equal(11, m.AdditionalImages.Count);   // 12 images: the primary is the poster
        Assert.All(m.AdditionalImages, i => Assert.StartsWith("https://", i.Url));
    }

    [Fact]
    public void AReleaseWithNoMaster_IsItsOwnAlbum_WithItsOwnScore()
    {
        var release = FakeDiscogs.Json("release.json");
        var m = DiscogsMapper.Album(new AlbumDoc { Kind = DiscogsKind.Release, Id = 22253038, Record = release });

        Assert.Equal("discogs:release:22253038", m.ExternalId);
        Assert.Equal("Fear Inoculum", m.Title);
        Assert.Equal(4.8, m.Rating);
        var score = Assert.Single(m.ExtendedData!.Value.EnumerateObject().Where(p => p.Name == "ratings")).Value[0];
        Assert.Equal("discogs", score.GetProperty("key").GetString());
        Assert.Equal(5, score.GetProperty("scale").GetInt32());
        Assert.Equal(991, score.GetProperty("votes").GetInt32());
        Assert.Equal(1598307, m.ExtendedData.Value.GetProperty("master_id").GetInt64());
        Assert.Equal("Tool", m.Lineage.Single().Name);
    }

    [Fact]
    public void AScoreAboveItsScale_IsNeverReported()
    {
        var release = ParseObject("""{"id":1,"title":"X","year":2001,"artists":[{"id":9,"name":"A"}],"community":{"rating":{"average":9.1,"count":4}}}""");
        var m = DiscogsMapper.Album(new AlbumDoc { Kind = DiscogsKind.Release, Id = 1, Record = release });

        Assert.Null(m.Rating);
        Assert.False(m.ExtendedData!.Value.TryGetProperty("ratings", out _));
    }

    [Fact]
    public void AnAlbumByVariousArtists_IsFiledUnderVarious_ButVariousIsNotAPerson()
    {
        var rec = ParseObject("""{"id":5,"title":"Hits","year":1999,"artists":[{"id":194,"name":"Various"}],"extraartists":[{"id":77,"name":"Dee Jay","role":"Mixed By"}]}""");
        var m = DiscogsMapper.Album(new AlbumDoc { Kind = DiscogsKind.Release, Id = 5, Record = rec });

        Assert.Equal("Various", m.Lineage.Single().Name);
        Assert.Equal("discogs:artist:194", m.Lineage.Single().ExternalId);
        Assert.DoesNotContain(m.Cast, c => c.Name == "Various");
        Assert.Contains(m.Crew, c => c.Name == "Dee Jay" && c.Job == "Mixed By");
    }

    [Fact]
    public void ARoleList_IsSplit_AndACommaInsideBracketsIsNot()
    {
        Assert.Equal(["Vocals", "Guitar [Lead, Rhythm]", "Producer"], DiscogsMapper.SplitRoles("Vocals, Guitar [Lead, Rhythm], Producer"));
        Assert.Equal(["Credit"], DiscogsMapper.SplitRoles(""));
        Assert.Equal(["Credit"], DiscogsMapper.SplitRoles(null));
    }

    [Fact]
    public void APerformance_IsCast_AndAProductionRole_IsCrew()
    {
        var rec = ParseObject("""{"id":5,"title":"T","artists":[{"id":1,"name":"A"}],"extraartists":[{"id":2,"name":"Pat","role":"Bass, Producer"}]}""");
        var m = DiscogsMapper.Album(new AlbumDoc { Kind = DiscogsKind.Release, Id = 5, Record = rec });

        Assert.Contains(m.Cast, c => c.Name == "Pat" && c.Role == "Bass");
        Assert.Contains(m.Crew, c => c.Name == "Pat" && c.Job == "Producer");
    }

    [Fact]
    public void ACoreTitle_IsAnAlternateName_WhenTheTitleCarriesAnEdition()
    {
        var rec = ParseObject("""{"id":5,"title":"Abbey Road (Remastered)","artists":[{"id":1,"name":"A"}]}""");
        var m = DiscogsMapper.Album(new AlbumDoc { Kind = DiscogsKind.Release, Id = 5, Record = rec });

        Assert.Equal(["Abbey Road"], m.AlternateNames);
    }

    // ── tracks ────────────────────────────────────────────────────────────────

    [Fact]
    public void TheTrackList_IsInOrder_WithPositionsAsKeys()
    {
        var tracks = DiscogsMapper.TrackEntries(FakeDiscogs.Json("master.json"));

        Assert.Equal(11, tracks.Count);
        Assert.Equal(["1", "2", "3"], tracks.Take(3).Select(t => t.Key));
        Assert.Equal("Kryptonite", tracks[0].Title);
        Assert.Equal(236, tracks[0].Seconds);
        Assert.Equal(Enumerable.Range(1, 11), tracks.Select(t => t.Number));
    }

    [Fact]
    public void HeadingsAreNotTracks_AMissingPositionGetsAnIndexKey_AndARepeatedKeyIsNumbered()
    {
        var rec = ParseObject("""
            {"tracklist":[
              {"position":"","type_":"heading","title":"Disc one"},
              {"position":"A1","type_":"track","title":"One"},
              {"position":"","type_":"track","title":"Two"},
              {"position":"A1","type_":"track","title":"Three"}]}
            """);
        var tracks = DiscogsMapper.TrackEntries(rec);

        Assert.Equal(["A1", "i2", "A1#2"], tracks.Select(t => t.Key));
        Assert.Equal(["One", "Two", "Three"], tracks.Select(t => t.Title));
    }

    [Fact]
    public void AnIndexEntrysSubTracks_AreTheTracks()
    {
        var rec = ParseObject("""
            {"tracklist":[
              {"position":"1","type_":"index","title":"Suite","sub_tracks":[
                 {"position":"1.1","type_":"track","title":"Part I","duration":"1:00"},
                 {"position":"1.2","type_":"track","title":"Part II","duration":"2:00"}]},
              {"position":"2","type_":"track","title":"After"}]}
            """);
        var tracks = DiscogsMapper.TrackEntries(rec);

        Assert.Equal(["1.1", "1.2", "2"], tracks.Select(t => t.Key));
        Assert.Equal(60, tracks[0].Seconds);
    }

    [Fact]
    public void ATrack_CarriesItsAlbumAndArtistInItsLineage_AndItsLengthInMinutes()
    {
        var doc = Master();
        var album = DiscogsMapper.Album(doc);
        var t = DiscogsMapper.Track(doc, DiscogsMapper.TrackEntries(doc.Record)[0], album);

        Assert.Equal("discogs:track:master:89116:1", t.ExternalId);
        Assert.Equal("Kryptonite", t.Title);
        Assert.Equal(4, t.RuntimeMinutes);   // 3:56
        Assert.Equal(2, t.Lineage.Count);
        Assert.Equal("discogs:artist:166483", t.Lineage[0].ExternalId);
        Assert.Equal("discogs:master:89116", t.Lineage[1].ExternalId);
        Assert.Equal(236, t.ExtendedData!.Value.GetProperty("duration_seconds").GetInt32());
        Assert.Equal("Kryptonite", t.ExtendedData.Value.GetProperty("track").GetProperty("title").GetString());
    }

    [Fact]
    public void ATracksOwnCredits_AreItsPeople()
    {
        var rec = ParseObject("""
            {"id":1,"title":"T","artists":[{"id":1,"name":"Band"}],
             "tracklist":[{"position":"1","type_":"track","title":"Song","extraartists":[{"id":42,"name":"Sam","role":"Written-By"}]}]}
            """);
        var doc = new AlbumDoc { Kind = DiscogsKind.Release, Id = 1, Record = rec };
        var t = DiscogsMapper.Track(doc, DiscogsMapper.TrackEntries(rec)[0], DiscogsMapper.Album(doc));

        Assert.Contains(t.Crew, c => c.Name == "Sam" && c.Job == "Written-By" && c.ExternalPersonId == "discogs:artist:42");
        // and the album shows the people of its tracks too
        Assert.Contains(DiscogsMapper.Album(doc).Crew, c => c.Name == "Sam");
    }

    [Fact]
    public void AChild_IsATrack_WithItsOwnId()
    {
        var doc = Master();
        var child = DiscogsMapper.Child(DiscogsMapper.TrackEntries(doc.Record)[1], doc, 2000);

        Assert.Equal("Loser", child.Title);
        Assert.Equal(2, child.Number);
        Assert.Equal("discogs:track:master:89116:2", child.ExternalId);
        Assert.Equal(2000, child.Year);
    }

    // ── search results ────────────────────────────────────────────────────────

    [Fact]
    public void AMasterSearchHit_IsALeanAlbum()
    {
        var hit = FakeDiscogs.Json("search.json").Objs("results").First();
        var m = DiscogsMapper.AlbumFromSearch(hit, "master");

        Assert.Equal("discogs:master:89116", m.ExternalId);
        Assert.Equal("The Better Life", m.Title);
        Assert.Equal(2000, m.Year);
        Assert.Equal("3 Doors Down", m.Lineage.Single().Name);
        Assert.Contains("Rock", m.Genres);
    }

    [Fact]
    public void ARepertoireOfFieldsDeclaredForAnAlbum_IsFilledByAFullRecord()
    {
        // declared equals filled: every album field the plugin declares is present on a full album
        var m = DiscogsMapper.Album(Master());
        var support = new DiscogsMetadataProvider().GetSupportedMediaTypes().Single(t => t.MediaTypeName == "music");

        foreach (var field in support.LevelFields![1])
        {
            var filled = field switch
            {
                "title" => !string.IsNullOrEmpty(m.Title),
                "overview" => true,   // optional: only a record with notes has one
                "year" => m.Year is not null,
                "poster_url" => !string.IsNullOrEmpty(m.PosterUrl),
                "genres" => m.Genres.Count > 0,
                "tags" => m.Tags.Count > 0,
                "label" => m.ExtendedData!.Value.TryGetProperty("label", out var l) && l.ValueKind == JsonValueKind.String,
                "cast" => m.Cast.Count > 0,
                "crew" => m.Crew.Count > 0,
                "rating" => true,     // a master has no score until every pressing is held
                _ => false,
            };
            Assert.True(filled, $"declared field '{field}' is not filled");
        }
    }
}

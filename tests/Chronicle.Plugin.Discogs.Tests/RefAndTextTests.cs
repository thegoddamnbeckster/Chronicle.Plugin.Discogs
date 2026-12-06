using Chronicle.Plugin.Discogs;

namespace Chronicle.Plugin.Discogs.Tests;

public class DiscogsRefTests
{
    [Theory]
    [InlineData("discogs:artist:166483", "Artist", 166483)]
    [InlineData("artist:166483", "Artist", 166483)]
    [InlineData("Artist : 166483", "Artist", 166483)]
    [InlineData("discogs:master:89116", "Master", 89116)]
    [InlineData("master:89116", "Master", 89116)]
    [InlineData("discogs:release:22253038", "Release", 22253038)]
    [InlineData("release:22253038", "Release", 22253038)]
    [InlineData("89116", "Master", 89116)]   // a bare number means a master
    [InlineData("https://www.discogs.com/artist/166483-3-Doors-Down", "Artist", 166483)]
    [InlineData("https://www.discogs.com/master/89116-3-Doors-Down-The-Better-Life", "Master", 89116)]
    [InlineData("https://www.discogs.com/master/view/89116", "Master", 89116)]
    [InlineData("https://www.discogs.com/release/501684-3-Doors-Down-The-Better-Life", "Release", 501684)]
    [InlineData("https://www.discogs.com/de/release/501684-x", "Release", 501684)]
    [InlineData("https://api.discogs.com/masters/89116", "Master", 89116)]
    [InlineData("https://api.discogs.com/artists/166483/releases", "Artist", 166483)]
    public void WhatIsPastedOrStored_IsUnderstood(string text, string kind, long id)
    {
        var r = DiscogsRef.Parse(text);
        Assert.NotNull(r);
        Assert.Equal(Enum.Parse<DiscogsKind>(kind), r!.Kind);
        Assert.Equal(id, r.Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("artist:0")]
    [InlineData("artist:abc")]
    [InlineData("tmdb:550")]
    [InlineData("album:302127")]
    [InlineData("-5")]
    public void NonsenseIsRefused(string? text) => Assert.Null(DiscogsRef.Parse(text));

    [Theory]
    [InlineData("discogs:artist:166483")]
    [InlineData("discogs:master:89116")]
    [InlineData("discogs:release:22253038")]
    [InlineData("discogs:track:master:89116:1")]
    [InlineData("discogs:track:release:501684:A1")]
    [InlineData("discogs:track:master:89116:i4")]
    [InlineData("discogs:track:master:89116:A1#2")]
    public void TheStoredForm_RoundTrips(string stored) => Assert.Equal(stored, DiscogsRef.Parse(stored)!.Stored);

    [Fact]
    public void ATrackKnowsItsAlbum()
    {
        var r = DiscogsRef.Parse("discogs:track:release:501684:B2")!;
        Assert.Equal(DiscogsKind.Track, r.Kind);
        Assert.Equal(DiscogsKind.Release, r.AlbumKind);
        Assert.Equal("B2", r.TrackKey);
        Assert.Equal("discogs:release:501684", r.AlbumStored);
    }

    [Fact]
    public void AKeyWithAColon_IsKept() =>
        Assert.Equal("1:2", DiscogsRef.Parse("discogs:track:master:5:1:2")!.TrackKey);
}

public class TextRulesTests
{
    [Theory]
    [InlineData("Nirvana (2)", "Nirvana")]
    [InlineData("Nirvana", "Nirvana")]
    [InlineData("Tool (2)  ", "Tool")]
    [InlineData("Blink-182", "Blink-182")]
    [InlineData("Matt Roberts (2)", "Matt Roberts")]
    [InlineData("+44", "+44")]
    [InlineData("Maroon 5 (live)", "Maroon 5 (live)")]   // only a bare number is Discogs' disambiguator
    public void TheDisambiguationNumber_IsRemovedFromAName(string raw, string clean) => Assert.Equal(clean, TextRules.CleanName(raw));

    [Fact]
    public void TheProfileMarkup_BecomesPlainText()
    {
        var text = TextRules.PlainProfile("Formed by [a=Brad Arnold] and [a123456]. See [url=http://x.example]the site[/url] and [b]bold[/b].\r\n\r\n\r\n\r\nEnd.");
        Assert.Equal("Formed by Brad Arnold and . See the site and bold.\n\nEnd.", text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("[a123]")]
    public void AnEmptyProfile_IsNothing(string? profile) => Assert.Null(TextRules.PlainProfile(profile));

    [Theory]
    [InlineData("3:56", 236)]
    [InlineData("1:02:03", 3723)]
    [InlineData("0:45", 45)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("3", null)]
    [InlineData("a:b", null)]
    [InlineData("0:00", null)]
    public void ADuration_IsReadInSeconds(string? text, int? seconds) => Assert.Equal(seconds, TextRules.DurationSeconds(text));

    [Theory]
    [InlineData("The Beatles", "beatles")]
    [InlineData("Simon & Garfunkel", "simonandgarfunkel")]
    [InlineData("Beyoncé", "beyonce")]
    [InlineData("AC/DC", "acdc")]
    public void TheComparisonKey_IgnoresPunctuationAccentsAndALeadingThe(string text, string key) => Assert.Equal(key, TextRules.Key(text));

    [Theory]
    [InlineData("Abbey Road (Remastered)", "Abbey Road")]
    [InlineData("Abbey Road - Remastered 2019", "Abbey Road")]
    [InlineData("The Wall (Deluxe Edition)", "The Wall")]
    [InlineData("Heaven (Live)", "Heaven (Live)")]
    [InlineData("OK Computer (1997)", "OK Computer")]
    public void EditionQualifiers_AreRemovedFromACoreTitle(string title, string core) => Assert.Equal(core, TextRules.CoreTitle(title));

    [Theory]
    [InlineData("3 Doors Down - The Better Life", "3 Doors Down", "The Better Life")]
    [InlineData("Just A Title", null, "Just A Title")]
    [InlineData("A - B - C", "A", "B - C")]
    public void ASearchTitle_IsSplitIntoArtistAndTitle(string text, string? artist, string title) =>
        Assert.Equal((artist, title), TextRules.SplitSearchTitle(text));

    [Theory]
    [InlineData("2000", 2000)]
    [InlineData("2000-05-23", 2000)]
    [InlineData("May 2000", 2000)]
    [InlineData("", null)]
    [InlineData("n/a", null)]
    public void AYear_IsFoundInADate(string? text, int? year) => Assert.Equal(year, TextRules.YearOf(text));
}

public class MatcherTests
{
    [Fact]
    public void AnExactAlbum_ByTheRightArtist_ScoresHigh() =>
        Assert.True(Matchers.ScoreAlbum("The Better Life", "3 Doors Down", 2000, "The Better Life", "3 Doors Down", 2000) >= 95);

    [Fact]
    public void ADifferentArtist_IsBelowTheGate() =>
        Assert.True(Matchers.ScoreAlbum("Greatest Hits", "Queen", 1981, "Greatest Hits", "ABBA", 1976) < Matchers.Gate);

    [Fact]
    public void AnEditionQualifier_StillMatches() =>
        Assert.True(Matchers.ScoreAlbum("Abbey Road", "The Beatles", null, "Abbey Road (Remastered)", "Beatles", 1969) >= Matchers.Gate);

    [Fact]
    public void ADistantYear_CostsPoints() =>
        Assert.True(
            Matchers.ScoreAlbum("X", "Y", 1990, "X", "Y", 1990) > Matchers.ScoreAlbum("X", "Y", 1990, "X", "Y", 2010));

    [Fact]
    public void AnUnrelatedTitle_IsNotAMatch() =>
        Assert.Equal(0, Matchers.ScoreAlbum("Kryptonite", "A", null, "Totally Different", "A", null));

    [Theory]
    [InlineData("Nirvana", "Nirvana", 92)]
    [InlineData("Nirvana", "Nirvana (2)", 80)]
    [InlineData("nirvana", "Nirvana", 92)]
    [InlineData("Nirvana", "Nirvana UK", 0)]
    public void ArtistsAreToldApartByTheirNumber(string wanted, string found, int score) => Assert.Equal(score, Matchers.ScoreArtist(wanted, found));

    [Fact]
    public void ATrackInPosition_ScoresHigherThanTheSameTitleElsewhere() =>
        Assert.True(Matchers.ScoreTrack("Loser", 2, "Loser", 2) > Matchers.ScoreTrack("Loser", 5, "Loser", 2));
}

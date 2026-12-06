using System.Globalization;
using System.Text.RegularExpressions;

namespace Chronicle.Plugin.Discogs;

internal enum DiscogsKind { Artist, Master, Release, Track }

/// <summary>
/// What a stored or pasted identifier refers to. Stored forms (the host keeps them exactly as issued):
/// <c>discogs:artist:166483</c>, <c>discogs:master:89116</c>, <c>discogs:release:22253038</c> and, for a track,
/// <c>discogs:track:master:89116:A1</c> (or <c>release:N</c>); the key is the track's position, or <c>i&lt;index&gt;</c> when it has none,
/// with <c>#2</c> on a repeat. Discogs numbers overlap between kinds, so a bare number is only ever read as a master.
/// </summary>
internal sealed record DiscogsRef(DiscogsKind Kind, long Id)
{
    /// <summary>For a track: the album it sits on (Master or Release) and its key within that album's list.</summary>
    public DiscogsKind? AlbumKind { get; init; }
    public string? TrackKey { get; init; }

    private static readonly Regex Typed = new(@"^(artist|master|release)\s*:\s*(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TrackForm = new(@"^track\s*:\s*(master|release)\s*:\s*(\d+)\s*:\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Url = new(
        @"discogs\.com/(?:[a-z]{2}(?:-[A-Z]{2})?/)?(artist|master|release)/(?:view/)?(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ApiUrl = new(@"api\.discogs\.com/(artists|masters|releases)/(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Bare = new(@"^\d+$", RegexOptions.Compiled);

    public static DiscogsRef? Parse(string? text)
    {
        var s = (text ?? "").Trim();
        if (s.Length == 0) return null;
        if (s.StartsWith("discogs:", StringComparison.OrdinalIgnoreCase)) s = s["discogs:".Length..].Trim();

        if (TrackForm.Match(s) is { Success: true } t && long.TryParse(t.Groups[2].Value, CultureInfo.InvariantCulture, out var albumId) && albumId > 0)
        {
            var albumKind = t.Groups[1].Value.Equals("master", StringComparison.OrdinalIgnoreCase) ? DiscogsKind.Master : DiscogsKind.Release;
            return new DiscogsRef(DiscogsKind.Track, albumId) { AlbumKind = albumKind, TrackKey = t.Groups[3].Value.Trim() };
        }
        if (ApiUrl.Match(s) is { Success: true } api) return Make(api.Groups[1].Value.TrimEnd('s'), api.Groups[2].Value);
        if (Url.Match(s) is { Success: true } url) return Make(url.Groups[1].Value, url.Groups[2].Value);
        if (Typed.Match(s) is { Success: true } typed) return Make(typed.Groups[1].Value, typed.Groups[2].Value);
        if (Bare.IsMatch(s)) return Make("master", s);
        return null;
    }

    private static DiscogsRef? Make(string kind, string id)
    {
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0) return null;
        return kind.ToLowerInvariant() switch
        {
            "artist" => new DiscogsRef(DiscogsKind.Artist, n),
            "master" => new DiscogsRef(DiscogsKind.Master, n),
            _ => new DiscogsRef(DiscogsKind.Release, n),
        };
    }

    public static string ArtistId(long id) => $"discogs:artist:{id}";
    public static string MasterId(long id) => $"discogs:master:{id}";
    public static string ReleaseId(long id) => $"discogs:release:{id}";
    public static string TrackId(DiscogsKind albumKind, long albumId, string key) =>
        $"discogs:track:{(albumKind == DiscogsKind.Master ? "master" : "release")}:{albumId}:{key}";

    /// <summary>The id as Chronicle stores it.</summary>
    public string Stored => Kind switch
    {
        DiscogsKind.Artist => ArtistId(Id),
        DiscogsKind.Master => MasterId(Id),
        DiscogsKind.Release => ReleaseId(Id),
        _ => TrackId(AlbumKind ?? DiscogsKind.Master, Id, TrackKey ?? ""),
    };

    /// <summary>The id of the album a track sits on, in stored form.</summary>
    public string? AlbumStored => Kind != DiscogsKind.Track ? null
        : AlbumKind == DiscogsKind.Release ? ReleaseId(Id) : MasterId(Id);
}

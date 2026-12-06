using System.Text.Json;
using Chronicle.Plugins.Models;

namespace Chronicle.Plugin.Discogs;

/// <summary>One entry of an album's track list, with the key Chronicle files it under.</summary>
internal sealed record TrackEntry(string Key, int Number, JsonElement Raw, string Title, string? Position, int? Seconds);

/// <summary>An album as fetched: the master or release record, the main release behind a master, and the pressings listed so far.</summary>
internal sealed class AlbumDoc
{
    public DiscogsKind Kind { get; init; }
    public long Id { get; init; }
    /// <summary>The master (or the release when it has no master): the record the album's own fields come from.</summary>
    public JsonElement Record { get; init; }
    /// <summary>The main release of a master, when it could be read (its labels, credits, identifiers and notes).</summary>
    public JsonElement? MainRelease { get; init; }
    /// <summary>True when the main release and the pressings were read (a track only needs the track list).</summary>
    public bool HasDetail { get; init; }
    public List<JsonElement> Versions { get; init; } = [];
    public int VersionsTotal { get; init; }
    public bool VersionsComplete { get; init; } = true;
}

/// <summary>
/// Turns Discogs records into Chronicle's metadata shape. Nothing is invented. What Discogs says that has no first-class field is kept whole
/// in ExtendedData: the album's master and main release records as received ("master", "main_release", "release"), and every pressing
/// listed ("versions"). Not kept: nothing is dropped from a record the plugin read.
/// </summary>
internal static class DiscogsMapper
{
    public const string Source = "discogs";
    public const long VariousArtistsId = 194;
    public const long UnknownArtistId = 355;

    private static readonly string[] PerformerWords =
    [
        "vocals", "voice", "guitar", "bass", "drums", "percussion", "keyboards", "piano", "organ", "synthesizer", "violin", "viola",
        "cello", "saxophone", "trumpet", "trombone", "flute", "clarinet", "harmonica", "banjo", "mandolin", "ukulele", "harp", "horn",
        "performer", "featuring", "lead", "backing", "choir", "chorus", "rap", "dj", "turntables", "programming", "sampler", "strings",
    ];

    // ── artists ───────────────────────────────────────────────────────────────

    public static MediaMetadata Artist(JsonElement artist)
    {
        var id = artist.Long("id") ?? 0;
        var name = artist.Str("name") ?? "";
        var (poster, others) = Images(artist);

        var alternate = new List<string>();
        void Alt(string? text)
        {
            var clean = TextRules.CleanName(text);
            if (clean.Length > 0 && !clean.Equals(TextRules.CleanName(name), StringComparison.OrdinalIgnoreCase)
                && !alternate.Contains(clean, StringComparer.OrdinalIgnoreCase)) alternate.Add(clean);
        }
        Alt(artist.Str("realname"));
        foreach (var v in artist.Strs("namevariations")) Alt(v);
        foreach (var a in artist.Objs("aliases")) Alt(a.Str("name"));

        var members = artist.Objs("members")
            .Where(m => m.Long("id") is > 0 && !string.IsNullOrWhiteSpace(m.Str("name")))
            .Select(m => new CastMember(TextRules.CleanName(m.Str("name")), m.Has("active") && m.TryBool("active") == false ? "Former member" : "Member",
                DiscogsRef.ArtistId(m.Long("id")!.Value)))
            .ToList();

        return new MediaMetadata
        {
            ExternalId = DiscogsRef.ArtistId(id),
            Source = Source,
            Title = TextRules.CleanName(name),
            Overview = TextRules.PlainProfile(artist.Str("profile")),
            PosterUrl = poster,
            SourceUrl = artist.Str("uri"),
            AdditionalImages = others,
            AlternateNames = alternate,
            Cast = members,
            ExtendedData = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["discogs_id"] = id,
                ["kind"] = "artist",
                ["name_as_listed"] = name,
                ["artist"] = artist,
            }),
        };
    }

    private static bool? TryBool(this JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    // ── albums ────────────────────────────────────────────────────────────────

    public static MediaMetadata Album(AlbumDoc doc)
    {
        var rec = doc.Record;
        var release = doc.Kind == DiscogsKind.Release ? rec : doc.MainRelease;
        var artists = rec.Objs("artists").ToList();
        if (artists.Count == 0 && release is { } r0) artists = r0.Objs("artists").ToList();

        var (poster, others) = Images(rec);
        if (poster is null && release is { } rr) (poster, others) = Images(rr);

        var tracks = TrackEntries(rec);
        if (tracks.Count == 0 && release is { } rr2) tracks = TrackEntries(rr2);

        var (cast, crew) = Credits(artists, release is null ? [] : release.Value.Objs("extraartists"), tracks);

        var label = release is { } rl
            ? rl.Objs("labels").Select(l => TextRules.CleanName(l.Str("name"))).FirstOrDefault(n => n.Length > 0)
            : null;
        var genres = rec.Strs("genres").ToList();
        var styles = rec.Strs("styles").ToList();
        if (genres.Count == 0 && release is { } rg) genres = rg.Strs("genres").ToList();
        if (styles.Count == 0 && release is { } rs) styles = rs.Strs("styles").ToList();

        var data = new Dictionary<string, object?>
        {
            ["discogs_id"] = doc.Id,
            ["kind"] = doc.Kind == DiscogsKind.Master ? "master" : "release",
            ["label"] = label,
            ["uri"] = rec.Str("uri"),
            ["data_quality"] = rec.Str("data_quality"),
            ["num_for_sale"] = rec.Long("num_for_sale"),
            ["lowest_price"] = rec.Dbl("lowest_price"),
            [doc.Kind == DiscogsKind.Master ? "master" : "release"] = rec,
        };
        if (doc.Kind == DiscogsKind.Master)
        {
            data["main_release_id"] = rec.Long("main_release");
            data["most_recent_release_id"] = rec.Long("most_recent_release");
            data["main_release"] = doc.MainRelease;
            data["versions"] = doc.Versions;
            data["versions_total"] = doc.VersionsTotal;
            data["versions_complete"] = doc.VersionsComplete;
        }
        else if (rec.Long("master_id") is > 0 and var masterId)
        {
            data["master_id"] = masterId;
        }

        double? rating = null;
        if (doc.Kind == DiscogsKind.Release && rec.Obj("community")?.Obj("rating") is { } community
            && community.Dbl("average") is { } avg && avg is > 0 and <= 5)
        {
            // A release with no master is its own album: its own score (an album with a master gets its score only once every pressing is held).
            rating = Math.Round(avg, 2);
            var votes = community.Long("count");
            data["ratings"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["key"] = "discogs", ["value"] = rating, ["scale"] = 5, ["votes"] = votes, ["url"] = rec.Str("uri"),
                },
            };
        }
        if (doc.Kind == DiscogsKind.Release && rec.Obj("community") is { } comm)
        {
            data["have"] = comm.Long("have");
            data["want"] = comm.Long("want");
        }

        var title = rec.Str("title") ?? "";
        return new MediaMetadata
        {
            ExternalId = doc.Kind == DiscogsKind.Master ? DiscogsRef.MasterId(doc.Id) : DiscogsRef.ReleaseId(doc.Id),
            Source = Source,
            Title = title,
            Year = rec.Int("year") is > 0 and var y ? y : TextRules.YearOf(release?.Str("released")),
            Overview = TextRules.PlainProfile(release?.Str("notes") ?? rec.Str("notes")),
            PosterUrl = poster,
            SourceUrl = rec.Str("uri"),
            AdditionalImages = others,
            Genres = genres,
            Tags = styles,
            Cast = cast,
            Crew = crew,
            Rating = rating,
            RuntimeMinutes = null,
            Lineage = [ArtistAncestor(artists)],
            AlternateNames = TextRules.CoreTitle(title) is { Length: > 0 } core && !core.Equals(title, StringComparison.OrdinalIgnoreCase) ? [core] : [],
            ExtendedData = JsonSerializer.SerializeToElement(data),
        };
    }

    /// <summary>The artist an album is filed under: the first credited artist (Various is an artist, not a credit).</summary>
    public static ProviderAncestor ArtistAncestor(IReadOnlyList<JsonElement> artists)
    {
        var first = artists.FirstOrDefault();
        if (first.ValueKind != JsonValueKind.Object) return new ProviderAncestor("Unknown Artist");
        var id = first.Long("id");
        return new ProviderAncestor(TextRules.CleanName(first.Str("name")), id is > 0 ? DiscogsRef.ArtistId(id.Value) : null);
    }

    // ── tracks ────────────────────────────────────────────────────────────────

    /// <summary>
    /// The tracks of an album record, in order. Headings are not tracks; an "index" entry's sub-tracks are. A track's key is its
    /// position, or "i&lt;index&gt;" when it has none; a repeated key gets "#2", "#3".
    /// </summary>
    public static List<TrackEntry> TrackEntries(JsonElement record)
    {
        var list = new List<TrackEntry>();
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var rawIndex = 0;

        void Add(JsonElement entry, int index)
        {
            var title = entry.Str("title")?.Trim() ?? "";
            var position = entry.Str("position")?.Trim();
            var key = string.IsNullOrEmpty(position) ? "i" + index : position!;
            seen[key] = seen.TryGetValue(key, out var n) ? n + 1 : 1;
            if (seen[key] > 1) key += "#" + seen[key];
            list.Add(new TrackEntry(key, list.Count + 1, entry, title, position, TextRules.DurationSeconds(entry.Str("duration"))));
        }

        foreach (var entry in record.Objs("tracklist"))
        {
            var type = entry.Str("type_") ?? "track";
            var index = rawIndex++;
            if (type.Equals("heading", StringComparison.OrdinalIgnoreCase)) continue;
            if (type.Equals("index", StringComparison.OrdinalIgnoreCase) && entry.Objs("sub_tracks").Any())
            {
                var sub = 0;
                foreach (var s in entry.Objs("sub_tracks")) Add(s, index * 1000 + sub++);
                continue;
            }
            Add(entry, index);
        }
        return list;
    }

    public static MediaMetadata Track(AlbumDoc album, TrackEntry track, MediaMetadata albumMetadata)
    {
        var rec = album.Record;
        var artists = rec.Objs("artists").ToList();
        if (artists.Count == 0 && album.MainRelease is { } mr) artists = mr.Objs("artists").ToList();

        var trackArtists = track.Raw.Objs("artists").ToList();
        var (cast, crew) = Credits(trackArtists.Count > 0 ? trackArtists : artists, track.Raw.Objs("extraartists"), []);

        var minutes = track.Seconds is > 0 ? Math.Max(1, (int)Math.Round(track.Seconds.Value / 60.0)) : (int?)null;
        return new MediaMetadata
        {
            ExternalId = DiscogsRef.TrackId(album.Kind, album.Id, track.Key),
            Source = Source,
            Title = track.Title,
            Year = albumMetadata.Year,
            RuntimeMinutes = minutes,
            PosterUrl = albumMetadata.PosterUrl,
            Genres = albumMetadata.Genres,
            Cast = cast,
            Crew = crew,
            Lineage =
            [
                ArtistAncestor(artists),
                new ProviderAncestor(albumMetadata.Title, albumMetadata.ExternalId),
            ],
            ExtendedData = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["discogs_key"] = track.Key,
                ["position"] = track.Position,
                ["number"] = track.Number,
                ["duration_seconds"] = track.Seconds,
                ["album_id"] = albumMetadata.ExternalId,
                ["track"] = track.Raw,
            }),
        };
    }

    public static ProviderChild Child(TrackEntry track, AlbumDoc album, int? year) =>
        new(track.Title, track.Number, DiscogsRef.TrackId(album.Kind, album.Id, track.Key), year,
            RuntimeMinutes: track.Seconds is > 0 ? Math.Max(1, (int)Math.Round(track.Seconds.Value / 60.0)) : null);

    // ── search results (lean) ─────────────────────────────────────────────────

    /// <summary>A search hit of type master or release: what the search itself returned (no tracks, credits or labels).</summary>
    public static MediaMetadata AlbumFromSearch(JsonElement hit, string type)
    {
        var (artist, title) = TextRules.SplitSearchTitle(hit.Str("title"));
        var id = hit.Long("id") ?? 0;
        return new MediaMetadata
        {
            ExternalId = type == "master" ? DiscogsRef.MasterId(id) : DiscogsRef.ReleaseId(id),
            Source = Source,
            Title = title,
            Year = TextRules.YearOf(hit.Str("year")),
            PosterUrl = hit.Str("cover_image") is { } c && !c.Contains("spacer.gif") ? c : null,
            SourceUrl = hit.Str("uri") is { } uri ? "https://www.discogs.com" + uri : null,
            Genres = hit.Strs("genre").ToList(),
            Tags = hit.Strs("style").ToList(),
            Lineage = artist is null ? [] : [new ProviderAncestor(TextRules.CleanName(artist))],
            Cast = artist is null ? [] : [new CastMember(TextRules.CleanName(artist), "Main")],
            ExtendedData = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["discogs_id"] = id,
                ["kind"] = type,
                ["search_hit"] = hit,
            }),
        };
    }

    public static MediaMetadata ArtistFromSearch(JsonElement hit)
    {
        var id = hit.Long("id") ?? 0;
        return new MediaMetadata
        {
            ExternalId = DiscogsRef.ArtistId(id),
            Source = Source,
            Title = TextRules.CleanName(hit.Str("title")),
            PosterUrl = hit.Str("cover_image") is { } c && !c.Contains("spacer.gif") ? c : null,
            SourceUrl = hit.Str("uri") is { } uri ? "https://www.discogs.com" + uri : null,
            ExtendedData = JsonSerializer.SerializeToElement(new Dictionary<string, object?>
            {
                ["discogs_id"] = id,
                ["kind"] = "artist",
                ["name_as_listed"] = hit.Str("title"),
                ["search_hit"] = hit,
            }),
        };
    }

    // ── pieces ────────────────────────────────────────────────────────────────

    /// <summary>The primary image (or the first) and every other, each at full size with its thumbnail.</summary>
    internal static (string? Poster, List<AdditionalImage> Others) Images(JsonElement record)
    {
        var all = record.Objs("images").Where(i => !string.IsNullOrWhiteSpace(i.Str("uri") ?? i.Str("resource_url"))).ToList();
        if (all.Count == 0) return (null, []);
        var primary = all.FirstOrDefault(i => string.Equals(i.Str("type"), "primary", StringComparison.OrdinalIgnoreCase));
        if (primary.ValueKind != JsonValueKind.Object) primary = all[0];
        string Url(JsonElement i) => i.Str("uri") ?? i.Str("resource_url")!;
        var others = all.Where(i => Url(i) != Url(primary))
            .Select(i => new AdditionalImage { Url = Url(i), Type = i.Str("type"), ThumbnailUrl = i.Str("uri150") })
            .ToList();
        return (Url(primary), others);
    }

    /// <summary>
    /// People on an album or track. The credited artists are the main cast; credits (extra artists) are split by role: a performance
    /// (vocals, guitar ...) is cast, anything else (producer, mastered by ...) is crew. One entry per person and role. "Various" and
    /// "Unknown Artist" are not people.
    /// </summary>
    internal static (List<CastMember> Cast, List<CrewMember> Crew) Credits(
        IEnumerable<JsonElement> artists, IEnumerable<JsonElement> extra, IReadOnlyList<TrackEntry> tracks)
    {
        var cast = new List<CastMember>();
        var crew = new List<CrewMember>();
        var seenCast = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenCrew = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCast(JsonElement a, string role)
        {
            var id = a.Long("id");
            var name = TextRules.CleanName(a.Str("name"));
            if (name.Length == 0 || id is VariousArtistsId or UnknownArtistId) return;
            var pid = id is > 0 ? DiscogsRef.ArtistId(id.Value) : null;
            if (seenCast.Add($"{pid ?? name}|{role}")) cast.Add(new CastMember(name, role, pid));
        }
        void AddCrew(JsonElement a, string role)
        {
            var id = a.Long("id");
            var name = TextRules.CleanName(a.Str("name"));
            if (name.Length == 0 || id is VariousArtistsId or UnknownArtistId) return;
            var pid = id is > 0 ? DiscogsRef.ArtistId(id.Value) : null;
            if (seenCrew.Add($"{pid ?? name}|{role}")) crew.Add(new CrewMember(name, role, pid));
        }
        void AddExtra(JsonElement a)
        {
            foreach (var role in SplitRoles(a.Str("role")))
            {
                if (IsPerformance(role)) AddCast(a, role); else AddCrew(a, role);
            }
        }

        foreach (var a in artists) AddCast(a, "Main");
        foreach (var a in extra) AddExtra(a);
        // Every person credited on any one track is also a person of the album.
        foreach (var t in tracks)
        {
            foreach (var a in t.Raw.Objs("artists")) AddCast(a, "Main");
            foreach (var a in t.Raw.Objs("extraartists")) AddExtra(a);
        }
        return (cast, crew);
    }

    /// <summary>"Vocals, Guitar [Lead]" is two roles; a comma inside brackets does not separate.</summary>
    internal static IEnumerable<string> SplitRoles(string? roles)
    {
        if (string.IsNullOrWhiteSpace(roles)) { yield return "Credit"; yield break; }
        var depth = 0;
        var start = 0;
        for (var i = 0; i <= roles.Length; i++)
        {
            if (i == roles.Length || (roles[i] == ',' && depth == 0))
            {
                var part = roles[start..i].Trim();
                if (part.Length > 0) yield return part;
                start = i + 1;
            }
            else if (roles[i] == '[') depth++;
            else if (roles[i] == ']' && depth > 0) depth--;
        }
    }

    private static bool IsPerformance(string role)
    {
        var r = role.ToLowerInvariant();
        return PerformerWords.Any(w => r.Contains(w));
    }
}

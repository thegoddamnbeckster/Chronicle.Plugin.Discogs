using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Chronicle.Plugins;
using Chronicle.Plugins.Models;

namespace Chronicle.Plugin.Discogs;

/// <summary>The keys Chronicle files this plugin's records under. Item ids (<see cref="DiscogsRef"/>) are separate: a record's key is its own.</summary>
internal static class RecordKeys
{
    public const string Release = "release";
    public const string ReleaseFigures = "release-figures";
    public const string Master = "master";
    public const string Artist = "artist";
    public const string Label = "label";
    public const string VersionsPage = "versions-page";
    public const string ArtistReleases = "artist-releases";

    public static string ReleaseKey(long id) => $"discogs:release:{id}";
    public static string FiguresKey(long id) => $"discogs:release-figures:{id}";
    public static string MasterKey(long id) => $"discogs:master:{id}";
    public static string ArtistKey(long id) => $"discogs:artist:{id}";
    public static string LabelKey(long id) => $"discogs:label:{id}";
    public static string VersionsKey(long masterId, int page) => $"discogs:versions:{masterId}:{page}";
    public static string ArtistReleasesKey(long artistId) => $"discogs:artist-releases:{artistId}";

    /// <summary>The trailing number of a record key ("discogs:label:132607" is 132607).</summary>
    public static long? IdOf(string key) =>
        long.TryParse(key[(key.LastIndexOf(':') + 1)..], out var n) && n > 0 ? n : null;

    /// <summary>The page of a versions-page key ("discogs:versions:89116:4" is 4) and its master.</summary>
    public static (long Master, int Page)? VersionsOf(string key)
    {
        var parts = key.Split(':');
        return parts.Length == 4 && long.TryParse(parts[2], out var m) && int.TryParse(parts[3], out var p) && m > 0 && p > 0 ? (m, p) : null;
    }
}

/// <summary>
/// What this plugin hands Chronicle's record store (see docs/plans/2026-12-05-discogs-host-changes.md): every pressing of an album as a
/// record of its own, each label and company, an artist's list of releases, and what all the pressings of an album add to the album itself.
/// </summary>
public sealed partial class DiscogsMetadataProvider
{
    internal static readonly TimeSpan ReleaseRefresh = TimeSpan.FromDays(90);
    internal static readonly TimeSpan LabelRefresh = TimeSpan.FromDays(180);
    internal static readonly TimeSpan ArtistListRefresh = TimeSpan.FromDays(30);

    // Priority: 1 an artist's list of albums; 2 the main release of an album; 3 a pressing; 4 a label or company.
    private const int PriorityArtistList = 1;
    private const int PriorityPressing = 3;
    private const int PriorityLabel = 4;

    // ── what a metadata call hands over ───────────────────────────────────────

    private static void AttachArtistRecords(MediaMetadata metadata, JsonElement artist, long id)
    {
        metadata.Records = [new ProviderRecord(RecordKeys.ArtistKey(id), RecordKeys.Artist, artist.GetRawText())
        {
            Title = metadata.Title, Url = artist.Str("uri"), SearchText = metadata.Title,
        }];
        metadata.RecordRefs =
        [
            new RecordRef(RecordKeys.ArtistReleasesKey(id), RecordKeys.ArtistReleases)
            {
                SubjectKey = RecordKeys.ArtistKey(id), Priority = PriorityArtistList, RefreshAfter = ArtistListRefresh, SkipForPeople = true,
            },
        ];
    }

    /// <summary>The album's own record and main release, and a reference to every pressing the call read (and to the pages it did not).</summary>
    private static void AttachAlbumRecords(MediaMetadata metadata, AlbumDoc doc)
    {
        var albumKey = metadata.ExternalId;
        var records = new List<ProviderRecord>();
        var refs = new List<RecordRef>();

        if (doc.Kind == DiscogsKind.Master)
        {
            records.Add(new ProviderRecord(RecordKeys.MasterKey(doc.Id), RecordKeys.Master, doc.Record.GetRawText())
            {
                SubjectKey = albumKey, Title = metadata.Title, Url = doc.Record.Str("uri"), SearchText = metadata.Title,
            });
            if (doc.MainRelease is { } main && main.Long("id") is > 0 and var mainId)
                records.AddRange(ReleaseRecords(main, mainId, albumKey));

            foreach (var version in doc.Versions)
                if (version.Long("id") is > 0 and var versionId)
                    refs.Add(new RecordRef(RecordKeys.ReleaseKey(versionId), RecordKeys.Release)
                    { SubjectKey = albumKey, GroupKey = albumKey, Priority = PriorityPressing, RefreshAfter = ReleaseRefresh });

            if (!doc.VersionsComplete && doc.VersionsTotal > doc.Versions.Count)
            {
                var pages = (int)Math.Ceiling(doc.VersionsTotal / (double)DiscogsClient.PerPage);
                for (var page = MaxVersionPages + 1; page <= pages; page++)
                    refs.Add(new RecordRef(RecordKeys.VersionsKey(doc.Id, page), RecordKeys.VersionsPage)
                    { SubjectKey = albumKey, GroupKey = albumKey, Priority = PriorityPressing, RefreshAfter = ReleaseRefresh });
            }
        }
        else
        {
            records.AddRange(ReleaseRecords(doc.Record, doc.Id, albumKey));
            refs.AddRange(LabelRefs(doc.Record, albumKey));
        }

        metadata.Records = records;
        metadata.RecordRefs = refs;
    }

    /// <summary>A release is two records: what it is (steady) and its figures (have, want, rating, number for sale: they change daily,
    /// and would otherwise make a new version of the release at every fetch).</summary>
    internal static IEnumerable<ProviderRecord> ReleaseRecords(JsonElement release, long id, string albumKey)
    {
        var (stable, figures) = SplitFigures(release);
        var title = release.Str("title") ?? "";
        var label = release.Objs("labels").FirstOrDefault();
        var details = new List<RecordDetail>();
        void Add(string name, string? value) { if (!string.IsNullOrWhiteSpace(value)) details.Add(new RecordDetail(name, value!)); }
        Add("Format", string.Join(", ", release.Objs("formats").Select(f => f.Str("name")).Where(n => n is not null)));
        Add("Country", release.Str("country"));
        Add("Released", release.Str("released") ?? release.Str("year"));
        Add("Label", label.ValueKind == JsonValueKind.Object ? TextRules.CleanName(label.Str("name")) : null);
        Add("Catalogue no.", label.ValueKind == JsonValueKind.Object ? label.Str("catno") : null);

        var searchText = string.Join(' ', new[] { title, release.Str("country"), release.Str("released") }
            .Concat(release.Objs("labels").SelectMany(l => new[] { l.Str("name"), l.Str("catno") }))
            .Concat(release.Objs("formats").SelectMany(f => new[] { f.Str("name"), string.Join(' ', f.Strs("descriptions")) }))
            .Concat(release.Objs("identifiers").Select(i => i.Str("value")))
            .Where(t => !string.IsNullOrWhiteSpace(t)));

        yield return new ProviderRecord(RecordKeys.ReleaseKey(id), RecordKeys.Release, stable)
        {
            SubjectKey = albumKey, Title = title, Url = release.Str("uri"), SearchText = searchText, Summary = details,
            References = LabelKeys(release).ToList(),
        };
        yield return new ProviderRecord(RecordKeys.FiguresKey(id), RecordKeys.ReleaseFigures, figures)
        {
            SubjectKey = albumKey, Title = title + " (figures)", Url = release.Str("uri"),
        };
    }

    /// <summary>The release as it is, minus what changes by itself (kept in a record of its own so nothing is lost).</summary>
    internal static (string Stable, string Figures) SplitFigures(JsonElement release)
    {
        var node = JsonNode.Parse(release.GetRawText())!.AsObject();
        var figures = new JsonObject { ["id"] = node["id"]?.DeepClone() };
        foreach (var name in new[] { "community", "num_for_sale", "lowest_price", "date_changed" })
        {
            if (node.TryGetPropertyValue(name, out var value) && value is not null)
            {
                figures[name] = value.DeepClone();
                node.Remove(name);
            }
        }
        return (node.ToJsonString(), figures.ToJsonString());
    }

    private static IEnumerable<long> LabelIds(JsonElement release) =>
        release.Objs("labels").Concat(release.Objs("companies")).Select(l => l.Long("id")).Where(i => i is > 0).Select(i => i!.Value).Distinct();

    private static IEnumerable<string> LabelKeys(JsonElement release) => LabelIds(release).Select(RecordKeys.LabelKey);

    private static IEnumerable<RecordRef> LabelRefs(JsonElement release, string? groupKey) =>
        LabelIds(release).Select(id => new RecordRef(RecordKeys.LabelKey(id), RecordKeys.Label)
        { GroupKey = groupKey, Priority = PriorityLabel, RefreshAfter = LabelRefresh });

    // ── fetching one record ───────────────────────────────────────────────────

    public async Task<RecordFetch> FetchRecordAsync(RecordRef reference, CancellationToken ct)
    {
        EnsureConfigured();
        try
        {
            return reference.Kind switch
            {
                RecordKeys.Release => await FetchReleaseAsync(reference, ct).ConfigureAwait(false),
                RecordKeys.Label => await FetchLabelAsync(reference, ct).ConfigureAwait(false),
                RecordKeys.VersionsPage => await FetchVersionsPageAsync(reference, ct).ConfigureAwait(false),
                RecordKeys.ArtistReleases => await FetchArtistReleasesAsync(reference, ct).ConfigureAwait(false),
                _ => new RecordFetch([]),     // a kind this plugin does not fetch: nothing comes back and the record is set aside as gone
            };
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            return new RecordFetch([]) { Unavailable = new RecordUnavailable(true, null, "Discogs does not let this account read that record.") };
        }
    }

    private async Task<RecordFetch> FetchReleaseAsync(RecordRef reference, CancellationToken ct)
    {
        var id = RecordKeys.IdOf(reference.Key) ?? throw new KeyNotFoundException($"{reference.Key} is not a release key.");
        var release = await _client!.GetReleaseAsync(id, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Discogs has no release {id}.");
        var albumKey = reference.SubjectKey ?? RecordKeys.ReleaseKey(id);
        return new RecordFetch(ReleaseRecords(release, id, albumKey).ToList())
        {
            Further = LabelRefs(release, reference.GroupKey).ToList(),
        };
    }

    private async Task<RecordFetch> FetchLabelAsync(RecordRef reference, CancellationToken ct)
    {
        var id = RecordKeys.IdOf(reference.Key) ?? throw new KeyNotFoundException($"{reference.Key} is not a label key.");
        var label = await _client!.GetLabelAsync(id, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Discogs has no label {id}.");
        var name = TextRules.CleanName(label.Str("name"));
        var details = new List<RecordDetail>();
        if (label.Obj("parent_label")?.Str("name") is { } parent) details.Add(new RecordDetail("Parent label", parent));
        if (label.Str("contact_info") is { } contact) details.Add(new RecordDetail("Contact", contact));
        return new RecordFetch([new ProviderRecord(reference.Key, RecordKeys.Label, label.GetRawText())
        {
            Title = name, Url = label.Str("uri"), SearchText = name, Summary = details,
        }]);
    }

    private async Task<RecordFetch> FetchVersionsPageAsync(RecordRef reference, CancellationToken ct)
    {
        var (master, page) = RecordKeys.VersionsOf(reference.Key) ?? throw new KeyNotFoundException($"{reference.Key} is not a versions key.");
        var answer = await _client!.MasterVersionsPageAsync(master, page, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Discogs has no pressings page {page} for master {master}.");
        var albumKey = reference.SubjectKey ?? RecordKeys.MasterKey(master);
        var releases = answer.Objs("versions").Select(v => v.Long("id")).Where(i => i is > 0).Select(i => i!.Value).Distinct()
            .Select(id => new RecordRef(RecordKeys.ReleaseKey(id), RecordKeys.Release)
            { SubjectKey = albumKey, GroupKey = reference.GroupKey ?? albumKey, Priority = PriorityPressing, RefreshAfter = ReleaseRefresh })
            .ToList();
        return new RecordFetch([new ProviderRecord(reference.Key, RecordKeys.VersionsPage, answer.GetRawText())
        {
            SubjectKey = albumKey, Title = $"Pressings, page {page}",
        }])
        { Further = releases };
    }

    /// <summary>An artist's whole list of releases, kept as one record; the albums in it that are the artist's own become items beneath it.</summary>
    private async Task<RecordFetch> FetchArtistReleasesAsync(RecordRef reference, CancellationToken ct)
    {
        var artistId = RecordKeys.IdOf(reference.Key) ?? throw new KeyNotFoundException($"{reference.Key} is not an artist list key.");
        var parentKey = RecordKeys.ArtistKey(artistId);
        if (artistId is DiscogsMapper.VariousArtistsId or DiscogsMapper.UnknownArtistId)
            return new RecordFetch([]);

        var entries = new List<JsonElement>();
        var pages = 0;
        for (var page = 1; page <= MaxArtistPages; page++)
        {
            var answer = await _client!.ArtistReleasesPageAsync(artistId, page, ct).ConfigureAwait(false);
            if (answer is null)
            {
                if (page == 1) throw new KeyNotFoundException($"Discogs has no artist {artistId}.");
                break;
            }
            pages = page;
            entries.AddRange(answer.Value.Objs("releases").Select(r => r.Clone()));
            if (page >= (answer.Value.Obj("pagination")?.Int("pages") ?? 1)) break;
        }

        var listing = JsonSerializer.Serialize(new { artist_id = artistId, pages, releases = entries });
        var children = OwnAlbums(entries).Select(c => new ListedChild(parentKey, c)).ToList();
        return new RecordFetch([new ProviderRecord(reference.Key, RecordKeys.ArtistReleases, listing)
        {
            SubjectKey = parentKey, Title = $"Releases ({entries.Count})",
        }])
        { Children = children };
    }

    // ── composing ─────────────────────────────────────────────────────────────

    /// <summary>
    /// What an album's pressings add to the album: everyone credited on any of them, the labels and companies, every format and
    /// identifier, a short table of the pressings, and the combined score. The score needs every pressing's figures: with any
    /// missing it is left out, never worked out from some.
    /// </summary>
    public async Task<RecordComposition> ComposeAsync(string groupKey, IHeldRecords held, CancellationToken ct)
    {
        var albumRef = DiscogsRef.Parse(groupKey);
        if (albumRef is null || albumRef.Kind is not (DiscogsKind.Master or DiscogsKind.Release)) return new RecordComposition([]);

        var pressings = new List<(long Id, JsonElement Release)>();
        await foreach (var record in held.BySubjectAsync(groupKey, RecordKeys.Release, ct).ConfigureAwait(false))
        {
            if (RecordKeys.IdOf(record.Key) is not { } id) continue;
            using var doc = JsonDocument.Parse(record.RawJson);
            pressings.Add((id, doc.RootElement.Clone()));
        }
        if (pressings.Count == 0) return new RecordComposition([]);

        var cast = new List<CastMember>();
        var crew = new List<CrewMember>();
        var genres = new List<string>();
        var styles = new List<string>();
        var identifiers = new List<JsonElement>();
        var table = new List<Dictionary<string, object?>>();
        var sharedKeys = new List<string>();
        var perTrack = new Dictionary<string, (List<CastMember> Cast, List<CrewMember> Crew)>(StringComparer.OrdinalIgnoreCase);

        foreach (var (id, release) in pressings)
        {
            var tracks = DiscogsMapper.TrackEntries(release);
            var (c, k) = DiscogsMapper.Credits(release.Objs("artists"), release.Objs("extraartists"), tracks);
            cast.AddRange(c);
            crew.AddRange(k);
            genres.AddRange(release.Strs("genres"));
            styles.AddRange(release.Strs("styles"));
            identifiers.AddRange(release.Objs("identifiers"));
            sharedKeys.AddRange(LabelKeys(release));

            var label = release.Objs("labels").FirstOrDefault();
            table.Add(new Dictionary<string, object?>
            {
                ["id"] = id,
                ["title"] = release.Str("title"),
                ["country"] = release.Str("country"),
                ["released"] = release.Str("released"),
                ["format"] = string.Join(", ", release.Objs("formats").Select(f => f.Str("name"))),
                ["descriptions"] = release.Objs("formats").SelectMany(f => f.Strs("descriptions")).Distinct().ToList(),
                ["label"] = label.ValueKind == JsonValueKind.Object ? TextRules.CleanName(label.Str("name")) : null,
                ["catno"] = label.ValueKind == JsonValueKind.Object ? label.Str("catno") : null,
            });

            foreach (var track in tracks)
            {
                var (tc, tk) = DiscogsMapper.Credits(track.Raw.Objs("artists"), track.Raw.Objs("extraartists"), []);
                if (tc.Count == 0 && tk.Count == 0) continue;
                if (!perTrack.TryGetValue(track.Key, out var slot)) perTrack[track.Key] = slot = ([], []);
                slot.Cast.AddRange(tc);
                slot.Crew.AddRange(tk);
            }
        }

        var extended = new Dictionary<string, object?>
        {
            ["pressing_count"] = pressings.Count,
            ["pressings_missing"] = held.Missing.Count,
            ["pressings"] = table,
            ["pressing_formats"] = table.Select(t => (string?)t["format"]).Where(f => !string.IsNullOrEmpty(f)).Distinct().ToList(),
            ["pressing_countries"] = table.Select(t => (string?)t["country"]).Where(f => !string.IsNullOrEmpty(f)).Distinct().ToList(),
            ["pressing_identifiers"] = identifiers.Select(i => new { type = i.Str("type"), value = i.Str("value"), description = i.Str("description") })
                .Where(i => i.value is not null).DistinctBy(i => (i.type, i.value)).ToList(),
        };

        var partial = new MediaMetadata
        {
            ExternalId = groupKey, Source = DiscogsMapper.Source,
            Cast = Distinct(cast, c => $"{c.ExternalPersonId ?? c.Name}|{c.Role}"),
            Crew = Distinct(crew, c => $"{c.ExternalPersonId ?? c.Name}|{c.Job}"),
            Genres = genres.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Tags = styles.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        };

        if (held.Missing.Count == 0 && await CombinedScoreAsync(pressings.Select(p => p.Id), held, ct).ConfigureAwait(false) is { } score)
        {
            partial.Rating = score.Average;
            extended["ratings"] = new[]
            {
                new Dictionary<string, object?> { ["key"] = "discogs", ["value"] = score.Average, ["scale"] = 5, ["votes"] = score.Votes },
            };
        }
        partial.ExtendedData = JsonSerializer.SerializeToElement(extended);

        var items = new List<ItemContribution> { new(groupKey, partial) };
        foreach (var (key, slot) in perTrack)
        {
            items.Add(new ItemContribution(DiscogsRef.TrackId(albumRef.Kind, albumRef.Id, key), new MediaMetadata
            {
                Cast = Distinct(slot.Cast, c => $"{c.ExternalPersonId ?? c.Name}|{c.Role}"),
                Crew = Distinct(slot.Crew, c => $"{c.ExternalPersonId ?? c.Name}|{c.Job}"),
            }));
        }
        return new RecordComposition(items) { SharedKeys = sharedKeys.Distinct().ToList() };
    }

    private static List<T> Distinct<T>(IEnumerable<T> items, Func<T, string> key) =>
        items.GroupBy(key, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();

    /// <summary>The votes-weighted average of every pressing's rating; null when any pressing has no figures held or nobody voted.</summary>
    private static async Task<(double Average, long Votes)?> CombinedScoreAsync(IEnumerable<long> pressingIds, IHeldRecords held, CancellationToken ct)
    {
        double sum = 0;
        long votes = 0;
        foreach (var id in pressingIds)
        {
            var figures = await held.GetAsync(RecordKeys.FiguresKey(id), ct).ConfigureAwait(false);
            if (figures is null) return null;
            using var doc = JsonDocument.Parse(figures.RawJson);
            if (doc.RootElement.Obj("community")?.Obj("rating") is { } rating
                && rating.Dbl("average") is { } average && average is > 0 and <= 5
                && rating.Long("count") is { } count && count > 0)
            {
                sum += average * count;
                votes += count;
            }
        }
        return votes > 0 ? (Math.Round(sum / votes, 2), votes) : null;
    }
}

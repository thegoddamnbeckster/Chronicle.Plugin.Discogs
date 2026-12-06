using System.Text.Json;
using Chronicle.Plugins;

namespace Chronicle.Plugin.Discogs;

/// <summary>
/// Turns the owner's Discogs collection and wantlist into Chronicle library entries. One collection entry is one COPY of a release (Discogs calls it an
/// instance): two copies of one album are two entries naming one album. What is particular to a copy (the folder it is in, its notes and custom
/// fields, its rating) goes in <see cref="ImportedLibraryEntry.Details"/> and the raw record, never on the shared album.
/// </summary>
internal static class DiscogsLibrary
{
    public const string Source = "discogs";

    /// <summary>The album an entry belongs to: its master when it has one, otherwise the release itself.</summary>
    public static string AlbumId(JsonElement basicInformation, long releaseId) =>
        basicInformation.Long("master_id") is > 0 and var master ? DiscogsRef.MasterId(master) : DiscogsRef.ReleaseId(releaseId);

    public static string CopyKey(long releaseId, long instanceId) => $"release:{releaseId}#{instanceId}";
    public static string WantKey(long releaseId) => $"release:{releaseId}#want";

    /// <summary>One collection entry (an item of <c>/collection/folders/0/releases</c>) as a library entry.</summary>
    public static ImportedLibraryEntry? Copy(JsonElement entry, IReadOnlyDictionary<long, string> folders, IReadOnlyDictionary<long, string> fields, int? ratingToImport)
    {
        if (entry.Long("id") is not { } releaseId || releaseId <= 0) return null;
        var instance = entry.Long("instance_id") ?? 0;
        var basic = entry.Obj("basic_information") ?? default;
        var title = TextRules.CleanName(basic.Str("title"));
        if (title.Length == 0) return null;

        var details = new Dictionary<string, object?>
        {
            ["release_id"] = releaseId,
            ["instance_id"] = instance,
            ["folder"] = entry.Long("folder_id") is { } f ? (folders.TryGetValue(f, out var folder) ? folder : f.ToString()) : null,
            ["rating"] = entry.Int("rating") is > 0 and var r ? r : null,
            ["date_added"] = entry.Str("date_added"),
            ["notes"] = Notes(entry, fields),
        };
        return Build(entry, basic, releaseId, CopyKey(releaseId, instance), wish: false, details, ratingToImport);
    }

    /// <summary>One wantlist entry as a wish.</summary>
    public static ImportedLibraryEntry? Wish(JsonElement entry, IReadOnlyDictionary<long, string> fields)
    {
        if (entry.Long("id") is not { } releaseId || releaseId <= 0) return null;
        var basic = entry.Obj("basic_information") ?? default;
        if (TextRules.CleanName(basic.Str("title")).Length == 0) return null;
        var details = new Dictionary<string, object?>
        {
            ["release_id"] = releaseId,
            ["rating"] = entry.Int("rating") is > 0 and var r ? r : null,
            ["date_added"] = entry.Str("date_added"),
            ["notes"] = entry.Str("notes") is { } text ? new Dictionary<string, string> { ["notes"] = text } : Notes(entry, fields),
        };
        return Build(entry, basic, releaseId, WantKey(releaseId), wish: true, details, null);
    }

    private static ImportedLibraryEntry Build(JsonElement entry, JsonElement basic, long releaseId, string key, bool wish,
        Dictionary<string, object?> details, int? rating)
    {
        var formats = basic.Objs("formats").ToList();
        var platform = formats.Select(x => x.Str("name")).FirstOrDefault(n => n is not null) ?? "Discogs";
        var tags = formats.SelectMany(x => new[] { x.Str("name") }.Concat(x.Strs("descriptions"))).Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var year = basic.Int("year") is > 0 and var y ? y : (int?)null;
        var acquired = DateTimeOffset.TryParse(entry.Str("date_added"), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var when) ? when : (DateTimeOffset?)null;

        // The artist the album sits beneath: the first main artist Discogs names (with its id, so the same artist is never two items).
        var lineage = new List<ImportedLineage>();
        if (basic.Objs("artists").FirstOrDefault(a => a.Long("id") is > 0) is { ValueKind: JsonValueKind.Object } artist)
        {
            var name = TextRules.CleanName(artist.Str("name"));
            if (name.Length > 0) lineage.Add(new ImportedLineage(name, DiscogsRef.ArtistId(artist.Long("id")!.Value)));
        }

        return new ImportedLibraryEntry(
            ExternalId: AlbumId(basic, releaseId), AdditionalIds: new Dictionary<string, string>(), MediaType: "music",
            Title: TextRules.CleanName(basic.Str("title")), Year: year, Platform: platform, StoreSource: Source,
            PlaytimeMinutes: null, LastPlayedAt: null, AcquiredAt: acquired, OwnedViaSubscription: false, IsWishlist: wish,
            RawJson: entry.GetRawText(), Tags: tags, PosterUrl: null, BackdropUrl: null, Overview: null, AlternateNames: null)
        {
            OwnershipKey = key, Level = 1, Lineage = lineage,
            UserRating = rating, Details = JsonSerializer.Serialize(details),
        };
    }

    /// <summary>The copy's notes by the name of each custom field (Discogs gives only a field id on the entry).</summary>
    private static Dictionary<string, string> Notes(JsonElement entry, IReadOnlyDictionary<long, string> fields)
    {
        var notes = new Dictionary<string, string>();
        if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("notes", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var n in arr.EnumerateArray())
            {
                var value = n.Str("value");
                if (value is null) continue;
                var id = n.Long("field_id");
                notes[id is { } fid && fields.TryGetValue(fid, out var name) ? name : $"field {id}"] = value;
            }
        return notes;
    }

    /// <summary>
    /// The user's rating, carried by ONE copy of each album: the stars on its most recently added rated copy, doubled to Chronicle's 1 to 10. Keyed by
    /// the copy's ownership key. One copy carries it, so two copies of an album never take turns writing different ratings.
    /// </summary>
    public static Dictionary<string, int> RatingCarriers(IEnumerable<JsonElement> collection)
    {
        var best = new Dictionary<string, (DateTimeOffset Added, int Stars, string Copy)>();
        foreach (var e in collection)
        {
            if (e.Long("id") is not { } releaseId || e.Int("rating") is not { } stars || stars is < 1 or > 5) continue;
            var album = AlbumId(e.Obj("basic_information") ?? default, releaseId);
            _ = DateTimeOffset.TryParse(e.Str("date_added"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var added);
            if (!best.TryGetValue(album, out var cur) || added > cur.Added) best[album] = (added, stars, CopyKey(releaseId, e.Long("instance_id") ?? 0));
        }
        return best.Values.ToDictionary(v => v.Copy, v => v.Stars * 2);
    }
}

using System.Text.Json;
using Chronicle.Plugins;
using Chronicle.Plugins.Models;
using Serilog;
using ILogger = Serilog.ILogger;

namespace Chronicle.Plugin.Discogs;

/// <summary>
/// Chronicle metadata provider for Discogs (music: Artist, Album, Track; and the people credited on them).
///
///   level 0  Artist  found by name (the number Discogs puts after a namesake, "Nirvana (2)", is told apart from the plain name)
///   level 1  Album   a master (all pressings of one album) or, when there is none, a single release; found by artist and title
///   level 2  Track   found inside the track list of its album
///   people           an artist record, found only by the id a credit carries (never by name: two people share a name, an id does not)
///
/// Ids are kept as <c>discogs:artist:N</c>, <c>discogs:master:N</c>, <c>discogs:release:N</c> and <c>discogs:track:master:N:key</c>.
///
/// What is NOT here yet, and why: every pressing in full, the labels and companies as records of their own, the combined album score and the
/// owner's collection need host work that is not built (a record store, a long-running job, an account owner). What each call does
/// read is kept whole: the master, its main release and the list of pressings, as Discogs sent them.
/// </summary>
public sealed class DiscogsMetadataProvider : IMetadataProvider, IExternalIdPolicyProvider, IDisposable
{
    public string PluginId => DiscogsClient.PluginId;
    public string Name => "Discogs";
    public string Version => System.Reflection.CustomAttributeExtensions
        .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(DiscogsMetadataProvider).Assembly)?.InformationalVersion.Split('+')[0] ?? "1.0.0";
    public string Author => "thegoddamnbeckster";

    public const string KeyConsumerKey = "consumer_key";
    public const string KeyConsumerSecret = "consumer_secret";
    public const string KeyPersonalToken = "personal_token";

    /// <summary>Pages of pressings read per master in one call (100 a page). A master with more is marked incomplete.</summary>
    internal const int MaxVersionPages = 3;
    /// <summary>Pages of an artist's releases read (100 a page). Discogs itself stops at 1000 entries, so ten is all there is; the cap only guards a bad answer.</summary>
    internal const int MaxArtistPages = 20;
    /// <summary>A search typed by a person must answer inside the host's limit (2.5 seconds).</summary>
    internal static readonly TimeSpan InteractiveDeadline = TimeSpan.FromMilliseconds(2300);

    private static readonly ILogger Log = Serilog.Log.ForContext<DiscogsMetadataProvider>();
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(10);

    private DiscogsClient? _client;
    private HttpClient? _http;
    private readonly bool _clientSupplied;
    private readonly TtlCache<AlbumDoc> _albums = new(CacheFor);
    private readonly TtlCache<AlbumResolution> _resolved = new(CacheFor);

    private sealed record AlbumResolution(DiscogsRef? Album, int Score);

    /// <summary>Chronicle makes plugins with <c>Activator.CreateInstance</c>: a public parameterless constructor is required.</summary>
    public DiscogsMetadataProvider() { }

    internal DiscogsMetadataProvider(DiscogsClient client)
    {
        _client = client;
        _clientSupplied = true;
    }

    // ── declarations ──────────────────────────────────────────────────────────

    private static readonly MediaTypeSupport[] SupportedTypes =
    [
        // Declared as the other music plugins declare it, so the type is created the same way whichever plugin loads first.
        new MediaTypeSupport
        {
            MediaTypeName = "music",
            DisplayName = "Music",
            HierarchyLevels = 3,
            HierarchyLabels = ["Artist", "Album", "Track"],
            InteractionVerb = "listened",
            DefaultPriority = 40,
            SupportedFields = ["title", "overview", "poster_url"],
            LevelFields = new Dictionary<int, List<string>>
            {
                [1] = ["title", "overview", "year", "poster_url", "genres", "tags", "label", "cast", "crew", "rating"],
                [2] = ["title", "runtime_minutes", "cast", "crew"],
            },
        },
        // No display name: this plugin only contributes to the person type, the way Wikidata and TMDB do.
        new MediaTypeSupport
        {
            MediaTypeName = "people",
            HierarchyLevels = 1,
            InteractionVerb = "viewed",
            ProgressUnit = "percent",
            DefaultPriority = 40,
            SupportedFields = ["title", "overview", "poster_url"],
        },
    ];

    public MediaTypeSupport[] GetSupportedMediaTypes() => SupportedTypes;

    public IReadOnlyList<string> GetAcceptedCrossRefPrefixes() => ["discogs:"];

    /// <summary>
    /// Ids are kept exactly as issued. Albums and tracks do not embed their parent's id, or the host would throw them away for not matching it.
    /// </summary>
    public ExternalIdPolicy GetExternalIdPolicy() => new()
    {
        Source = DiscogsMapper.Source,
        IdShapes =
        [
            new ExternalIdShape { Pattern = @"^discogs:artist:\d+$", Depths = [0] },
            new ExternalIdShape { Pattern = @"^discogs:(?:master|release):\d+$", Depths = [1], EmbedsParentId = false },
            new ExternalIdShape { Pattern = @"^discogs:track:(?:master|release):\d+:.+$", Depths = [2], EmbedsParentId = false },
        ],
    };

    public PluginSettingsSchema GetSettingsSchema() => new()
    {
        Settings =
        [
            new SettingDefinition
            {
                Key = "about", Label = "Before you start", Type = SettingType.Notice,
                Description = "Needs a free Discogs application: on discogs.com open Settings, Developers, and create an application. This application uses " +
                              "Discogs' API but is not affiliated with, sponsored or endorsed by Discogs. 'Discogs' is a trademark of Zink Media, LLC. " +
                              "Data provided by Discogs.",
            },
            new SettingDefinition
            {
                Key = KeyConsumerKey, Label = "Consumer Key", Type = SettingType.Password,
                Description = "On the Developers page, the \"Consumer Key\" of your application (about 20 letters). Not your user name or e-mail address.",
            },
            new SettingDefinition
            {
                Key = KeyConsumerSecret, Label = "Consumer Secret", Type = SettingType.Password,
                Description = "The \"Consumer Secret\" beside it. Not the request, authorize or access token addresses.",
            },
            new SettingDefinition
            {
                Key = KeyPersonalToken, Label = "Personal access token (optional)", Type = SettingType.Password,
                Description = "Instead of a key and secret, or beside them: on the same Developers page, generate a token and copy it. A token is used in preference. " +
                              "It is not needed for metadata.",
            },
        ],
    };

    public void Configure(IReadOnlyDictionary<string, string> settings)
    {
        string? Get(string key) => settings.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
        var credentials = new Credentials(Get(KeyConsumerKey), Get(KeyConsumerSecret), Get(KeyPersonalToken));

        if (_clientSupplied || _client is not null) { _client!.SetCredentials(credentials); return; }

        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        _http.DefaultRequestHeaders.UserAgent.TryParseAdd(DiscogsClient.UserAgent(Version));
        _client = new DiscogsClient(_http, credentials, log: Log);
        Log.Information("Discogs configured ({Mode})", credentials.HasToken ? "personal token" : credentials.HasKeyAndSecret ? "key and secret" : "no credentials");
    }

    // ── search ────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ScoredCandidate>> SearchAsync(MediaSearchContext context, CancellationToken ct = default)
    {
        EnsureConfigured();
        var isPeople = string.Equals(context.MediaTypeName, "people", StringComparison.OrdinalIgnoreCase);
        if (context.MediaTypeName is not (null or "music") && !isPeople) return [];

        // An id the item already holds is the surest match, and the only way a person is found.
        if (await KnownIdentifierAsync(context, isPeople, ct).ConfigureAwait(false) is { } known) return [known];
        if (isPeople) return [];

        var name = TextRules.StripYearSuffix(context.PreciseName ?? context.Name);
        if (name.Length == 0) return [];

        var isFreeSearch = context.HierarchyLevel == 0 && !context.IsRealHierarchyPosition && context.ParentName is null;
        if (isFreeSearch) return await FreeSearchAsync(context.Name, ct).ConfigureAwait(false);

        return context.HierarchyLevel switch
        {
            0 => await SearchArtistsAsync(name, context, ct).ConfigureAwait(false),
            1 => await SearchAlbumsAsync(name, context, ct).ConfigureAwait(false),
            _ => await SearchTracksAsync(name, context, ct).ConfigureAwait(false),
        };
    }

    private async Task<ScoredCandidate?> KnownIdentifierAsync(MediaSearchContext context, bool isPeople, CancellationToken ct)
    {
        var ids = context.KnownExternalIds;
        if (ids is null || !ids.TryGetValue(DiscogsMapper.Source, out var own) || DiscogsRef.Parse(own) is not { } reference) return null;
        var rightKind = isPeople || context.HierarchyLevel == 0 ? reference.Kind == DiscogsKind.Artist
            : context.HierarchyLevel == 1 ? reference.Kind is DiscogsKind.Master or DiscogsKind.Release
            : reference.Kind == DiscogsKind.Track;
        if (!rightKind) return null;
        try
        {
            var metadata = await GetByIdAsync(own, ct).ConfigureAwait(false);
            return string.IsNullOrEmpty(metadata.Title) ? null : new ScoredCandidate(metadata, 100, "known Discogs id") { IdentifierMatch = true };
        }
        catch (KeyNotFoundException) { return null; }   // the stored id no longer exists: search by name instead
    }

    // ── artists ───────────────────────────────────────────────────────────────

    private async Task<IReadOnlyList<ScoredCandidate>> SearchArtistsAsync(string name, MediaSearchContext context, CancellationToken ct)
    {
        var answer = await _client!.SearchAsync("artist", name, null, null, 10, ct).ConfigureAwait(false);
        var scored = (answer?.Objs("results") ?? [])
            .Where(h => h.Long("id") is > 0)
            .Select(h => (Hit: h, Score: Matchers.ScoreArtist(name, h.Str("title"))))
            .Where(s => s.Score > 0).OrderByDescending(s => s.Score).ToList();
        if (scored.Count == 0) return [];

        var candidates = scored.Select(s => (s.Hit, s.Score, Reason: "artist name search")).ToList();

        // Several artists answer to the name and the library's own albums can tell them apart: read the catalogue of each close candidate.
        var libraryAlbums = context.ChildNames ?? [];
        if (candidates.Count > 1 && candidates[0].Score - candidates[1].Score <= 12)
        {
            var close = candidates.Where(c => candidates[0].Score - c.Score <= 12).Take(2).ToList();
            if (libraryAlbums.Count > 0)
            {
                var confirmed = new List<(JsonElement Hit, int Score, string Reason)>();
                foreach (var c in close)
                {
                    var page = await _client.ArtistReleasesPageAsync(c.Hit.Long("id")!.Value, 1, ct).ConfigureAwait(false);
                    var bonus = CatalogueBonus(libraryAlbums, page);
                    confirmed.Add((c.Hit, Math.Min(99, c.Score + bonus), bonus > 0 ? "artist name and catalogue" : c.Reason));
                }
                candidates = confirmed.Concat(candidates.Skip(close.Count)).OrderByDescending(c => c.Score).ToList();
            }
            // Still two artists the library cannot tell apart: matching neither is right; a wrong artist would take another's albums.
            if (candidates.Count > 1 && candidates[0].Score - candidates[1].Score <= 5 && candidates[0].Score >= Matchers.Gate)
                candidates = candidates.Select((c, i) => i < 2 ? (c.Hit, Math.Min(c.Score, Matchers.Gate - 1), "two artists of that name") : c).ToList();
        }

        return candidates.Take(5)
            .Select(c => new ScoredCandidate(DiscogsMapper.ArtistFromSearch(c.Hit), c.Score, c.Reason)).ToList();
    }

    /// <summary>Up to +15 for the share of the library's albums that appear in the candidate artist's first page of releases.</summary>
    private static int CatalogueBonus(IReadOnlyList<string> libraryAlbums, JsonElement? page)
    {
        if (page is null || libraryAlbums.Count == 0) return 0;
        var titles = page.Value.Objs("releases").Select(r => TextRules.Key(TextRules.CoreTitle(r.Str("title")))).Where(t => t.Length > 0).ToHashSet();
        if (titles.Count == 0) return 0;
        var found = libraryAlbums.Count(a => titles.Contains(TextRules.Key(TextRules.CoreTitle(a))));
        return (int)Math.Round(15.0 * found / libraryAlbums.Count);
    }

    // ── albums ────────────────────────────────────────────────────────────────

    private async Task<IReadOnlyList<ScoredCandidate>> SearchAlbumsAsync(string title, MediaSearchContext context, CancellationToken ct)
    {
        var found = await FindAlbumsAsync(title, context.ParentName, context.Year, ct).ConfigureAwait(false);
        return found.Take(5).Select(f => new ScoredCandidate(f.Metadata, f.Score, f.Reason)).ToList();
    }

    private sealed record FoundAlbum(MediaMetadata Metadata, int Score, string Reason);

    /// <summary>
    /// Candidate albums for an artist and title, best first. Masters are looked for first (one per album); a release with no master is the
    /// fallback. Two close, different candidates are both held below the gate: matching neither is better than the wrong one.
    /// </summary>
    private async Task<List<FoundAlbum>> FindAlbumsAsync(string title, string? artist, int? year, CancellationToken ct)
    {
        var results = new List<FoundAlbum>();
        var seen = new HashSet<string>();

        async Task Take(string type, string? q, string? art, string? rel)
        {
            var answer = await _client!.SearchAsync(type, q, art, rel, 10, ct).ConfigureAwait(false);
            foreach (var hit in answer?.Objs("results") ?? [])
            {
                if (hit.Long("id") is not > 0) continue;
                var (hitArtist, hitTitle) = TextRules.SplitSearchTitle(hit.Str("title"));
                var score = Matchers.ScoreAlbum(title, artist, year, hitTitle, hitArtist, TextRules.YearOf(hit.Str("year")));
                if (score <= 0) continue;
                var metadata = DiscogsMapper.AlbumFromSearch(hit, type);
                if (seen.Add(metadata.ExternalId)) results.Add(new FoundAlbum(metadata, score, type + " search"));
            }
        }

        var artistText = TextRules.CleanName(artist);
        await Take("master", null, artistText.Length > 0 ? artistText : null, title).ConfigureAwait(false);
        if (!results.Any(r => r.Score >= Matchers.Gate))
            await Take("release", null, artistText.Length > 0 ? artistText : null, title).ConfigureAwait(false);
        if (results.Count == 0)
            await Take("master", $"{artistText} {title}".Trim(), null, null).ConfigureAwait(false);

        results = results.OrderByDescending(r => r.Score).ThenBy(r => r.Metadata.ExternalId.Contains(":master:") ? 0 : 1).ToList();

        if (results.Count > 1 && results[0].Score >= Matchers.Gate && results[0].Score - results[1].Score <= 2
            && TextRules.SameKey(results[0].Metadata.Title, results[1].Metadata.Title))
        {
            results[0] = results[0] with { Score = Matchers.Gate - 1, Reason = "two albums of that name" };
            results[1] = results[1] with { Score = Matchers.Gate - 1, Reason = "two albums of that name" };
        }
        return results;
    }

    // ── tracks ────────────────────────────────────────────────────────────────

    private async Task<IReadOnlyList<ScoredCandidate>> SearchTracksAsync(string title, MediaSearchContext context, CancellationToken ct)
    {
        var artist = context.GrandparentName;
        var albumName = context.ParentName;
        if (string.IsNullOrWhiteSpace(albumName)) return [];

        var album = await ResolveAlbumAsync(artist, albumName!, context.Year, ct).ConfigureAwait(false);
        if (album.Album is null || album.Score < Matchers.Gate) return [];

        var doc = await LoadAlbumAsync(album.Album, withDetail: false, ct).ConfigureAwait(false);
        if (doc is null) return [];
        var albumMeta = DiscogsMapper.Album(doc);

        var best = DiscogsMapper.TrackEntries(doc.Record)
            .Select(t => (Track: t, Score: Math.Max(
                Matchers.ScoreTrack(title, context.ItemNumber, t.Title, t.Number),
                context.FilenameStem is { Length: > 0 } stem ? Matchers.ScoreTrack(stem, context.ItemNumber, t.Title, t.Number) : 0)))
            .Where(s => s.Score > 0).OrderByDescending(s => s.Score).Take(5).ToList();
        return best.Select(b => new ScoredCandidate(DiscogsMapper.Track(doc, b.Track, albumMeta), b.Score, "track in its album")).ToList();
    }

    /// <summary>The album a track sits on, found once and remembered (a missing album is not searched for again for each of its tracks).</summary>
    private async Task<AlbumResolution> ResolveAlbumAsync(string? artist, string albumName, int? year, CancellationToken ct)
    {
        var key = TextRules.Key(TextRules.CleanName(artist)) + "|" + TextRules.Key(albumName);
        if (_resolved.TryGet(key, out var cached)) return cached;
        var found = await FindAlbumsAsync(TextRules.StripYearSuffix(albumName), artist, year, ct).ConfigureAwait(false);
        var best = found.FirstOrDefault();
        var resolution = new AlbumResolution(best is null ? null : DiscogsRef.Parse(best.Metadata.ExternalId), best?.Score ?? 0);
        _resolved.Set(key, resolution);
        return resolution;
    }

    // ── free text (Add Media) ─────────────────────────────────────────────────

    /// <summary>The user typed something that may be an album or an artist: masters first, then artists, inside the host's 2.5 seconds.</summary>
    private async Task<IReadOnlyList<ScoredCandidate>> FreeSearchAsync(string text, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(InteractiveDeadline);
        var all = new List<ScoredCandidate>();
        try
        {
            var masters = await _client!.SearchAsync("master", text, null, null, 8, deadline.Token).ConfigureAwait(false);
            foreach (var hit in masters?.Objs("results") ?? [])
            {
                if (hit.Long("id") is not > 0) continue;
                var (_, title) = TextRules.SplitSearchTitle(hit.Str("title"));
                var score = Math.Max(Matchers.TitleScore(text, title), Matchers.TitleScore(text, hit.Str("title")));
                if (score > 0) all.Add(new ScoredCandidate(DiscogsMapper.AlbumFromSearch(hit, "master"), Math.Min(99, score + 20), "album search"));
            }
            var artists = await _client.SearchAsync("artist", text, null, null, 5, deadline.Token).ConfigureAwait(false);
            foreach (var hit in artists?.Objs("results") ?? [])
            {
                if (hit.Long("id") is not > 0) continue;
                var score = Matchers.ScoreArtist(text, hit.Str("title"));
                if (score > 0) all.Add(new ScoredCandidate(DiscogsMapper.ArtistFromSearch(hit), score, "artist name search"));
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Log.Information("Discogs interactive search for \"{Text}\" ran past {Seconds}s; showing what it had", text, InteractiveDeadline.TotalSeconds);
        }
        // The user is choosing from a list, so nothing is capped; the order is the score.
        return all.OrderByDescending(c => c.Score).Take(10).ToList();
    }

    // ── fetch by id ───────────────────────────────────────────────────────────

    public async Task<MediaMetadata> GetByIdAsync(string externalId, CancellationToken ct = default)
    {
        EnsureConfigured();
        var reference = DiscogsRef.Parse(externalId);
        if (reference is null) return new MediaMetadata { ExternalId = externalId, Source = DiscogsMapper.Source };

        switch (reference.Kind)
        {
            case DiscogsKind.Artist:
            {
                var artist = await _client!.GetArtistAsync(reference.Id, ct).ConfigureAwait(false)
                    ?? throw new KeyNotFoundException($"Discogs has no artist {reference.Id}.");
                return DiscogsMapper.Artist(artist);
            }

            case DiscogsKind.Master:
            case DiscogsKind.Release:
            {
                var doc = await LoadAlbumAsync(reference, withDetail: true, ct).ConfigureAwait(false)
                    ?? throw new KeyNotFoundException($"Discogs has no {(reference.Kind == DiscogsKind.Master ? "master" : "release")} {reference.Id}.");
                return DiscogsMapper.Album(doc);
            }

            default:
            {
                var album = new DiscogsRef(reference.AlbumKind ?? DiscogsKind.Master, reference.Id);
                var doc = await LoadAlbumAsync(album, withDetail: false, ct).ConfigureAwait(false)
                    ?? throw new KeyNotFoundException($"Discogs has no album {album.Stored}.");
                var track = DiscogsMapper.TrackEntries(doc.Record).FirstOrDefault(t => string.Equals(t.Key, reference.TrackKey, StringComparison.OrdinalIgnoreCase))
                    ?? throw new KeyNotFoundException($"Album {album.Stored} has no track {reference.TrackKey}.");
                return DiscogsMapper.Track(doc, track, DiscogsMapper.Album(doc));
            }
        }
    }

    /// <summary>
    /// An album's records. A master is its master record and, when <paramref name="withDetail"/>, its main release (labels, credits,
    /// identifiers, notes) and the pressings Discogs lists for it (up to <see cref="MaxVersionPages"/> pages). A release with no master is its
    /// release record. A track only needs the track list, so it asks for no detail.
    /// </summary>
    private async Task<AlbumDoc?> LoadAlbumAsync(DiscogsRef album, bool withDetail, CancellationToken ct)
    {
        var key = album.Stored;
        if (_albums.TryGet(key, out var cached) && (!withDetail || cached.HasDetail || cached.Kind == DiscogsKind.Release)) return cached;

        AlbumDoc? doc;
        if (album.Kind == DiscogsKind.Release)
        {
            var release = await _client!.GetReleaseAsync(album.Id, ct).ConfigureAwait(false);
            doc = release is null ? null : new AlbumDoc { Kind = DiscogsKind.Release, Id = album.Id, Record = release.Value };
        }
        else
        {
            var master = await _client!.GetMasterAsync(album.Id, ct).ConfigureAwait(false);
            if (master is null) return null;
            JsonElement? main = null;
            var versions = new List<JsonElement>();
            var total = 0;
            var complete = true;
            if (withDetail)
            {
                if (master.Value.Long("main_release") is > 0 and var mainId)
                    main = await _client.GetReleaseAsync(mainId, ct).ConfigureAwait(false);
                for (var page = 1; page <= MaxVersionPages; page++)
                {
                    var answer = await _client.MasterVersionsPageAsync(album.Id, page, ct).ConfigureAwait(false);
                    if (answer is null) break;
                    versions.AddRange(answer.Value.Objs("versions").Select(v => v.Clone()));
                    var pages = answer.Value.Obj("pagination")?.Int("pages") ?? 1;
                    total = answer.Value.Obj("pagination")?.Int("items") ?? versions.Count;
                    if (page >= pages) break;
                    if (page == MaxVersionPages) complete = false;
                }
                if (total == 0) total = versions.Count;
            }
            doc = new AlbumDoc
            {
                Kind = DiscogsKind.Master, Id = album.Id, Record = master.Value, MainRelease = main, HasDetail = withDetail,
                Versions = versions, VersionsTotal = total, VersionsComplete = complete,
            };
        }
        if (doc is not null) _albums.Set(key, doc);
        return doc;
    }

    // ── children ──────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<ProviderChild>> GetChildrenAsync(string externalId, int hierarchyLevel, CancellationToken ct = default)
    {
        EnsureConfigured();
        var reference = DiscogsRef.Parse(externalId);
        if (reference is null) return [];

        if (hierarchyLevel == 0 && reference.Kind == DiscogsKind.Artist)
            return await ArtistAlbumsAsync(reference.Id, ct).ConfigureAwait(false);

        if (hierarchyLevel == 1 && reference.Kind is DiscogsKind.Master or DiscogsKind.Release)
        {
            var doc = await LoadAlbumAsync(reference, withDetail: false, ct).ConfigureAwait(false);
            if (doc is null) return [];
            var year = doc.Record.Int("year");
            return DiscogsMapper.TrackEntries(doc.Record).Select(t => DiscogsMapper.Child(t, doc, year)).ToList();
        }
        return [];
    }

    /// <summary>
    /// An artist's own albums: masters and masterless releases it is the Main artist of. Discogs also lists each pressing of a master as a release;
    /// a release whose title matches a master already listed, or an earlier release, is a pressing of that album, not another album. Appearances,
    /// remixes and compilations credited to others are other artists' albums and are not followed. "Various" has no list (Discogs answers 404).
    /// </summary>
    private async Task<IReadOnlyList<ProviderChild>> ArtistAlbumsAsync(long artistId, CancellationToken ct)
    {
        if (artistId is DiscogsMapper.VariousArtistsId or DiscogsMapper.UnknownArtistId) return [];

        var entries = new List<JsonElement>();
        for (var page = 1; page <= MaxArtistPages; page++)
        {
            var answer = await _client!.ArtistReleasesPageAsync(artistId, page, ct).ConfigureAwait(false);
            if (answer is null) break;
            entries.AddRange(answer.Value.Objs("releases").Select(r => r.Clone()));
            var pages = answer.Value.Obj("pagination")?.Int("pages") ?? 1;
            if (page == 1 && answer.Value.Obj("pagination")?.Int("items") is >= 1000)
                Log.Warning("Discogs lists {Count} entries for artist {Id}, the most it will page through; the newest may be missing", 1000, artistId);
            if (page >= pages) break;
        }

        var children = new List<ProviderChild>();
        var titles = new HashSet<string>();
        // Discogs joins the artists of a split release with " / " ("Pearl Jam / 3 Doors Down"): a share of someone else's record, not this artist's album.
        static bool IsMain(JsonElement e)
        {
            if (!string.Equals(e.Str("role"), "Main", StringComparison.OrdinalIgnoreCase)) return false;
            return e.Str("artist") is not { } credited || !credited.Contains(" / ", StringComparison.Ordinal);
        }

        foreach (var m in entries.Where(e => IsMain(e) && string.Equals(e.Str("type"), "master", StringComparison.OrdinalIgnoreCase)))
        {
            if (m.Long("id") is not { } id || id <= 0) continue;
            var title = m.Str("title") ?? "";
            titles.Add(TextRules.Key(TextRules.CoreTitle(title)));
            children.Add(new ProviderChild(title, ExternalId: DiscogsRef.MasterId(id), Year: m.Int("year") is > 0 and var y ? y : null, PosterUrl: m.Str("thumb")));
        }
        foreach (var r in entries.Where(e => IsMain(e) && string.Equals(e.Str("type"), "release", StringComparison.OrdinalIgnoreCase)))
        {
            if (r.Long("id") is not { } id || id <= 0) continue;
            var title = r.Str("title") ?? "";
            if (!titles.Add(TextRules.Key(TextRules.CoreTitle(title)))) continue;   // a pressing of an album already listed
            children.Add(new ProviderChild(title, ExternalId: DiscogsRef.ReleaseId(id), Year: r.Int("year") is > 0 and var y ? y : null, PosterUrl: r.Str("thumb")));
        }
        return children.OrderBy(c => c.Year ?? int.MaxValue).ThenBy(c => c.Title, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ── images and health ─────────────────────────────────────────────────────

    /// <summary>The application is given each picture's address and fetches it itself; this plugin is never asked to carry the bytes.</summary>
    public Task<byte[]> GetImageAsync(string url, CancellationToken ct = default) =>
        throw new NotSupportedException("Discogs artwork is fetched from its address; this plugin does not serve image bytes.");

    public async Task<bool> HealthCheckAsync(CancellationToken ct = default)
    {
        if (_client is null || !_client.Credentials.Any)
        {
            Log.Warning("Discogs health check: not configured");
            return false;
        }
        try
        {
            if (_client.Credentials.HasToken)
            {
                var me = await _client.IdentityAsync(ct).ConfigureAwait(false);
                if (me is not null) { Log.Information("Discogs health check: signed in as {User}", me.Value.Str("username")); return true; }
                return false;
            }
            return await _client.GetArtistAsync(1, ct).ConfigureAwait(false) is not null;
        }
        catch (PluginAuthException ex)
        {
            Log.Warning("Discogs health check: {Message}", ex.Message);
            return false;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            Log.Warning(ex, "Discogs health check failed");
            return false;
        }
    }

    public void Dispose()
    {
        if (!_clientSupplied) _client?.Dispose();
        _http?.Dispose();
        _client = null;
        _http = null;
    }

    private void EnsureConfigured()
    {
        if (_client is null)
            throw new InvalidOperationException("Discogs plugin is not configured. Call Configure() first.");
    }
}

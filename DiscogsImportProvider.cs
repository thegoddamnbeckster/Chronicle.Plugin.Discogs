using System.Text.Json;
using Chronicle.Plugins;
using Chronicle.Plugins.Models;
using Serilog;

namespace Chronicle.Plugin.Discogs;

/// <summary>
/// The owner's own Discogs account: their collection (every copy of every release, with its folder, notes, custom fields and rating), their wantlist,
/// and the account itself (profile, folders, fields, collection value, lists, inventory, submissions, contributions) kept whole. Needs a personal access
/// token: a key and secret alone name no account. Never reads orders or messages.
///
/// The connection belongs to one person (manifest <c>account_settings</c>): Chronicle runs this for the administrator who saved the token, and no one else.
/// </summary>
public sealed class DiscogsImportProvider : IImportProvider
{
    private static readonly ILogger Log = Serilog.Log.ForContext<DiscogsImportProvider>();
    private readonly DiscogsClient? _supplied;
    private Credentials _credentials = Credentials.None;
    private string? _username;

    /// <summary>Chronicle makes plugins with <c>Activator.CreateInstance</c>: a public parameterless constructor is required.</summary>
    public DiscogsImportProvider() { }
    internal DiscogsImportProvider(DiscogsClient client) { _supplied = client; _credentials = client.Credentials; }

    public string PluginId => DiscogsClient.PluginId;
    public string Name => "Discogs";
    public string Version => System.Reflection.CustomAttributeExtensions
        .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(DiscogsImportProvider).Assembly)?.InformationalVersion.Split('+')[0] ?? "1.2.0";
    public string Author => "thegoddamnbeckster";
    public string Description => "Your Discogs collection (every copy), wantlist and account, kept whole. Never orders or messages.";

    private DiscogsClient Client => _supplied ?? DiscogsHub.Current ?? DiscogsHub.Configure(_credentials, Version, Log);

    public PluginSettingsSchema GetSettingsSchema() => new() { Settings = [] };   // the settings are the metadata provider's: one set, one token

    public void Configure(IReadOnlyDictionary<string, string> settings)
    {
        string? Get(string key) => settings.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
        _credentials = new Credentials(Get(DiscogsMetadataProvider.KeyConsumerKey), Get(DiscogsMetadataProvider.KeyConsumerSecret), Get(DiscogsMetadataProvider.KeyPersonalToken));
        _username = null;
        if (_supplied is not null) _supplied.SetCredentials(_credentials);
        else DiscogsHub.Configure(_credentials, Version, Log);
    }

    public Task<DeviceAuthStart> StartAuthAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("Discogs uses a personal access token: create one at discogs.com/settings/developers and paste it into the plugin's settings.");

    public Task<DeviceAuthPollResult> PollAuthAsync(string pollCode, CancellationToken ct = default) =>
        throw new NotSupportedException("Discogs does not use a device code.");

    public async Task<bool> IsAuthenticatedAsync(CancellationToken ct = default)
    {
        if (!_credentials.HasToken) return false;
        try { return await UsernameAsync(ct).ConfigureAwait(false) is not null; }
        catch (PluginAuthException) { return false; }
        catch (HttpRequestException) { return false; }
    }

    public ImportCapabilities GetCapabilities() =>
        new(SupportsHistory: false, SupportsRatings: false, SupportsWatchlist: false, RequiresDeviceAuth: false)
        { SupportsLibrary = true, LibraryIsComplete = true };

    public Task<List<ImportedWatchEvent>> GetWatchHistoryAsync(DateTimeOffset? since = null, CancellationToken ct = default) => Task.FromResult(new List<ImportedWatchEvent>());
    public Task<List<ImportedRating>> GetRatingsAsync(CancellationToken ct = default) => Task.FromResult(new List<ImportedRating>());
    public Task<List<ImportedWatchlistEntry>> GetWatchlistAsync(CancellationToken ct = default) => Task.FromResult(new List<ImportedWatchlistEntry>());

    public async Task<bool> HealthCheckAsync(CancellationToken ct = default)
    {
        try { return await IsAuthenticatedAsync(ct).ConfigureAwait(false); }
        catch (PluginAuthException) { return false; }
    }

    // ── the account's name ────────────────────────────────────────────────────

    private async Task<string?> UsernameAsync(CancellationToken ct)
    {
        if (_username is not null) return _username;
        var identity = await GetAsync("/oauth/identity", ct).ConfigureAwait(false);
        return _username = identity?.Str("username");
    }

    // ── the library ───────────────────────────────────────────────────────────

    public async Task<List<ImportedLibraryEntry>> GetLibraryAsync(CancellationToken ct = default)
    {
        if (!_credentials.HasToken)
            throw new PluginAuthException(PluginId, "Importing a Discogs collection needs a personal access token (discogs.com/settings/developers), not a key and secret.");
        var user = await UsernameAsync(ct).ConfigureAwait(false)
            ?? throw new PluginAuthException(PluginId, "Discogs did not say whose token this is.");
        var enc = Uri.EscapeDataString(user);

        var folders = await FoldersAsync(enc, ct).ConfigureAwait(false);
        var fields = await FieldsAsync(enc, ct).ConfigureAwait(false);
        var collection = await PagedAsync($"/users/{enc}/collection/folders/0/releases", "releases", ct).ConfigureAwait(false);
        var wants = await PagedAsync($"/users/{enc}/wants", "wants", ct).ConfigureAwait(false);

        var carriers = DiscogsLibrary.RatingCarriers(collection);
        var entries = new List<ImportedLibraryEntry>();
        foreach (var c in collection)
        {
            var key = DiscogsLibrary.CopyKey(c.Long("id") ?? 0, c.Long("instance_id") ?? 0);
            if (DiscogsLibrary.Copy(c, folders, fields, carriers.TryGetValue(key, out var rating) ? rating : null) is { } copy) entries.Add(copy);
        }
        foreach (var w in wants)
            if (DiscogsLibrary.Wish(w, fields) is { } wish) entries.Add(wish);
        Log.Information("Discogs library read: {Copies} copies, {Wants} wants", collection.Count, wants.Count);
        return entries;
    }

    private async Task<Dictionary<long, string>> FoldersAsync(string user, CancellationToken ct)
    {
        var answer = await GetAsync($"/users/{user}/collection/folders", ct).ConfigureAwait(false);
        var map = new Dictionary<long, string>();
        if (answer is { } a)
            foreach (var f in a.Objs("folders"))
                if (f.Long("id") is { } id && f.Str("name") is { } name) map[id] = name;
        return map;
    }

    private async Task<Dictionary<long, string>> FieldsAsync(string user, CancellationToken ct)
    {
        var answer = await GetAsync($"/users/{user}/collection/fields", ct).ConfigureAwait(false);
        var map = new Dictionary<long, string>();
        if (answer is { } a)
            foreach (var f in a.Objs("fields"))
                if (f.Long("id") is { } id && f.Str("name") is { } name) map[id] = name;
        return map;
    }

    /// <summary>Every item of a paged list. A short or unreadable page is an error, never "the rest is empty": a library that came back
    /// partial must not be mistaken for a complete one.</summary>
    private async Task<List<JsonElement>> PagedAsync(string path, string property, CancellationToken ct, int maxPages = 500)
    {
        var all = new List<JsonElement>();
        for (var page = 1; page <= maxPages; page++)
        {
            var answer = await GetAsync($"{path}?page={page}&per_page={DiscogsClient.PerPage}", ct).ConfigureAwait(false);
            if (answer is null) { if (page == 1) break; throw new InvalidOperationException($"Discogs lost page {page} of {path}."); }
            if (!answer.Value.Has(property) && page == 1 && answer.Value.Obj("pagination") is null)
                throw new InvalidOperationException($"Discogs answered {path} in a form this plugin does not recognise.");
            all.AddRange(answer.Value.Objs(property).Select(x => x.Clone()));
            if (page >= (answer.Value.Obj("pagination")?.Int("pages") ?? 1)) return all;
        }
        throw new InvalidOperationException($"{path} has more than {maxPages} pages; refusing to treat a partial list as the whole.");
    }

    // ── the account ───────────────────────────────────────────────────────────

    public async Task<ImportedAccountInfo?> GetAccountInfoAsync(CancellationToken ct = default)
    {
        if (!_credentials.HasToken) return null;
        var user = await UsernameAsync(ct).ConfigureAwait(false);
        if (user is null) return null;
        var enc = Uri.EscapeDataString(user);

        var sections = new List<ImportedAccountSection>();
        async Task Add(string name, string path)
        {
            try
            {
                var answer = await GetAsync(path, ct).ConfigureAwait(false);
                if (answer is { } a) sections.Add(new ImportedAccountSection(name, a.GetRawText()));
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden) { /* this account may not read it: no section */ }
        }

        await Add("profile", $"/users/{enc}").ConfigureAwait(false);
        await Add("folders", $"/users/{enc}/collection/folders").ConfigureAwait(false);
        await Add("fields", $"/users/{enc}/collection/fields").ConfigureAwait(false);
        await Add("collection_value", $"/users/{enc}/collection/value").ConfigureAwait(false);

        var lists = await GetAsync($"/users/{enc}/lists?per_page=100", ct).ConfigureAwait(false);
        if (lists is { } l)
        {
            var withEntries = new List<JsonElement>();
            foreach (var summary in l.Objs("lists"))
            {
                if (summary.Long("id") is not { } listId) continue;
                var detail = await GetAsync($"/lists/{listId}", ct).ConfigureAwait(false);
                withEntries.Add((detail ?? summary).Clone());
            }
            sections.Add(new ImportedAccountSection("lists", JsonSerializer.Serialize(withEntries)));
        }

        await AddPaged("inventory", $"/users/{enc}/inventory", "listings").ConfigureAwait(false);
        await AddPaged("submissions", $"/users/{enc}/submissions", "submissions").ConfigureAwait(false);
        await AddPaged("contributions", $"/users/{enc}/contributions", "contributions").ConfigureAwait(false);

        async Task AddPaged(string name, string path, string property)
        {
            try
            {
                var items = await PagedAsync(path, property, ct, maxPages: 50).ConfigureAwait(false);
                sections.Add(new ImportedAccountSection(name, JsonSerializer.Serialize(items)));
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Forbidden) { }
        }

        var profile = sections.FirstOrDefault(s => s.Name == "profile")?.RawJson ?? "{}";
        return new ImportedAccountInfo(user, profile) { Sections = sections };
    }

    // ── transport: a rate limit is waited out, never mistaken for "nothing there" ──

    private async Task<JsonElement?> GetAsync(string path, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await Client.GetPathAsync(path, ct).ConfigureAwait(false); }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests && attempt < 8)
            {
                var wait = ex.Data["RetryAfter"] is TimeSpan t && t > TimeSpan.Zero ? t : TimeSpan.FromSeconds(60);
                Log.Information("Discogs is rate limiting; waiting {Seconds}s before {Path}", (int)wait.TotalSeconds, path);
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
        }
    }
}

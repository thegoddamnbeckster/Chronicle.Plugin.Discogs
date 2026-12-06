# Second read-only Discogs probe: errors, paging, labels, marketplace, your own account, images, search, data dumps.
# Only GET and HEAD requests. Asks for credentials, never prints or saves them. Results go to .\out (git-ignored).
#Requires -Version 7.1
$ErrorActionPreference = 'Stop'

$key    = Read-Host 'Consumer Key' -MaskInput
$secret = Read-Host 'Consumer Secret' -MaskInput
$token  = Read-Host 'Personal access token (Discogs Settings > Developers; Enter to skip your account)' -MaskInput
$burst  = (Read-Host 'Also find the rate limit by sending requests quickly until Discogs says stop? (y/N)') -eq 'y'
if (-not $key -or -not $secret) { Write-Host 'Both the key and the secret are needed.'; return }

$out = Join-Path $PSScriptRoot 'out'
$two = Join-Path $out 'probe2'
New-Item -ItemType Directory -Force $two | Out-Null
Set-Content (Join-Path $out '.gitignore') '*'

$agent    = 'ChronicleProbe/0.2'
$app      = "Discogs key=$key, secret=$secret"
$own      = if ($token) { "Discogs token=$token" } else { $null }
$username = $null
$summary  = [System.Collections.Generic.List[object]]::new()

function Protect-Text([string]$text) {
    foreach ($s in @($key, $secret, $token, $username)) { if ($s) { $text = $text.Replace($s, '<removed>') } }
    $text -replace '[\w.+-]+@[\w-]+\.[\w.-]+', '<email>'
}

# Field names only, for records that hold other people's names and addresses.
function Get-Shape($value, [string]$path = '') {
    if ($value -is [System.Management.Automation.PSCustomObject]) {
        foreach ($p in $value.PSObject.Properties) { Get-Shape $p.Value "$path.$($p.Name)" }
    } elseif ($value -is [array]) {
        if ($value.Count) { Get-Shape $value[0] "$path[]" } else { "$path[] (empty)" }
    } else { $path }
}

function Invoke-Probe([string]$name, [string]$route, [string]$auth, [switch]$ShapeOnly) {
    Start-Sleep -Milliseconds 1100
    try {
        $h = @{}
        if ($auth) { $h.Authorization = $auth }
        $r = Invoke-WebRequest "https://api.discogs.com/$route" -Headers $h -UserAgent $agent -SkipHttpErrorCheck -TimeoutSec 30
    } catch {
        $summary.Add([ordered]@{ call = $name; status = 'no answer'; error = (Protect-Text $_.Exception.Message) })
        Write-Host ("{0,-28} no answer" -f $name); return $null
    }
    $raw  = [string]$r.Content
    $json = try { $raw | ConvertFrom-Json } catch { $null }
    if (-not $ShapeOnly -and $json.community) {
        # Other users' names travel with a release: they are not needed.
        $json.community.PSObject.Properties.Remove('submitter'); $json.community.PSObject.Properties.Remove('contributors')
        $raw = $json | ConvertTo-Json -Depth 40
    }
    $save = if ($ShapeOnly -and [int]$r.StatusCode -eq 200) { (@(Get-Shape $json) | Sort-Object -Unique) -join "`n" } else { $raw }
    Set-Content (Join-Path $two "$name.json") (Protect-Text $save)
    $summary.Add([ordered]@{
        call = $name; route = (Protect-Text $route); status = [int]$r.StatusCode
        type = "$($r.Headers['Content-Type'])"; bytes = $raw.Length
        limit = "$($r.Headers['X-Discogs-Ratelimit'])"; remaining = "$($r.Headers['X-Discogs-Ratelimit-Remaining'])"
        retryAfter = "$($r.Headers['Retry-After'])"; pagination = $json.pagination | Select-Object page, pages, per_page, items
        message = if ([int]$r.StatusCode -ne 200) { Protect-Text "$($json.message)" } else { $null }
    })
    Write-Host ("{0,-28} {1}" -f $name, [int]$r.StatusCode)
    $json
}

try {

# Errors
Invoke-Probe 'bad_secret'         'releases/22253038' "Discogs key=$key, secret=wrong" | Out-Null
Invoke-Probe 'bad_token'          'oauth/identity'    'Discogs token=wrong' | Out-Null
Invoke-Probe 'missing_release'    'releases/999999999' $app | Out-Null
Invoke-Probe 'missing_master'     'masters/999999999'  $app | Out-Null
Invoke-Probe 'missing_artist'     'artists/999999999'  $app | Out-Null

# Paging and limits
Invoke-Probe 'artist_releases_500' 'artists/166483/releases?per_page=500' $app | Out-Null
$big = Invoke-Probe 'various_releases' 'artists/194/releases?per_page=100' $app
if ($big.pagination.pages) { Invoke-Probe 'various_releases_last' "artists/194/releases?per_page=100&page=$($big.pagination.pages)" $app | Out-Null }
Invoke-Probe 'versions_100' 'masters/89116/versions?per_page=100' $app | Out-Null

# Records the first probe did not read
$release = Invoke-Probe 'release_again' 'releases/22253038' $app
$labelId = if ($release.labels) { $release.labels[0].id }
if ($labelId) {
    Invoke-Probe 'label'          "labels/$labelId" $app | Out-Null
    Invoke-Probe 'label_releases' "labels/$labelId/releases?per_page=100" $app | Out-Null
}
if ($release.companies) { Invoke-Probe 'company' "labels/$($release.companies[0].id)" $app | Out-Null }
Invoke-Probe 'credited_person' 'artists/516569' $app | Out-Null
$barcode = ($release.identifiers | Where-Object type -eq 'Barcode' | Select-Object -First 1).value
if ($barcode) { Invoke-Probe 'barcode_search' "database/search?barcode=$([uri]::EscapeDataString($barcode))" $app | Out-Null }
$vinyl = Invoke-Probe 'vinyl_search' 'database/search?artist=Tool&release_title=Lateralus&format=Vinyl&type=release&per_page=5' $app
if ($vinyl.results) { Invoke-Probe 'vinyl_release' "releases/$($vinyl.results[0].id)" $app | Out-Null }
$various = Invoke-Probe 'compilation_search' 'database/search?artist=Various&release_title=The+Crow&type=release&per_page=50' $app
$loose = $various.results | Where-Object { -not $_.master_id } | Select-Object -First 1
if ($loose) { Invoke-Probe 'release_without_master' "releases/$($loose.id)" $app | Out-Null }
Invoke-Probe 'release_rating'    'releases/22253038/rating' $app | Out-Null
Invoke-Probe 'release_stats'     'releases/22253038/stats' $app | Out-Null
Invoke-Probe 'second_rating'     'releases/249504/rating' $app | Out-Null
Invoke-Probe 'second_stats'      'releases/249504/stats' $app | Out-Null
Invoke-Probe 'market_stats'      'marketplace/stats/22253038' $app | Out-Null

# Your own account
if ($own) {
    $me = Invoke-Probe 'identity' 'oauth/identity' $own -ShapeOnly
    $username = $me.username
    if ($username) {
        $u = "users/$([uri]::EscapeDataString($username))"
        Invoke-Probe 'profile'           $u $own -ShapeOnly | Out-Null
        Invoke-Probe 'folders'           "$u/collection/folders" $own -ShapeOnly | Out-Null
        Invoke-Probe 'fields'            "$u/collection/fields" $own -ShapeOnly | Out-Null
        Invoke-Probe 'collection_value'  "$u/collection/value" $own -ShapeOnly | Out-Null
        $c = Invoke-Probe 'collection'   "$u/collection/folders/0/releases?per_page=100" $own -ShapeOnly
        if ($c.releases) {
            $rid = $c.releases[0].basic_information.id
            Invoke-Probe 'collection_instances' "$u/collection/releases/$rid" $own -ShapeOnly | Out-Null
            Invoke-Probe 'my_release_rating'    "releases/$rid/rating/$([uri]::EscapeDataString($username))" $own -ShapeOnly | Out-Null
            Invoke-Probe 'price_suggestions'    "marketplace/price_suggestions/$rid" $own | Out-Null
        }
        Invoke-Probe 'wantlist'      "$u/wants?per_page=100" $own -ShapeOnly | Out-Null
        $lists = Invoke-Probe 'lists' "$u/lists?per_page=100" $own -ShapeOnly
        if ($lists.lists) { Invoke-Probe 'one_list' "lists/$($lists.lists[0].id)" $own -ShapeOnly | Out-Null }
        Invoke-Probe 'inventory'     "$u/inventory?per_page=100" $own -ShapeOnly | Out-Null
        $orders = Invoke-Probe 'orders' 'marketplace/orders?per_page=50' $own -ShapeOnly
        if ($orders.orders) {
            $oid = [uri]::EscapeDataString("$($orders.orders[0].id)")
            Invoke-Probe 'one_order'      "marketplace/orders/$oid" $own -ShapeOnly | Out-Null
            Invoke-Probe 'order_messages' "marketplace/orders/$oid/messages" $own -ShapeOnly | Out-Null
        }
        $inv = Invoke-Probe 'inventory_again' "$u/inventory?per_page=1" $own -ShapeOnly
        if ($inv.listings) { Invoke-Probe 'one_listing' "marketplace/listings/$($inv.listings[0].id)" $own -ShapeOnly | Out-Null }
        # A valid token asking for something it may not see: how a refusal differs from a bad credential.
        Invoke-Probe 'not_permitted'  'users/rodneyfool/collection/value' $own -ShapeOnly | Out-Null
        Invoke-Probe 'submissions'   "$u/submissions?per_page=100" $own -ShapeOnly | Out-Null
        Invoke-Probe 'contributions' "$u/contributions?per_page=100" $own -ShapeOnly | Out-Null
        Invoke-Probe 'export_list'   'inventory/export' $own -ShapeOnly | Out-Null
    }
}

# Images: does an address saved earlier still answer, also when a browser sends Chronicle as the referrer?
$saved = Join-Path $out 'master.json'
if (Test-Path $saved) {
    $uri = (Get-Content $saved -Raw | ConvertFrom-Json).images[0].uri
    foreach ($referer in @('', 'http://localhost:8888/')) {
        $h = @{}; if ($referer) { $h.Referer = $referer }
        try { $r = Invoke-WebRequest $uri -Method Head -Headers $h -UserAgent $agent -SkipHttpErrorCheck -TimeoutSec 30 }
        catch { Write-Host 'old_image                    no answer'; continue }
        $summary.Add([ordered]@{ call = "old_image referer='$referer'"; status = [int]$r.StatusCode; cors = "$($r.Headers['Access-Control-Allow-Origin'])"; cache = "$($r.Headers['Cache-Control'])" })
        Write-Host ("{0,-28} {1}" -f 'old_image', [int]$r.StatusCode)
    }
}

# Search sample: albums from the library whose Discogs master is already known.
$sample = Join-Path $out 'search_sample.json'
if (Test-Path $sample) {
    $results = foreach ($s in (Get-Content $sample -Raw | ConvertFrom-Json)) {
        Start-Sleep -Milliseconds 1100
        $q = "artist=$([uri]::EscapeDataString($s.artist))&release_title=$([uri]::EscapeDataString($s.album))&type=master&per_page=10"
        $status = 'no answer'; $found = @()
        try {
            $r = Invoke-WebRequest "https://api.discogs.com/database/search?$q" -Headers @{ Authorization = $app } -UserAgent $agent -SkipHttpErrorCheck -TimeoutSec 30
            $status = [int]$r.StatusCode
            $found = @(($r.Content | ConvertFrom-Json).results)
        } catch { }   # recorded through $status and an empty result
        $position = 0
        for ($i = 0; $i -lt $found.Count; $i++) { if ("$($found[$i].id)" -eq "$($s.master)") { $position = $i + 1; break } }
        [ordered]@{ artist = $s.artist; album = $s.album; status = $status; position = $position; titles = @($found | Select-Object -First 3 | ForEach-Object { $_.title }) }
    }
    $results | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $two 'search_results.json')
    Write-Host ("search sample: {0} of {1} first" -f @($results | Where-Object { $_.position -eq 1 }).Count, @($results).Count)
}

# Monthly data dumps: which files exist and how large they are. Nothing is downloaded.
try {
    $year = (Get-Date).Year
    $r = Invoke-WebRequest "https://discogs-data-dumps.s3.us-west-2.amazonaws.com/?prefix=data/$year/" -UserAgent $agent -SkipHttpErrorCheck -TimeoutSec 60
    Set-Content (Join-Path $two 'dumps.xml') ([string]$r.Content)
    $summary.Add([ordered]@{ call = 'dump_listing'; status = [int]$r.StatusCode })
    Write-Host ("{0,-28} {1}" -f 'dump_listing', [int]$r.StatusCode)
} catch { Write-Host 'dump_listing                 no answer' }

# Optional: the real rate limit. Stops at the first refusal.
if ($burst) {
    for ($i = 1; $i -le 80; $i++) {
        try { $r = Invoke-WebRequest 'https://api.discogs.com/releases/249504' -Headers @{ Authorization = $app } -UserAgent $agent -SkipHttpErrorCheck -TimeoutSec 30 }
        catch { Write-Host "burst: no answer at request $i"; break }
        if ([int]$r.StatusCode -ne 200) {
            Set-Content (Join-Path $two 'rate_limit.json') (Protect-Text ([string]$r.Content))
            $summary.Add([ordered]@{ call = 'burst'; refusedAt = $i; status = [int]$r.StatusCode; retryAfter = "$($r.Headers['Retry-After'])"; type = "$($r.Headers['Content-Type'])" })
            Write-Host "burst: refused at request $i with $([int]$r.StatusCode)"; break
        }
    }
}

} finally {
    # Written even if something above stopped the run.
    Protect-Text ($summary | ConvertTo-Json -Depth 6) | Set-Content (Join-Path $two 'summary.json')
}
Write-Host "Done. Results are in $two"

# Read-only Discogs probe. Asks for your application's key and secret, never prints or saves them.
# Results go to .\out (git-ignored). Needs PowerShell 7.1 or later.
#Requires -Version 7.1
$ErrorActionPreference = 'Stop'

$key      = Read-Host 'Consumer Key' -MaskInput
$secret   = Read-Host 'Consumer Secret' -MaskInput
$username = Read-Host 'Discogs username, to test a public collection (Enter to skip)'
if (-not $key -or -not $secret) { Write-Host 'Both the key and the secret are needed.'; return }

$out = Join-Path $PSScriptRoot 'out'
New-Item -ItemType Directory -Force $out | Out-Null
Set-Content (Join-Path $out '.gitignore') '*'

$agent   = 'ChronicleProbe/0.1'
$headers = @{ Authorization = "Discogs key=$key, secret=$secret" }

function Protect-Text([string]$text) {
    $text = $text.Replace($key, '<key>').Replace($secret, '<secret>')
    if ($username) { $text = $text.Replace($username, '<username>') }
    $text
}

# Sample ids taken from the links already stored on albums and artists in the dev database.
$calls = [ordered]@{
    'master'          = 'masters/89116'
    'master_versions' = 'masters/89116/versions?per_page=25'
    'release'         = 'releases/22253038'
    'artist'          = 'artists/166483'
    'artist_releases' = 'artists/166483/releases?per_page=25'
    'search'          = 'database/search?artist=3+Doors+Down&release_title=The+Better+Life&type=master&per_page=5'
}
if ($username) {
    $u = [uri]::EscapeDataString($username)
    $calls['collection_folders']  = "users/$u/collection/folders"
    $calls['collection_releases'] = "users/$u/collection/folders/0/releases?per_page=10"
    $calls['wantlist']            = "users/$u/wants?per_page=10"
}

$summary = foreach ($name in $calls.Keys) {
    $r = Invoke-WebRequest "https://api.discogs.com/$($calls[$name])" -Headers $headers -UserAgent $agent -SkipHttpErrorCheck -TimeoutSec 30
    $body = Protect-Text ([string]$r.Content)
    Set-Content (Join-Path $out "$name.json") $body

    $json = try { $body | ConvertFrom-Json } catch { $null }
    $image = $null
    if ($json.images) {
        $first = $json.images[0].uri
        if ($first) {
            $head = Invoke-WebRequest $first -Method Head -UserAgent $agent -SkipHttpErrorCheck -TimeoutSec 30
            $image = [ordered]@{ count = @($json.images).Count; host = ([uri]$first).Host; statusWithoutAuth = [int]$head.StatusCode }
        }
    }
    [ordered]@{
        call      = $name
        status    = [int]$r.StatusCode
        limit     = "$($r.Headers['X-Discogs-Ratelimit'])"
        remaining = "$($r.Headers['X-Discogs-Ratelimit-Remaining'])"
        bytes     = $body.Length
        fields    = @($json.PSObject.Properties.Name)
        images    = $image
    }
    Write-Host ("{0,-20} {1}" -f $name, [int]$r.StatusCode)
    if ([int]$r.StatusCode -in 401, 429) { Write-Host 'Stopping: the key was refused or the limit was reached.'; break }
    Start-Sleep -Milliseconds 1100
}

$summary | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $out 'summary.json')
Write-Host "Done. Results are in $out"

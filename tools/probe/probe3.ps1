# Third read-only Discogs probe: where does the rating on a master release page come from?
# GET requests only. Asks for the application's key and secret, never prints or saves them. Results go to .\out (git-ignored).
#Requires -Version 7.1
$ErrorActionPreference = 'Stop'

$key    = Read-Host 'Consumer Key' -MaskInput
$secret = Read-Host 'Consumer Secret' -MaskInput
if (-not $key -or -not $secret) { Write-Host 'Both the key and the secret are needed.'; return }

$out = Join-Path $PSScriptRoot 'out'
New-Item -ItemType Directory -Force (Join-Path $out 'probe3') | Out-Null
Set-Content (Join-Path $out '.gitignore') '*'

function Get-Discogs([string]$route) {
    Start-Sleep -Milliseconds 1100
    $r = Invoke-WebRequest "https://api.discogs.com/$route" -Headers @{ Authorization = "Discogs key=$key, secret=$secret" } -UserAgent 'ChronicleProbe/0.3' -SkipHttpErrorCheck -TimeoutSec 30
    if ([int]$r.StatusCode -ne 200) { throw "$route answered $([int]$r.StatusCode)" }
    $r.Content | ConvertFrom-Json
}

$id       = 594358   # Dave Matthews Band, The Central Park Concert
$master   = Get-Discogs "masters/$id"
$versions = @()
$page     = 1
do {
    $p = Get-Discogs "masters/$id/versions?per_page=100&page=$page"
    $versions += $p.versions
    $page++
} while ($page -le $p.pagination.pages -and $page -le 2)

$ratings = foreach ($v in $versions) {
    $x = Get-Discogs "releases/$($v.id)/rating"
    [pscustomobject]@{
        id = $v.id; main = ($v.id -eq $master.main_release)
        average = $x.rating.average; count = $x.rating.count
        have = $v.stats.community.in_collection; want = $v.stats.community.in_wantlist
    }
}

$votes    = ($ratings | Measure-Object count -Sum).Sum
$weighted = if ($votes) { ($ratings | ForEach-Object { $_.average * $_.count } | Measure-Object -Sum).Sum / $votes } else { 0 }
$result = [ordered]@{
    masterFields    = @($master.PSObject.Properties.Name)
    versions        = $versions.Count
    mainRelease     = $ratings | Where-Object main
    allVotes        = $votes
    weightedAverage = [math]::Round($weighted, 2)
    allHave         = ($ratings | Measure-Object have -Sum).Sum
    allWant         = ($ratings | Measure-Object want -Sum).Sum
    ratings         = @($ratings)
}
$result | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $out 'probe3\summary.json')

Write-Host "Your screenshot : 4.27 from 181 ratings; have 2870, want 314"
Write-Host "All $($versions.Count) versions : $($result.weightedAverage) from $votes ratings; have $($result.allHave), want $($result.allWant)"
$m = $result.mainRelease
Write-Host "Main release    : $($m.average) from $($m.count) ratings; have $($m.have), want $($m.want)"

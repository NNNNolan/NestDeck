param(
    [Parameter(Mandatory)]
    [ValidatePattern('^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$')]
    [string] $Version,
    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9a-f]{40}$')]
    [string] $Commit,
    [string] $Directory = 'dist'
)

$ErrorActionPreference = 'Stop'
$tag = "v$Version"
$ipa = "NestDeck-$Version-ios-arm64-unsigned.ipa"
$pending = '| iOS | IPA pending / IPA 待补充 | — |'
$ready = "| iOS | $ipa | — |"
$api = 'repos/{owner}/{repo}/releases'
$expected = @(& "$PSScriptRoot/release-packages.ps1" -Version $Version) + 'LICENSES.txt'

function Get-Release {
    $release = gh api "$api/tags/$tag" | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $release.tag_name -cne $tag -or $release.draft -or $release.immutable) {
        throw 'Expected an editable published release.'
    }
    return $release
}

function Get-Asset([string] $Name) {
    return $release.assets | Where-Object name -CEQ $Name
}

function Rename-Asset($Asset, [string] $Name) {
    gh api --silent --method PATCH "$api/assets/$($Asset.id)" -f "name=$Name"
    if ($LASTEXITCODE -ne 0) { throw "Could not rename $($Asset.name) to $Name." }
}

function Write-Manifest($Assets, $Names, $Path) {
    if (Compare-Object $Names $Assets.name -CaseSensitive) { throw 'Unexpected release asset set.' }
    $lines = $Assets | Sort-Object name | ForEach-Object {
        if ($_.state -ne 'uploaded' -or $_.size -le 0 -or $_.digest -cnotmatch '^sha256:([0-9a-f]{64})$') {
            throw "Cannot verify $($_.name)."
        }
        "$($Matches[1])  $($_.name)"
    }
    [IO.File]::WriteAllLines($Path, $lines, [Text.UTF8Encoding]::new($false))
    return 'sha256:' + (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

$sha = git rev-parse --verify "refs/tags/$tag^{commit}"
if ($LASTEXITCODE -ne 0 -or $sha -cne $Commit) { throw 'Tag changed during the iOS build.' }
$release = Get-Release
if (-not $release.body.Contains($pending)) {
    if ($release.body.Contains($ready) -and (Get-Asset $ipa)) { return }
    throw 'The release is missing its pending iOS row.'
}
$Directory = [IO.Path]::GetFullPath($Directory, (Get-Location).Path)
New-Item -ItemType Directory -Path $Directory -Force | Out-Null
$path = Join-Path $Directory $ipa
$manifest = 'SHA256SUMS.txt'
$staged = "$manifest.next"
$backup = "$manifest.previous"
$nextPath = Join-Path $Directory $staged
$current = Get-Asset $manifest
$previous = Get-Asset $backup
$main = @($release.assets | Where-Object { $_.name -cnotin @($manifest, $staged, $backup, $ipa) })
$mainDigest = Write-Manifest $main ($expected -cne $ipa) $nextPath
if ($previous -and $previous.digest -ne $mainDigest) { throw 'Main release checksum mismatch.' }
if (-not (Get-Asset $ipa) -and $current.digest -ne $mainDigest) { throw 'Main release checksum mismatch.' }
if (-not (Get-Asset $ipa)) {
    if ((Get-Item -LiteralPath $path).Length -eq 0) { throw 'Empty IPA.' }
    gh release upload $tag $path
    if ($LASTEXITCODE -ne 0) { throw 'IPA upload failed.' }
    $release = Get-Release
}
if (Test-Path -LiteralPath $path) {
    $digest = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
    if ((Get-Asset $ipa).digest -ne "sha256:$digest") { throw 'Published IPA digest mismatch.' }
}

# A rerun can complete the checksum swap after the IPA has already been uploaded.
$assets = @($release.assets | Where-Object { $_.name -cnotin @($manifest, $staged, $backup) })
$target = Write-Manifest $assets $expected $nextPath
if ($current.digest -ne $target) {
    if (($previous ?? $current).digest -ne $mainDigest) { throw 'Main release checksum mismatch.' }
    if (-not (Get-Asset $staged)) {
        gh release upload $tag $nextPath
        if ($LASTEXITCODE -ne 0) { throw 'Checksum upload failed.' }
        $release = Get-Release
    }
    $next = Get-Asset $staged
    if ($next.digest -ne $target) { throw 'Staged checksum digest mismatch.' }
    if ($current) { Rename-Asset $current $backup }
    try {
        Rename-Asset $next $manifest
    } catch {
        if ($current) { Rename-Asset $current $manifest }
        throw
    }
    $release = Get-Release
}
if ((Get-Asset $manifest).digest -ne $target) { throw 'Published checksum digest mismatch.' }
$previous = Get-Asset $backup
if ($previous) {
    gh api --silent --method DELETE "$api/assets/$($previous.id)"
    if ($LASTEXITCODE -ne 0) { throw 'Could not remove the superseded checksum file.' }
}
$notes = Join-Path $Directory 'release-notes.md'
[IO.File]::WriteAllText($notes, $release.body.Replace($pending, $ready), [Text.UTF8Encoding]::new($false))
gh release edit $tag --notes-file $notes
if ($LASTEXITCODE -ne 0) { throw 'Could not update the iOS download row.' }
$release = Get-Release
if (-not $release.body.Contains($ready) -or (Compare-Object ($expected + $manifest) $release.assets.name -CaseSensitive)) {
    throw 'Incomplete iOS release.'
}

param(
    [Parameter(Mandatory)]
    [ValidatePattern('^[1-9][0-9]*$')]
    [string] $RunId,
    [switch] $ForIos
)

$ErrorActionPreference = 'Stop'
$run = gh api "repos/{owner}/{repo}/actions/runs/$RunId" | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or $run.event -cne 'push' -or $run.path -cne '.github/workflows/release.yml' -or
    $run.head_repository.full_name -cne $env:GITHUB_REPOSITORY) {
    throw 'Expected a release tag push from this repository.'
}
if (-not $ForIos -and $run.status -ne 'completed') { throw 'The original build is still running.' }
$tag = $run.head_branch
if ($tag -cnotmatch '^v(?<version>(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?)$') {
    throw 'Invalid release tag.'
}
$version = $Matches.version
$sha = git rev-parse --verify "refs/tags/$tag^{commit}"
if ($LASTEXITCODE -ne 0 -or $sha -cne $run.head_sha) { throw 'Release tag and source commit differ.' }
git merge-base --is-ancestor $sha origin/master
if ($LASTEXITCODE -ne 0) { throw 'The release commit must belong to master.' }

if ($ForIos) {
    $release = gh api "repos/{owner}/{repo}/releases/tags/$tag" | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $release.draft -or $release.immutable) { throw 'Expected an editable published release.' }
    $ipa = "NestDeck-$version-ios-arm64-unsigned.ipa"
    $exists = $release.assets.name -ccontains $ipa
    if (-not $exists -and -not $release.body.Contains('| iOS | IPA pending / IPA 待补充 | — |')) {
        throw 'This release is not waiting for an iOS package.'
    }
    Add-Content $env:GITHUB_OUTPUT "build=$((!$exists).ToString().ToLowerInvariant())" -Encoding utf8
}
Add-Content $env:GITHUB_OUTPUT @(
    "version=$version"
    "prerelease=$($version.Contains('-').ToString().ToLowerInvariant())"
    "sha=$sha"
    "number=$($run.run_number)"
) -Encoding utf8
Write-Output "Verified $tag at $sha from release run $RunId."

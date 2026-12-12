param(
    [Parameter(Mandatory)]
    [string] $Tag,
    [string] $OutputDirectory = 'artifacts/release'
)

$ErrorActionPreference = 'Stop'
$OutputDirectory = [System.IO.Path]::GetFullPath($OutputDirectory, (Get-Location).Path)
$versionPattern = '^v(?<version>(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?)$'
if ($Tag -cnotmatch $versionPattern) {
    throw 'Release tags must use vMAJOR.MINOR.PATCH, optionally followed by a prerelease suffix.'
}
$version = $Matches.version

git merge-base --is-ancestor HEAD origin/master
if ($LASTEXITCODE -ne 0) { throw 'The release commit must belong to master.' }
$tagCommit = git rev-parse --verify "${Tag}^{commit}"
if ($LASTEXITCODE -ne 0) { throw 'The release tag does not exist.' }
$headCommit = git rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $tagCommit -ne $headCommit) {
    throw 'The checkout must match the release tag.'
}

$parents = (git rev-list --parents -n 1 HEAD).Split(' ')
if ($LASTEXITCODE -ne 0) { throw 'Could not read the release history.' }
$previousTag = $null
if ($parents.Length -gt 1) {
    $tags = @(git -c versionsort.suffix=- tag --merged $parents[1] --sort=-version:refname --list 'v*')
    if ($LASTEXITCODE -ne 0) { throw 'Could not read previous release tags.' }
    $previousTag = $tags | Where-Object { $_ -cmatch $versionPattern } | Select-Object -First 1
}

$notes = [System.Collections.Generic.List[string]]::new()
$notes.Add("# Remote $version")
$notes.Add('')
$curatedNotes = "changelogs/release-notes-$version.md"
if (Test-Path -LiteralPath $curatedNotes) {
    $body = Get-Content -LiteralPath $curatedNotes -Raw
    if ([string]::IsNullOrWhiteSpace($body)) { throw 'The release notes file is empty.' }
    $notes.Add($body.Trim())
} else {
    $range = if ($previousTag) { "${previousTag}..HEAD" } else { 'HEAD' }
    $commits = @(git log --no-merges --reverse '--format=%h%x09%s' $range)
    if ($LASTEXITCODE -ne 0) { throw 'Could not generate release notes from commits.' }
    if ($commits.Count -eq 0) { throw 'The release contains no changes and has no curated notes.' }
    $groups = [ordered]@{ '新增与改进' = @(); '修复' = @(); '其他变更' = @() }
    foreach ($commit in $commits) {
        $hash, $subject = $commit -split "`t", 2
        $group = '其他变更'
        if ($subject -match '^feat(?:\([^)]*\))?!?:\s*(.+)$') {
            $group = '新增与改进'
            $subject = $Matches[1]
        } elseif ($subject -match '^fix(?:\([^)]*\))?!?:\s*(.+)$') {
            $group = '修复'
            $subject = $Matches[1]
        }
        $groups[$group] += "- $subject ($hash)"
    }
    foreach ($group in $groups.Keys) {
        if ($groups[$group].Count -eq 0) { continue }
        $notes.Add("## $group")
        $notes.Add('')
        $notes.AddRange([string[]] $groups[$group])
        $notes.Add('')
    }
}

$notes.Add('')
$notes.Add('## 下载')
$notes.Add('')
$notes.Add('原生 AOT 单文件，无需安装 .NET。Windows 文件扩展名为 .exe，Linux 和 macOS 文件名无扩展名。')
$notes.Add('Linux 和 macOS 下载后先使用 chmod +x 为文件添加执行权限。')
$notes.Add('')
$notes.Add('- Windows x64 和 ARM64')
$notes.Add('- Linux x64 和 ARM64')
$notes.Add('- macOS Intel 和 Apple 芯片')
$notes.Add('')
$notes.Add('SHA256SUMS.txt 包含全部下载文件的校验和。')
if ($previousTag -and $env:GITHUB_REPOSITORY) {
    $notes.Add('')
    $notes.Add("[完整变更](https://github.com/$env:GITHUB_REPOSITORY/compare/$previousTag...$Tag)")
}

New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$notesPath = Join-Path $OutputDirectory 'release-notes.md'
[System.IO.File]::WriteAllText($notesPath, ($notes -join "`n") + "`n", [System.Text.UTF8Encoding]::new($false))
if ($env:GITHUB_OUTPUT) {
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "version=$version" -Encoding utf8
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "prerelease=$($version.Contains('-').ToString().ToLowerInvariant())" -Encoding utf8
}
Write-Output "Prepared Remote $version release notes at $notesPath"

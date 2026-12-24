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
$notes.Add("# NestDeck $version")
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
    $features = 'Features and improvements / 新增与改进'
    $fixes = 'Fixes / 修复'
    $other = 'Other changes / 其他变更'
    $groups = [ordered]@{ $features = @(); $fixes = @(); $other = @() }
    foreach ($commit in $commits) {
        $hash, $subject = $commit -split "`t", 2
        $group = $other
        if ($subject -match '^feat(?:\([^)]*\))?!?:\s*(.+)$') {
            $group = $features
            $subject = $Matches[1]
        } elseif ($subject -match '^fix(?:\([^)]*\))?!?:\s*(.+)$') {
            $group = $fixes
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
$notes.Add('## Downloads / 下载')
$notes.Add('')
$notes.Add('Desktop installers and portable packages include a standalone Native AOT executable for x64 or ARM64. The .NET runtime is built in.')
$notes.Add('')
$notes.Add('桌面安装包与便携包均包含 Native AOT 单文件主程序，无需安装 .NET。支持 x64 和 ARM64。')
$notes.Add('')
$notes.Add('| Platform / 平台 | Installer / 安装包 | Portable / 便携包 |')
$notes.Add('| --- | --- | --- |')
$notes.Add("| Windows | NestDeck-$version-online-setup.exe<br>NestDeck-$version-win-{x64,arm64}-setup.exe | NestDeck-$version-win-{x64,arm64}.zip |")
$notes.Add("| Linux | nestdeck-$version-1.{x86_64,aarch64}.rpm<br>nestdeck_${version}_{amd64,arm64}.deb | NestDeck-$version-{x86_64,aarch64}.AppImage<br>NestDeck-$version-linux-{x64,arm64}.tar.gz |")
$notes.Add("| macOS | NestDeck-$version-osx-{x64,arm64}.dmg | NestDeck-$version-osx-{x64,arm64}.tar.gz |")
$notes.Add("| Android | NestDeck-$version-android.apk | — |")
$notes.Add("| iOS | NestDeck-$version-ios-arm64-unsigned.ipa | — |")
$notes.Add('')
$notes.Add('### Installation')
$notes.Add('')
$notes.Add('- **Windows** The online installer detects your architecture, downloads the matching ZIP, and verifies its SHA-256 digest. The offline installer includes the app. Uninstalling keeps your data.')
$notes.Add('- **Linux** Make the AppImage executable or extract the tarball and run `./nestdeck` from the extracted directory.')
$notes.Add('- **macOS** Drag `NestDeck.app` into Applications. The app uses an ad hoc signature and is not notarized by Apple.')
$notes.Add('- **Android** Install the APK on your device.')
$notes.Add('- **iOS** Sign the unsigned ARM64 IPA before installing it on your device.')
$notes.Add('')
$notes.Add('Use `SHA256SUMS.txt` to verify the downloads.')
$notes.Add('')
$notes.Add('### 安装说明')
$notes.Add('')
$notes.Add('- **Windows** 在线安装器会选择本机架构，下载同版本 ZIP 并校验 SHA-256。离线安装器内置主程序。卸载保留用户数据。')
$notes.Add('- **Linux** 为 AppImage 添加执行权限后运行，或解压 tar.gz 并进入目录执行 `./nestdeck`。')
$notes.Add('- **macOS** 将 `NestDeck.app` 拖入 Applications。当前使用 ad hoc 签名，未进行 Apple 公证。')
$notes.Add('- **Android** 在设备上安装 APK。')
$notes.Add('- **iOS** ARM64 IPA 未签名，安装前需自行签名。')
$notes.Add('')
$notes.Add('`SHA256SUMS.txt` 包含全部下载文件的校验和。')
if ($previousTag -and $env:GITHUB_REPOSITORY) {
    $notes.Add('')
    $notes.Add("[Full changelog / 完整变更](https://github.com/$env:GITHUB_REPOSITORY/compare/$previousTag...$Tag)")
}

New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$notesPath = Join-Path $OutputDirectory 'release-notes.md'
[System.IO.File]::WriteAllText($notesPath, ($notes -join "`n") + "`n", [System.Text.UTF8Encoding]::new($false))
if ($env:GITHUB_OUTPUT) {
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "version=$version" -Encoding utf8
    Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "prerelease=$($version.Contains('-').ToString().ToLowerInvariant())" -Encoding utf8
}
Write-Output "Prepared NestDeck $version release notes at $notesPath"

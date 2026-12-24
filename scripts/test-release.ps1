$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$testDirectory = Join-Path $repository "artifacts/release-tests/$([Guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Path $testDirectory -Force | Out-Null
$originalOutput = $env:GITHUB_OUTPUT
$originalRepository = $env:GITHUB_REPOSITORY

function Run-Git {
    param([Parameter(ValueFromRemainingArguments)][string[]] $Arguments)
    git @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Git test setup failed $Arguments" }
}

function Assert-Rejected {
    param([string] $Tag)
    $rejected = $false
    try { & "$PSScriptRoot/prepare-release.ps1" -Tag $Tag -OutputDirectory output }
    catch { $rejected = $true }
    if (-not $rejected) { throw "Tag $Tag was unexpectedly accepted." }
}

Push-Location $testDirectory
try {
    $env:GITHUB_OUTPUT = Join-Path $testDirectory 'github-output.txt'
    $env:GITHUB_REPOSITORY = 'NNNNolan/NestDeck'
    Run-Git init --initial-branch=master
    Run-Git config user.name 'Release tests'
    Run-Git config user.email 'release-tests@localhost'
    Run-Git commit --allow-empty -m 'feat: first release feature'
    Run-Git update-ref refs/remotes/origin/master HEAD
    Run-Git tag v1.0.0
    Run-Git tag v1.0.0-beta.1
    & "$PSScriptRoot/prepare-release.ps1" -Tag v1.0.0 -OutputDirectory output
    $notes = Get-Content -LiteralPath output/release-notes.md -Raw
    if ($notes -notmatch 'first release feature' -or -not $notes.Contains('Features and improvements / 新增与改进')) {
        throw 'The first release did not include its actual changes.'
    }
    if (-not $notes.StartsWith('# NestDeck 1.0.0') -or -not $notes.Contains('NestDeck-1.0.0-online-setup.exe')) {
        throw 'The release title or installer name does not match the product.'
    }
    if (-not $notes.Contains('## Downloads / 下载') -or -not $notes.Contains('### Installation') -or
        -not $notes.Contains('### 安装说明')) {
        throw 'The download and installation instructions must include English and Simplified Chinese.'
    }
    if ((Get-Content -LiteralPath $env:GITHUB_OUTPUT -Raw) -notmatch 'version=1.0.0') {
        throw 'The tag prefix was not removed from the version.'
    }

    Run-Git commit --allow-empty -m 'fix: corrected native startup'
    Run-Git update-ref refs/remotes/origin/master HEAD
    Run-Git tag v1.1.0
    & "$PSScriptRoot/prepare-release.ps1" -Tag v1.1.0 -OutputDirectory output
    $notes = Get-Content -LiteralPath output/release-notes.md -Raw
    if ($notes -notmatch 'corrected native startup' -or $notes -match 'first release feature' -or
        -not $notes.Contains("https://github.com/$env:GITHUB_REPOSITORY/compare/v1.0.0...v1.1.0")) {
        throw 'The incremental release notes used the wrong commit range.'
    }
    New-Item -ItemType Directory -Path changelogs -Force | Out-Null
    $curated = "## English`n`nCurated changes`n`n## 简体中文`n`n人工整理的更新内容"
    Set-Content -LiteralPath changelogs/release-notes-1.1.0.md -Value $curated -Encoding utf8
    & "$PSScriptRoot/prepare-release.ps1" -Tag v1.1.0 -OutputDirectory output
    if (-not (Get-Content -LiteralPath output/release-notes.md -Raw).Contains($curated)) {
        throw 'Curated release notes were not used.'
    }
    Assert-Rejected v1.1
    Assert-Rejected 'v1.1.0;Write-Output unsafe'
    Assert-Rejected v1.0.0
    Run-Git switch -c feature
    Run-Git commit --allow-empty -m 'feat: unreleased branch change'
    Run-Git tag v1.2.0
    Assert-Rejected v1.2.0

    New-Item -ItemType Directory -Path packages -Force | Out-Null
    Set-Content -LiteralPath packages/release-notes.md -Value 'Installation package test notes'
    $packageNames = @(
        'NestDeck-1.2.3-online-setup.exe'
        'NestDeck-1.2.3-android.apk', 'NestDeck-1.2.3-ios-arm64-unsigned.ipa'
        'NestDeck-1.2.3-win-x64.zip', 'NestDeck-1.2.3-win-x64-setup.exe'
        'NestDeck-1.2.3-win-arm64.zip', 'NestDeck-1.2.3-win-arm64-setup.exe'
        'NestDeck-1.2.3-linux-x64.tar.gz', 'NestDeck-1.2.3-linux-arm64.tar.gz'
        'nestdeck-1.2.3-1.x86_64.rpm', 'nestdeck-1.2.3-1.aarch64.rpm'
        'nestdeck_1.2.3_amd64.deb', 'nestdeck_1.2.3_arm64.deb'
        'NestDeck-1.2.3-x86_64.AppImage', 'NestDeck-1.2.3-aarch64.AppImage'
        'NestDeck-1.2.3-osx-x64.tar.gz', 'NestDeck-1.2.3-osx-arm64.tar.gz'
        'NestDeck-1.2.3-osx-x64.dmg', 'NestDeck-1.2.3-osx-arm64.dmg'
    )
    foreach ($name in $packageNames) { Set-Content -LiteralPath (Join-Path packages $name) -Value $name }
    & "$PSScriptRoot/finalize-release.ps1" -Version 1.2.3 -Directory packages
    $checksums = Get-Content -LiteralPath packages/SHA256SUMS.txt
    if ($checksums.Count -ne ($packageNames.Count + 1)) { throw 'Checksums must cover all packages and licenses.' }
    $zipHash = (Get-FileHash -LiteralPath packages/NestDeck-1.2.3-win-x64.zip -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($checksums -notcontains "$zipHash  NestDeck-1.2.3-win-x64.zip") { throw 'The package checksum is incorrect.' }
    foreach ($failure in @('missing', 'empty', 'unexpected')) {
        $zipPath = Join-Path packages 'NestDeck-1.2.3-win-x64.zip'
        if ($failure -eq 'missing') { Remove-Item -LiteralPath $zipPath }
        elseif ($failure -eq 'empty') { [IO.File]::WriteAllBytes((Join-Path $testDirectory $zipPath), [byte[]] @()) }
        else { Set-Content -LiteralPath packages/NestDeck-win-x64.exe -Value 'unexpected' }
        $rejected = $false
        try { & "$PSScriptRoot/finalize-release.ps1" -Version 1.2.3 -Directory packages }
        catch { $rejected = $true }
        if (-not $rejected) { throw "Release packages with $failure asset were unexpectedly accepted." }
        Set-Content -LiteralPath $zipPath -Value 'NestDeck-1.2.3-win-x64.zip'
    }
    Write-Output 'Release version, changelog, master tag and complete package checks passed.'
} finally {
    Pop-Location
    $env:GITHUB_OUTPUT = $originalOutput
    $env:GITHUB_REPOSITORY = $originalRepository
}

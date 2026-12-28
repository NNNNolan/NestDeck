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
    & {
        $ipa = 'NestDeck-1.2.3-ios-arm64-unsigned.ipa'
        $pending = '| iOS | IPA pending / IPA 待补充 | — |'
        $ready = "| iOS | $ipa | — |"
        $sha = git rev-parse master
        Run-Git tag v1.2.3 $sha
        New-Item -ItemType Directory -Path main,ios | Out-Null
        foreach ($name in $packageNames) {
            if ($name -ne $ipa) { Copy-Item "packages/$name" main }
        }
        Set-Content main/release-notes.md $ready
        & "$PSScriptRoot/finalize-release.ps1" -Version 1.2.3 -Directory main -PendingIos
        if ((Get-Content main/release-notes.md -Raw).Trim() -cne $pending -or
            (Get-Content main/SHA256SUMS.txt).Count -ne 19) { throw 'Invalid pending iOS release.' }
        $rejected = $false
        try { & "$PSScriptRoot/finalize-release.ps1" -Version 1.2.3 -Directory main }
        catch { $rejected = $true }
        if (-not $rejected) { throw 'A full release must include the IPA.' }

        $state = @{
            tag_name = 'v1.2.3'
            body = $pending
            assets = [Collections.ArrayList]::new()
            failSwap = $true
            uploads = 0
        }
        function Add-TestAsset($file) {
            $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
            [void]$state.assets.Add([pscustomobject]@{ id = $state.assets.Count + 1; name = $file.Name;
                size = $file.Length; state = 'uploaded'; digest = "sha256:$hash" })
        }
        foreach ($file in Get-ChildItem main -File | Where-Object Name -ne 'release-notes.md') { Add-TestAsset $file }
        function gh {
            $global:LASTEXITCODE = 0
            if ($args[1] -like '*/actions/runs/*') {
                return (@{ event = 'push'; path = '.github/workflows/release.yml'; head_branch = 'v1.2.3';
                    head_sha = $sha; head_repository = @{full_name = $env:GITHUB_REPOSITORY};
                    status = 'completed'; run_number = 33 } | ConvertTo-Json)
            }
            if ($args[1] -like '*/releases/tags/*') { return ($state | ConvertTo-Json -Depth 5) }
            if ($args[1] -eq 'upload') {
                $state.uploads++
                Add-TestAsset (Get-Item -LiteralPath $args[3])
                return
            }
            if ($args[1] -eq 'edit') { $state.body = Get-Content -LiteralPath $args[4] -Raw; return }
            if ($args[4] -match '/assets/(\d+)$') {
                $asset = $state.assets | Where-Object id -eq ([int]$Matches[1])
                if ($args[3] -eq 'DELETE') { $state.assets.Remove($asset); return }
                if ($state.failSwap -and $asset.name -eq 'SHA256SUMS.txt.next') {
                    $state.failSwap = $false
                    throw 'Simulated checksum rename failure.'
                }
                $asset.name = $args[6].Substring(5)
                return
            }
            throw "Unexpected GitHub operation $args"
        }

        & "$PSScriptRoot/release-source.ps1" -RunId 33 -ForIos
        Copy-Item "packages/$ipa" ios
        $publish = "$PSScriptRoot/publish-ios.ps1"
        $original = $state.assets[0].digest
        $state.assets[0].digest = 'sha256:' + ('0' * 64)
        try {
            & $publish -Version 1.2.3 -Commit $sha -Directory ios
            throw 'Changed desktop assets were accepted.'
        } catch {
            if ($_.Exception.Message -ne 'Main release checksum mismatch.' -or $state.uploads) { throw }
        }
        $state.assets[0].digest = $original
        try {
            & $publish -Version 1.2.3 -Commit $sha -Directory ios
            throw 'The simulated failure was ignored.'
        } catch {
            if ($_.Exception.Message -ne 'Simulated checksum rename failure.') { throw }
        }
        if ($state.assets.name -notcontains 'SHA256SUMS.txt' -or $state.body -ne $pending) {
            throw 'The failed swap did not preserve the original release.'
        }
        & "$PSScriptRoot/release-source.ps1" -RunId 33 -ForIos
        & $publish -Version 1.2.3 -Commit $sha -Directory resume
        & $publish -Version 1.2.3 -Commit $sha -Directory resume
        if ($state.uploads -ne 2 -or $state.assets.Count -ne 21 -or $state.body -cne $ready -or
            (Compare-Object $checksums (Get-Content resume/SHA256SUMS.txt.next))) {
            throw 'IPA repair or repeat publication produced an inconsistent release.'
        }
    }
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

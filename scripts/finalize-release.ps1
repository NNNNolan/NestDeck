param(
    [Parameter(Mandatory)]
    [ValidatePattern('^(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$')]
    [string] $Version,
    [string] $Directory = 'dist'
)

$ErrorActionPreference = 'Stop'
$Directory = [IO.Path]::GetFullPath($Directory, (Get-Location).Path)
$expectedNames = @(
    "Remote-$Version-online-setup.exe"
    "Remote-$Version-android.apk"
    "Remote-$Version-ios-arm64-unsigned.ipa"
)
foreach ($architecture in @('x64', 'arm64')) {
    $expectedNames += "Remote-$Version-win-$architecture.zip"
    $expectedNames += "Remote-$Version-win-$architecture-setup.exe"
    $expectedNames += "Remote-$Version-linux-$architecture.tar.gz"
    $expectedNames += "Remote-$Version-osx-$architecture.tar.gz"
    $expectedNames += "Remote-$Version-osx-$architecture.dmg"
    $rpmArchitecture = if ($architecture -eq 'x64') { 'x86_64' } else { 'aarch64' }
    $debArchitecture = if ($architecture -eq 'x64') { 'amd64' } else { 'arm64' }
    $expectedNames += "remote-$Version-1.$rpmArchitecture.rpm"
    $expectedNames += "remote_${Version}_$debArchitecture.deb"
    $expectedNames += "Remote-$Version-$rpmArchitecture.AppImage"
}
$files = @(Get-ChildItem -LiteralPath $Directory -File | Where-Object { $_.Name -notin @('release-notes.md', 'LICENSES.txt', 'SHA256SUMS.txt') })
$difference = @(Compare-Object ($expectedNames | Sort-Object) ($files.Name | Sort-Object) -CaseSensitive)
if ($difference.Count -ne 0) { throw "Release asset names do not match the complete package set: $($difference.InputObject -join ', ')." }
foreach ($file in $files) {
    if ($file.Length -eq 0) { throw "Empty release asset: $($file.Name)." }
}
$notesPath = Join-Path $Directory 'release-notes.md'
if (-not (Test-Path -LiteralPath $notesPath) -or [string]::IsNullOrWhiteSpace((Get-Content -LiteralPath $notesPath -Raw))) {
    throw 'Release notes are missing or empty.'
}
& "$PSScriptRoot/write-licenses.ps1" -OutputPath (Join-Path $Directory 'LICENSES.txt')
$assets = @($files) + @(Get-Item -LiteralPath (Join-Path $Directory 'LICENSES.txt'))
$checksums = $assets | Sort-Object Name | ForEach-Object {
    "$((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())  $($_.Name)"
}
[IO.File]::WriteAllLines((Join-Path $Directory 'SHA256SUMS.txt'), $checksums, [Text.UTF8Encoding]::new($false))
Write-Output "Verified all $($files.Count) installation and portable packages for Remote $Version."

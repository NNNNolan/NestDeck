param(
    [Parameter(Mandatory)]
    [string] $Version,
    [switch] $PendingIos
)

$expectedNames = @(
    "NestDeck-$Version-online-setup.exe"
    "NestDeck-$Version-android.apk"
)
if (-not $PendingIos) { $expectedNames += "NestDeck-$Version-ios-arm64-unsigned.ipa" }
foreach ($architecture in @('x64', 'arm64')) {
    $expectedNames += "NestDeck-$Version-win-$architecture.zip"
    $expectedNames += "NestDeck-$Version-win-$architecture-setup.exe"
    $expectedNames += "NestDeck-$Version-linux-$architecture.tar.gz"
    $expectedNames += "NestDeck-$Version-osx-$architecture.tar.gz"
    $expectedNames += "NestDeck-$Version-osx-$architecture.dmg"
    $rpmArchitecture = if ($architecture -eq 'x64') { 'x86_64' } else { 'aarch64' }
    $debArchitecture = if ($architecture -eq 'x64') { 'amd64' } else { 'arm64' }
    $expectedNames += "nestdeck-$Version-1.$rpmArchitecture.rpm"
    $expectedNames += "nestdeck_${Version}_$debArchitecture.deb"
    $expectedNames += "NestDeck-$Version-$rpmArchitecture.AppImage"
}
$expectedNames

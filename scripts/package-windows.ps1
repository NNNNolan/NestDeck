[CmdletBinding(DefaultParameterSetName = 'Offline')]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^\d+\.\d+\.\d+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$')]
    [string] $Version,

    [Parameter(Mandatory, ParameterSetName = 'Offline')]
    [ValidateSet('win-x64', 'win-arm64')]
    [string] $RuntimeIdentifier,

    [Parameter(Mandatory, ParameterSetName = 'Offline')]
    [string] $BinaryPath,

    [Parameter(Mandatory, ParameterSetName = 'Online')]
    [switch] $Online,

    [Parameter(Mandatory, ParameterSetName = 'Online')]
    [string] $PackageDirectory,

    [Parameter(Mandatory, ParameterSetName = 'Online')]
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9_.-]+$')]
    [string] $GitHubRepo,

    [Parameter(Mandatory)]
    [string] $OutputDirectory,

    [string] $IsccPath = (Join-Path $PSScriptRoot '../artifacts/tools/inno/compiler/ISCC.exe')
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Windows installers must be compiled on Windows.' }
if (-not (Test-Path -LiteralPath $IsccPath -PathType Leaf)) {
    throw "Inno Setup 6.7.4 is required. Supply its compiler with -IsccPath. Missing $IsccPath"
}
$IsccPath = (Resolve-Path -LiteralPath $IsccPath).Path
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$OutputDirectory = (Resolve-Path -LiteralPath $OutputDirectory).Path
$licensePath = Join-Path $OutputDirectory 'LICENSES.txt'
if (-not (Test-Path -LiteralPath $licensePath -PathType Leaf)) {
    throw "The shared license bundle must exist before packaging. Missing $licensePath"
}
$numericVersion = $Version.Split('-')[0]
$compilerArguments = @(
    "/DAppVersion=$Version",
    "/DNumericVersion=$numericVersion",
    "/DLicensePath=$licensePath",
    "/O$OutputDirectory"
)

if ($PSCmdlet.ParameterSetName -eq 'Offline') {
    $RuntimeIdentifier = $RuntimeIdentifier.ToLowerInvariant()
    if (-not (Test-Path -LiteralPath $BinaryPath -PathType Leaf)) { throw "Missing AOT executable $BinaryPath" }
    $BinaryPath = (Resolve-Path -LiteralPath $BinaryPath).Path
    $stream = [IO.File]::OpenRead($BinaryPath)
    try {
        $reader = [IO.BinaryReader]::new($stream)
        if ($reader.ReadUInt16() -ne 0x5A4D) { throw 'The input is not a Windows executable.' }
        $stream.Position = 0x3C
        $peOffset = $reader.ReadUInt32()
        $stream.Position = $peOffset
        if ($reader.ReadUInt32() -ne 0x00004550) { throw 'The input has no PE header.' }
        $machine = $reader.ReadUInt16()
        $expectedMachine = if ($RuntimeIdentifier -eq 'win-arm64') { 0xAA64 } else { 0x8664 }
        if ($machine -ne $expectedMachine) { throw "The executable architecture does not match $RuntimeIdentifier." }
    } finally {
        $stream.Dispose()
    }

    $binaryName = "NestDeck-$RuntimeIdentifier.exe"
    $assetName = "NestDeck-$Version-$RuntimeIdentifier"
    $zipPath = Join-Path $OutputDirectory "$assetName.zip"
    $zipStream = [IO.File]::Open($zipPath, [IO.FileMode]::Create, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    try {
        $zip = [IO.Compression.ZipArchive]::new($zipStream, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $BinaryPath, $binaryName, [IO.Compression.CompressionLevel]::Optimal)
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $licensePath, 'LICENSES.txt', [IO.Compression.CompressionLevel]::Optimal)
        } finally {
            $zip.Dispose()
        }
    } finally {
        $zipStream.Dispose()
    }
    $installerName = "$assetName-setup"
    $compilerArguments += @(
        "/DRuntimeIdentifier=$RuntimeIdentifier",
        "/DBinaryPath=$BinaryPath",
        "/DBinaryName=$binaryName"
    )
} else {
    $PackageDirectory = (Resolve-Path -LiteralPath $PackageDirectory).Path
    $compilerArguments += @('/DOnlineInstaller', "/DGitHubRepo=$GitHubRepo")
    foreach ($rid in 'win-x64', 'win-arm64') {
        $zipName = "NestDeck-$Version-$rid.zip"
        $zipPath = Join-Path $PackageDirectory $zipName
        if (-not (Test-Path -LiteralPath $zipPath -PathType Leaf)) { throw "Missing same-version portable package $zipPath" }
        $zip = [IO.Compression.ZipFile]::OpenRead($zipPath)
        try {
            $expectedEntries = @("NestDeck-$rid.exe", 'LICENSES.txt')
            if ($zip.Entries.Count -ne 2 -or @($zip.Entries | Where-Object FullName -NotIn $expectedEntries).Count -ne 0) {
                throw "Portable package $zipName must contain only NestDeck-$rid.exe and LICENSES.txt."
            }
            foreach ($entryName in $expectedEntries) {
                if ($null -eq $zip.GetEntry($entryName)) { throw "Portable package $zipName is missing $entryName." }
            }
        } finally {
            $zip.Dispose()
        }
        $architecture = $rid.Substring(4)
        $hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
        $size = (Get-Item -LiteralPath $zipPath).Length
        $compilerArguments += @("/D$($architecture)Hash=$hash", "/D$($architecture)Size=$size")
    }
    $installerName = "NestDeck-$Version-online-setup"
}

$compilerArguments += @("/F$installerName", (Join-Path $PSScriptRoot '../build/windows/NestDeck.iss'))
& $IsccPath @compilerArguments
if ($LASTEXITCODE -ne 0) { throw "Inno Setup compilation failed for $installerName." }
$installerPath = Join-Path $OutputDirectory "$installerName.exe"
if (-not (Test-Path -LiteralPath $installerPath -PathType Leaf)) { throw "Inno Setup did not produce $installerPath." }
Write-Output "Created $installerPath"

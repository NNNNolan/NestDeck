param(
    [Parameter(Mandatory)]
    [ValidateSet('win-x64', 'win-arm64', 'win-x86', 'linux-x64', 'linux-arm64', 'osx-x64', 'osx-arm64')]
    [string] $RuntimeIdentifier,
    [Parameter(Mandatory)]
    [ValidatePattern('^\d+\.\d+\.\d+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$')]
    [string] $Version
)

$ErrorActionPreference = 'Stop'
if ($IsWindows) { $env:OS = 'Windows_NT' }
$publishDirectory = "artifacts/publish/$RuntimeIdentifier"
$releaseDirectory = 'artifacts/release'
New-Item -ItemType Directory -Path $releaseDirectory -Force | Out-Null

dotnet publish src/Remote.UI/Remote.UI.csproj -c Release -r $RuntimeIdentifier `
    --self-contained true --disable-build-servers -maxcpucount:1 `
    -p:UseSharedCompilation=false -p:PublishAot=true -p:Version=$Version `
    -p:DebugType=None -p:StripSymbols=true -p:EmbedNativeLibraries=true `
    -o $publishDirectory --verbosity minimal
if ($LASTEXITCODE -ne 0) { throw "Native AOT publish failed for $RuntimeIdentifier." }

$extension = if ($IsWindows) { '.exe' } else { '' }
$binary = Join-Path $releaseDirectory "Remote-$RuntimeIdentifier$extension"
Copy-Item -LiteralPath (Join-Path $publishDirectory "Remote.UI$extension") -Destination $binary -Force
$binary = (Resolve-Path -LiteralPath $binary).Path
if (-not $IsWindows) {
    chmod +x $binary
    if ($LASTEXITCODE -ne 0) { throw 'Could not make the release file executable.' }
}
if ($IsMacOS) {
    codesign --force --sign - $binary
    if ($LASTEXITCODE -ne 0) { throw 'Could not apply the macOS ad hoc signature.' }
}

$startOptions = @{
    FilePath = $binary
    ArgumentList = '--smoke-test'
    PassThru = $true
    WorkingDirectory = Split-Path $binary -Parent
    Environment = @{ REMOTE_NATIVE_CACHE = Join-Path (Get-Location).Path "artifacts/publish/$RuntimeIdentifier-smoke-cache/$([Guid]::NewGuid().ToString('N'))" }
    RedirectStandardOutput = "artifacts/publish/$RuntimeIdentifier-smoke.log"
    RedirectStandardError = "artifacts/publish/$RuntimeIdentifier-smoke-error.log"
}
if ($IsWindows) { $startOptions.WindowStyle = 'Hidden' }
$process = Start-Process @startOptions
try {
    if (-not $process.WaitForExit(60000)) {
        $process.Kill($true)
        $process.WaitForExit()
        throw "Published AOT smoke test timed out for $RuntimeIdentifier."
    }
    Get-Content -LiteralPath $startOptions.RedirectStandardOutput
    Get-Content -LiteralPath $startOptions.RedirectStandardError
    if ($process.ExitCode -ne 0) { throw "Published AOT smoke test failed for $RuntimeIdentifier." }
} finally {
    $process.Dispose()
}
Write-Output "Verified single-file Native AOT release $binary"

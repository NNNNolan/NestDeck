param(
    [string] $OutputPath = 'artifacts/release/LICENSES.txt'
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$licensePaths = @(
    'LICENSE'
    'vendor/velashell/ssh/LICENSE'
    'vendor/velashell/ssh/NOTICE.md'
    'vendor/velashell/rdp/LICENSE'
    'vendor/velashell/rdp/THIRD-PARTY-NOTICES.txt'
    'src/Remote.UI/Assets/Import/LICENSE.1Remote.txt'
    'src/Remote.UI/Assets/Import/NOTICE.1Remote.txt'
    'src/Remote.UI/Assets/MaterialSymbols/LICENSE.txt'
)
$licenses = $licensePaths | ForEach-Object {
    "===== $_ =====`n$(Get-Content -LiteralPath (Join-Path $repository $_) -Raw)"
}
$OutputPath = [IO.Path]::GetFullPath($OutputPath, (Get-Location).Path)
New-Item -ItemType Directory -Path (Split-Path $OutputPath -Parent) -Force | Out-Null
[IO.File]::WriteAllText($OutputPath, ($licenses -join "`n"), [Text.UTF8Encoding]::new($false))
Write-Output "Prepared release licenses at $OutputPath"

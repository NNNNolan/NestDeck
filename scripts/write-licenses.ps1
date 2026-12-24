param(
    [string] $OutputPath = 'artifacts/release/LICENSES.txt'
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path $PSScriptRoot -Parent
$licensePaths = @(
    'LICENSE'
    'src/Protocols/NestDeck.Protocols.Ssh/LICENSE'
    'src/Protocols/NestDeck.Protocols.Ssh/NOTICE.md'
    'src/Protocols/NestDeck.Protocols.Rdp/LICENSE'
    'src/Protocols/NestDeck.Protocols.Rdp/THIRD-PARTY-NOTICES.txt'
    'src/Protocols/NestDeck.Protocols.Vnc/LICENSE'
    'src/NestDeck.Ssh/Assets/OhMyPosh/LICENSE.txt'
    'src/NestDeck/Assets/Import/LICENSE.1Remote.txt'
    'src/NestDeck/Assets/Import/NOTICE.1Remote.txt'
    'src/NestDeck/Assets/MaterialSymbols/LICENSE.txt'
)
$licenses = $licensePaths | ForEach-Object {
    "===== $_ =====`n$(Get-Content -LiteralPath (Join-Path $repository $_) -Raw)"
}
$OutputPath = [IO.Path]::GetFullPath($OutputPath, (Get-Location).Path)
New-Item -ItemType Directory -Path (Split-Path $OutputPath -Parent) -Force | Out-Null
[IO.File]::WriteAllText($OutputPath, ($licenses -join "`n"), [Text.UTF8Encoding]::new($false))
Write-Output "Prepared release licenses at $OutputPath"

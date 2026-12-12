$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Inno Setup requires Windows.' }

$toolDirectory = Join-Path (Split-Path $PSScriptRoot -Parent) 'artifacts/tools/inno'
$compilerDirectory = Join-Path $toolDirectory 'compiler'
$compiler = Join-Path $compilerDirectory 'ISCC.exe'
if (-not (Test-Path -LiteralPath $compiler)) {
    New-Item -ItemType Directory -Path $toolDirectory -Force | Out-Null
    $installer = Join-Path $toolDirectory 'innosetup-6.7.4.exe'
    Invoke-WebRequest -Uri 'https://github.com/jrsoftware/issrc/releases/download/is-6_7_4/innosetup-6.7.4.exe' -OutFile $installer
    $expectedHash = 'a549929319f9120716677c685535ca4671e4b937b5fdc87e2585f32d8eb30e8c'
    if ((Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash.ToLowerInvariant() -ne $expectedHash) {
        throw 'Inno Setup compiler installer checksum mismatch.'
    }
    $process = Start-Process -FilePath $installer -ArgumentList @(
        '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/CURRENTUSER', '/NOICONS',
        '/MERGETASKS="!fileassoc"', ('/DIR="' + $compilerDirectory + '"')
    ) -WindowStyle Hidden -PassThru
    try {
        if (-not $process.WaitForExit(60000)) { throw 'Inno Setup compiler installation timed out.' }
        if ($process.ExitCode -ne 0) { throw "Inno Setup compiler installation failed with $($process.ExitCode)." }
    } finally {
        $process.Dispose()
    }
}
if (-not (Test-Path -LiteralPath $compiler)) { throw 'ISCC.exe is missing after installation.' }
if ($env:GITHUB_OUTPUT) { Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "compiler=$compiler" -Encoding utf8 }
Write-Output $compiler

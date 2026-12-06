[CmdletBinding()]
param(
    [string]$OutputPath = (Join-Path $PSScriptRoot '..\third_party\telegram\tg-ws-proxy-v1.12.0\TgWsProxy_console.exe')
)

$ErrorActionPreference = 'Stop'
$tag = 'v1.12.0'
$commit = '3fc8b9ee984fc36f52d59b2323735dc8d681864d'
$workRoot = Join-Path $env:TEMP ('krot-tg-ws-proxy-' + [Guid]::NewGuid().ToString('N'))
$sourceRoot = Join-Path $workRoot 'source'
$venvRoot = Join-Path $workRoot 'venv'
$distRoot = Join-Path $workRoot 'dist'
$buildRoot = Join-Path $workRoot 'build'
$entryPoint = Join-Path $workRoot 'tg_ws_proxy_console.py'

New-Item -ItemType Directory -Path $workRoot | Out-Null
git clone --branch $tag --depth 1 https://github.com/Flowseal/tg-ws-proxy.git $sourceRoot
if ($LASTEXITCODE -ne 0) {
    throw "Could not clone tg-ws-proxy $tag."
}

$actualCommit = (git -C $sourceRoot rev-parse HEAD).Trim()
if ($actualCommit -ne $commit) {
    throw "Unexpected tg-ws-proxy commit: $actualCommit"
}

python -m venv $venvRoot
$python = Join-Path $venvRoot 'Scripts\python.exe'
& $python -m pip install --disable-pip-version-check `
    pyinstaller==6.16.0 `
    cryptography==46.0.5 `
    certifi==2025.10.5 `
    psutil==7.0.0 `
    'httpx[http2]==0.28.1' `
    h2==4.4.1
if ($LASTEXITCODE -ne 0) {
    throw 'Could not install pinned TG WS Proxy build dependencies.'
}

# The upstream console entry point now imports sibling modules as a package.
@'
from proxy.tg_ws_proxy import main

if __name__ == "__main__":
    main()
'@ | Set-Content -LiteralPath $entryPoint -Encoding utf8

& $python -m PyInstaller `
    --noconfirm `
    --clean `
    --onefile `
    --console `
    --name TgWsProxy_console `
    --paths $sourceRoot `
    --collect-data certifi `
    --recursive-copy-metadata httpx `
    --recursive-copy-metadata h2 `
    --exclude-module PIL `
    --exclude-module tkinter `
    --exclude-module customtkinter `
    --exclude-module pystray `
    --exclude-module pyperclip `
    --distpath $distRoot `
    --workpath $buildRoot `
    --specpath $buildRoot `
    $entryPoint
if ($LASTEXITCODE -ne 0) {
    throw 'PyInstaller failed to build TG WS Proxy.'
}

$outputDirectory = Split-Path -Parent $OutputPath
New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $distRoot 'TgWsProxy_console.exe') -Destination $OutputPath -Force
$hash = (Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "TG WS Proxy: $OutputPath"
Write-Host "SHA-256: $hash"

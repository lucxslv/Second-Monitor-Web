<#
.SYNOPSIS
    Compila e empacota o SecondMonitor.Agent para distribuição no Windows x64.
.DESCRIPTION
    Compila o projeto C# SecondMonitor.Agent em modo Release para win-x64,
    copia a interface Web estática (web-client), os scripts de driver IDD
    e gera a pasta completa pronta para uso em dist/SecondMonitor-Windows-x64.
#>
[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [string]$OutputDir = "",
    [switch]$SelfContained = $false
)

$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path "$PSScriptRoot\..").Path
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $targetDist = [System.IO.Path]::Combine($repoRoot, "dist", "SecondMonitor-Windows-x64")
} else {
    $targetDist = [System.IO.Path]::GetFullPath($OutputDir)
}

$projectPath = "$repoRoot\windows-agent\SecondMonitor.Agent\SecondMonitor.Agent.csproj"

if (Test-Path $targetDist) {
    Write-Host "[1/5] Limpando diretório de distribuição anterior: $targetDist" -ForegroundColor Yellow
    Remove-Item -Path $targetDist -Recurse -Force
}
New-Item -ItemType Directory -Path $targetDist -Force | Out-Null

$dotnetCmd = if ($env:DOTNET_ROOT -and (Test-Path "$env:DOTNET_ROOT\dotnet.exe")) {
    "$env:DOTNET_ROOT\dotnet.exe"
} elseif (Test-Path "$env:USERPROFILE\.dotnet\dotnet.exe") {
    "$env:USERPROFILE\.dotnet\dotnet.exe"
} else {
    "dotnet"
}

$selfContainedArg = if ($SelfContained) { "true" } else { "false" }
& $dotnetCmd publish $projectPath -c $Configuration -r win-x64 --self-contained $selfContainedArg -o $targetDist
if ($LASTEXITCODE -ne 0) {
    throw "Falha na compilação do SecondMonitor.Agent com código de saída $LASTEXITCODE."
}

Write-Host "[3/5] Copiando arquivos estáticos do cliente web (web-client)..." -ForegroundColor Yellow
$webClientDist = "$targetDist\web-client"
New-Item -ItemType Directory -Path "$webClientDist\public" -Force | Out-Null
New-Item -ItemType Directory -Path "$webClientDist\src" -Force | Out-Null

Copy-Item -Path "$repoRoot\web-client\public\*" -Destination "$webClientDist\public" -Recurse -Force
Copy-Item -Path "$repoRoot\web-client\src\*" -Destination "$webClientDist\src" -Recurse -Force

Write-Host "[4/5] Copiando scripts de driver e configuração..." -ForegroundColor Yellow
$vddDist = "$targetDist\virtual-display"
New-Item -ItemType Directory -Path $vddDist -Force | Out-Null
Copy-Item -Path "$repoRoot\virtual-display\*" -Destination $vddDist -Recurse -Force

if (Test-Path "$PSScriptRoot\setup.ps1") {
    Copy-Item -Path "$PSScriptRoot\setup.ps1" -Destination "$targetDist\setup.ps1" -Force
}

if (Test-Path "$repoRoot\docs\MANUAL_USUARIO.md") {
    Copy-Item -Path "$repoRoot\docs\MANUAL_USUARIO.md" -Destination "$targetDist\MANUAL_USUARIO.md" -Force
}

$runBatContent = @"
@echo off
title Second Monitor Agent
cd /d "%~dp0"
if not defined DOTNET_ROOT (
    if exist "%USERPROFILE%\.dotnet\dotnet.exe" set "DOTNET_ROOT=%USERPROFILE%\.dotnet"
)
if defined DOTNET_ROOT set "PATH=%DOTNET_ROOT%;%PATH%"
echo ===================================================
echo   Iniciando Second Monitor Agent (Windows x64)...
echo ===================================================
SecondMonitor.Agent.exe
pause
"@
Set-Content -Path "$targetDist\run-agent.bat" -Value $runBatContent -Encoding ASCII

Write-Host "[5/5] Publicação concluída com sucesso!" -ForegroundColor Green
Write-Host "Diretório pronto para distribuição em: $targetDist" -ForegroundColor Green
Write-Host "==========================================================" -ForegroundColor Cyan

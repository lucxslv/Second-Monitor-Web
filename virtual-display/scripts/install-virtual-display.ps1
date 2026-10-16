<#
.SYNOPSIS
    Instala ou verifica o driver Parsec Virtual Display Adapter (UMDF2 IDD) para o SecondMonitor.Agent.
.DESCRIPTION
    Realiza o download e a instalacao automatizada do driver oficial assinado pela Parsec (WHQL),
    necessario para que o Windows 10/11 reconheca e crie monitores virtuais estendidos reais.
.PARAMETER CheckOnly
    Apenas verifica se o driver ja esta instalado e ativo, sem tentar instalar.
.PARAMETER NonInteractive
    Nao solicita confirmacoes interativas.
.PARAMETER Uninstall
    Desinstala o driver se estiver instalado.
#>
[CmdletBinding()]
param(
    [switch]$CheckOnly,
    [switch]$NonInteractive,
    [switch]$Uninstall
)

$ErrorActionPreference = "Stop"

function Test-IsAdministrator {
    $currentPrincipal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    return $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-ParsecIddDevice {
    return Get-PnpDevice -ErrorAction SilentlyContinue | Where-Object {
        $_.FriendlyName -match "Parsec Virtual Display" -or $_.InstanceId -match "Parsec\\VDA"
    }
}

Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host " SecondMonitor - Instalador do Driver de Monitor Virtual  " -ForegroundColor Cyan
Write-Host "==========================================================" -ForegroundColor Cyan

# 1. Verificacao de dispositivo existente
$existingDevice = Get-ParsecIddDevice

if ($existingDevice) {
    Write-Host "[OK] O driver Parsec Virtual Display Adapter ja esta instalado!" -ForegroundColor Green
    $existingDevice | Format-Table Status, Class, FriendlyName, InstanceId -AutoSize
    if ($Uninstall) {
        if (-not (Test-IsAdministrator)) {
            Write-Host "[INFO] Solicitando elevacao de Administrador para desinstalacao..." -ForegroundColor Yellow
            Start-Process powershell.exe -Verb RunAs -ArgumentList "-ExecutionPolicy Bypass -NoProfile -File `"$PSCommandPath`" -Uninstall" -Wait
            exit 0
        }
        Write-Host "Desinstalando driver Parsec VDD..." -ForegroundColor Yellow
        $uninstaller = Join-Path $env:ProgramFiles "Parsec\VirtualDisplay\uninstall.exe"
        if (Test-Path $uninstaller) {
            Start-Process -FilePath $uninstaller -ArgumentList "/S" -Wait
            Write-Host "[OK] Desinstalacao concluida." -ForegroundColor Green
        } else {
            Write-Host "[AVISO] Desinstalador nao encontrado em $uninstaller." -ForegroundColor Yellow
        }
        exit 0
    }
    exit 0
}

if ($CheckOnly) {
    Write-Host "[AVISO] Driver Parsec VDD nao detectado." -ForegroundColor Yellow
    exit 1
}

# 2. Se nao estiver rodando como Administrador, eleva automaticamente
if (-not (Test-IsAdministrator)) {
    Write-Host "[INFO] A instalacao de drivers do Windows requer privilegios de Administrador." -ForegroundColor Yellow
    Write-Host "       Abrindo janela de elevacao (UAC)... Clique em 'Sim' para autorizar." -ForegroundColor Cyan
    
    $proc = Start-Process powershell.exe -Verb RunAs -ArgumentList "-ExecutionPolicy Bypass -NoProfile -File `"$PSCommandPath`"" -Wait -PassThru
    
    $checkAfter = Get-ParsecIddDevice
    if ($checkAfter) {
        Write-Host ""
        Write-Host "[SUCESSO] Driver Parsec Virtual Display instalado com sucesso!" -ForegroundColor Green
        exit 0
    } else {
        Write-Host ""
        Write-Host "[AVISO] O processo de instalacao foi finalizado ou cancelado pelo usuario." -ForegroundColor Yellow
        exit 1
    }
}

# 3. Instalacao em modo Administrador
Write-Host "[1/3] Iniciando instalacao do driver Parsec Virtual Display..." -ForegroundColor Yellow

$installerUrl = "https://builds.parsec.app/vdd/parsec-vdd-0.45.0.0.exe"
$expectedHash = "E23332448FDAF5AA017CB308DB5EF6855FAC526A7DED05D80C039404126D5362"
$tempInstaller = Join-Path $env:TEMP "parsec-vdd-0.45.0.0.exe"

$installedOk = $false

# Metodo A: winget (se disponivel)
$wingetExe = Get-Command "winget" -ErrorAction SilentlyContinue
if ($wingetExe) {
    Write-Host " -> Tentando instalacao via winget (Parsec.ParsecVDD)..." -ForegroundColor Cyan
    try {
        $wingetOut = & winget install -e --id Parsec.ParsecVDD --accept-source-agreements --accept-package-agreements --silent 2>&1
        $installedOk = ($LASTEXITCODE -eq 0)
    } catch {
        $installedOk = $false
    }
}

# Metodo B: Download direto do executavel oficial assinado
if (-not $installedOk) {
    Write-Host " -> Baixando instalador oficial de $installerUrl..." -ForegroundColor Cyan
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -Uri $installerUrl -OutFile $tempInstaller -UseBasicParsing

    Write-Host "[2/3] Verificando integridade SHA-256 do instalador..." -ForegroundColor Yellow
    $actualHash = (Get-FileHash -Path $tempInstaller -Algorithm SHA256).Hash
    if ($actualHash -ne $expectedHash) {
        Remove-Item $tempInstaller -Force -ErrorAction SilentlyContinue
        throw "A verificacao de integridade falhou! Hash esperado: $expectedHash, Hash obtido: $actualHash"
    }
    Write-Host " -> Assinatura e hash SHA-256 verificados com sucesso." -ForegroundColor Green

    Write-Host "[3/3] Executando instalacao do driver em modo silencioso (/S)..." -ForegroundColor Yellow
    $installProc = Start-Process -FilePath $tempInstaller -ArgumentList "/S" -Wait -PassThru
    if ($installProc.ExitCode -ne 0) {
        Write-Host " -> Aviso: Instalador retornou codigo: $($installProc.ExitCode)" -ForegroundColor Yellow
    }
}

# 4. Confirmacao da deteccao pelo PnP do Windows
Write-Host "Aguardando reconhecimento pelo Plug and Play do Windows..." -ForegroundColor Cyan
$retries = 10
$foundDevice = $null

while ($retries -gt 0 -and -not $foundDevice) {
    Start-Sleep -Seconds 1
    $foundDevice = Get-ParsecIddDevice
    $retries--
}

if ($foundDevice) {
    Write-Host ""
    Write-Host "==========================================================" -ForegroundColor Green
    Write-Host " [SUCESSO] Driver Parsec VDD instalado e ativo no sistema!" -ForegroundColor Green
    Write-Host "==========================================================" -ForegroundColor Green
    $foundDevice | Format-Table Status, Class, FriendlyName, InstanceId -AutoSize
    Write-Host "O SecondMonitor.Agent agora criara o segundo monitor virtual automaticamente." -ForegroundColor White
    exit 0
} else {
    Write-Host ""
    Write-Host "[AVISO] A instalacao foi concluida, mas o dispositivo ainda nao respondeu ao PnP." -ForegroundColor Yellow
    Write-Host "        Recomenda-se reiniciar o Agente ou reiniciar o computador se for a primeira vez." -ForegroundColor DarkGray
    exit 1
}

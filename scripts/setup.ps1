<#
.SYNOPSIS
    Configuração guiada e instalação inicial do SecondMonitor.Agent no Windows 11.
.DESCRIPTION
    Configura regra de firewall na porta 5000, habilita inicialização automática,
    instala driver de monitor virtual estendido e cria atalho na Área de Trabalho.
#>
[CmdletBinding()]
param(
    [switch]$NonInteractive = $false,
    [switch]$EnableAutoStart = $true,
    [switch]$ConfigureFirewall = $true,
    [switch]$InstallDriver = $true,
    [int]$Port = 5000
)

$ErrorActionPreference = "Continue"

Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host " Configuração Inicial do SecondMonitor.Agent" -ForegroundColor Cyan
Write-Host " Segundo Monitor Virtual via Navegador para Chromebook" -ForegroundColor Cyan
Write-Host "==========================================================" -ForegroundColor Cyan

$currentPrincipal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
$isAdmin = $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)

$baseDir = $PSScriptRoot
$exePath = Join-Path $baseDir "SecondMonitor.Agent.exe"
if (-not (Test-Path $exePath)) {
    # Procura na pasta de compilação ou na pasta pai
    $devExe = Join-Path $baseDir "..\windows-agent\SecondMonitor.Agent\bin\Debug\net8.0-windows\SecondMonitor.Agent.exe"
    if (Test-Path $devExe) {
        $exePath = (Resolve-Path $devExe).Path
    }
}

# 1. Regra de Firewall do Windows
if ($ConfigureFirewall) {
    Write-Host "`n[1/4] Verificando Regra de Firewall do Windows..." -ForegroundColor Yellow
    $ruleCheck = netsh advfirewall firewall show rule name="SecondMonitorAgent" 2>&1
    if ($ruleCheck -match "SecondMonitorAgent") {
        Write-Host " -> Regra de firewall 'SecondMonitorAgent' já está configurada." -ForegroundColor Green
    } else {
        if ($isAdmin) {
            Write-Host " -> Adicionando regra de entrada para porta TCP $Port..." -ForegroundColor Cyan
            netsh advfirewall firewall add rule name="SecondMonitorAgent" dir=in action=allow protocol=TCP localport=$Port | Out-Null
            Write-Host " -> Regra de firewall adicionada com sucesso!" -ForegroundColor Green
        } else {
            Write-Host " -> AVISO: É necessário executar como Administrador para adicionar a regra de Firewall." -ForegroundColor Yellow
            Write-Host "    Comando manual: netsh advfirewall firewall add rule name=`"SecondMonitorAgent`" dir=in action=allow protocol=TCP localport=$Port" -ForegroundColor DarkGray
        }
    }
}

# 2. Inicialização Automática no Windows (Auto-Start HKCU)
if ($EnableAutoStart -and (Test-Path $exePath)) {
    Write-Host "`n[2/4] Configurando Inicialização Automática no Windows..." -ForegroundColor Yellow
    try {
        & $exePath --autostart enable
    } catch {
        Write-Host " -> Falha ao invocar CLI de autostart: $_" -ForegroundColor Red
    }
}

# 3. Verificação do Driver de Monitor Virtual (Parsec VDD)
if ($InstallDriver) {
    Write-Host "`n[3/4] Verificando Driver de Monitor Virtual (IDD)..." -ForegroundColor Yellow
    $vddScript = Join-Path $baseDir "virtual-display\scripts\install-virtual-display.ps1"
    if (-not (Test-Path $vddScript)) {
        $vddScript = Join-Path $baseDir "..\virtual-display\scripts\install-virtual-display.ps1"
    }

    if (Test-Path $vddScript) {
        if ($isAdmin) {
            Write-Host " -> Executando instalador do driver virtual..." -ForegroundColor Cyan
            & powershell.exe -ExecutionPolicy Bypass -File $vddScript
        } else {
            Write-Host " -> Para instalar o driver virtual, execute '$vddScript' como Administrador." -ForegroundColor Yellow
        }
    } else {
        Write-Host " -> Script de driver não encontrado neste diretório (operação em modo espelho disponível)." -ForegroundColor DarkGray
    }
}

# 4. Criação de Atalho na Área de Trabalho
Write-Host "`n[4/4] Criando Atalho na Área de Trabalho..." -ForegroundColor Yellow
if (Test-Path $exePath) {
    try {
        $desktopPath = [Environment]::GetFolderPath([Environment+SpecialFolder]::Desktop)
        $shortcutPath = Join-Path $desktopPath "Second Monitor Agent.lnk"
        $wshShell = New-Object -ComObject WScript.Shell
        $shortcut = $wshShell.CreateShortcut($shortcutPath)
        $shortcut.TargetPath = $exePath
        $shortcut.WorkingDirectory = [System.IO.Path]::GetDirectoryName($exePath)
        $shortcut.Description = "Iniciar Second Monitor Agent"
        $shortcut.Save()
        Write-Host " -> Atalho criado com sucesso em: $shortcutPath" -ForegroundColor Green
    } catch {
        Write-Host " -> Não foi possível criar atalho na Área de Trabalho: $_" -ForegroundColor DarkGray
    }
}

# Diagnóstico Final
if (Test-Path $exePath) {
    Write-Host "`n[Diagnóstico de Pré-Voo]" -ForegroundColor Cyan
    & $exePath --check-setup
}

Write-Host "`n==========================================================" -ForegroundColor Green
Write-Host " Configuração concluída! Abra o navegador no seu Chromebook" -ForegroundColor Green
Write-Host " e acesse a URL indicada pelo Agente." -ForegroundColor Green
Write-Host "==========================================================" -ForegroundColor Green

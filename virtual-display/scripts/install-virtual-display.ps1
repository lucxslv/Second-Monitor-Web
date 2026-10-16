<#
.SYNOPSIS
    Verifica ou auxilia no provisionamento de um driver Indirect Display Driver (IDD) para o SecondMonitor.Agent.
.DESCRIPTION
    O SecondMonitor.Agent suporta dois backends IDD:
      1. Parsec Virtual Display Adapter (GUID {00b41627-04c4-429e-a26e-0265cf50c8fa}) — driver UMDF2 assinado
      2. SecondMonitor Custom IDD (Named Pipe \\.\pipe\SecondMonitorIddControl) — código-fonte em virtual-display/driver/
#>
[CmdletBinding()]
param(
    [switch]$CheckOnly
)

$ErrorActionPreference = "Stop"

Write-Host "==========================================================" -ForegroundColor Cyan
Write-Host " SecondMonitor — Diagnóstico e Provisionamento IDD (M3/M4)" -ForegroundColor Cyan
Write-Host "==========================================================" -ForegroundColor Cyan

$parsecDevices = Get-PnpDevice -ErrorAction SilentlyContinue | Where-Object {
    $_.FriendlyName -match "Parsec Virtual Display" -or $_.InstanceId -match "Parsec\\VDA"
}

$customIddDevices = Get-PnpDevice -ErrorAction SilentlyContinue | Where-Object {
    $_.FriendlyName -match "SecondMonitor Virtual Display"
}

if ($parsecDevices) {
    Write-Host "[OK] Parsec Virtual Display Adapter detectado:" -ForegroundColor Green
    $parsecDevices | Format-Table Status, Class, FriendlyName, InstanceId -AutoSize
    exit 0
}

if ($customIddDevices) {
    Write-Host "[OK] SecondMonitor Custom IDD detectado:" -ForegroundColor Green
    $customIddDevices | Format-Table Status, Class, FriendlyName, InstanceId -AutoSize
    exit 0
}

Write-Host "[AVISO] Nenhum driver IDD (Parsec VDD ou SecondMonitor Custom IDD) foi encontrado ativo no sistema." -ForegroundColor Yellow
Write-Host "Enquanto nenhum driver IDD estiver instalado, o SecondMonitor.Agent operará automaticamente em modo de fallback seguro (capturando o monitor físico selecionado)." -ForegroundColor Gray

if ($CheckOnly) {
    exit 0
}

Write-Host ""
Write-Host "Para habilitar a criação de Monitor Virtual Estendido real no Windows 10/11:" -ForegroundColor White
Write-Host "  Opção A (Recomendada - Driver WHQL Assinado):" -ForegroundColor Green
Write-Host "    Instale o pacote Parsec Virtual Display Driver (vdd) v0.45+."
Write-Host "  Opção B (Driver Próprio UMDF2 em virtual-display/driver/):" -ForegroundColor Green
Write-Host "    1. Habilite Test Signing (bcdedit /set testsigning on) em ambiente de desenvolvimento."
Write-Host "    2. Compile virtual-display/driver/ com WDK + Visual Studio 2022."
Write-Host "    3. Instale via: pnputil /add-driver SecondMonitorIdd.inf /install"

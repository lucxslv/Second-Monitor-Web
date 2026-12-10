<#
.SYNOPSIS
    Pipeline automatizado do Second Monitor: agente .NET + sidecars + app Tauri + instalador Windows.
.DESCRIPTION
    1. Publica o SecondMonitor.Agent (.NET 8, Release, win-x64) direto em desktop-host/src-tauri/sidecars
    2. Copia o web-client (o proprio agente serve a interface estaticamente)
    3. Copia os scripts/driver de tela virtual (virtual-display)
    4. Copia (ou baixa) o cloudflared.exe para o tunel remoto zero-config
    5. Executa o Tauri Build (alvos nsis/msi)
    6. Valida o pacote e publica em dist/installer/SecondMonitor-Setup.exe
.PARAMETER Configuration
    Configuracao do build .NET (padrao: Release).
.PARAMETER Targets
    Alvos do bundler: nsis, msi ou nsis,msi (padrao).
.PARAMETER FrameworkDependent
    Publica o agente dependente do .NET 8 Runtime (menor instalador).
    Padrao: self-contained (funciona em qualquer Windows 10/11 x64).
.EXAMPLE
    powershell -ExecutionPolicy Bypass -File scripts\build-installer.ps1
#>
[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [ValidateSet("nsis", "msi", "nsis,msi", "all")]
    [string]$Targets = "nsis,msi",
    [switch]$FrameworkDependent = $false
)

$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path "$PSScriptRoot\..").Path
$desktopHost = Join-Path $repoRoot "desktop-host"
$srcTauri = Join-Path $desktopHost "src-tauri"
$sidecars = Join-Path $srcTauri "sidecars"
$projectPath = Join-Path $repoRoot "windows-agent\SecondMonitor.Agent\SecondMonitor.Agent.csproj"

function Write-Etapa([string]$Texto) {
    Write-Host "`n==> $Texto" -ForegroundColor Cyan
}

function Resolve-Dotnet {
    if ($env:DOTNET_ROOT -and (Test-Path (Join-Path $env:DOTNET_ROOT "dotnet.exe"))) {
        return (Join-Path $env:DOTNET_ROOT "dotnet.exe")
    }
    if (Test-Path (Join-Path $env:USERPROFILE ".dotnet\dotnet.exe")) {
        return (Join-Path $env:USERPROFILE ".dotnet\dotnet.exe")
    }
    if (Get-Command dotnet -ErrorAction SilentlyContinue) {
        return "dotnet"
    }
    throw "dotnet (.NET 8 SDK) nao encontrado. Instale o .NET 8 SDK ou defina `$env:DOTNET_ROOT."
}

# ---------------------------------------------------------------------------
Write-Etapa "[1/6] Limpando sidecars anteriores"
# ---------------------------------------------------------------------------
if (Test-Path $sidecars) {
    # remove o conteudo, mas preserva o README.md de documentacao do staging
    Get-ChildItem $sidecars | Where-Object { $_.Name -ne "README.md" } | Remove-Item -Recurse -Force
} else {
    New-Item -ItemType Directory -Path $sidecars -Force | Out-Null
}

# ---------------------------------------------------------------------------
Write-Etapa "[2/6] Publicando o SecondMonitor.Agent ($Configuration win-x64)"
# ---------------------------------------------------------------------------
$dotnet = Resolve-Dotnet
$selfContained = if ($FrameworkDependent) { "false" } else { "true" }
Write-Host "dotnet: $dotnet | self-contained: $selfContained"

& $dotnet publish $projectPath -c $Configuration -r win-x64 --self-contained $selfContained -o $sidecars
if ($LASTEXITCODE -ne 0) {
    throw "Falha na publicacao do SecondMonitor.Agent (codigo $LASTEXITCODE)."
}

# ---------------------------------------------------------------------------
Write-Etapa "[3/6] Copiando web-client (interface servida pelo agente)"
# ---------------------------------------------------------------------------
$webDist = Join-Path $sidecars "web-client"
New-Item -ItemType Directory -Path (Join-Path $webDist "public") -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $webDist "src") -Force | Out-Null
Copy-Item (Join-Path $repoRoot "web-client\public\*") (Join-Path $webDist "public") -Recurse -Force
Copy-Item (Join-Path $repoRoot "web-client\src\*") (Join-Path $webDist "src") -Recurse -Force

# ---------------------------------------------------------------------------
Write-Etapa "[4/6] Copiando driver de tela virtual (virtual-display)"
# ---------------------------------------------------------------------------
$vddDist = Join-Path $sidecars "virtual-display"
New-Item -ItemType Directory -Path $vddDist -Force | Out-Null
Copy-Item (Join-Path $repoRoot "virtual-display\*") $vddDist -Recurse -Force

# ---------------------------------------------------------------------------
Write-Etapa "[4b/6] Provisionando cloudflared.exe (tunel remoto)"
# ---------------------------------------------------------------------------
$cloudflaredDest = Join-Path $sidecars "cloudflared.exe"
$cloudflaredFonte = $null
if (Test-Path "C:\Program Files (x86)\cloudflared\cloudflared.exe") {
    $cloudflaredFonte = "C:\Program Files (x86)\cloudflared\cloudflared.exe"
} elseif (Get-Command cloudflared -ErrorAction SilentlyContinue) {
    $cloudflaredFonte = (Get-Command cloudflared).Source
}
if ($cloudflaredFonte) {
    Copy-Item $cloudflaredFonte $cloudflaredDest -Force
    Write-Host "cloudflared copiado de: $cloudflaredFonte"
} else {
    Write-Warning "cloudflared nao encontrado localmente - baixando do GitHub releases..."
    try {
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        Invoke-WebRequest `
            -Uri "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe" `
            -OutFile $cloudflaredDest -UseBasicParsing
        Write-Host "cloudflared baixado com sucesso."
    } catch {
        Write-Warning "Nao foi possivel baixar o cloudflared ($($_.Exception.Message))."
        Write-Warning "O app tambem procura cloudflared no PATH e em Program Files (x86) em tempo de execucao."
    }
}

# ---------------------------------------------------------------------------
Write-Etapa "[5/6] Tauri Build (targets: $Targets)"
# ---------------------------------------------------------------------------
# O repositorio fica dentro do OneDrive: o driver de sincronizacao trava a copia
# do WebView2Loader.dll para <target> com "os error 32". Compilar com o target
# fora da pasta sincronizada elimina o problema (e acelera o build).
if (-not $env:CARGO_TARGET_DIR) {
    $env:CARGO_TARGET_DIR = Join-Path $env:LOCALAPPDATA "SecondMonitor-tauri-target"
}
Write-Host "CARGO_TARGET_DIR: $env:CARGO_TARGET_DIR"

$tauriArgs = @("build", "--bundles", $Targets)

# Toolchain do Rust. O alvo padrao (MSVC) precisa do componente C++ do Visual
# Studio (link.exe). Sem ele, compila com o toolchain GNU (MSYS2/MinGW), que
# gera o mesmo painel. Nunca reaproveita um binario de build anterior: foi
# assim que um instalador saiu com o painel antigo depois do redesenho.
$rustTarget = $null
$vswhere = Join-Path ${env:ProgramFiles(x86)} "Microsoft Visual Studio\Installer\vswhere.exe"
$temMsvc = (Test-Path $vswhere) -and
    [bool](& $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath)
if (-not $temMsvc) {
    $mingwBin = if ($env:MINGW_BIN) { $env:MINGW_BIN } else { "C:\msys64\mingw64\bin" }
    $temGnu = (Test-Path (Join-Path $mingwBin "gcc.exe")) -and (Test-Path (Join-Path $mingwBin "dlltool.exe")) -and
        ((& rustup toolchain list 2>$null) -match "stable-x86_64-pc-windows-gnu")
    if (-not $temGnu) {
        throw ("Sem compilador para o painel: instale o componente C++ do Visual Studio Build Tools, " +
            "ou o MSYS2 (mingw-w64-x86_64-toolchain em $mingwBin) com 'rustup toolchain install stable-x86_64-pc-windows-gnu'.")
    }
    $rustTarget = "x86_64-pc-windows-gnu"
    $env:PATH = "$mingwBin;$env:PATH"
    $env:RUSTUP_TOOLCHAIN = "stable-x86_64-pc-windows-gnu"
    $tauriArgs += @("--target", $rustTarget)
    Write-Host "Visual Studio C++ ausente: compilando com o toolchain GNU ($mingwBin)" -ForegroundColor Yellow
}

$tauriCmd = $null
if (Get-Command tauri -ErrorAction SilentlyContinue) {
    $tauriCmd = "tauri"
} elseif (Get-Command cargo-tauri -ErrorAction SilentlyContinue) {
    $tauriCmd = "cargo"
    $tauriArgs = @("tauri") + $tauriArgs
} else {
    $tauriCmd = "npx"
    $tauriArgs = @("-y", "@tauri-apps/cli@2") + $tauriArgs
}
Write-Host "CLI: $tauriCmd $($tauriArgs -join ' ')"

$inicioBuild = Get-Date
Push-Location $srcTauri
try {
    & $tauriCmd @tauriArgs
    if ($LASTEXITCODE -ne 0) {
        throw "Tauri Build falhou (codigo $LASTEXITCODE)."
    }
} finally {
    Pop-Location
}

# ---------------------------------------------------------------------------
Write-Etapa "[6/6] Validando e publicando o instalador em dist/installer"
# ---------------------------------------------------------------------------
$targetDir = $env:CARGO_TARGET_DIR
if (-not $targetDir) { $targetDir = Join-Path $srcTauri "target" }
$releaseDir = if ($rustTarget) { Join-Path $targetDir "$rustTarget\release" } else { Join-Path $targetDir "release" }
$bundleDir = Join-Path $releaseDir "bundle"
$outDir = Join-Path $repoRoot "dist\installer"

# O painel e os instaladores TEM de ser desta execucao (painel antigo nunca mais).
$painel = Get-Item (Join-Path $releaseDir "second-monitor-desktop-host.exe") -ErrorAction SilentlyContinue
if (-not $painel -or $painel.LastWriteTime -lt $inicioBuild) {
    throw "O painel em $releaseDir nao foi compilado nesta execucao; abortando para nao publicar uma versao antiga."
}
New-Item -ItemType Directory -Path $outDir -Force | Out-Null

$setupExe = $null
if (Test-Path (Join-Path $bundleDir "nsis")) {
    $setupExe = Get-ChildItem (Join-Path $bundleDir "nsis") -Filter "*-setup.exe" | Select-Object -First 1
}
$setupMsi = $null
if (Test-Path (Join-Path $bundleDir "msi")) {
    $setupMsi = Get-ChildItem (Join-Path $bundleDir "msi") -Filter "*.msi" | Select-Object -First 1
}

if (-not $setupExe -and -not $setupMsi) {
    throw "Nenhum instalador gerado em $bundleDir (nsis/msi)."
}
foreach ($pacote in @($setupExe, $setupMsi) | Where-Object { $_ }) {
    if ($pacote.LastWriteTime -lt $inicioBuild) {
        throw "$($pacote.Name) e de um build anterior; abortando para nao publicar uma versao antiga."
    }
}

if ($setupExe) {
    $destino = Join-Path $outDir "SecondMonitor-Setup.exe"
    Copy-Item $setupExe.FullName $destino -Force
    $tamanho = (Get-Item $destino).Length
    if ($tamanho -lt 1MB) {
        throw "Instalador suspeito: apenas $([math]::Round($tamanho/1KB,1)) KB."
    }
    $versao = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($destino)
    Write-Host ""
    Write-Host "Instalador : $destino" -ForegroundColor Green
    Write-Host ("Tamanho   : {0:N1} MB" -f ($tamanho / 1MB)) -ForegroundColor Green
    Write-Host "Versao    : $($versao.ProductVersion)  |  Produto: $($versao.ProductName)" -ForegroundColor Green
}
if ($setupMsi) {
    $destinoMsi = Join-Path $outDir "SecondMonitor-Setup.msi"
    Copy-Item $setupMsi.FullName $destinoMsi -Force
    Write-Host "MSI        : $destinoMsi ($([math]::Round((Get-Item $destinoMsi).Length/1MB,1)) MB)" -ForegroundColor Green
}

Write-Host ""
Write-Host "Sidecars empacotados:" -ForegroundColor Cyan
Get-ChildItem $sidecars | ForEach-Object {
    Write-Host ("  - {0}" -f $_.Name)
}
Write-Host ""
Write-Host "Concluido: instalador pronto em dist\installer\" -ForegroundColor Green

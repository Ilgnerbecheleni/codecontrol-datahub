<#
.SYNOPSIS
    Instala (ou atualiza) o CodeControl DataHub a partir do pacote ZIP.

.DESCRIPTION
    - Copia a interface e o serviço para "C:\Program Files\CodeControl\DataHub" (ou -InstallDir).
    - Instala o serviço do Windows (início automático, reinício em falha) ou, se ele já existe, para,
      atualiza os arquivos e inicia de novo.
    - Cria atalhos no Menu Iniciar e na Área de Trabalho pública.
    - Nunca apaga dados: cadastro, histórico e logs ficam em %ProgramData%\CodeControl\DataHub.
    Requer PowerShell como Administrador (o Instalar.cmd do pacote já pede a elevação).

.EXAMPLE
    .\scripts\install.ps1
#>
[CmdletBinding()]
param(
    [string] $InstallDir = (Join-Path $env:ProgramFiles "CodeControl\DataHub"),

    [string] $DataDir = (Join-Path $env:ProgramData "CodeControl\DataHub"),

    [string] $ServiceName = "CodeControlDataHub",

    [switch] $NoService
)

$ErrorActionPreference = "Stop"

# O Windows marca o serviço como parado um pouco antes de o processo terminar; até lá os .dll ficam travados.
function Wait-ServiceProcessExit([int] $TimeoutSeconds = 60) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while (Get-Process -Name "CodeControl.DataHub.Service" -ErrorAction SilentlyContinue) {
        if ((Get-Date) -gt $deadline) { throw "O processo do serviço não terminou em $TimeoutSeconds s. Tente de novo em instantes." }
        Start-Sleep -Milliseconds 500
    }
}

# Remove uma pasta do programa, tentando de novo por alguns segundos se um arquivo ainda estiver em uso.
function Remove-ProgramFolder([string] $Path) {
    for ($attempt = 1; Test-Path $Path; $attempt++) {
        try { Remove-Item -Recurse -Force $Path; return }
        catch {
            if ($attempt -ge 10) { throw }
            Start-Sleep -Seconds 1
        }
    }
}

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Execute este script em um PowerShell aberto como Administrador (ou use Instalar.cmd)."
}

$package = Split-Path -Parent $PSScriptRoot
$sourceApp = Join-Path $package "app"
$sourceService = Join-Path $package "service"
foreach ($required in $sourceApp, $sourceService) {
    if (-not (Test-Path (Join-Path $required "*.exe"))) { throw "Pacote incompleto: '$required' não encontrado. Extraia o ZIP inteiro antes de instalar." }
}

$appExe = Join-Path $InstallDir "app\CodeControl.DataHub.exe"
$serviceExe = Join-Path $InstallDir "service\CodeControl.DataHub.Service.exe"

# A interface aberta trava os arquivos: pede para fechar em vez de matar o processo (nada é perdido no serviço).
$running = Get-Process -Name "CodeControl.DataHub" -ErrorAction SilentlyContinue
if ($running) {
    throw "Feche o CodeControl DataHub (interface) antes de instalar ou atualizar. A aquisição no serviço continua enquanto isso."
}

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($service -and $service.Status -ne "Stopped") {
    Write-Host "Parando o serviço para atualizar os arquivos..."
    Stop-Service -Name $ServiceName -Force
    $service.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(60))
    Wait-ServiceProcessExit
}

# Atualização: cópia do cadastro antes de trocar a versão (a migração do banco roda na primeira execução da
# versão nova). Com o serviço parado, config.db e o WAL estão consistentes. Nada é apagado.
$configDir = Join-Path $DataDir "config"
if (Test-Path (Join-Path $configDir "config.db")) {
    $backupDir = Join-Path $DataDir ("backups\antes-da-atualizacao-" + (Get-Date -Format "yyyyMMdd-HHmmss"))
    New-Item -ItemType Directory -Force -Path $backupDir | Out-Null
    Get-ChildItem -Path $configDir -File | Where-Object { $_.Name -like "config.db*" -or $_.Name -like "*.cclic" } | Copy-Item -Destination $backupDir
    Write-Host "Cópia do cadastro antes da atualização: $backupDir"
}

Write-Host "Copiando arquivos para $InstallDir ..."
New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
foreach ($pair in @(@($sourceApp, "app"), @($sourceService, "service"))) {
    $target = Join-Path $InstallDir $pair[1]
    # Substitui só os binários do programa; os dados ficam em $DataDir e não são tocados.
    Remove-ProgramFolder $target
    Copy-Item -Recurse -Force $pair[0] $target
}
Copy-Item -Force (Join-Path $PSScriptRoot "*.ps1") (New-Item -ItemType Directory -Force -Path (Join-Path $InstallDir "scripts"))
# Arquivos vindos de um ZIP baixado carregam a marca "da Internet"; o pacote é o mesmo gerado pelo CI.
Get-ChildItem -Recurse -File $InstallDir | Unblock-File

if (-not $NoService) {
    if ($service) {
        Start-Service -Name $ServiceName
        (Get-Service -Name $ServiceName).WaitForStatus("Running", [TimeSpan]::FromSeconds(30))
        Write-Host "Serviço '$ServiceName' atualizado e em execução."
    }
    else {
        & (Join-Path $PSScriptRoot "install-service.ps1") -ExePath $serviceExe -DataDir $DataDir -ServiceName $ServiceName
    }
}

# Atalhos (Menu Iniciar de todos os usuários e Área de Trabalho pública).
$shell = New-Object -ComObject WScript.Shell
$startMenu = Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\CodeControl"
New-Item -ItemType Directory -Force -Path $startMenu | Out-Null
foreach ($link in (Join-Path $startMenu "CodeControl DataHub.lnk"), (Join-Path $env:PUBLIC "Desktop\CodeControl DataHub.lnk")) {
    $shortcut = $shell.CreateShortcut($link)
    $shortcut.TargetPath = $appExe
    $shortcut.WorkingDirectory = Split-Path -Parent $appExe
    $shortcut.Description = "CodeControl DataHub"
    $shortcut.Save()
}

Write-Host ""
Write-Host "CodeControl DataHub instalado."
Write-Host "  Programa: $InstallDir"
Write-Host "  Dados:    $DataDir"
Write-Host "  Abra pelo atalho 'CodeControl DataHub' na Área de Trabalho ou no Menu Iniciar."

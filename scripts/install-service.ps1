<#
.SYNOPSIS
    Instala o CodeControl DataHub como serviço do Windows.

.DESCRIPTION
    - Cria a pasta de dados (padrão: C:\ProgramData\CodeControl\DataHub) e concede a "Usuários"
      permissão de modificação, para que a interface (rodando como usuário comum) e o serviço
      (rodando como LocalSystem) compartilhem o mesmo cadastro SQLite.
    - Registra o serviço com início automático e reinício automático em caso de falha.
    - Inicia o serviço e aguarda o estado "Running".
    Nunca apaga dados existentes. Requer PowerShell como Administrador.

.EXAMPLE
    .\scripts\install-service.ps1 -ExePath "C:\Program Files\CodeControl\DataHub\service\CodeControl.DataHub.Service.exe"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $ExePath,

    [string] $DataDir = (Join-Path $env:ProgramData "CodeControl\DataHub"),

    [string] $PipeName = "",

    [string] $ServiceName = "CodeControlDataHub"
)

$ErrorActionPreference = "Stop"

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Execute este script em um PowerShell aberto como Administrador."
}

$ExePath = (Resolve-Path $ExePath).Path
if (Get-Service -Name $ServiceName -ErrorAction SilentlyContinue) {
    throw "O serviço '$ServiceName' já existe. Rode scripts\uninstall-service.ps1 antes de reinstalar."
}

# Pasta de dados compartilhada. S-1-5-32-545 = BUILTIN\Usuários (independe do idioma do Windows).
New-Item -ItemType Directory -Force -Path $DataDir | Out-Null
& icacls.exe $DataDir /grant "*S-1-5-32-545:(OI)(CI)M" /T /Q | Out-Null
if ($LASTEXITCODE -ne 0) { throw "icacls falhou ($LASTEXITCODE) ao ajustar as permissões de '$DataDir'." }

$arguments = "--data-dir `"$DataDir`""
if ($PipeName) { $arguments += " --pipe-name `"$PipeName`"" }
$binPath = "`"$ExePath`" $arguments"

& sc.exe create $ServiceName binPath= $binPath start= auto DisplayName= "CodeControl DataHub" | Out-Host
if ($LASTEXITCODE -ne 0) { throw "sc.exe create falhou ($LASTEXITCODE)." }
& sc.exe description $ServiceName "Motor de aquisição do CodeControl DataHub: lê os dispositivos e atende a interface por Named Pipes." | Out-Null
# Reinicia após 5 s nas três primeiras falhas; zera a contagem depois de 1 dia sem falhas.
& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/5000/restart/5000 | Out-Null

Start-Service -Name $ServiceName
(Get-Service -Name $ServiceName).WaitForStatus("Running", [TimeSpan]::FromSeconds(30))
Write-Host "Serviço '$ServiceName' instalado e em execução. Dados em: $DataDir"

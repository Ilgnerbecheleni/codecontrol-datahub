<#
.SYNOPSIS
    Para e remove o serviço do Windows do CodeControl DataHub.

.DESCRIPTION
    Remove apenas o registro do serviço. A pasta de dados (cadastro, histórico e logs)
    é preservada. Requer PowerShell como Administrador.
#>
[CmdletBinding()]
param(
    [string] $ServiceName = "CodeControlDataHub"
)

$ErrorActionPreference = "Stop"

$service = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $service) {
    Write-Host "O serviço '$ServiceName' não está instalado."
    exit 0
}

if ($service.Status -ne "Stopped") {
    Stop-Service -Name $ServiceName -Force
    $service.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(30))
}

& sc.exe delete $ServiceName | Out-Host
if ($LASTEXITCODE -ne 0) { throw "sc.exe delete falhou ($LASTEXITCODE)." }
Write-Host "Serviço '$ServiceName' removido. Os dados foram preservados."

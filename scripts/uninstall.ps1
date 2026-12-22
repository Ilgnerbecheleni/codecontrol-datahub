<#
.SYNOPSIS
    Remove o CodeControl DataHub (serviço, programa e atalhos).

.DESCRIPTION
    Os dados (cadastro, histórico, buffer e logs em %ProgramData%\CodeControl\DataHub) são preservados.
    Para apagá-los, remova essa pasta manualmente depois de conferir que não precisa mais dela.
    Requer PowerShell como Administrador.
#>
[CmdletBinding()]
param(
    [string] $InstallDir = (Join-Path $env:ProgramFiles "CodeControl\DataHub"),

    [string] $ServiceName = "CodeControlDataHub"
)

$ErrorActionPreference = "Stop"

$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Execute este script em um PowerShell aberto como Administrador (ou use Desinstalar.cmd)."
}

if (Get-Process -Name "CodeControl.DataHub" -ErrorAction SilentlyContinue) {
    throw "Feche o CodeControl DataHub (interface) antes de desinstalar."
}

& (Join-Path $PSScriptRoot "uninstall-service.ps1") -ServiceName $ServiceName

Remove-Item -Force -ErrorAction SilentlyContinue (Join-Path $env:PUBLIC "Desktop\CodeControl DataHub.lnk")
Remove-Item -Recurse -Force -ErrorAction SilentlyContinue (Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\CodeControl")

# O script pode estar rodando de dentro de $InstallDir\scripts: remove app e service, e a pasta se ficar vazia.
foreach ($part in "app", "service") {
    $path = Join-Path $InstallDir $part
    if (Test-Path $path) { Remove-Item -Recurse -Force $path }
}

Write-Host "CodeControl DataHub removido. Os dados em $(Join-Path $env:ProgramData 'CodeControl\DataHub') foram preservados."

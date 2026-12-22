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
    throw "Execute este script em um PowerShell aberto como Administrador (ou use Desinstalar.cmd)."
}

if (Get-Process -Name "CodeControl.DataHub" -ErrorAction SilentlyContinue) {
    throw "Feche o CodeControl DataHub (interface) antes de desinstalar."
}

& (Join-Path $PSScriptRoot "uninstall-service.ps1") -ServiceName $ServiceName
Wait-ServiceProcessExit

Remove-Item -Force -ErrorAction SilentlyContinue (Join-Path $env:PUBLIC "Desktop\CodeControl DataHub.lnk")
Remove-Item -Recurse -Force -ErrorAction SilentlyContinue (Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\CodeControl")

# O script pode estar rodando de dentro de $InstallDir\scripts: remove app e service, e a pasta se ficar vazia.
foreach ($part in "app", "service") {
    $path = Join-Path $InstallDir $part
    Remove-ProgramFolder $path
}

Write-Host "CodeControl DataHub removido. Os dados em $(Join-Path $env:ProgramData 'CodeControl\DataHub') foram preservados."

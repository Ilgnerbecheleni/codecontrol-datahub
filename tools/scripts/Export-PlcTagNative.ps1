# Grava a biblioteca nativa da libplctag (plctag.dll / libplctag.so) ao lado do executável publicado.
# A libplctag.NET traz essas bibliotecas embutidas como recurso e as extrairia na primeira execução, o que
# falha quando o programa está em "Arquivos de Programas" sem permissão de escrita. Usado pelo CI ao gerar o pacote.
param(
    [Parameter(Mandatory)] [string] $PublishDir,
    [string] $Runtime = "win_x64"
)

$ErrorActionPreference = "Stop"
$assemblyPath = Join-Path $PublishDir "libplctag.NativeImport.dll"
if (-not (Test-Path $assemblyPath)) { throw "libplctag.NativeImport.dll não encontrada em $PublishDir" }

$fileName = if ($Runtime -like "win_*") { "plctag.dll" } else { "libplctag.so" }
$resource = "libplctag.NativeImport.runtime.$Runtime.$fileName"
$bytes = [System.IO.File]::ReadAllBytes($assemblyPath)
$assembly = [System.Reflection.Assembly]::Load($bytes)
$stream = $assembly.GetManifestResourceStream($resource)
if ($null -eq $stream) { throw "Recurso $resource não encontrado. Recursos: $($assembly.GetManifestResourceNames() -join ', ')" }
$target = Join-Path $PublishDir $fileName
$file = [System.IO.File]::Create($target)
try { $stream.CopyTo($file) } finally { $file.Dispose(); $stream.Dispose() }
Write-Host "Biblioteca nativa: $target ($((Get-Item $target).Length) bytes)"

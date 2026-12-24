#Requires -RunAsAdministrator
param(
    [string]$ServiceName = "ArcaVaultService"
)

$ErrorActionPreference = "Stop"

$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if (-not $svc) {
    Write-Host "El servicio '$ServiceName' no está instalado." -ForegroundColor Yellow
    exit 0
}

if ($svc.Status -ne "Stopped") {
    Write-Host "Deteniendo '$ServiceName'..." -ForegroundColor Cyan
    Stop-Service -Name $ServiceName -Force
}

Write-Host "Eliminando servicio '$ServiceName'..." -ForegroundColor Cyan
sc.exe delete $ServiceName | Out-Null
Write-Host "Servicio '$ServiceName' eliminado correctamente. Los archivos del baúl no fueron borrados." -ForegroundColor Green

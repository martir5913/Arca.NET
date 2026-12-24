#Requires -RunAsAdministrator
param(
    [string]$ExecutablePath = (Join-Path $PSScriptRoot "..\Arca.Service.exe"),
    [string]$VaultDirectory = "$env:ProgramData\Arca",
    [string]$ServiceName = "ArcaVaultService"
)

$ErrorActionPreference = "Stop"

$resolvedExe = (Resolve-Path $ExecutablePath).Path
if (-not (Test-Path $resolvedExe)) {
    throw "No se encontró Arca.Service.exe en: $ExecutablePath"
}

Write-Host "[1/4] Preparando directorio de datos seguro: $VaultDirectory" -ForegroundColor Cyan
New-Item -ItemType Directory -Path $VaultDirectory -Force | Out-Null

# Aplicar ACL estricta (SYSTEM + Administradores)
$acl = Get-Acl $VaultDirectory
$acl.SetAccessRuleProtection($true, $false)
$systemRule = New-Object System.Security.AccessControl.FileSystemAccessRule("NT AUTHORITY\SYSTEM", "FullControl", "ContainerInherit,ObjectInherit", "None", "Allow")
$adminRule  = New-Object System.Security.AccessControl.FileSystemAccessRule("BUILTIN\Administrators", "FullControl", "ContainerInherit,ObjectInherit", "None", "Allow")
$acl.SetAccessRule($systemRule)
$acl.SetAccessRule($adminRule)
Set-Acl -Path $VaultDirectory -AclObject $acl

Write-Host "[2/4] Registrando servicio de Windows '$ServiceName'..." -ForegroundColor Cyan
$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    if ($existing.Status -ne "Stopped") { Stop-Service -Name $ServiceName -Force }
    sc.exe delete $ServiceName | Out-Null
    Start-Sleep -Seconds 2
}

$binPath = "`"$resolvedExe`" --Arca:VaultDirectory=`"$VaultDirectory`""
sc.exe create $ServiceName binPath= $binPath start= auto DisplayName= "Arca.NET Vault Service" | Out-Null
sc.exe description $ServiceName "Servicio 24/7 de Arca.NET para servir secretos locales a IIS, aplicaciones web, escritorio y microservicios via Windows Named Pipes." | Out-Null

Write-Host "[3/4] Configurando recuperación automática ante fallos..." -ForegroundColor Cyan
sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/15000/restart/30000 | Out-Null

Write-Host "[4/4] Iniciando servicio '$ServiceName'..." -ForegroundColor Cyan
Start-Service -Name $ServiceName

Write-Host ""
Write-Host "ArcaVaultService instalado e iniciado correctamente." -ForegroundColor Green
Write-Host "Recuerda abrir Arca.NET Desktop -> Ajustes -> pestaña 'Servicio (24/7)' para habilitar Auto-Unseal DPAPI sobre '$VaultDirectory\vault.vlt'." -ForegroundColor Yellow

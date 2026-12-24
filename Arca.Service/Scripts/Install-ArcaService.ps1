#Requires -RunAsAdministrator
param(
    [string]$ExecutablePath = (Join-Path $PSScriptRoot "..\Arca.Service.exe"),
    [string]$VaultDirectory = "$env:ProgramData\Arca",
    [string]$ServiceName = "ArcaVaultService",
    [ValidateSet("auto", "delayed-auto", "demand")]
    [string]$StartupMode = "auto"
)

$ErrorActionPreference = "Stop"

$resolvedExe = (Resolve-Path $ExecutablePath).Path
if (-not (Test-Path $resolvedExe)) {
    throw "No se encontró Arca.Service.exe en: $ExecutablePath"
}

Write-Host "[1/4] Preparando directorio de datos: $VaultDirectory" -ForegroundColor Cyan
New-Item -ItemType Directory -Path $VaultDirectory -Force | Out-Null

# Aplicar ACL estricta solo si se trata de la carpeta compartida ProgramData (no alterar perfiles de usuario)
$programDataRoot = [Environment]::GetFolderPath("CommonApplicationData")
if ($VaultDirectory.StartsWith($programDataRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
    $acl = Get-Acl $VaultDirectory
    $acl.SetAccessRuleProtection($true, $false)
    $systemRule = New-Object System.Security.AccessControl.FileSystemAccessRule("NT AUTHORITY\SYSTEM", "FullControl", "ContainerInherit,ObjectInherit", "None", "Allow")
    $adminRule  = New-Object System.Security.AccessControl.FileSystemAccessRule("BUILTIN\Administrators", "FullControl", "ContainerInherit,ObjectInherit", "None", "Allow")
    $acl.SetAccessRule($systemRule)
    $acl.SetAccessRule($adminRule)
    Set-Acl -Path $VaultDirectory -AclObject $acl
}

Write-Host "[2/4] Registrando servicio de Windows '$ServiceName'..." -ForegroundColor Cyan
$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    if ($existing.Status -ne "Stopped") { Stop-Service -Name $ServiceName -Force }
    & sc.exe delete $ServiceName | Out-Null
    Start-Sleep -Seconds 2
}

$startupType = if ($StartupMode -eq "demand") { "Manual" } else { "Automatic" }
$binaryPathName = "`"$resolvedExe`" --Arca:VaultDirectory=`"$VaultDirectory`""

New-Service `
    -Name $ServiceName `
    -BinaryPathName $binaryPathName `
    -DisplayName "Arca.NET Vault Service" `
    -Description "Servicio 24/7 de Arca.NET para servir secretos locales a IIS, aplicaciones web, escritorio y microservicios via Windows Named Pipes." `
    -StartupType $startupType | Out-Null

if ($StartupMode -eq "delayed-auto") {
    & sc.exe config $ServiceName start= delayed-auto | Out-Null
}

Write-Host "[3/4] Configurando recuperación automática ante fallos..." -ForegroundColor Cyan
& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/15000/restart/30000 | Out-Null

Write-Host "[4/4] Iniciando servicio '$ServiceName'..." -ForegroundColor Cyan
Start-Service -Name $ServiceName

Write-Host ""
Write-Host "ArcaVaultService instalado e iniciado correctamente." -ForegroundColor Green
Write-Host "Recuerda abrir Arca.NET Desktop -> Ajustes -> pestaña 'Servicio (24/7)' para habilitar Auto-Unseal DPAPI sobre '$VaultDirectory\vault.vlt'." -ForegroundColor Yellow

param(
    [string]$Version = "",
    [switch]$SkipTests,
    [switch]$SkipInstaller
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot

# 1. Leer versión desde Directory.Build.props si no se pasó por parámetro
if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$props = Get-Content (Join-Path $root "Directory.Build.props")
    $Version = $props.Project.PropertyGroup.ArcaVersion
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    throw "No se pudo determinar la versión desde Directory.Build.props."
}

Write-Host "==================================================" -ForegroundColor Cyan
Write-Host "  Publicación Unificada Arca.NET Suite v$Version" -ForegroundColor Cyan
Write-Host "==================================================" -ForegroundColor Cyan

# 2. Ejecutar suite de pruebas de seguridad y SDK antes de publicar
if (-not $SkipTests) {
    Write-Host "`n[1/5] Ejecutando pruebas automatizadas..." -ForegroundColor Yellow
    dotnet test (Join-Path $root "Arca.Security.Tests\Arca.Security.Tests.csproj") -c Release
    if ($LASTEXITCODE -ne 0) { throw "Las pruebas automatizadas fallaron. Publicación cancelada." }
}

$publishRoot = Join-Path $root "publish"
$appOut      = Join-Path $publishRoot "Arca.NET-v$Version"
$svcOut      = Join-Path $publishRoot "Arca.Service-v$Version"
$nugetOut    = Join-Path $publishRoot "NuGet"

# 3. Publicar Arca.NET Desktop (win-x64, sin símbolos PDB en salida)
Write-Host "`n[2/5] Publicando Arca.NET Desktop v$Version -> $appOut" -ForegroundColor Yellow
dotnet publish (Join-Path $root "Arca.NET\Arca.NET.csproj") `
    -c Release -r win-x64 --self-contained false `
    -p:ArcaVersion=$Version -p:DebugType=None -p:DebugSymbols=false `
    -o $appOut
if ($LASTEXITCODE -ne 0) { throw "Error publicando Arca.NET." }

# 4. Publicar Arca.Service Windows Service 24/7 (win-x64, sin PDB)
Write-Host "`n[3/5] Publicando Arca.Service v$Version -> $svcOut" -ForegroundColor Yellow
dotnet publish (Join-Path $root "Arca.Service\Arca.Service.csproj") `
    -c Release -r win-x64 --self-contained false `
    -p:ArcaVersion=$Version -p:DebugType=None -p:DebugSymbols=false `
    -o $svcOut
if ($LASTEXITCODE -ne 0) { throw "Error publicando Arca.Service." }

# 5. Empaquetar Arca.SDK (net10.0 + net48)
Write-Host "`n[4/5] Empaquetando Arca.SDK v$Version -> $nugetOut" -ForegroundColor Yellow
New-Item -ItemType Directory -Path $nugetOut -Force | Out-Null
dotnet pack (Join-Path $root "Arca.SDK\Arca.SDK.csproj") `
    -c Release -p:ArcaVersion=$Version `
    -o $nugetOut
if ($LASTEXITCODE -ne 0) { throw "Error empaquetando Arca.SDK." }

# 6. Compilar instalador Inno Setup si ISCC.exe está disponible
if (-not $SkipInstaller) {
    $isccCandidates = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles}\Inno Setup 6\ISCC.exe",
        (Get-Command ISCC.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source)
    ) | Where-Object { $_ -and (Test-Path $_) }

    $iscc = $isccCandidates | Select-Object -First 1
    if ($iscc) {
        Write-Host "`n[5/5] Generando instalador Arca.NET_Setup_v$Version.exe..." -ForegroundColor Yellow
        & $iscc "/DMyAppVersion=$Version" (Join-Path $root "Arca.NET\Arca.NET.iss")
        if ($LASTEXITCODE -ne 0) { throw "Error compilando instalador Inno Setup." }
    }
    else {
        Write-Host "`n[5/5] Inno Setup (ISCC.exe) no encontrado; omitiendo generación de instalador." -ForegroundColor DarkYellow
    }
}

Write-Host "`nPublicación v$Version completada con éxito." -ForegroundColor Green
Write-Host " - Desktop : $appOut"
Write-Host " - Service : $svcOut"
Write-Host " - NuGet   : $nugetOut\Arca.SDK.$Version.nupkg"

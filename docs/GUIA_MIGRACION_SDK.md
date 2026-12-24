# Guía de Migración e Implementación: Arca.SDK v1.4.0

Esta guía proporciona las instrucciones paso a paso para actualizar proyectos .NET que utilizaban versiones anteriores de `Arca.SDK` (`v1.0.x` o `v1.3.x`) hacia **Arca.SDK v1.4.0**, incorporando el **protocolo binario `ARC2`**, compatibilidad nativa con el **Servicio de Windows 24/7 (`Arca.Service`)**, protección anti *Pipe Squatting* y manejo completo de errores tipados.

---

## 1. ¿Por qué actualizar a Arca.SDK v1.4.0?

- **Protocolo binario `ARC2` (v2) con retrocompatibilidad v1:** Admite secretos con `|`, saltos de línea, JSON y certificados PEM de hasta 2 MB sin truncamiento, manteniendo *fallback* automático si se conecta a un servidor Arca.NET antiguo (≤ v1.3.2).
- **Soporte nativo para Servicio Windows 24/7 (`Arca.Service`):** Prioriza automáticamente el pipe oficial `arca-vault-service` sin necesidad de mantener abierta la app WPF ni sesiones RDP en servidores productivos.
- **Seguridad reforzada en transporte y autorización:** Validación del SID propietario del pipe (`ValidatePipeOwner = true`), envío de identidad real Windows/IIS (`TokenImpersonationLevel.Identification`) para auditoría y vinculación por `IIS APPPOOL\*`.
- **Recuperación exacta de carpetas (`GetFolderSecretsAsync`):** Un solo viaje de memoria en protocolo v2, sin depender de `CanList` y sin colisiones por subcadena.
- **Captación precisa de errores:** Incorpora `ArcaAuthenticationException` (diferenciándola de `ArcaAccessDeniedException` y `ArcaSecretNotFoundException`).

---

## 2. Paso 1: Actualizar el Paquete NuGet

### Opción A: Mediante .NET CLI
```powershell
dotnet add package Arca.SDK --version 1.4.0
```

### Opción B: Editando el archivo `.csproj`
```xml
<ItemGroup>
  <PackageReference Include="Arca.SDK" Version="1.4.0" />
</ItemGroup>
```

> **Sin breaking changes:** Las firmas de `IArcaClient`, `AddArcaClient` y `ArcaSimpleClient` son 100% compatibles con código escrito para `v1.3.x`.

---

## 3. Paso 2: Configuración en Arca.NET / Arca.Service

1. **En Desarrollo Local:** Abre `Arca.NET` e ingresa tu contraseña maestra.
2. **En Producción (IIS / Servidores 24/7):**
   - En **Arca.NET → Ajustes → `🚀 Servicio (24/7)`**, activa **Auto-Unseal DPAPI** e instala **ArcaVaultService**.
   - En **Ajustes → `🔐 Seguridad e IPC`**, verifica que `IIS_IUSRS` esté habilitado y agrega cuentas personalizadas si algún AppPool no usa `ApplicationPoolIdentity`.
3. **Generar la API Key del proyecto:**
   - En **API Keys**, asigna un nombre (ej. `PortalWeb-Prod`), selecciona la carpeta del proyecto (ej. `PortalWeb`) y, opcionalmente, vincula la cuenta Windows/IIS (`IIS APPPOOL\PortalWeb`).
   - Recuerda que el servidor opera en modo **Fail-Closed** (siempre exige API Key activa).

---

## 4. Paso 3: Implementación en Código C#

### Caso 1: ASP.NET Core / IIS (`.NET 10` / `.NET 8` / `.NET 6`)

#### A. Registro en `Program.cs`
```csharp
using Arca.SDK;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddArcaClient(options =>
{
    options.ApiKey = builder.Configuration["Arca:ApiKey"]
                     ?? Environment.GetEnvironmentVariable("ARCA_API_KEY");
    options.Timeout = TimeSpan.FromSeconds(5);
    options.PreferWindowsService = true;  // Prioriza ArcaVaultService (24/7)
    options.ValidatePipeOwner = true;     // Verifica el propietario del pipe (anti Pipe Squatting)

    // Opcional solo si consumes desde una sesión Desktop específica en lugar del Servicio 24/7:
    // options.TargetUser = "usuario_windows_servidor";
    // options.AllowPipeAutoDiscovery = false;
});

var app = builder.Build();
```

#### B. Consumo en Servicios / Controladores con Captación Completa de Errores
```csharp
using Arca.SDK;

public class FacturacionService
{
    private readonly IArcaClient _arca;
    private readonly ILogger<FacturacionService> _logger;

    public FacturacionService(IArcaClient arca, ILogger<FacturacionService> logger)
    {
        _arca = arca;
        _logger = logger;
    }

    public async Task IniciarProcesoAsync()
    {
        try
        {
            // Forma 1: Secreto puntual con prefijo de carpeta
            string sqlConnection = await _arca.GetSecretValueAsync("PortalWeb:ConnectionStrings:Sql");

            // Forma 2: Carpeta completa en 1 viaje (stripFolderPrefix = true por defecto)
            Dictionary<string, string> config = await _arca.GetFolderSecretsAsync("PortalWeb");
            string jwtKey = config["JwtSettings:SecretKey"];

            _logger.LogInformation("Secretos obtenidos correctamente desde Arca.NET.");
        }
        catch (ArcaAuthenticationException ex)
        {
            _logger.LogError(ex, "API Key inválida, revocada o bloqueada por rate limiting.");
            throw;
        }
        catch (ArcaAccessDeniedException ex)
        {
            _logger.LogError(ex, "Sin permisos para '{Resource}' ({Operation}). Revisa alcance de carpeta y AllowedWindowsUsers.",
                ex.Resource, ex.Operation);
            throw;
        }
        catch (ArcaSecretNotFoundException ex)
        {
            _logger.LogError(ex, "El secreto '{SecretKey}' no existe en el baúl.", ex.Key);
            throw;
        }
        catch (ArcaException ex)
        {
            _logger.LogError(ex, "Arca.Service / Arca.NET no está disponible o falló la validación IPC.");
            throw;
        }
    }
}
```

---

### Caso 2: Consolas, Microservicios o Apps de Escritorio (`.NET 10` / `.NET Framework 4.8`)

```csharp
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Arca.SDK;
using Arca.SDK.Clients;

class Program
{
    static async Task Main(string[] args)
    {
        string apiKey = Environment.GetEnvironmentVariable("ARCA_API_KEY")
                        ?? throw new InvalidOperationException("Define ARCA_API_KEY.");

        using var client = new ArcaSimpleClient(apiKey: apiKey);

        if (!await client.IsAvailableAsync())
        {
            Console.WriteLine("Arca no está activo/desbloqueado o la API Key no es válida.");
            return;
        }

        // Lectura puntual con manejo de errores sin excepciones
        SecretResult sqlResult = await client.GetSecretAsync("PortalWeb:ConnectionStrings:Sql");
        if (sqlResult.Success)
        {
            Console.WriteLine("[OK] Cadena de conexión cargada.");
        }
        else if (sqlResult.IsAuthenticationFailed)
        {
            Console.WriteLine($"[401] Error de autenticación: {sqlResult.Error}");
        }
        else if (sqlResult.IsAccessDenied)
        {
            Console.WriteLine($"[403] Acceso denegado: {sqlResult.Error}");
        }
        else
        {
            Console.WriteLine($"[404/Error] {sqlResult.Error}");
        }

        // Lectura de carpeta completa con manejo de excepciones
        try
        {
            Dictionary<string, string> carpeta = await client.GetFolderSecretsAsync("PortalWeb");
            Console.WriteLine($"Secretos cargados de PortalWeb: {carpeta.Count}");
        }
        catch (ArcaAuthenticationException ex)
        {
            Console.WriteLine($"Error de autenticación: {ex.Message}");
        }
        catch (ArcaAccessDeniedException ex)
        {
            Console.WriteLine($"Sin permisos para la carpeta: {ex.Message}");
        }
        catch (ArcaException ex)
        {
            Console.WriteLine($"Error IPC: {ex.Message}");
        }
    }
}
```

---

## 5. Tabla de Comparación de Versiones

| Característica | v1.0.x | v1.3.x | v1.4.0 |
|---|---|---|---|
| **Transporte** | gRPC daemon | Named Pipes v1 (`\|`, máx 4 KB) | Named Pipes **v2 (`ARC2`, máx 2 MB)** + fallback v1 |
| **Servicio 24/7 sin RDP** | No | No (requería app WPF abierta) | **Sí (`Arca.Service` + DPAPI Auto-Unseal)** |
| **Anti *Pipe Squatting*** | No | No | **Sí (`ValidatePipeOwner = true`)** |
| **Carpeta completa** | No | `N+1` viajes vía `LIST` (`Contains`) | **1 viaje exacto (`GETFOLDER`)**, sin requerir `CanList` |
| **Vinculación Windows/IIS** | No | No | **Sí (`AllowedWindowsUsers` + `ClientIdentity` en auditoría)** |
| **Errores de autenticación** | Genérica | `ArcaSecretNotFoundException` | **`ArcaAuthenticationException` + `IsAuthenticationFailed`** |

---

## 6. Lista de Verificación de Despliegue

1. [ ] Actualizar el paquete a `Arca.SDK` **`1.4.0`** (o mantener `1.3.x` durante la transición gracias a la compatibilidad dual v1/v2).
2. [ ] Asegurar que `ArcaVaultService` (en producción) o `Arca.NET` Desktop (en desarrollo) estén activos y desbloqueados.
3. [ ] Configurar una **API Key restringida por carpeta** y un **Application Pool dedicado por sitio IIS**, vinculando opcionalmente `AllowedWindowsUsers`.
4. [ ] Verificar que `using Arca.SDK;` sea el namespace usado para todas las excepciones tipadas (`ArcaAuthenticationException`, `ArcaAccessDeniedException`, `ArcaSecretNotFoundException`, `ArcaException`).

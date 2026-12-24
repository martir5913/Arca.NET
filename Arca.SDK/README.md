# Arca.SDK (v1.4.0)

**Arca.SDK** es el cliente oficial y de alto rendimiento para interactuar con **Arca.NET Vault** (tanto con **Arca.Service 24/7** como con **Arca.NET Desktop**). Recupera secretos y configuraciones confidenciales en aplicaciones web (IIS), microservicios, Worker Services y apps de escritorio en tiempo real a través de Windows Named Pipes con latencia inferior a **1 milisegundo**.

---

## Características del SDK v1.4.0

- **Latencia Ultra-Baja (< 1 ms):** Comunicación local en memoria vía Windows Named Pipes sin sobrecarga HTTP/TLS ni puertos abiertos.
- **Protocolo Binario `ARC2` (v2) + Retrocompatibilidad Automática v1:** Soporta valores con `|`, saltos de línea, JSON y certificados PEM hasta 2 MB, con *fallback* transparente si se conecta a servidores Arca.NET anteriores (≤ v1.3.2).
- **Soporte Nativo para Servicio Windows 24/7 (`Arca.Service`):** Prioriza automáticamente el pipe oficial `arca-vault-service` (`PreferWindowsService = true`), incluso haciendo *fallback* desde configuraciones IIS existentes con `TargetUser` cuando la sesión RDP está cerrada.
- **Protección Anti *Pipe Squatting*:** Verifica el **SID propietario del Named Pipe** en el kernel de Windows (`ValidatePipeOwner = true`) antes de transmitir la API Key, y envía identificación real de proceso (`TokenImpersonationLevel.Identification`) para auditoría y vinculación por `IIS APPPOOL\*`.
- **Gestión Exacta por Carpetas (`GetFolderSecretsAsync`):** Recupera todos los secretos de un proyecto en un solo viaje de memoria sin requerir `CanList` y sin falsos positivos por subcadena.
- **Excepciones Tipadas y Sin Dependencias Extra:** Diferencia claramente autenticación (`ArcaAuthenticationException`), permisos (`ArcaAccessDeniedException`), ausencia (`ArcaSecretNotFoundException`) y conectividad (`ArcaException`).
- **Multi-Targeting:** Compatible con **.NET 10+** (`net10.0`) y **.NET Framework 4.8+** (`net48`).

---

## Instalación

### .NET CLI
```bash
dotnet add package Arca.SDK --version 1.4.0
```

### Visual Studio Package Manager Console
```powershell
Install-Package Arca.SDK -Version 1.4.0
```

### Referencia directa de proyecto
```xml
<ItemGroup>
  <ProjectReference Include="..\Arca.SDK\Arca.SDK.csproj" />
</ItemGroup>
```

---

## Formato de Nombres de Secretos

### 1. Formato Completo con Carpeta (Recomendado)
Estructura: `NombreCarpeta:NombreSecreto`
```csharp
string sqlConn = await client.GetSecretValueAsync("PortalWeb:ConnectionStrings:Sql");
string jwtKey  = await client.GetSecretValueAsync("PortalWeb:JwtSettings:SecretKey");
```

### 2. Formato Corto / Relativo
Estructura: `NombreSecreto` (sin el prefijo de la carpeta)
```csharp
// Válido cuando la API Key está restringida a la carpeta correspondiente
// y la clave corta resuelve de forma única dentro de las carpetas autorizadas:
string sqlConn = await client.GetSecretValueAsync("ConnectionStrings:Sql");
```

### 3. Recuperación de Carpeta Completa
```csharp
// stripFolderPrefix = true por defecto: entrega las claves limpias sin "PortalWeb:"
Dictionary<string, string> secretos = await client.GetFolderSecretsAsync("PortalWeb");
string sql = secretos["ConnectionStrings:Sql"];

// Conservar prefijo completo:
// Dictionary<string, string> secretos = await client.GetFolderSecretsAsync("PortalWeb", stripFolderPrefix: false);
// string sql = secretos["PortalWeb:ConnectionStrings:Sql"];
```

---

## Ejemplos de Código y Captación de Errores

> **Nota sobre namespaces:** Todas las excepciones (`ArcaException`, `ArcaAuthenticationException`, `ArcaAccessDeniedException`, `ArcaSecretNotFoundException`) y modelos (`SecretResult`, `VaultStatus`, `IArcaClient`) se encuentran en `namespace Arca.SDK;`. El cliente directo `ArcaSimpleClient` está en `namespace Arca.SDK.Clients;`.

### Ejemplo 1: Consumo Completo con Captación de Errores Tipados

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

        // 1. Validar conexión y autenticación
        if (!await client.IsAvailableAsync())
        {
            Console.WriteLine("No se pudo conectar: Arca está cerrado/bloqueado o la API Key no es válida.");
            return;
        }

        var status = await client.GetStatusAsync();
        Console.WriteLine($"Baúl conectado: {status.SecretCount} secretos autorizados.");

        // =========================================================================
        // ESCENARIO 1: OBTENER UN SECRETO INDIVIDUAL
        // =========================================================================
        try
        {
            string dbSql = await client.GetSecretValueAsync("PortalWeb:ConnectionStrings:Sql");
            Console.WriteLine("[Secreto Individual] Recuperado correctamente.");
        }
        catch (ArcaAuthenticationException ex)
        {
            Console.WriteLine($"API Key inválida, revocada o bloqueada por rate-limit: {ex.Message}");
        }
        catch (ArcaAccessDeniedException ex)
        {
            Console.WriteLine($"Sin permisos para '{ex.Resource}' ({ex.Operation}): {ex.Message}");
        }
        catch (ArcaSecretNotFoundException ex)
        {
            Console.WriteLine($"El secreto '{ex.Key}' no existe en el baúl.");
        }
        catch (ArcaException ex)
        {
            Console.WriteLine($"Error de comunicación con Arca: {ex.Message}");
        }

        // =========================================================================
        // ESCENARIO 2: OBTENER TODOS LOS SECRETOS DE UNA CARPETA / PROYECTO
        // =========================================================================
        try
        {
            Dictionary<string, string> carpeta = await client.GetFolderSecretsAsync("PortalWeb");
            Console.WriteLine($"Se recuperaron {carpeta.Count} secretos de la carpeta.");
        }
        catch (ArcaAuthenticationException ex)
        {
            Console.WriteLine($"Error de autenticación: {ex.Message}");
        }
        catch (ArcaAccessDeniedException ex)
        {
            Console.WriteLine($"La API Key no tiene permisos sobre esta carpeta: {ex.Message}");
        }

        // =========================================================================
        // ESCENARIO 3: LISTAR CLAVES AUTORIZADAS (Requiere CanList = true)
        // =========================================================================
        try
        {
            IReadOnlyList<string> listaClaves = await client.ListKeysAsync();
            Console.WriteLine($"Claves autorizadas ({listaClaves.Count}):");
            foreach (var clave in listaClaves)
            {
                Console.WriteLine($" • {clave}");
            }
        }
        catch (ArcaAccessDeniedException)
        {
            Console.WriteLine("Esta API Key no tiene habilitado el permiso de listar secretos (CanList).");
        }
    }
}
```

---

### Ejemplo 2: Patrón Sin Excepciones (`GetSecretAsync` + `SecretResult`)

Ideal para flujos donde prefieres evaluar el resultado sin bloques `try/catch`:

```csharp
using Arca.SDK;

SecretResult res = await client.GetSecretAsync("PortalWeb:JwtSettings:SecretKey");

if (res.Success)
{
    string jwtKey = res.Value!;
    // Usar secreto...
}
else if (res.IsAuthenticationFailed)
{
    // API Key inválida, faltante, revocada o rate-limited
    Console.WriteLine($"Autenticación fallida: {res.Error}");
}
else if (res.IsAccessDenied)
{
    // API Key sin permisos sobre el secreto o cuenta Windows/IIS no autorizada
    Console.WriteLine($"Acceso denegado: {res.Error}");
}
else
{
    // Secreto no encontrado o error de conectividad IPC
    Console.WriteLine($"No disponible: {res.Error}");
}
```

---

### Ejemplo 3: ASP.NET Core / IIS / Producción 24/7 (`Arca.Service`)

Si despliegas **Arca.Service** (Servicio de Windows 24/7), `Arca.SDK` detecta y prioriza automáticamente el pipe oficial `arca-vault-service` (validando el SID propietario) sin necesidad de especificar `TargetUser` ni mantener la app de escritorio abierta:

```csharp
using Arca.SDK;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddArcaClient(options =>
{
    options.ApiKey = builder.Configuration["Arca:ApiKey"]
                     ?? Environment.GetEnvironmentVariable("ARCA_API_KEY");
    options.Timeout = TimeSpan.FromSeconds(5);
    options.PreferWindowsService = true;       // Prioriza ArcaVaultService 24/7 (por defecto)
    options.ValidatePipeOwner = true;          // Verifica SID propietario del pipe (anti Pipe Squatting)
});

var app = builder.Build();
```

Si en su lugar utilizas la app de escritorio Arca.NET bajo una sesión de usuario específica:

```csharp
builder.Services.AddArcaClient(options =>
{
    options.ApiKey = builder.Configuration["Arca:ApiKey"]
                     ?? Environment.GetEnvironmentVariable("ARCA_API_KEY");
    options.TargetUser = "usuario_windows";    // Usuario de Windows donde corre Arca.NET Desktop
    options.ValidatePipeOwner = true;          // Verifica el SID propietario del pipe
    options.AllowPipeAutoDiscovery = false;    // Recomendado en producción multi-usuario
    // Si luego migras a Arca.Service y cierras esa sesión RDP,
    // PreferWindowsService = true permite fallback seguro automático a arca-vault-service.
});
```

---

## Excepciones y Diagnóstico

| Excepción (`namespace Arca.SDK`) | Causa | Propiedades Útiles | Acción Recomendada |
|---|---|---|---|
| `ArcaAuthenticationException` | API Key faltante, inválida, revocada o bloqueada por rate limiting. | `Message` | Verificar/regenerar la API Key en Arca.NET y revisar `ARCA_API_KEY`. |
| `ArcaAccessDeniedException` | La API Key no tiene asignada la carpeta/secreto, tiene `CanList = false`, o la cuenta Windows / IIS AppPool no está en `AllowedWindowsUsers`. | `Resource`, `Operation`, `Message` | Revisar los permisos de la API Key y su columna `ClientIdentity` en Auditoría. |
| `ArcaSecretNotFoundException` | La clave solicitada no existe dentro del ámbito autorizado de la API Key. | `Key`, `Message` | Verificar el nombre exacto de carpeta y clave en Arca.NET. |
| `ArcaException` | El baúl está bloqueado/cerrado, timeout de conexión o fallo de verificación del propietario del pipe. | `Message`, `InnerException` | Verificar que `ArcaVaultService` o `Arca.NET` estén activos y desbloqueados, y revisar ACLs en Ajustes → Seguridad e IPC. |

---

## Licencia

Distribuido bajo la **[Licencia MIT](../LICENSE.txt)**.

Copyright (c) 2026 Ing. Fredy Martir.

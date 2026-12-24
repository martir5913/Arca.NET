# Arca.NET

<p align="center">
  <strong>Gestor de secretos local, seguro y de alto rendimiento para el ecosistema .NET (v1.4.0)</strong><br>
  <em>Alternativa On-Premise a Azure Key Vault y AWS Secrets Manager — 100% Air-Gapped, Servicio Windows 24/7 y sin suscripciones en la nube.</em>
</p>

<p align="center">
  <a href="#vision-y-proposito">Visión</a> •
  <a href="#capturas-de-pantalla">Capturas</a> •
  <a href="#comparativa">Comparativa</a> •
  <a href="#caracteristicas-principales">Características</a> •
  <a href="#servicio-de-windows-247-produccion-iis">Servicio 24/7</a> •
  <a href="#formatos-de-nombres-de-secretos">Formatos de Secretos</a> •
  <a href="#guia-de-inicio-rapido">Inicio Rápido</a> •
  <a href="#pruebas-de-integracion-y-manejo-de-errores">Ejemplos & Errores</a> •
  <a href="#publicacion-y-versionamiento">Publicación</a> •
  <a href="#sdk-oficial">SDK</a> •
  <a href="#licencia">Licencia</a>
</p>

---

## Visión y Propósito

**Arca.NET** proporciona a desarrolladores, equipos de ingeniería y empresas un **baúl de secretos y variables de entorno centralizado (Argon2id + AES-256-GCM + HKDF)** que opera **100% local en memoria** mediante Windows Named Pipes con latencias inferiores a **1 milisegundo**.

Sirve a aplicaciones web en **IIS**, **microservicios**, **Worker Services** y **aplicaciones de escritorio** sin exponer credenciales en archivos `appsettings.json` ni repositorios de código, y sin abrir puertos de red.

---

## Capturas de Pantalla

| Inicio de Sesión y Desbloqueo (Español) | Panel Principal y Proyectos (English) |
| :---: | :---: |
| <img src="docs/images/Login.png" alt="Pantalla de desbloqueo de Arca.NET" width="320" /> | <img src="docs/images/Administracion.png" alt="Panel principal de administración de carpetas y secretos" width="560" /> |

<p align="center">
  <strong>Creación de Secretos con Plantillas Rápidas y Generadores Criptográficos (Password / AES-256)</strong><br/><br/>
  <img src="docs/images/Crear_Secreto.png" alt="Modal de creación de secretos en Arca.NET" width="760" />
</p>

---

## Comparativa

| Característica | Arca.NET v1.4.0 | Azure Key Vault | AWS Secrets Manager | HashiCorp Vault (On-Prem) |
|---|:---:|:---:|:---:|:---:|
| **Costo / Suscripción** | **$0 (Gratis y Open Source)** | Pago por consumo/clave | \$0.40/secreto/mes + API calls | Complejo de mantener / Enterprise |
| **Latencia de Acceso** | **< 1 ms (Named Pipes en RAM)** | 15 - 80 ms (HTTP/TLS) | 20 - 90 ms (HTTP/TLS) | 5 - 20 ms (HTTP Local) |
| **Requiere Internet (Air-Gapped)** | **No (100% Offline)** | Sí | Sí | No |
| **Servicio de Windows 24/7 + Auto-Unseal DPAPI** | **Integrado (`Arca.Service`)** | Nube | Nube | Requiere KMS/HSM |
| **Organización por Carpetas / Proyectos** | **Nativa (Copiar/Mover en lote)** | Plana (Convención de nombres) | Por prefijos de path | Por Paths |
| **API Keys con Alcance + Vinculación Windows/IIS** | **Sí (Árbol granular + AppPool)** | RBAC complejo en Azure AD | Políticas IAM complejas | Políticas HCL |
| **Respaldos Automáticos y Cifrados** | **Integrados (Rotativos + `.arcavault` v3)** | Manual / Backup Vault | AWS Backup | Snapshot manual |
| **Soporte .NET 10 y .NET Framework 4.8** | **Nativo (Multi-Targeting)** | Sí (NuGet) | Sí (NuGet) | Vía API REST / VaultSharp |

---

## Características Principales

- **Criptografía Endurecida:** **Argon2id** (64 MiB, 3 iteraciones) + **AES-256-GCM con cabeceras autenticadas (AAD)** + separación de sub-claves **HKDF-SHA256** para `vault.vlt` y `vault.keys`, con escrituras atómicas en disco y limpieza de claves en memoria (`ZeroMemory`).
- **Servicio de Windows 24/7 (`Arca.Service`) + Auto-Unseal DPAPI:** Opera en Sesión 0 sobre el pipe oficial `arca-vault-service` con recarga en caliente (`FileSystemWatcher`), permitiendo que IIS, microservicios y apps consulten secretos tras reinicios del servidor **sin tener abierta la app de escritorio ni sesiones RDP**.
- **Protocolo IPC Dual (`ARC2` v2 + Retrocompatibilidad v1):** Framing binario con prefijo de longitud (soporta valores con `|`, saltos de línea, JSON y certificados PEM hasta 2 MB) manteniendo compatibilidad automática bidireccional con apps que aún usan `Arca.SDK` v1.x.
- **Seguridad *Fail-Closed* y ACLs Estrictas:** Sin modo anónimo automático; Named Pipes restringidos al propietario + `IIS_IUSRS` + cuentas configurables (sin `Everyone`), validación anti *Pipe Squatting* por SID en el SDK, rate limiting y vinculación opcional de API Keys a cuentas Windows / `IIS APPPOOL\*`.
- **Administración Completa de Secretos:** Organización por carpetas/proyectos, **copiar (duplicar) y mover secretos individualmente o en lote**, control de sobrescritura ante conflictos y generador criptográfico (`RandomNumberGenerator.GetInt32`) con auto-limpieza y exclusión del historial del portapapeles (`Win+V`).
- **Interfaz Moderna con Pestañas y Ayudas `(?)`:** Panel de Ajustes organizado en 4 pestañas (*General*, *Seguridad e IPC*, *Servicio 24/7*, *Respaldos*) con tooltips no invasivos y localización completa **Español / English**.
- **Auditoría en Tiempo Real con Identidad Real del Cliente:** Registra `ClientIdentity` (ej. `IIS APPPOOL\PortalPagos`), retención automática y exportación a CSV protegida contra inyección de fórmulas.

---

## Servicio de Windows 24/7 (Producción IIS)

Para servidores productivos donde no deseas depender de tener abierta la interfaz de escritorio:

1. Abre **Arca.NET → Ajustes → pestaña `🚀 Servicio (24/7)`**.
2. Selecciona la carpeta compartida del baúl (por defecto `C:\ProgramData\Arca` o la del baúl actual).
3. Haz clic en **`🔓 Activar Auto-Unseal`** (sella la clave maestra con Windows DPAPI atada a esta máquina y al salt del baúl).
4. Haz clic en **`⚙️ Instalar`** (o ejecuta [Arca.Service/Scripts/Install-ArcaService.ps1](Arca.Service/Scripts/Install-ArcaService.ps1) como Administrador).
5. Opcionalmente marca *"Usar esta app solo como consola administrativa cuando el Servicio 24/7 esté activo"*.

Desde ese momento puedes cerrar `Arca.NET` y cerrar RDP: `ArcaVaultService` seguirá sirviendo secretos 24/7 en `arca-vault-service`, y cuando abras la app para modificar secretos o API Keys, el servicio recargará los cambios en caliente en ~500 ms.

---

## Formatos de Nombres de Secretos

### 1. Formato Completo con Carpeta (Recomendado)
Estructura: `NombreCarpeta:NombreSecreto`
```csharp
string sqlConn = await client.GetSecretValueAsync("PortalWeb:ConnectionStrings:Sql");
string jwtKey  = await client.GetSecretValueAsync("PortalWeb:JwtSettings:SecretKey");
```

### 2. Formato Corto / Relativo
Estructura: `NombreSecreto` (sin prefijo de carpeta)
```csharp
// Válido cuando la API Key está restringida a la carpeta correspondiente
// y el nombre corto resuelve de forma única dentro de su ámbito autorizado:
string sqlConn = await client.GetSecretValueAsync("ConnectionStrings:Sql");
```

### 3. Recuperación de Carpeta Completa (1 viaje en protocolo v2)
```csharp
// stripFolderPrefix = true por defecto: claves limpias listas para IConfiguration
Dictionary<string, string> carpeta = await client.GetFolderSecretsAsync("PortalWeb");
string sqlConn = carpeta["ConnectionStrings:Sql"];

// Conservar prefijo completo:
// Dictionary<string, string> carpeta = await client.GetFolderSecretsAsync("PortalWeb", stripFolderPrefix: false);
// string sqlConn = carpeta["PortalWeb:ConnectionStrings:Sql"];
```

---

## Seguridad y Aislamiento de API Keys (*Principio de Menor Privilegio*)

Arca.NET opera bajo **Denegación por Defecto (*Default Deny*)** y **Fail-Closed**:

- **Sin Acceso Anónimo Automático:** Toda solicitud requiere una API Key activa y válida.
- **Aislamiento por Carpeta y Sin Oráculo de Existencia:** Una API Key restringida a `PortalWeb:*` solo puede acceder a dicha carpeta; consultar claves fuera de su ámbito devuelve `ArcaAccessDeniedException` sin revelar si existen en otros proyectos o en la raíz.
- **Protección de la Raíz:** Los secretos sin carpeta son invisibles para API Keys restringidas salvo permiso explícito.
- **Vinculación a Identidad Windows / IIS AppPool (Opcional):** Cada API Key puede restringirse a cuentas específicas (ej. `IIS APPPOOL\PortalWeb`), impidiendo su uso desde otra cuenta incluso si la clave se filtra.

---

## Guía de Inicio Rápido

```powershell
# Clonar repositorio
git clone https://github.com/martir5913/Arca.NET.git
cd Arca.NET

# Compilar solución completa (incluye Arca.NET, Arca.Service y Arca.SDK)
dotnet build Arca.NET.slnx

# Ejecutar suite de pruebas de seguridad y SDK
dotnet test Arca.Security.Tests/Arca.Security.Tests.csproj

# Ejecutar la aplicación de escritorio
dotnet run --project Arca.NET
```

---

## Pruebas de Integración y Manejo de Errores

### Caso 1: Consumo Completo con Captación de Errores Tipados (`.NET 10` / `.NET Framework 4.8`)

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
                        ?? throw new InvalidOperationException("Define la variable de entorno ARCA_API_KEY.");

        using var client = new ArcaSimpleClient(apiKey: apiKey);

        // 1. Validar disponibilidad y autenticación
        if (!await client.IsAvailableAsync())
        {
            Console.WriteLine("No se pudo conectar: Arca está cerrado/bloqueado o la API Key es inválida.");
            return;
        }

        var status = await client.GetStatusAsync();
        Console.WriteLine($"Baúl conectado ({status.SecretCount} secretos autorizados).");

        // =========================================================================
        // ESCENARIO 1: OBTENER UN SECRETO INDIVIDUAL CON CAPTACIÓN DE ERRORES
        // =========================================================================
        try
        {
            string dbSql = await client.GetSecretValueAsync("PortalWeb:ConnectionStrings:Sql");
            Console.WriteLine("[Secreto Individual] Recuperado correctamente.");
        }
        catch (ArcaAuthenticationException ex)
        {
            // API Key inválida, revocada, faltante o bloqueada por rate limiting
            Console.WriteLine($"Error de autenticación: {ex.Message}");
        }
        catch (ArcaAccessDeniedException ex)
        {
            // API Key sin permisos sobre el secreto o identidad Windows/IIS no autorizada
            Console.WriteLine($"Acceso denegado a '{ex.Resource}' ({ex.Operation}): {ex.Message}");
        }
        catch (ArcaSecretNotFoundException ex)
        {
            // El secreto no existe dentro del ámbito autorizado de esta API Key
            Console.WriteLine($"Secreto no encontrado: {ex.Key}");
        }
        catch (ArcaException ex)
        {
            // Error de comunicación IPC, timeout, baúl bloqueado o validación de propietario de pipe
            Console.WriteLine($"Error de comunicación con Arca: {ex.Message}");
        }

        // =========================================================================
        // ESCENARIO 2: OBTENER TODOS LOS SECRETOS DE UNA CARPETA / PROYECTO
        // =========================================================================
        try
        {
            Dictionary<string, string> carpeta = await client.GetFolderSecretsAsync("PortalWeb");
            Console.WriteLine($"Secretos recuperados de PortalWeb: {carpeta.Count}");
        }
        catch (ArcaAuthenticationException ex)
        {
            Console.WriteLine($"Autenticación rechazada: {ex.Message}");
        }
        catch (ArcaAccessDeniedException ex)
        {
            Console.WriteLine($"Sin permisos para la carpeta: {ex.Message}");
        }

        // =========================================================================
        // ESCENARIO 3: CONSUMO SIN EXCEPCIONES (SecretResult)
        // =========================================================================
        SecretResult result = await client.GetSecretAsync("PortalWeb:JwtSettings:SecretKey");
        if (result.Success)
        {
            Console.WriteLine("Secreto leído correctamente mediante SecretResult.");
        }
        else if (result.IsAuthenticationFailed)
        {
            Console.WriteLine($"API Key inválida o rate-limited: {result.Error}");
        }
        else if (result.IsAccessDenied)
        {
            Console.WriteLine($"Permisos insuficientes: {result.Error}");
        }
        else
        {
            Console.WriteLine($"No encontrado o error: {result.Error}");
        }
    }
}
```

---

### Caso 2: Inyección de Dependencias en ASP.NET Core / IIS

```csharp
using Arca.SDK;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddArcaClient(options =>
{
    options.ApiKey = builder.Configuration["Arca:ApiKey"]
                     ?? Environment.GetEnvironmentVariable("ARCA_API_KEY");
    options.Timeout = TimeSpan.FromSeconds(5);
    options.PreferWindowsService = true;  // Prioriza ArcaVaultService (24/7) automáticamente
    options.ValidatePipeOwner = true;     // Verifica el SID propietario del pipe (anti Pipe Squatting)

    // Opcional si usas Arca Desktop bajo una sesión específica en lugar del Servicio 24/7:
    // options.TargetUser = "usuario_windows";
    // options.AllowPipeAutoDiscovery = false;
});

var app = builder.Build();

app.MapGet("/api/health/secrets", async (IArcaClient arca) =>
{
    try
    {
        var portalSecrets = await arca.GetFolderSecretsAsync("PortalWeb");
        return Results.Ok(new { Status = "OK", Loaded = portalSecrets.Count });
    }
    catch (ArcaAuthenticationException)
    {
        return Results.Unauthorized();
    }
    catch (ArcaAccessDeniedException)
    {
        return Results.Forbid();
    }
    catch (ArcaException ex)
    {
        return Results.Problem(title: "Arca Vault no disponible", detail: ex.Message, statusCode: 503);
    }
});

app.Run();
```

---

## Publicación y Versionamiento

El versionamiento de toda la suite está centralizado en [Directory.Build.props](Directory.Build.props) (`<ArcaVersion>1.4.0</ArcaVersion>`). Para compilar pruebas, publicar `Arca.NET`, `Arca.Service`, empaquetar `Arca.SDK` y generar el instalador Inno Setup en un solo paso:

```powershell
.\publish-release.ps1
```

---

## SDK Oficial

El paquete ligero **Arca.SDK v1.4.0** está disponible para:
- **.NET 10 / .NET 8 / .NET 6** (`net10.0`)
- **.NET Framework 4.8 / 4.8.1** (`net48`)

Consulta la [Documentación Completa del SDK](Arca.SDK/README.md) y la [Guía de Migración](docs/GUIA_MIGRACION_SDK.md).

---

## Licencia

Distribuido bajo la **[Licencia MIT](LICENSE.txt)**.

```
MIT License
Copyright (c) 2026 Ing. Fredy Martir
```

<p align="center">
  <b>Autor:</b> Ing. Fredy Martir • 
  <b>GitHub:</b> <a href="https://github.com/martir5913/Arca.NET">https://github.com/martir5913/Arca.NET</a> • 
  <b>Email:</b> <a href="mailto:martir.dev@gmail.com">martir.dev@gmail.com</a>
</p>

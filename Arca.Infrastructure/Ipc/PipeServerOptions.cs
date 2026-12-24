using Arca.Core.Common;

namespace Arca.Infrastructure.Ipc;

/// <summary>
/// Configuración del servidor IPC por Named Pipes, diseñada para operar tanto embebido en WPF
/// como segmentado dentro de un Windows Service independiente.
/// </summary>
public sealed class PipeServerOptions
{
    /// <summary>Nombre personalizado del pipe. Si es nulo, usa el pipe del usuario actual.</summary>
    public string? CustomPipeName { get; set; }

    /// <summary>
    /// Exige autenticación por API Key (Fail-Closed). Debe mantenerse en true salvo modo desarrollo explícito.
    /// </summary>
    public bool RequireAuthentication { get; set; } = true;

    /// <summary>
    /// Permite acceso Read/Write al grupo IIS_IUSRS (S-1-5-32-568) para compatibilidad con IIS Application Pools,
    /// sin abrir el pipe a Everyone (WorldSid) ni a usuarios locales arbitrarios.
    /// </summary>
    public bool AllowIisUsers { get; set; } = true;

    /// <summary>
    /// Cuentas o grupos adicionales de Windows autorizados en la ACL del pipe
    /// (ej. "NT AUTHORITY\\NETWORK SERVICE", "IIS APPPOOL\\MiSitio", "MiGrupoLocal").
    /// </summary>
    public List<string> AdditionalAllowedAccounts { get; set; } = new();

    /// <summary>Número máximo de clientes atendidos simultáneamente.</summary>
    public int MaxConcurrentClients { get; set; } = 64;

    /// <summary>Timeout de lectura/escritura por cliente para prevenir ataques Slowloris locales.</summary>
    public TimeSpan ClientIoTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Máximo de intentos fallidos de autenticación permitidos por ventana de tiempo.</summary>
    public int MaxFailedAuthAttemptsPerWindow { get; set; } = 20;

    /// <summary>Duración de la ventana de rate limiting para intentos fallidos.</summary>
    public TimeSpan RateLimitWindow { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Habilita el registro de auditoría en disco.</summary>
    public bool AuditLoggingEnabled { get; set; } = true;

    /// <summary>Días de retención para archivos de auditoría.</summary>
    public int AuditRetentionDays { get; set; } = 90;

    /// <summary>Directorio personalizado de logs de auditoría (útil para tests o Windows Service).</summary>
    public string? AuditLogDirectory { get; set; }

    public string ResolvePipeName()
        => string.IsNullOrWhiteSpace(CustomPipeName)
            ? ArcaConstants.GetUserPipeName()
            : CustomPipeName!;
}

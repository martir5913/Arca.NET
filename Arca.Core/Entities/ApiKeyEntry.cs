namespace Arca.Core.Entities;

public sealed record ApiKeyEntry(
    Guid Id,
    string Name,
    string KeyHash,
    string? Description,
    DateTime CreatedAt,
    DateTime? LastUsedAt,
    bool IsActive,
    ApiKeyPermissions Permissions
);

public sealed record ApiKeyPermissions(
    AccessLevel Level,                                // Nivel de acceso: Full, Restricted, ReadOnly
    List<string> AllowedSecrets,                      // Lista de secretos permitidos (si Level != Full)
    List<string> AllowedPrefixes,                     // Prefijos de carpetas permitidos
    bool CanList,                                     // Si puede listar secretos disponibles
    List<string>? AllowedWindowsUsers = null          // Opcional: identidades Windows/IIS autorizadas (ej. "IIS APPPOOL\\PortalPagos")
);

public enum AccessLevel
{
    Full = 0,
    Restricted = 1,
    ReadOnly = 2
}

namespace Arca.SDK;

public sealed class SecretResult
{
    public bool Success { get; init; }
    public string? Value { get; init; }
    public string? Description { get; init; }
    public string? Error { get; init; }
    public bool IsAccessDenied { get; init; }
    public bool IsAuthenticationFailed { get; init; }

    public static SecretResult Found(string value, string? description = null)
        => new() { Success = true, Value = value, Description = description };

    public static SecretResult NotFound(string key)
        => new() { Success = false, Error = $"Secret '{key}' not found." };

    public static SecretResult AccessDenied(string key)
        => new() { Success = false, IsAccessDenied = true, Error = $"Access denied to secret '{key}'. Check your API Key permissions." };

    public static SecretResult AuthenticationFailed(string error)
        => new() { Success = false, IsAuthenticationFailed = true, Error = error };

    public static SecretResult Failed(string error)
        => new() { Success = false, Error = error };
}

public sealed class VaultStatus
{
    public bool IsUnlocked { get; init; }
    public string? VaultPath { get; init; }
    public int SecretCount { get; init; }
    public bool RequiresAuthentication { get; init; }
}

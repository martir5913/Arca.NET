using Arca.Core.Entities;
using Arca.Core.Services;
using Arca.Infrastructure.Ipc;

namespace Arca.NET.Services;

/// <summary>
/// Fachada del servidor embebido para la aplicación WPF Arca.NET.
/// Delega toda la lógica de seguridad, ACLs, protocolo dual v1/v2 y autorización al motor
/// segmentado <see cref="SecretPipeServer"/> en Arca.Infrastructure.
/// </summary>
public sealed class EmbeddedSecretServer : IDisposable
{
    private readonly SecretPipeServer _inner;

    public bool RequireAuthentication
    {
        get => _inner.RequireAuthentication;
        set => _inner.RequireAuthentication = value;
    }

    public bool IsRunning => _inner.IsRunning;

    public string PipeName => _inner.PipeName;

    public AuditService AuditService => _inner.AuditService;

    public event EventHandler<string>? ApiKeyUsed
    {
        add => _inner.ApiKeyUsed += value;
        remove => _inner.ApiKeyUsed -= value;
    }

    public EmbeddedSecretServer(string? customPipeName = null, PipeServerOptions? options = null)
    {
        var serverOptions = options ?? new PipeServerOptions();
        if (!string.IsNullOrWhiteSpace(customPipeName))
        {
            serverOptions.CustomPipeName = customPipeName;
        }

        _inner = new SecretPipeServer(serverOptions);
    }

    public void UpdateSecrets(IEnumerable<SecretEntry> secrets) => _inner.UpdateSecrets(secrets);

    public void UpdateApiKeys(IEnumerable<ApiKeyEntry> apiKeys) => _inner.UpdateApiKeys(apiKeys);

    public void ClearInMemoryState() => _inner.ClearInMemoryState();

    public void Start() => _inner.Start();

    public void Stop() => _inner.Stop();

    public void Dispose() => _inner.Dispose();
}

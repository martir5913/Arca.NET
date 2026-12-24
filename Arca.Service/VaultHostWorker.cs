using Arca.Core.Common;
using Arca.Core.Services;
using Arca.Infrastructure.Ipc;
using Arca.Infrastructure.Persistence;
using Arca.Infrastructure.Security;
using System.Security.Cryptography;

namespace Arca.Service;

/// <summary>
/// Worker principal del Servicio de Windows de Arca.NET (Sesión 0 / 24/7).
/// Desbloquea automáticamente el baúl mediante Windows DPAPI Auto-Unseal, expone
/// SecretPipeServer en el pipe oficial "arca-vault-service" y recarga en caliente
/// cada vez que la consola WPF guarda cambios en disco.
/// </summary>
public sealed class VaultHostWorker : BackgroundService
{
    private readonly ILogger<VaultHostWorker> _logger;
    private readonly IConfiguration _configuration;
    private readonly SemaphoreSlim _reloadLock = new(1, 1);

    private SecretPipeServer? _pipeServer;
    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private byte[]? _derivedKey;
    private string _dataDirectory = string.Empty;

    public VaultHostWorker(ILogger<VaultHostWorker> logger, IConfiguration configuration)
    {
        _logger = logger;
        _configuration = configuration;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _dataDirectory = ResolveDataDirectory();
        Directory.CreateDirectory(_dataDirectory);

        _logger.LogInformation("Arca.Service starting. Vault directory: {Directory}, Pipe: {PipeName}",
            _dataDirectory, ArcaConstants.ServicePipeName);

        await ReloadVaultAndServerAsync("startup", stoppingToken);

        StartDirectoryWatcher();

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Apagado limpio del servicio
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Arca.Service stopping...");

        _watcher?.Dispose();
        _watcher = null;

        _debounceTimer?.Dispose();
        _debounceTimer = null;

        await _reloadLock.WaitAsync(cancellationToken);
        try
        {
            StopAndDisposeServer();
            ZeroDerivedKey();
        }
        finally
        {
            _reloadLock.Release();
        }

        await base.StopAsync(cancellationToken);
    }

    private string ResolveDataDirectory()
    {
        // Prioridad: 1) Configuración / CLI (--Arca:VaultDirectory)  2) Variable de entorno ARCA_VAULT_DIR  3) %ProgramData%\Arca
        var configured = _configuration["Arca:VaultDirectory"]
                         ?? Environment.GetEnvironmentVariable("ARCA_VAULT_DIR");

        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured.Trim());

        return ArcaConstants.GetSharedServiceDataDirectory();
    }

    private void StartDirectoryWatcher()
    {
        _debounceTimer = new Timer(_ => _ = ReloadVaultAndServerAsync("file-change", CancellationToken.None),
            null, Timeout.Infinite, Timeout.Infinite);

        _watcher = new FileSystemWatcher(_dataDirectory)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size,
            IncludeSubdirectories = false,
            EnableRaisingEvents = true
        };

        void OnChange(object sender, FileSystemEventArgs e)
        {
            var name = e.Name ?? "";
            if (name.Equals("vault.vlt", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("vault.keys", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("vault.unseal", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("settings.json", StringComparison.OrdinalIgnoreCase))
            {
                _debounceTimer?.Change(TimeSpan.FromMilliseconds(500), Timeout.InfiniteTimeSpan);
            }
        }

        _watcher.Changed += OnChange;
        _watcher.Created += OnChange;
        _watcher.Deleted += OnChange;
        _watcher.Renamed += (s, e) => OnChange(s, e);
    }

    private async Task ReloadVaultAndServerAsync(string reason, CancellationToken cancellationToken)
    {
        await _reloadLock.WaitAsync(cancellationToken);
        try
        {
            var vaultPath = Path.Combine(_dataDirectory, "vault.vlt");
            if (!File.Exists(vaultPath))
            {
                _logger.LogWarning("[{Reason}] No vault.vlt found at {VaultPath}. Waiting for vault initialization...",
                    reason, vaultPath);
                StopAndDisposeServer();
                ZeroDerivedKey();
                return;
            }

            var aesService = new AesGcmService();
            var repository = new BinaryVaultRepository(aesService, vaultPath);
            var metadata = await repository.LoadMetadataAsync();
            if (metadata == null)
            {
                _logger.LogWarning("[{Reason}] Vault metadata could not be read.", reason);
                StopAndDisposeServer();
                ZeroDerivedKey();
                return;
            }

            if (!DpapiAutoUnsealService.HasUnsealFile(vaultPath))
            {
                _logger.LogWarning("[{Reason}] Auto-Unseal is not enabled (missing vault.unseal). Service remains in LOCKED state.", reason);
                StopAndDisposeServer();
                ZeroDerivedKey();
                return;
            }

            var unsealedKey = DpapiAutoUnsealService.TryUnsealKey(vaultPath, metadata.Salt);
            if (unsealedKey == null)
            {
                _logger.LogError("[{Reason}] Failed to unseal vault key via DPAPI. Verify permissions or re-enable Auto-Unseal from Arca.NET Desktop.", reason);
                StopAndDisposeServer();
                ZeroDerivedKey();
                return;
            }

            try
            {
                var secrets = await repository.LoadSecretsAsync(unsealedKey);
                var apiKeys = await repository.LoadApiKeysAsync(unsealedKey);

                ZeroDerivedKey();
                _derivedKey = unsealedKey;

                var settingsService = new SettingsService(_dataDirectory);
                var settings = settingsService.Current;

                var serverOptions = new PipeServerOptions
                {
                    CustomPipeName = ArcaConstants.ServicePipeName,
                    RequireAuthentication = true, // Fail-Closed estricto siempre
                    AllowIisUsers = settings.AllowIisUsersOnPipe,
                    AdditionalAllowedAccounts = new List<string>(settings.AdditionalAllowedPipeAccounts ?? []),
                    AuditLoggingEnabled = settings.AuditLoggingEnabled,
                    AuditRetentionDays = settings.AuditRetentionDays,
                    AuditLogDirectory = Path.Combine(_dataDirectory, "Logs")
                };

                // Si cambió configuración o el servidor aún no estaba iniciado, recrear limpiamente
                StopAndDisposeServer();
                _pipeServer = new SecretPipeServer(serverOptions);
                _pipeServer.UpdateSecrets(secrets);
                _pipeServer.UpdateApiKeys(apiKeys);
                _pipeServer.Start();

                _logger.LogInformation(
                    "[{Reason}] Arca.Service active on pipe '{Pipe}'. Loaded {SecretCount} secrets and {ApiKeyCount} active API keys.",
                    reason,
                    ArcaConstants.ServicePipeName,
                    secrets.Count,
                    apiKeys.Count(k => k.IsActive));
            }
            catch (Exception ex)
            {
                CryptographicOperations.ZeroMemory(unsealedKey);
                _logger.LogError(ex, "[{Reason}] Failed to load vault or API keys. Server kept stopped (Fail-Closed).", reason);
                StopAndDisposeServer();
                ZeroDerivedKey();
            }
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    private void StopAndDisposeServer()
    {
        if (_pipeServer != null)
        {
            try
            {
                _pipeServer.Stop();
                _pipeServer.Dispose();
            }
            catch { }
            _pipeServer = null;
        }
    }

    private void ZeroDerivedKey()
    {
        if (_derivedKey != null)
        {
            CryptographicOperations.ZeroMemory(_derivedKey);
            _derivedKey = null;
        }
    }
}

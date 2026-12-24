using Arca.Core.Entities;
using Arca.Core.Security;
using Arca.Core.Services;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Arca.Infrastructure.Ipc;

/// <summary>
/// Motor IPC segmentado de Arca.NET sobre Windows Named Pipes.
/// Soporta protocolo v2 (binario con prefijo de longitud "ARC2") y compatibilidad retroactiva
/// transparente con clientes v1 (texto delimitado por '|').
/// Desacoplado de la UI para poder ejecutarse embebido en WPF o en un Windows Service dedicado.
/// </summary>
public sealed class SecretPipeServer : IDisposable
{
    // Well-Known SID de IIS_IUSRS en Windows (miembros automáticos de todos los Application Pools)
    private const string IisIusrsSidValue = "S-1-5-32-568";

    private readonly ConcurrentDictionary<string, SecretEntry> _secrets = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ApiKeyEntry> _apiKeys = new(); // KeyHash -> ApiKeyEntry
    private readonly ConcurrentDictionary<string, ConcurrentQueue<DateTime>> _failedAuthTracker = new(StringComparer.OrdinalIgnoreCase);

    private readonly PipeServerOptions _options;
    private readonly AuditService _auditService;
    private readonly SemaphoreSlim _clientConcurrencyGate;
    private readonly string _pipeName;

    private CancellationTokenSource? _cts;
    private Task? _serverTask;
    private bool _disposed;
    private volatile bool _isRunning;
    private volatile bool _requireAuthentication;

    public bool RequireAuthentication
    {
        get => _requireAuthentication;
        set => _requireAuthentication = value;
    }

    public bool IsRunning => _isRunning;

    public string PipeName => _pipeName;

    public AuditService AuditService => _auditService;

    public event EventHandler<string>? ApiKeyUsed;

    public SecretPipeServer(PipeServerOptions? options = null)
    {
        _options = options ?? new PipeServerOptions();
        _pipeName = _options.ResolvePipeName();
        _requireAuthentication = _options.RequireAuthentication;
        _clientConcurrencyGate = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentClients));
        _auditService = new AuditService(
            logDirectory: _options.AuditLogDirectory,
            retentionDays: _options.AuditRetentionDays)
        {
            IsEnabled = _options.AuditLoggingEnabled
        };
    }

    public void UpdateSecrets(IEnumerable<SecretEntry> secrets)
    {
        _secrets.Clear();
        foreach (var secret in secrets)
        {
            _secrets[secret.FullKey] = secret;
        }
        Debug.WriteLine($"[SecretPipeServer] Secrets updated: {_secrets.Count} entries indexed");
    }

    public void UpdateApiKeys(IEnumerable<ApiKeyEntry> apiKeys)
    {
        _apiKeys.Clear();
        foreach (var key in apiKeys.Where(k => k.IsActive))
        {
            _apiKeys[key.KeyHash] = key;
        }
        Debug.WriteLine($"[SecretPipeServer] API Keys updated: {_apiKeys.Count} active keys");
    }

    public void ClearInMemoryState()
    {
        _secrets.Clear();
        _apiKeys.Clear();
        _failedAuthTracker.Clear();
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_isRunning) return;

        _cts = new CancellationTokenSource();
        _isRunning = true;
        _serverTask = Task.Run(() => RunServerLoopAsync(_cts.Token));

        Debug.WriteLine($"[SecretPipeServer] Server started on pipe: {_pipeName} (AuthRequired={_requireAuthentication})");

        if (!_requireAuthentication)
        {
            LogAudit("SYSTEM", "", "SERVER_START", null, true, "WARNING: Server started WITHOUT authentication", null);
        }
    }

    public void Stop()
    {
        if (!_isRunning) return;

        Debug.WriteLine("[SecretPipeServer] Stopping server...");
        _isRunning = false;
        _cts?.Cancel();

        // Desbloquear WaitForConnectionAsync
        try
        {
            using var dummyClient = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut);
            dummyClient.Connect(150);
        }
        catch { }

        try
        {
            _serverTask?.Wait(1000);
        }
        catch { }

        ClearInMemoryState();
        Debug.WriteLine("[SecretPipeServer] Server stopped and memory cleared");
    }

    private async Task RunServerLoopAsync(CancellationToken cancellationToken)
    {
        while (_isRunning && !cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipeServer = null;

            try
            {
                pipeServer = CreatePipeServerStream();
                await pipeServer.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                if (!_isRunning || cancellationToken.IsCancellationRequested)
                {
                    pipeServer.Dispose();
                    break;
                }

                if (!await _clientConcurrencyGate.WaitAsync(TimeSpan.FromMilliseconds(250), cancellationToken).ConfigureAwait(false))
                {
                    // Saturación de conexiones concurrentes: rechazar limpiamente
                    try { pipeServer.Disconnect(); } catch { }
                    pipeServer.Dispose();
                    continue;
                }

                var clientPipe = pipeServer;
                pipeServer = null;

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await HandleClientAsync(clientPipe, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        try
                        {
                            if (clientPipe.IsConnected) clientPipe.Disconnect();
                            clientPipe.Dispose();
                        }
                        catch { }

                        _clientConcurrencyGate.Release();
                    }
                });
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[SecretPipeServer] Loop error: {ex.Message}");
                try { await Task.Delay(100, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
            finally
            {
                try { pipeServer?.Dispose(); }
                catch { }
            }
        }
    }

    private NamedPipeServerStream CreatePipeServerStream()
    {
        if (OperatingSystem.IsWindows())
        {
            var pipeSecurity = new PipeSecurity();

            // 1. FullControl exclusivo al usuario que ejecuta el servidor
            var currentUser = WindowsIdentity.GetCurrent().User;
            if (currentUser != null)
            {
                pipeSecurity.AddAccessRule(new PipeAccessRule(
                    currentUser,
                    PipeAccessRights.FullControl,
                    AccessControlType.Allow));
            }

            // 2. Acceso al grupo IIS_IUSRS (S-1-5-32-568) solo si está habilitado (sin WorldSid ni BuiltinUsersSid)
            if (_options.AllowIisUsers)
            {
                TryAddPipeAccessRule(pipeSecurity, new SecurityIdentifier(IisIusrsSidValue));
            }

            // 3. Cuentas o grupos explícitamente autorizados en la configuración
            foreach (var accountName in _options.AdditionalAllowedAccounts.Where(a => !string.IsNullOrWhiteSpace(a)))
            {
                TryAddPipeAccessRuleByName(pipeSecurity, accountName.Trim());
            }

            return NamedPipeServerStreamAcl.Create(
                _pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                inBufferSize: 0,
                outBufferSize: 0,
                pipeSecurity: pipeSecurity);
        }

        return new NamedPipeServerStream(
            _pipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
    }

    [SupportedOSPlatform("windows")]
    private static void TryAddPipeAccessRule(PipeSecurity pipeSecurity, SecurityIdentifier sid)
    {
        try
        {
            pipeSecurity.AddAccessRule(new PipeAccessRule(
                sid,
                PipeAccessRights.ReadWrite,
                AccessControlType.Allow));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SecretPipeServer] Could not add ACL for SID {sid}: {ex.Message}");
        }
    }

    [SupportedOSPlatform("windows")]
    private static void TryAddPipeAccessRuleByName(PipeSecurity pipeSecurity, string accountName)
    {
        try
        {
            IdentityReference identity;
            if (accountName.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
            {
                identity = new SecurityIdentifier(accountName);
            }
            else
            {
                identity = new NTAccount(accountName).Translate(typeof(SecurityIdentifier));
            }

            pipeSecurity.AddAccessRule(new PipeAccessRule(
                identity,
                PipeAccessRights.ReadWrite,
                AccessControlType.Allow));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SecretPipeServer] Could not resolve Windows account '{accountName}': {ex.Message}");
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipeServer, CancellationToken serverToken)
    {
        using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        ioCts.CancelAfter(_options.ClientIoTimeout);
        var ct = ioCts.Token;

        try
        {
            // Leer los primeros hasta 4 bytes para detectar protocolo v2 ("ARC2") vs legacy v1
            var prefix = new byte[IpcProtocol.MagicLength];
            var firstRead = await pipeServer.ReadAsync(prefix.AsMemory(0, prefix.Length), ct).ConfigureAwait(false);
            if (firstRead == 0)
                return;

            // Obtener identidad real de Windows del proceso cliente (solo disponible tras leer al menos 1 byte)
            var clientIdentity = TryGetClientWindowsIdentity(pipeServer);

            // Si recibimos menos de 4 bytes y coinciden con el inicio de "ARC2", intentar completar los 4 bytes
            if (firstRead < IpcProtocol.MagicLength &&
                IpcProtocol.MagicV2[..firstRead].SequenceEqual(prefix.AsSpan(0, firstRead)))
            {
                while (firstRead < IpcProtocol.MagicLength)
                {
                    var more = await pipeServer.ReadAsync(prefix.AsMemory(firstRead, IpcProtocol.MagicLength - firstRead), ct)
                        .ConfigureAwait(false);
                    if (more == 0)
                        break;
                    firstRead += more;
                }
            }

            if (firstRead == IpcProtocol.MagicLength && IpcProtocol.IsMagicV2(prefix))
            {
                var fields = await IpcProtocol.ReadFrameAfterMagicAsync(pipeServer, ct).ConfigureAwait(false);
                var responseFields = ProcessV2Request(fields, clientIdentity);
                await IpcProtocol.WriteFrameAsync(pipeServer, responseFields, ct).ConfigureAwait(false);
            }
            else
            {
                // Protocolo legacy v1 (100% retrocompatible con SDKs existentes)
                var requestLine = await ReadV1LineAsync(pipeServer, prefix, firstRead, ct).ConfigureAwait(false);
                var responseLine = ProcessV1Request(requestLine, clientIdentity);

                var responseBytes = Encoding.UTF8.GetBytes(responseLine + "\n");
                await pipeServer.WriteAsync(responseBytes, ct).ConfigureAwait(false);
                await pipeServer.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            Debug.WriteLine("[SecretPipeServer] Client I/O timed out or server stopped.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[SecretPipeServer] HandleClient error: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static string? TryGetClientWindowsIdentity(NamedPipeServerStream pipeServer)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            string? fullIdentity = null;
            pipeServer.RunAsClient(() =>
            {
                if (OperatingSystem.IsWindows())
                {
                    using var identity = WindowsIdentity.GetCurrent();
                    fullIdentity = identity.Name;
                }
            });

            if (!string.IsNullOrWhiteSpace(fullIdentity))
                return fullIdentity;
        }
        catch
        {
            // Fallback para clientes legacy v1 sin nivel Identification
        }

        try
        {
            return pipeServer.GetImpersonationUserName();
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> ReadV1LineAsync(
        NamedPipeServerStream pipeServer,
        byte[] initialBytes,
        int initialCount,
        CancellationToken cancellationToken)
    {
        using var ms = new MemoryStream(256);

        // Revisar si el salto de línea ya vino en los bytes iniciales
        for (int i = 0; i < initialCount; i++)
        {
            if (initialBytes[i] == (byte)'\n')
            {
                return Encoding.UTF8.GetString(ms.ToArray()).TrimEnd('\r', '\n');
            }
            ms.WriteByte(initialBytes[i]);
        }

        var chunk = new byte[1024];
        while (ms.Length < IpcProtocol.MaxV1LineBytes)
        {
            var read = await pipeServer.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;

            var newlineIndex = Array.IndexOf(chunk, (byte)'\n', 0, read);
            if (newlineIndex >= 0)
            {
                ms.Write(chunk, 0, newlineIndex);
                break;
            }

            var allowed = (int)Math.Min(read, IpcProtocol.MaxV1LineBytes - ms.Length);
            ms.Write(chunk, 0, allowed);

            if (ms.Length >= IpcProtocol.MaxV1LineBytes)
                throw new InvalidDataException("Legacy v1 request exceeds maximum allowed size.");
        }

        return Encoding.UTF8.GetString(ms.ToArray()).TrimEnd('\r', '\n');
    }

    // =========================================================================
    // PROTOCOLO V2 (Binario con prefijo de longitud "ARC2")
    // =========================================================================
    private string?[] ProcessV2Request(string?[] fields, string? clientIdentity)
    {
        if (fields.Length == 0 || string.IsNullOrWhiteSpace(fields[0]))
            return ["ERROR", "INVALID_REQUEST", "Empty command"];

        var command = fields[0]!.Trim().ToUpperInvariant();
        Debug.WriteLine($"[SecretPipeServer] V2 Command={command} Client={clientIdentity ?? "unknown"}");

        if (command == "STATUS")
        {
            var authRequired = _requireAuthentication ? "AUTH_REQUIRED" : "NO_AUTH";
            int visibleCount = 0;

            if (!_requireAuthentication)
            {
                visibleCount = _secrets.Count;
            }
            else if (fields.Length >= 2 && !string.IsNullOrWhiteSpace(fields[1]))
            {
                var (isValid, entry) = ValidateApiKeyWithInfo(fields[1]!);
                if (isValid && entry != null && IsClientIdentityAllowed(entry, clientIdentity))
                {
                    visibleCount = GetAuthorizedKeys(entry, null).Count;
                }
            }

            return ["OK", "UNLOCKED", visibleCount.ToString(), authRequired];
        }

        if (command == "AUTH")
        {
            if (!_requireAuthentication)
                return ["OK", "AUTHENTICATED"];

            var apiKey = fields.Length >= 2 ? fields[1] : null;
            return ValidateV2Authentication(apiKey, "AUTH", clientIdentity, out var entry)
                ? ["OK", "AUTHENTICATED", _secrets.Count.ToString()]
                : entry;
        }

        if (_requireAuthentication)
        {
            var apiKey = fields.Length >= 2 ? fields[1] : null;
            if (!ValidateV2Authentication(apiKey, command, clientIdentity, out var errorResponse, out var keyEntry))
                return errorResponse;

            var keyHash = ApiKeyService.ComputeHash(apiKey!);
            ApiKeyUsed?.Invoke(this, keyHash);

            return ExecuteAuthenticatedV2Command(command, fields, keyEntry!, clientIdentity);
        }

        return ExecuteUnauthenticatedV2Command(command, fields, clientIdentity);
    }

    private bool ValidateV2Authentication(
        string? apiKey,
        string command,
        string? clientIdentity,
        out string?[] errorResponse)
        => ValidateV2Authentication(apiKey, command, clientIdentity, out errorResponse, out _);

    private bool ValidateV2Authentication(
        string? apiKey,
        string command,
        string? clientIdentity,
        out string?[] errorResponse,
        out ApiKeyEntry? keyEntry)
    {
        keyEntry = null;

        if (IsRateLimited(clientIdentity))
        {
            LogAudit("RateLimited", "", command, null, false, "Too many failed authentication attempts", clientIdentity);
            errorResponse = ["ERROR", "RATE_LIMITED", "Too many failed authentication attempts. Please try again later."];
            return false;
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            RecordFailedAuth(clientIdentity);
            LogAudit("Unknown", "", command, null, false, "Missing API Key", clientIdentity);
            errorResponse = ["ERROR", "AUTH_FAILED", "Authentication required. Provide API Key."];
            return false;
        }

        var (isValid, entry) = ValidateApiKeyWithInfo(apiKey);
        if (!isValid || entry == null)
        {
            RecordFailedAuth(clientIdentity);
            LogAudit("Unknown", "", command, null, false, "Invalid API Key", clientIdentity);
            errorResponse = ["ERROR", "AUTH_FAILED", "Invalid API Key"];
            return false;
        }

        if (!IsClientIdentityAllowed(entry, clientIdentity))
        {
            RecordFailedAuth(clientIdentity);
            LogAudit(entry.Name, entry.Id.ToString(), command, null, false,
                $"Windows identity '{clientIdentity ?? "unknown"}' is not authorized for this API Key", clientIdentity);
            errorResponse = ["ERROR", "ACCESS_DENIED", "Windows identity not authorized for this API Key"];
            return false;
        }

        if (command == "AUTH")
        {
            LogAudit(entry.Name, entry.Id.ToString(), "AUTH", null, true, null, clientIdentity);
        }

        keyEntry = entry;
        errorResponse = [];
        return true;
    }

    private string?[] ExecuteAuthenticatedV2Command(string command, string?[] fields, ApiKeyEntry keyEntry, string? clientIdentity)
    {
        var param1 = fields.Length >= 3 ? fields[2] : null;

        switch (command)
        {
            case "GET" when !string.IsNullOrWhiteSpace(param1):
            {
                var requestedKey = param1!;
                var secret = FindAuthorizedSecret(requestedKey, keyEntry);
                if (secret != null)
                {
                    LogAudit(keyEntry.Name, keyEntry.Id.ToString(), "GET", secret.FullKey, true, null, clientIdentity);
                    return ["OK", secret.Value, secret.Description ?? ""];
                }

                // Política primero (sin consultar _secrets para claves fuera de alcance -> sin oráculo de existencia)
                if (!IsKeyWithinPolicyScope(keyEntry, requestedKey))
                {
                    LogAudit(keyEntry.Name, keyEntry.Id.ToString(), "GET", requestedKey, false, "Access denied - outside authorized scope", clientIdentity);
                    return ["ERROR", "ACCESS_DENIED", "Access denied to this secret"];
                }

                LogAudit(keyEntry.Name, keyEntry.Id.ToString(), "GET", requestedKey, false, "Secret not found", clientIdentity);
                return ["NOTFOUND"];
            }

            case "GETFOLDER" when !string.IsNullOrWhiteSpace(param1):
            {
                var folderName = param1!.Trim();
                if (!IsFolderWithinPolicyScope(keyEntry, folderName))
                {
                    LogAudit(keyEntry.Name, keyEntry.Id.ToString(), "GETFOLDER", folderName, false, "Access denied to folder", clientIdentity);
                    return ["ERROR", "ACCESS_DENIED", $"Access denied to folder '{folderName}'"];
                }

                var matchedSecrets = _secrets.Values
                    .Where(s => !string.IsNullOrWhiteSpace(s.Folder) &&
                                s.Folder.Equals(folderName, StringComparison.OrdinalIgnoreCase) &&
                                HasPermissionToSecret(keyEntry, s))
                    .OrderBy(s => s.FullKey, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var response = new List<string?>(1 + matchedSecrets.Count * 2) { "OK" };
                foreach (var s in matchedSecrets)
                {
                    response.Add(s.FullKey);
                    response.Add(s.Value);
                }

                LogAudit(keyEntry.Name, keyEntry.Id.ToString(), "GETFOLDER", folderName, true, null, clientIdentity);
                return response.ToArray();
            }

            case "EXISTS" when !string.IsNullOrWhiteSpace(param1):
            {
                var checkKey = param1!;
                var secret = FindAuthorizedSecret(checkKey, keyEntry);
                if (secret != null)
                {
                    LogAudit(keyEntry.Name, keyEntry.Id.ToString(), "EXISTS", secret.FullKey, true, null, clientIdentity);
                    return ["TRUE"];
                }

                var inScope = IsKeyWithinPolicyScope(keyEntry, checkKey);
                LogAudit(keyEntry.Name, keyEntry.Id.ToString(), "EXISTS", checkKey, inScope,
                    inScope ? null : "Access denied - outside authorized scope", clientIdentity);
                return ["FALSE"];
            }

            case "LIST":
            case "KEYS":
            {
                if (!keyEntry.Permissions.CanList)
                {
                    LogAudit(keyEntry.Name, keyEntry.Id.ToString(), "LIST", null, false, "Access denied - cannot list secrets", clientIdentity);
                    return ["ERROR", "ACCESS_DENIED", "Access denied - cannot list secrets"];
                }

                var keys = GetAuthorizedKeys(keyEntry, param1);
                LogAudit(keyEntry.Name, keyEntry.Id.ToString(), "LIST", param1, true, null, clientIdentity);

                var response = new string?[1 + keys.Count];
                response[0] = "OK";
                for (int i = 0; i < keys.Count; i++)
                    response[i + 1] = keys[i];

                return response;
            }

            default:
                LogAudit(keyEntry.Name, keyEntry.Id.ToString(), command, param1, false, "Unknown command", clientIdentity);
                return ["ERROR", "UNKNOWN_COMMAND", "Unknown command"];
        }
    }

    private string?[] ExecuteUnauthenticatedV2Command(string command, string?[] fields, string? clientIdentity)
    {
        var param1 = fields.Length >= 2 ? fields[1] : null;

        switch (command)
        {
            case "GET" when !string.IsNullOrWhiteSpace(param1):
            {
                var secret = FindAuthorizedSecret(param1!, null);
                if (secret != null)
                {
                    LogAudit("Anonymous", "N/A", "GET", secret.FullKey, true, null, clientIdentity);
                    return ["OK", secret.Value, secret.Description ?? ""];
                }
                LogAudit("Anonymous", "N/A", "GET", param1, false, "Secret not found", clientIdentity);
                return ["NOTFOUND"];
            }

            case "GETFOLDER" when !string.IsNullOrWhiteSpace(param1):
            {
                var folderName = param1!.Trim();
                var matchedSecrets = _secrets.Values
                    .Where(s => !string.IsNullOrWhiteSpace(s.Folder) &&
                                s.Folder.Equals(folderName, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(s => s.FullKey, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var response = new List<string?>(1 + matchedSecrets.Count * 2) { "OK" };
                foreach (var s in matchedSecrets)
                {
                    response.Add(s.FullKey);
                    response.Add(s.Value);
                }

                LogAudit("Anonymous", "N/A", "GETFOLDER", folderName, true, null, clientIdentity);
                return response.ToArray();
            }

            case "EXISTS" when !string.IsNullOrWhiteSpace(param1):
            {
                var exists = FindAuthorizedSecret(param1!, null) != null;
                LogAudit("Anonymous", "N/A", "EXISTS", param1, true, null, clientIdentity);
                return [exists ? "TRUE" : "FALSE"];
            }

            case "LIST":
            case "KEYS":
            {
                var keys = FilterKeys(_secrets.Keys, param1);
                LogAudit("Anonymous", "N/A", "LIST", param1, true, null, clientIdentity);

                var response = new string?[1 + keys.Count];
                response[0] = "OK";
                for (int i = 0; i < keys.Count; i++)
                    response[i + 1] = keys[i];

                return response;
            }

            default:
                LogAudit("Anonymous", "N/A", command, param1, false, "Unknown command", clientIdentity);
                return ["ERROR", "UNKNOWN_COMMAND", "Unknown command"];
        }
    }

    // =========================================================================
    // PROTOCOLO LEGACY V1 (Retrocompatibilidad con SDKs desplegados)
    // =========================================================================
    private string ProcessV1Request(string request, string? clientIdentity)
    {
        var parts = request.Split('|');
        var command = parts[0].ToUpperInvariant();

        Debug.WriteLine($"[SecretPipeServer] V1 Command={command} Client={clientIdentity ?? "unknown"}");

        if (command == "STATUS")
        {
            var authRequired = _requireAuthentication ? "AUTH_REQUIRED" : "NO_AUTH";
            var count = _requireAuthentication ? 0 : _secrets.Count;
            return $"OK|UNLOCKED|{count}|{authRequired}";
        }

        if (command == "AUTH" && parts.Length >= 2)
        {
            if (IsRateLimited(clientIdentity))
            {
                LogAudit("RateLimited", "", "AUTH", null, false, "Too many failed authentication attempts", clientIdentity);
                return "ERROR|Too many failed authentication attempts";
            }

            var (isValid, keyEntry) = ValidateApiKeyWithInfo(parts[1]);
            if (isValid && (keyEntry == null || IsClientIdentityAllowed(keyEntry, clientIdentity)))
            {
                LogAudit(keyEntry?.Name ?? "Anonymous", keyEntry?.Id.ToString() ?? "", "AUTH", null, true, null, clientIdentity);
                return "OK|AUTHENTICATED";
            }

            RecordFailedAuth(clientIdentity);
            LogAudit(keyEntry?.Name ?? "Invalid", keyEntry?.Id.ToString() ?? "", "AUTH", null, false, "Invalid API Key or unauthorized identity", clientIdentity);
            return "ERROR|Invalid API Key";
        }

        if (_requireAuthentication)
        {
            if (IsRateLimited(clientIdentity))
            {
                LogAudit("RateLimited", "", command, null, false, "Too many failed authentication attempts", clientIdentity);
                return "ERROR|Too many failed authentication attempts";
            }

            if (parts.Length < 2)
            {
                RecordFailedAuth(clientIdentity);
                LogAudit("Unknown", "", command, null, false, "Missing API Key", clientIdentity);
                return "ERROR|Authentication required. Provide API Key.";
            }

            var apiKey = parts[1];
            var (isValid, keyEntry) = ValidateApiKeyWithInfo(apiKey);
            if (!isValid || keyEntry == null)
            {
                RecordFailedAuth(clientIdentity);
                LogAudit("Unknown", "", command, null, false, "Invalid API Key", clientIdentity);
                return "ERROR|Invalid API Key";
            }

            if (!IsClientIdentityAllowed(keyEntry, clientIdentity))
            {
                RecordFailedAuth(clientIdentity);
                LogAudit(keyEntry.Name, keyEntry.Id.ToString(), command, null, false,
                    $"Windows identity '{clientIdentity ?? "unknown"}' is not authorized", clientIdentity);
                return "ERROR|Access denied - Windows identity not authorized";
            }

            var keyHash = ApiKeyService.ComputeHash(apiKey);
            ApiKeyUsed?.Invoke(this, keyHash);

            return ProcessAuthenticatedV1Command(command, parts, keyEntry, clientIdentity);
        }

        return ProcessUnauthenticatedV1Command(command, parts, clientIdentity);
    }

    private string ProcessAuthenticatedV1Command(string command, string[] parts, ApiKeyEntry keyEntry, string? clientIdentity)
    {
        var secretKey = parts.Length > 2 ? parts[2] : null;

        switch (command)
        {
            case "GET" when parts.Length >= 3:
            {
                var requestedKey = parts[2];
                var secretToGet = FindAuthorizedSecret(requestedKey, keyEntry);
                if (secretToGet == null)
                {
                    if (!IsKeyWithinPolicyScope(keyEntry, requestedKey))
                    {
                        LogAudit(keyEntry.Name, keyEntry.Id.ToString(), "GET", requestedKey, false, "Access denied - outside authorized scope", clientIdentity);
                        return "ERROR|Access denied to this secret";
                    }

                    LogAudit(keyEntry.Name, keyEntry.Id.ToString(), "GET", requestedKey, false, "Secret not found", clientIdentity);
                    return "NOTFOUND";
                }

                LogAudit(keyEntry.Name, keyEntry.Id.ToString(), "GET", secretToGet.FullKey, true, null, clientIdentity);
                return $"OK|{secretToGet.Value}|{secretToGet.Description ?? ""}";
            }

            case "EXISTS" when parts.Length >= 3:
            {
                var checkKey = parts[2];
                var secretToCheck = FindAuthorizedSecret(checkKey, keyEntry);
                if (secretToCheck == null)
                {
                    var inScope = IsKeyWithinPolicyScope(keyEntry, checkKey);
                    LogAudit(keyEntry.Name, keyEntry.Id.ToString(), "EXISTS", checkKey, inScope,
                        inScope ? null : "Access denied - outside authorized scope", clientIdentity);
                    return "FALSE";
                }

                LogAudit(keyEntry.Name, keyEntry.Id.ToString(), "EXISTS", secretToCheck.FullKey, true, null, clientIdentity);
                return "TRUE";
            }

            case "LIST":
            case "KEYS":
            {
                if (!keyEntry.Permissions.CanList)
                {
                    LogAudit(keyEntry.Name, keyEntry.Id.ToString(), "LIST", null, false, "Access denied - cannot list secrets", clientIdentity);
                    return "ERROR|Access denied - cannot list secrets";
                }

                var keys = GetAuthorizedKeys(keyEntry, secretKey);
                LogAudit(keyEntry.Name, keyEntry.Id.ToString(), "LIST", secretKey, true, null, clientIdentity);
                return $"OK|{string.Join(",", keys)}";
            }

            default:
                LogAudit(keyEntry.Name, keyEntry.Id.ToString(), command, secretKey, false, "Unknown command", clientIdentity);
                return "ERROR|Unknown command";
        }
    }

    private string ProcessUnauthenticatedV1Command(string command, string[] parts, string? clientIdentity)
    {
        var param = parts.Length > 1 ? parts[1] : null;

        switch (command)
        {
            case "GET" when parts.Length >= 2:
                var secretToGet = FindAuthorizedSecret(parts[1], null);
                if (secretToGet != null)
                {
                    LogAudit("Anonymous", "N/A", "GET", secretToGet.FullKey, true, null, clientIdentity);
                    return $"OK|{secretToGet.Value}|{secretToGet.Description ?? ""}";
                }
                LogAudit("Anonymous", "N/A", "GET", parts[1], false, "Secret not found", clientIdentity);
                return "NOTFOUND";

            case "EXISTS" when parts.Length >= 2:
                var exists = FindAuthorizedSecret(parts[1], null) != null;
                LogAudit("Anonymous", "N/A", "EXISTS", parts[1], true, null, clientIdentity);
                return exists ? "TRUE" : "FALSE";

            case "LIST":
            case "KEYS":
                var keys = FilterKeys(_secrets.Keys, param);
                LogAudit("Anonymous", "N/A", "LIST", param, true, null, clientIdentity);
                return $"OK|{string.Join(",", keys)}";

            default:
                LogAudit("Anonymous", "N/A", command, param, false, "Unknown command", clientIdentity);
                return "ERROR|Unknown command";
        }
    }

    // =========================================================================
    // MOTOR DE AUTORIZACIÓN (Default Deny, Sin Oráculo de Existencia)
    // =========================================================================
    private (bool IsValid, ApiKeyEntry? Entry) ValidateApiKeyWithInfo(string apiKey)
    {
        if (!_requireAuthentication)
            return (true, null);

        if (string.IsNullOrWhiteSpace(apiKey))
            return (false, null);

        var keyHash = ApiKeyService.ComputeHash(apiKey);
        if (_apiKeys.TryGetValue(keyHash, out var entry) && entry.IsActive)
        {
            return (true, entry);
        }

        return (false, null);
    }

    private static bool IsClientIdentityAllowed(ApiKeyEntry entry, string? clientIdentity)
    {
        var allowedUsers = entry.Permissions.AllowedWindowsUsers;
        if (allowedUsers == null || allowedUsers.Count == 0)
            return true;

        if (string.IsNullOrWhiteSpace(clientIdentity))
            return false;

        foreach (var allowed in allowedUsers)
        {
            if (string.IsNullOrWhiteSpace(allowed))
                continue;

            var trimmed = allowed.Trim();
            if (clientIdentity.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
                return true;

            // Permitir coincidencia sin prefijo de dominio/máquina si el admin escribió solo el usuario (ej. "DefaultAppPool")
            if (!trimmed.Contains('\\') &&
                clientIdentity.EndsWith($"\\{trimmed}", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private SecretEntry? FindAuthorizedSecret(string key, ApiKeyEntry? keyEntry)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;

        // Default Deny: SOLO AccessLevel.Full (o modo anónimo explícito) tiene acceso global.
        // Tanto AccessLevel.Restricted como AccessLevel.ReadOnly o cualquier otro nivel pasan por control estricto.
        if (_requireAuthentication && keyEntry != null && keyEntry.Permissions.Level != AccessLevel.Full)
        {
            var permissions = keyEntry.Permissions;

            // A. Coincidencia exacta por FullKey
            if (_secrets.TryGetValue(key, out var directSecret) && HasPermissionToSecret(keyEntry, directSecret))
            {
                return directSecret;
            }

            // B. Clave relativa dentro de las carpetas autorizadas (requiere coincidencia única inequívoca)
            SecretEntry? resolvedCandidate = null;
            int matchCount = 0;

            foreach (var prefix in permissions.AllowedPrefixes)
            {
                var folder = NormalizeFolderPrefix(prefix);
                if (!string.IsNullOrWhiteSpace(folder))
                {
                    var scopedKey = $"{folder}:{key}";
                    if (_secrets.TryGetValue(scopedKey, out var scopedSecret) && HasPermissionToSecret(keyEntry, scopedSecret))
                    {
                        resolvedCandidate = scopedSecret;
                        matchCount++;
                    }
                }
            }

            if (matchCount == 1)
                return resolvedCandidate;

            if (matchCount > 1)
                return null; // Ambiguo entre varias carpetas autorizadas

            // C. Clave relativa dentro de AllowedSecrets individuales (también requiere coincidencia única inequívoca)
            SecretEntry? allowedCandidate = null;
            int allowedMatchCount = 0;

            foreach (var allowed in permissions.AllowedSecrets)
            {
                if (allowed.EndsWith($":{key}", StringComparison.OrdinalIgnoreCase) &&
                    _secrets.TryGetValue(allowed, out var allowedSecret) &&
                    HasPermissionToSecret(keyEntry, allowedSecret))
                {
                    allowedCandidate = allowedSecret;
                    allowedMatchCount++;
                }
            }

            return allowedMatchCount == 1 ? allowedCandidate : null;
        }

        // Modo Full Access o modo sin autenticación
        if (_secrets.TryGetValue(key, out var exactSecret))
            return exactSecret;

        var relativeMatches = _secrets.Values
            .Where(s => s.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
            .ToList();

        return relativeMatches.Count == 1 ? relativeMatches[0] : null;
    }

    private bool HasPermissionToSecret(ApiKeyEntry? keyEntry, SecretEntry secret)
    {
        if (!_requireAuthentication || keyEntry == null)
            return true;

        var permissions = keyEntry.Permissions;
        if (permissions.Level == AccessLevel.Full)
            return true;

        // 1. Permitido explícitamente en AllowedSecrets
        if (permissions.AllowedSecrets.Any(s =>
            s.Equals(secret.FullKey, StringComparison.OrdinalIgnoreCase) ||
            (string.IsNullOrWhiteSpace(secret.Folder) && s.Equals(secret.Key, StringComparison.OrdinalIgnoreCase))))
        {
            return true;
        }

        // 2. Default Deny para secretos en Raíz (Sin Carpeta)
        if (string.IsNullOrWhiteSpace(secret.Folder))
            return false;

        // 3. Coincidencia con AllowedPrefixes
        return IsFolderMatchingPrefixes(secret.Folder, permissions.AllowedPrefixes);
    }

    private static bool IsKeyWithinPolicyScope(ApiKeyEntry keyEntry, string requestedKey)
    {
        if (keyEntry.Permissions.Level == AccessLevel.Full)
            return true;

        if (keyEntry.Permissions.AllowedSecrets.Any(s => s.Equals(requestedKey, StringComparison.OrdinalIgnoreCase)))
            return true;

        foreach (var prefix in keyEntry.Permissions.AllowedPrefixes)
        {
            var folderPrefix = NormalizeFolderPrefix(prefix);
            if (!string.IsNullOrWhiteSpace(folderPrefix) &&
                requestedKey.StartsWith($"{folderPrefix}:", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsFolderWithinPolicyScope(ApiKeyEntry keyEntry, string folderName)
    {
        if (keyEntry.Permissions.Level == AccessLevel.Full)
            return true;

        if (IsFolderMatchingPrefixes(folderName, keyEntry.Permissions.AllowedPrefixes))
            return true;

        return keyEntry.Permissions.AllowedSecrets.Any(s =>
            s.StartsWith($"{folderName}:", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsFolderMatchingPrefixes(string folder, IEnumerable<string> allowedPrefixes)
    {
        foreach (var prefix in allowedPrefixes)
        {
            var folderPrefix = NormalizeFolderPrefix(prefix);
            if (string.IsNullOrWhiteSpace(folderPrefix))
                continue;

            if (folder.Equals(folderPrefix, StringComparison.OrdinalIgnoreCase) ||
                folder.StartsWith($"{folderPrefix}:", StringComparison.OrdinalIgnoreCase) ||
                folder.StartsWith($"{folderPrefix}/", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeFolderPrefix(string prefix)
        => prefix.Trim().TrimEnd('*').TrimEnd(':');

    private IReadOnlyList<string> GetAuthorizedKeys(ApiKeyEntry keyEntry, string? filter)
    {
        IEnumerable<string> keys = keyEntry.Permissions.Level == AccessLevel.Full
            ? _secrets.Keys
            : _secrets.Values
                .Where(s => HasPermissionToSecret(keyEntry, s))
                .Select(s => s.FullKey);

        return FilterKeys(keys, filter);
    }

    private static IReadOnlyList<string> FilterKeys(IEnumerable<string> keys, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();

        // Si el filtro termina en ':', aplicar coincidencia exacta de prefijo de carpeta
        if (filter.EndsWith(':'))
        {
            return keys
                .Where(k => k.StartsWith(filter, StringComparison.OrdinalIgnoreCase))
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return keys
            .Where(k => k.Contains(filter, StringComparison.OrdinalIgnoreCase))
            .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // =========================================================================
    // RATE LIMITING POR VENTANA DESLIZANTE
    // =========================================================================
    private bool IsRateLimited(string? clientIdentity)
    {
        if (_options.MaxFailedAuthAttemptsPerWindow <= 0)
            return false;

        var bucketKey = string.IsNullOrWhiteSpace(clientIdentity) ? "__anonymous__" : clientIdentity;
        if (!_failedAuthTracker.TryGetValue(bucketKey, out var queue))
            return false;

        var cutoff = DateTime.UtcNow - _options.RateLimitWindow;
        while (queue.TryPeek(out var ts) && ts < cutoff)
        {
            queue.TryDequeue(out _);
        }

        return queue.Count >= _options.MaxFailedAuthAttemptsPerWindow;
    }

    private void RecordFailedAuth(string? clientIdentity)
    {
        if (_options.MaxFailedAuthAttemptsPerWindow <= 0)
            return;

        var bucketKey = string.IsNullOrWhiteSpace(clientIdentity) ? "__anonymous__" : clientIdentity;
        var queue = _failedAuthTracker.GetOrAdd(bucketKey, _ => new ConcurrentQueue<DateTime>());
        queue.Enqueue(DateTime.UtcNow);
    }

    private void LogAudit(
        string apiKeyName,
        string apiKeyId,
        string action,
        string? secretKey,
        bool success,
        string? error,
        string? clientIdentity)
    {
        _auditService.Log(apiKeyName, apiKeyId, action, secretKey, success, error, clientIdentity);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _cts?.Dispose();
        _clientConcurrencyGate.Dispose();
        _auditService.Dispose();
    }
}

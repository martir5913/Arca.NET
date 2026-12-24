using System.Diagnostics;
using System.IO.Pipes;
#if !NET48
using System.Runtime.Versioning;
#endif
using System.Security.Principal;
using System.Text;

namespace Arca.SDK.Clients;

public sealed class ArcaSimpleClient : IArcaClient
{
    private readonly string _pipeName;
    private readonly string? _targetUser;
    private readonly bool _hasCustomPipeName;
    private readonly bool _hasExplicitTarget;
    private readonly bool _allowAutoDiscovery;
    private readonly bool _validatePipeOwner;
    private readonly bool _preferWindowsService;
    private readonly int _timeoutMs;
    private readonly string? _apiKey;

    private string? _resolvedPipeName;
    private volatile bool _useLegacyV1Protocol;

    public ArcaSimpleClient()
        : this(null, null, null, null)
    {
    }

    public ArcaSimpleClient(ArcaClientOptions options)
    {
        if (options == null)
            throw new ArgumentNullException(nameof(options));

        _targetUser = string.IsNullOrWhiteSpace(options.TargetUser) ? null : options.TargetUser!.Trim();
        _hasCustomPipeName = !string.IsNullOrWhiteSpace(options.CustomPipeName);
        _hasExplicitTarget = _hasCustomPipeName || _targetUser != null;
        _pipeName = _hasCustomPipeName
            ? options.CustomPipeName!.Trim()
            : ArcaConstants.GetUserPipeName(_targetUser);

        _timeoutMs = (int)options.Timeout.TotalMilliseconds;
        _apiKey = options.ApiKey;
        _validatePipeOwner = options.ValidatePipeOwner;
        _preferWindowsService = options.PreferWindowsService && !_hasCustomPipeName;
        _allowAutoDiscovery = options.AllowPipeAutoDiscovery ?? !_hasExplicitTarget;
    }

    public ArcaSimpleClient(
        string? apiKey = null,
        TimeSpan? timeout = null,
        string? targetUser = null,
        string? customPipeName = null)
        : this(new ArcaClientOptions
        {
            ApiKey = apiKey,
            Timeout = timeout ?? TimeSpan.FromMilliseconds(ArcaConstants.DefaultTimeoutMs),
            TargetUser = targetUser,
            CustomPipeName = customPipeName
        })
    {
    }

    public async Task<VaultStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        if (!_useLegacyV1Protocol)
        {
            var v2Fields = string.IsNullOrEmpty(_apiKey)
                ? new string?[] { "STATUS" }
                : new string?[] { "STATUS", _apiKey };

            var v2Response = await TrySendV2Async(v2Fields, cancellationToken).ConfigureAwait(false);
            if (v2Response != null)
            {
                if (v2Response.Length >= 3 && v2Response[0] == "OK")
                {
                    return new VaultStatus
                    {
                        IsUnlocked = v2Response[1] == "UNLOCKED",
                        SecretCount = int.TryParse(v2Response[2], out var count) ? count : 0,
                        RequiresAuthentication = v2Response.Length > 3 && v2Response[3] == "AUTH_REQUIRED"
                    };
                }

                return new VaultStatus { IsUnlocked = false };
            }
        }

        // Fallback v1
        var response = await SendV1CommandAsync("STATUS", cancellationToken).ConfigureAwait(false);
        var parts = response.Split('|');

        if (parts[0] == "OK" && parts.Length >= 3)
        {
            return new VaultStatus
            {
                IsUnlocked = parts[1] == "UNLOCKED",
                SecretCount = int.TryParse(parts[2], out var count) ? count : 0,
                RequiresAuthentication = parts.Length > 3 && parts[3] == "AUTH_REQUIRED"
            };
        }

        return new VaultStatus { IsUnlocked = false };
    }

    public async Task<bool> AuthenticateAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(_apiKey))
            return false;

        try
        {
            if (!_useLegacyV1Protocol)
            {
                var v2Response = await TrySendV2Async(new string?[] { "AUTH", _apiKey }, cancellationToken).ConfigureAwait(false);
                if (v2Response != null)
                {
                    return v2Response.Length >= 1 && v2Response[0] == "OK";
                }
            }

            ValidateV1Token(_apiKey!, nameof(_apiKey));
            var response = await SendV1CommandAsync($"AUTH|{_apiKey}", cancellationToken).ConfigureAwait(false);
            return response.StartsWith("OK", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public async Task<SecretResult> GetSecretAsync(string key, CancellationToken cancellationToken = default)
    {
#if NET48
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("Value cannot be null or whitespace.", nameof(key));
#else
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
#endif

        try
        {
            if (!_useLegacyV1Protocol)
            {
                var requestFields = string.IsNullOrEmpty(_apiKey)
                    ? new string?[] { "GET", key }
                    : new string?[] { "GET", _apiKey, key };

                var v2Response = await TrySendV2Async(requestFields, cancellationToken).ConfigureAwait(false);
                if (v2Response != null)
                {
                    return ParseV2SecretResult(key, v2Response);
                }
            }

            // Fallback v1
            ValidateV1Token(key, nameof(key));
            if (!string.IsNullOrEmpty(_apiKey))
                ValidateV1Token(_apiKey!, nameof(_apiKey));

            var command = string.IsNullOrEmpty(_apiKey)
                ? $"GET|{key}"
                : $"GET|{_apiKey}|{key}";

            var response = await SendV1CommandAsync(command, cancellationToken).ConfigureAwait(false);
            var parts = response.Split(new[] { '|' }, 3);

            return parts[0] switch
            {
                "OK" when parts.Length >= 2 => SecretResult.Found(parts[1], parts.Length > 2 ? parts[2] : null),
                "NOTFOUND" => SecretResult.NotFound(key),
                "ERROR" when parts.Length > 1 && IsAuthErrorMessage(parts[1])
                    => SecretResult.AuthenticationFailed(parts[1]),
                "ERROR" when parts.Length > 1 && ContainsOrdinalIgnoreCase(parts[1], "Access denied")
                    => SecretResult.AccessDenied(key),
                "ERROR" => SecretResult.Failed(parts.Length > 1 ? parts[1] : "Unknown error"),
                _ => SecretResult.Failed("Unexpected server response.")
            };
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ArcaSimpleClient] GetSecretAsync error: {ex.Message}");
            return SecretResult.Failed(ex.Message);
        }
    }

    public async Task<string> GetSecretValueAsync(string key, CancellationToken cancellationToken = default)
    {
        var result = await GetSecretAsync(key, cancellationToken).ConfigureAwait(false);

        if (result.IsAuthenticationFailed)
            throw new ArcaAuthenticationException(result.Error ?? "Authentication failed. Check your API Key.");

        if (result.IsAccessDenied)
            throw new ArcaAccessDeniedException(key, "GET");

        if (!result.Success)
            throw new ArcaSecretNotFoundException(key, result.Error);

        return result.Value!;
    }

    public async Task<Dictionary<string, SecretResult>> GetSecretsAsync(
        IEnumerable<string> keys,
        CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<string, SecretResult>();

        foreach (var key in keys)
        {
            results[key] = await GetSecretAsync(key, cancellationToken).ConfigureAwait(false);
        }

        return results;
    }

    public async Task<Dictionary<string, string>> GetFolderSecretsAsync(
        string folderName,
        bool stripFolderPrefix = true,
        CancellationToken cancellationToken = default)
    {
#if NET48
        if (string.IsNullOrWhiteSpace(folderName))
            throw new ArgumentException("Value cannot be null or whitespace.", nameof(folderName));
#else
        ArgumentException.ThrowIfNullOrWhiteSpace(folderName);
#endif

        var normalizedFolder = folderName.Trim().TrimEnd(':');
        var folderPrefix = $"{normalizedFolder}:";

        if (!_useLegacyV1Protocol)
        {
            var requestFields = string.IsNullOrEmpty(_apiKey)
                ? new string?[] { "GETFOLDER", normalizedFolder }
                : new string?[] { "GETFOLDER", _apiKey, normalizedFolder };

            var v2Response = await TrySendV2Async(requestFields, cancellationToken).ConfigureAwait(false);
            if (v2Response != null)
            {
                if (v2Response.Length >= 1 && v2Response[0] == "OK")
                {
                    var folderResults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 1; i + 1 < v2Response.Length; i += 2)
                    {
                        var fullKey = v2Response[i];
                        var secretVal = v2Response[i + 1];
                        if (string.IsNullOrEmpty(fullKey) || secretVal == null)
                            continue;

                        var targetKey = stripFolderPrefix && fullKey!.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase)
                            ? fullKey.Substring(folderPrefix.Length)
                            : fullKey!;

                        folderResults[targetKey] = secretVal;
                    }

                    return folderResults;
                }

                ThrowForV2Error(v2Response, normalizedFolder, "GETFOLDER");
            }
        }

        // Fallback v1 seguro: exige coincidencia estricta de prefijo "Carpeta:" para evitar fugas por subcadena
        var keys = await ListKeysAsync(folderPrefix, cancellationToken).ConfigureAwait(false);
        var results = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var key in keys)
        {
            if (!key.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase))
                continue;

            var secret = await GetSecretAsync(key, cancellationToken).ConfigureAwait(false);
            if (secret.IsAuthenticationFailed)
                throw new ArcaAuthenticationException(secret.Error ?? "Authentication failed.");

            if (secret.Success && secret.Value != null)
            {
                var targetKey = stripFolderPrefix
                    ? key.Substring(folderPrefix.Length)
                    : key;

                results[targetKey] = secret.Value;
            }
        }

        return results;
    }

    public async Task<IReadOnlyList<string>> ListKeysAsync(
        string? filter = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (!_useLegacyV1Protocol)
            {
                string?[] v2Fields;
                if (string.IsNullOrEmpty(_apiKey))
                {
                    v2Fields = string.IsNullOrWhiteSpace(filter)
                        ? new string?[] { "LIST" }
                        : new string?[] { "LIST", filter };
                }
                else
                {
                    v2Fields = string.IsNullOrWhiteSpace(filter)
                        ? new string?[] { "LIST", _apiKey }
                        : new string?[] { "LIST", _apiKey, filter };
                }

                var v2Response = await TrySendV2Async(v2Fields, cancellationToken).ConfigureAwait(false);
                if (v2Response != null)
                {
                    if (v2Response.Length >= 1 && v2Response[0] == "OK")
                    {
                        var list = new List<string>(Math.Max(0, v2Response.Length - 1));
                        for (int i = 1; i < v2Response.Length; i++)
                        {
                            if (!string.IsNullOrEmpty(v2Response[i]))
                                list.Add(v2Response[i]!);
                        }
                        return list;
                    }

                    ThrowForV2Error(v2Response, null, "LIST");
                }
            }

            // Fallback v1
            if (!string.IsNullOrEmpty(_apiKey))
                ValidateV1Token(_apiKey!, nameof(_apiKey));
            if (!string.IsNullOrWhiteSpace(filter))
                ValidateV1Token(filter!, nameof(filter));

            string command;
            if (string.IsNullOrEmpty(_apiKey))
            {
                command = string.IsNullOrWhiteSpace(filter) ? "LIST" : $"LIST|{filter}";
            }
            else
            {
                command = string.IsNullOrWhiteSpace(filter) ? $"LIST|{_apiKey}" : $"LIST|{_apiKey}|{filter}";
            }

            var response = await SendV1CommandAsync(command, cancellationToken).ConfigureAwait(false);
            var parts = response.Split(new[] { '|' }, 2);

            if (parts[0] == "OK" && parts.Length >= 2 && !string.IsNullOrEmpty(parts[1]))
            {
                return parts[1].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
            }

            if (parts[0] == "OK")
            {
                return Array.Empty<string>();
            }

            if (parts[0] == "ERROR")
            {
                var errorMessage = parts.Length > 1 ? parts[1] : "Unknown error";

                if (IsAuthErrorMessage(errorMessage))
                    throw new ArcaAuthenticationException(errorMessage);

                if (ContainsOrdinalIgnoreCase(errorMessage, "Access denied") ||
                    ContainsOrdinalIgnoreCase(errorMessage, "cannot list"))
                {
                    throw new ArcaAccessDeniedException(
                        "Your API Key does not have permission to list secrets. " +
                        "Contact your administrator to enable 'Can list available secrets' permission.",
                        resource: null,
                        operation: "LIST");
                }

                throw new ArcaException(errorMessage);
            }

            return Array.Empty<string>();
        }
        catch (ArcaException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ArcaSimpleClient] ListKeysAsync error: {ex.Message}");
            throw new ArcaException($"Failed to list secrets: {ex.Message}", ex);
        }
    }

    public async Task<bool> KeyExistsAsync(string key, CancellationToken cancellationToken = default)
    {
#if NET48
        if (string.IsNullOrWhiteSpace(key))
            throw new ArgumentException("Value cannot be null or whitespace.", nameof(key));
#else
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
#endif

        try
        {
            if (!_useLegacyV1Protocol)
            {
                var fields = string.IsNullOrEmpty(_apiKey)
                    ? new string?[] { "EXISTS", key }
                    : new string?[] { "EXISTS", _apiKey, key };

                var v2Response = await TrySendV2Async(fields, cancellationToken).ConfigureAwait(false);
                if (v2Response != null)
                {
                    return v2Response.Length >= 1 && v2Response[0] == "TRUE";
                }
            }

            ValidateV1Token(key, nameof(key));
            if (!string.IsNullOrEmpty(_apiKey))
                ValidateV1Token(_apiKey!, nameof(_apiKey));

            var command = string.IsNullOrEmpty(_apiKey)
                ? $"EXISTS|{key}"
                : $"EXISTS|{_apiKey}|{key}";

            var response = await SendV1CommandAsync(command, cancellationToken).ConfigureAwait(false);
            return response == "TRUE";
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ArcaSimpleClient] KeyExistsAsync error: {ex.Message}");
            return false;
        }
    }

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var status = await GetStatusAsync(cancellationToken).ConfigureAwait(false);

            if (!status.IsUnlocked)
                return false;

            if (status.RequiresAuthentication)
            {
                if (string.IsNullOrEmpty(_apiKey))
                {
                    Debug.WriteLine("[ArcaSimpleClient] Server requires authentication but no API Key provided");
                    return false;
                }

                return await AuthenticateAsync(cancellationToken).ConfigureAwait(false);
            }

            return true;
        }
        catch (ArcaException ex)
        {
            Debug.WriteLine($"[ArcaSimpleClient] IsAvailableAsync: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    // =========================================================================
    // TRANSPORTE V2 CON DETECCIÓN AUTOMÁTICA DE SERVIDORES LEGACY V1
    // =========================================================================
    private async Task<string?[]?> TrySendV2Async(string?[] fields, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_timeoutMs);

        var (pipeClient, connectedPipe) = await ConnectPipeAsync(cts.Token).ConfigureAwait(false);
#if NET48
        using (pipeClient)
#else
        await using (pipeClient)
#endif
        {
            try
            {
                var frame = IpcProtocolV2.EncodeFrame(fields);
                await pipeClient.WriteAsync(frame, 0, frame.Length, cts.Token).ConfigureAwait(false);
                await pipeClient.FlushAsync(cts.Token).ConfigureAwait(false);

                var magicBuf = new byte[IpcProtocolV2.MagicLength];
                var firstRead = await pipeClient.ReadAsync(magicBuf, 0, magicBuf.Length, cts.Token).ConfigureAwait(false);
                if (firstRead == 0)
                    throw new EndOfStreamException("Server closed connection without sending a response.");

                while (firstRead < magicBuf.Length && IsPartialMagicMatch(magicBuf, firstRead))
                {
                    var more = await pipeClient.ReadAsync(magicBuf, firstRead, magicBuf.Length - firstRead, cts.Token).ConfigureAwait(false);
                    if (more == 0)
                        break;
                    firstRead += more;
                }

                if (IpcProtocolV2.IsMagic(magicBuf, firstRead))
                {
                    return await IpcProtocolV2.ReadFrameAfterMagicAsync(pipeClient, cts.Token).ConfigureAwait(false);
                }

                // El servidor respondió texto v1 (instancia legacy de Arca.NET): drenar resto de línea y activar fallback
                try
                {
                    var drain = new byte[256];
                    while (await pipeClient.ReadAsync(drain, 0, drain.Length, cts.Token).ConfigureAwait(false) > 0)
                    {
                        if (Array.IndexOf(drain, (byte)'\n') >= 0)
                            break;
                    }
                }
                catch { }

                _useLegacyV1Protocol = true;
                Debug.WriteLine($"[ArcaSimpleClient] Legacy v1 server detected on pipe '{connectedPipe}'. Switching to v1 compatibility mode.");
                return null;
            }
            catch (ArcaException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _resolvedPipeName = null;
                throw new ArcaException($"Failed to communicate with Arca: {ex.Message}", ex);
            }
        }
    }

    private async Task<string> SendV1CommandAsync(string command, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(_timeoutMs);

        var (pipeClient, _) = await ConnectPipeAsync(cts.Token).ConfigureAwait(false);
#if NET48
        using (pipeClient)
#else
        await using (pipeClient)
#endif
        {
            try
            {
                var commandBytes = Encoding.UTF8.GetBytes(command + "\n");
                await pipeClient.WriteAsync(commandBytes, 0, commandBytes.Length, cts.Token).ConfigureAwait(false);
                await pipeClient.FlushAsync(cts.Token).ConfigureAwait(false);

                using var ms = new MemoryStream(256);
                var buffer = new byte[4096];
                while (ms.Length < IpcProtocolV2.MaxFramePayloadBytes)
                {
                    var bytesRead = await pipeClient.ReadAsync(buffer, 0, buffer.Length, cts.Token).ConfigureAwait(false);
                    if (bytesRead == 0)
                        break;

                    var newlineIdx = Array.IndexOf(buffer, (byte)'\n', 0, bytesRead);
                    if (newlineIdx >= 0)
                    {
                        ms.Write(buffer, 0, newlineIdx);
                        break;
                    }

                    ms.Write(buffer, 0, bytesRead);
                }

                return Encoding.UTF8.GetString(ms.ToArray()).TrimEnd('\r', '\n');
            }
            catch (ArcaException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _resolvedPipeName = null;
                throw new ArcaException($"Failed to communicate with Arca: {ex.Message}", ex);
            }
        }
    }

    // =========================================================================
    // CONEXIÓN SEGURA Y VALIDACIÓN DE PROPIETARIO DEL PIPE (ANTI PIPE-SQUATTING)
    // =========================================================================
    private async Task<(NamedPipeClientStream Stream, string PipeName)> ConnectPipeAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_resolvedPipeName))
        {
            var reused = await TryConnectAndVerifyCandidateAsync(_resolvedPipeName!, Math.Min(_timeoutMs, 1000), cancellationToken)
                .ConfigureAwait(false);
            if (reused != null)
                return (reused, _resolvedPipeName!);

            _resolvedPipeName = null;
        }

        var candidates = new List<string>();

        // 1. Si NO se indicó TargetUser ni CustomPipeName, priorizar el Servicio Windows 24/7 ("arca-vault-service")
        if (_preferWindowsService && _targetUser == null)
            candidates.Add(ArcaConstants.ServicePipeName);

        if (!string.IsNullOrWhiteSpace(_pipeName) && !candidates.Contains(_pipeName, StringComparer.OrdinalIgnoreCase))
            candidates.Add(_pipeName);

        // 2. Si se configuró TargetUser (ej. app IIS migrada) y su sesión RDP está cerrada,
        //    permitir fallback seguro al pipe oficial del Servicio 24/7 ("arca-vault-service")
        if (_preferWindowsService && _targetUser != null &&
            !candidates.Contains(ArcaConstants.ServicePipeName, StringComparer.OrdinalIgnoreCase))
        {
            candidates.Add(ArcaConstants.ServicePipeName);
        }

        if (_allowAutoDiscovery)
        {
            if (!candidates.Contains(ArcaConstants.LegacyPipeName, StringComparer.OrdinalIgnoreCase))
                candidates.Add(ArcaConstants.LegacyPipeName);

            if (!candidates.Contains(ArcaConstants.PipeName, StringComparer.OrdinalIgnoreCase))
                candidates.Add(ArcaConstants.PipeName);

            if (IsWindowsPlatform())
            {
                try
                {
                    var discovered = Directory.GetFiles(@"\\.\pipe\", "arca-vault*")
                        .Select(Path.GetFileName)
                        .Where(p => !string.IsNullOrWhiteSpace(p));

                    foreach (var pipe in discovered)
                    {
                        if (!candidates.Contains(pipe!, StringComparer.OrdinalIgnoreCase))
                            candidates.Add(pipe!);
                    }
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[ArcaSimpleClient] Pipe discovery warning: {ex.Message}");
                }
            }
        }

        var probeTimeoutMs = candidates.Count > 1 ? Math.Max(350, _timeoutMs / candidates.Count) : _timeoutMs;

        foreach (var candidate in candidates)
        {
            var connected = await TryConnectAndVerifyCandidateAsync(candidate, probeTimeoutMs, cancellationToken)
                .ConfigureAwait(false);
            if (connected != null)
            {
                _resolvedPipeName = candidate;
                Debug.WriteLine($"[ArcaSimpleClient] Connected and verified Arca pipe: {candidate}");
                return (connected, candidate);
            }
        }

        throw new ArcaException("Connection to Arca timed out or failed pipe ownership verification. Ensure Arca.NET is running and unlocked.");
    }

    private async Task<NamedPipeClientStream?> TryConnectAndVerifyCandidateAsync(
        string candidatePipe,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        NamedPipeClientStream? stream = null;
        try
        {
            stream = new NamedPipeClientStream(
                ".",
                candidatePipe,
                PipeDirection.InOut,
                PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
#if NET48
            await stream.ConnectAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
#else
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeCts.CancelAfter(timeoutMs);
            await stream.ConnectAsync(probeCts.Token).ConfigureAwait(false);
#endif

            if (_validatePipeOwner && IsWindowsPlatform())
            {
#if NET48
                var ownerValid = VerifyPipeOwner(stream, candidatePipe);
#else
                var ownerValid = OperatingSystem.IsWindows() && VerifyPipeOwner(stream, candidatePipe);
#endif
                if (!ownerValid)
                {
                    Debug.WriteLine($"[ArcaSimpleClient] Security warning: rejected pipe '{candidatePipe}' due to unexpected owner SID.");
                    stream.Dispose();
                    return null;
                }
            }

            return stream;
        }
        catch
        {
            stream?.Dispose();
            return null;
        }
    }

#if !NET48
    [SupportedOSPlatform("windows")]
#endif
    private bool VerifyPipeOwner(NamedPipeClientStream stream, string pipeName)
    {
        try
        {
            var ownerSid = GetPipeOwnerSid(stream);
            if (ownerSid == null)
                return false;

            // Siempre confiar en LocalSystem y Administradores locales (servicios del sistema)
            if (ownerSid.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
                ownerSid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid))
            {
                return true;
            }

            // 0. Si es el pipe oficial del Servicio de Windows, aceptar también NT SERVICE\ArcaVaultService o usuario actual (en pruebas locales)
            if (pipeName.Equals(ArcaConstants.ServicePipeName, StringComparison.OrdinalIgnoreCase))
            {
                var svcSid = TryResolveAccountSid(@"NT SERVICE\ArcaVaultService");
                if (svcSid != null && ownerSid.Equals(svcSid))
                    return true;

                var me = WindowsIdentity.GetCurrent().User;
                return me != null && ownerSid.Equals(me);
            }

            // 1. Si se especificó TargetUser explícito, exigir coincidencia con su SID
            if (!string.IsNullOrWhiteSpace(_targetUser))
            {
                var expectedSid = TryResolveAccountSid(_targetUser!);
                return expectedSid != null && ownerSid.Equals(expectedSid);
            }

            // 2. Si el pipe sigue el formato "arca-vault-{username}-simple", exigir que el dueño real
            //    del pipe en el kernel de Windows sea exactamente ese usuario (bloquea Pipe Squatting).
            var userFromPipe = TryExtractUserFromPipeName(pipeName);
            if (!string.IsNullOrWhiteSpace(userFromPipe))
            {
                var expectedSid = TryResolveAccountSid(userFromPipe!);
                return expectedSid != null && ownerSid.Equals(expectedSid);
            }

            // 3. Para nombres personalizados o legacy sin usuario, exigir que pertenezca al usuario actual
            var currentUserSid = WindowsIdentity.GetCurrent().User;
            return currentUserSid != null && ownerSid.Equals(currentUserSid);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ArcaSimpleClient] Pipe owner verification error: {ex.Message}");
            return false;
        }
    }

#if !NET48
    [SupportedOSPlatform("windows")]
#endif
    private static SecurityIdentifier? GetPipeOwnerSid(NamedPipeClientStream stream)
    {
#if NET48
        var security = stream.GetAccessControl();
        return security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
#else
        if (!OperatingSystem.IsWindows())
            return null;

        var security = PipesAclExtensions.GetAccessControl(stream);
        return security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
#endif
    }

#if !NET48
    [SupportedOSPlatform("windows")]
#endif
    private static SecurityIdentifier? TryResolveAccountSid(string accountName)
    {
        try
        {
            if (accountName.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase))
                return new SecurityIdentifier(accountName);

            return (SecurityIdentifier)new NTAccount(accountName).Translate(typeof(SecurityIdentifier));
        }
        catch
        {
            return null;
        }
    }

    private static string? TryExtractUserFromPipeName(string pipeName)
    {
        const string prefix = ArcaConstants.PipeName + "-";
        const string suffix = "-simple";

        if (pipeName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            pipeName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
            pipeName.Length > prefix.Length + suffix.Length)
        {
            return pipeName.Substring(prefix.Length, pipeName.Length - prefix.Length - suffix.Length);
        }

        return null;
    }

    private static SecretResult ParseV2SecretResult(string key, string?[] response)
    {
        if (response.Length == 0)
            return SecretResult.Failed("Empty server response.");

        var status = response[0];
        if (status == "OK" && response.Length >= 2 && response[1] != null)
            return SecretResult.Found(response[1]!, response.Length > 2 ? response[2] : null);

        if (status == "NOTFOUND")
            return SecretResult.NotFound(key);

        if (status == "ERROR")
        {
            var code = response.Length > 1 ? response[1] : "";
            var message = response.Length > 2 ? response[2] ?? "Unknown error" : code ?? "Unknown error";

            if (string.Equals(code, "AUTH_FAILED", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(code, "RATE_LIMITED", StringComparison.OrdinalIgnoreCase))
                return SecretResult.AuthenticationFailed(message);

            if (string.Equals(code, "ACCESS_DENIED", StringComparison.OrdinalIgnoreCase))
                return SecretResult.AccessDenied(key);

            return SecretResult.Failed(message);
        }

        return SecretResult.Failed("Unexpected server response.");
    }

    private static void ThrowForV2Error(string?[] response, string? resource, string operation)
    {
        var code = response.Length > 1 ? response[1] : "";
        var message = response.Length > 2 ? response[2] ?? "Unknown error" : code ?? "Unknown error";

        if (string.Equals(code, "AUTH_FAILED", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(code, "RATE_LIMITED", StringComparison.OrdinalIgnoreCase))
            throw new ArcaAuthenticationException(message);

        if (string.Equals(code, "ACCESS_DENIED", StringComparison.OrdinalIgnoreCase))
            throw new ArcaAccessDeniedException(message, resource, operation);

        throw new ArcaException(message);
    }

    private static bool IsPartialMagicMatch(byte[] buf, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (buf[i] != IpcProtocolV2.MagicBytes[i])
                return false;
        }
        return true;
    }

    private static void ValidateV1Token(string value, string paramName)
    {
        if (value.IndexOfAny(new[] { '|', '\r', '\n' }) >= 0)
            throw new ArgumentException("Invalid delimiter character ('|', '\\r', or '\\n') for legacy v1 protocol.", paramName);
    }

    private static bool IsAuthErrorMessage(string message)
        => ContainsOrdinalIgnoreCase(message, "Invalid API Key") ||
           ContainsOrdinalIgnoreCase(message, "Authentication required") ||
           ContainsOrdinalIgnoreCase(message, "Too many failed");

    private static bool IsWindowsPlatform()
    {
#if NET48
        return Environment.OSVersion.Platform == PlatformID.Win32NT;
#else
        return OperatingSystem.IsWindows();
#endif
    }

    private static bool ContainsOrdinalIgnoreCase(string source, string value)
        => source.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;

    public void Dispose()
    {
        _resolvedPipeName = null;
    }
}

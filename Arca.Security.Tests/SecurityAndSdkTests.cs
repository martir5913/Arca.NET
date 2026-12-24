using Arca.Core.Entities;
using Arca.Core.Security;
using Arca.Core.Services;
using Arca.Infrastructure.Ipc;
using Arca.Infrastructure.Persistence;
using Arca.Infrastructure.Security;
using Arca.SDK;
using Arca.SDK.Clients;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Arca.Security.Tests;

public sealed class SecurityAndSdkTests : IDisposable
{
    private readonly string _tempDir;

    public SecurityAndSdkTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"arca-sec-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    private SecretPipeServer CreateTestServer(out string pipeName, Action<PipeServerOptions>? configure = null)
    {
        pipeName = $"arca-test-{Guid.NewGuid():N}";
        var options = new PipeServerOptions
        {
            CustomPipeName = pipeName,
            RequireAuthentication = true,
            AllowIisUsers = false,
            AuditLogDirectory = Path.Combine(_tempDir, $"logs-{Guid.NewGuid():N}")
        };
        configure?.Invoke(options);
        return new SecretPipeServer(options);
    }

    private static ArcaSimpleClient CreateClient(string pipeName, string? apiKey = null, bool validateOwner = true)
        => new(new ArcaClientOptions
        {
            CustomPipeName = pipeName,
            ApiKey = apiKey,
            Timeout = TimeSpan.FromSeconds(5),
            ValidatePipeOwner = validateOwner,
            AllowPipeAutoDiscovery = false
        });

    [Fact]
    public async Task FailClosed_ZeroApiKeys_RejectsAllAccess()
    {
        using var server = CreateTestServer(out var pipeName);
        server.UpdateSecrets([new SecretEntry(Guid.NewGuid(), "Sql", "Server=prod;", "Portal")]);
        server.UpdateApiKeys([]);
        server.Start();
        await Task.Delay(100);

        using var client = CreateClient(pipeName, apiKey: null);

        var status = await client.GetStatusAsync();
        Assert.True(status.IsUnlocked);
        Assert.True(status.RequiresAuthentication);
        Assert.Equal(0, status.SecretCount); // No filtra conteo sin autenticar

        await Assert.ThrowsAsync<ArcaAuthenticationException>(() => client.GetSecretValueAsync("Portal:Sql"));
        await Assert.ThrowsAsync<ArcaAuthenticationException>(() => client.ListKeysAsync());
        await Assert.ThrowsAsync<ArcaAuthenticationException>(() => client.GetFolderSecretsAsync("Portal"));
    }

    [Fact]
    public async Task ProtocolV2_HandlesDelimitersNewlinesAndLargePayloads()
    {
        var (rawKey, keyHash) = ApiKeyService.GenerateApiKey();
        var largePemLikeSecret = "-----BEGIN PRIVATE KEY-----\n" +
                                 new string('A', 12_000) + "|pipe|delimited|value\r\n" +
                                 "line2,with,commas\n-----END PRIVATE KEY-----";

        using var server = CreateTestServer(out var pipeName);
        server.UpdateSecrets([
            new SecretEntry(Guid.NewGuid(), "Cert:Pem", largePemLikeSecret, "Portal", "Desc|with|pipes"),
            new SecretEntry(Guid.NewGuid(), "Conn", "User=a;Pass=p|a|s|s;", "Portal")
        ]);
        server.UpdateApiKeys([
            new ApiKeyEntry(Guid.NewGuid(), "FullKey", keyHash, null, DateTime.UtcNow, null, true,
                new ApiKeyPermissions(AccessLevel.Full, [], [], CanList: true))
        ]);
        server.Start();
        await Task.Delay(100);

        using var client = CreateClient(pipeName, rawKey);

        var certResult = await client.GetSecretAsync("Portal:Cert:Pem");
        Assert.True(certResult.Success);
        Assert.Equal(largePemLikeSecret, certResult.Value);
        Assert.Equal("Desc|with|pipes", certResult.Description);

        var conn = await client.GetSecretValueAsync("Portal:Conn");
        Assert.Equal("User=a;Pass=p|a|s|s;", conn);
    }

    [Fact]
    public async Task GranularAuthorization_DefaultDenyRoot_NoExistenceOracle_ExactFolderIsolation()
    {
        var (rawKey, keyHash) = ApiKeyService.GenerateApiKey();

        using var server = CreateTestServer(out var pipeName);
        server.UpdateSecrets([
            new SecretEntry(Guid.NewGuid(), "ConnectionStrings:Sql", "Server=DB_Pagos;", "Pagos"),
            new SecretEntry(Guid.NewGuid(), "Jwt:Key", "jwt-pagos", "Pagos"),
            new SecretEntry(Guid.NewGuid(), "ConnectionStrings:Sql", "Server=DB_PagosAdmin;", "PagosAdmin"),
            new SecretEntry(Guid.NewGuid(), "Pagos:Leak", "should-not-leak", "OtroProyecto"),
            new SecretEntry(Guid.NewGuid(), "ConnectionStrings:Sql", "Server=DB_RootOrphan;", Folder: null),
            new SecretEntry(Guid.NewGuid(), "SecretOnlyInAdmin", "top-secret", "Admin")
        ]);
        server.UpdateApiKeys([
            new ApiKeyEntry(Guid.NewGuid(), "PagosOnly", keyHash, null, DateTime.UtcNow, null, true,
                new ApiKeyPermissions(AccessLevel.Restricted, [], ["Pagos:*"], CanList: false))
        ]);
        server.Start();
        await Task.Delay(100);

        using var client = CreateClient(pipeName, rawKey);

        // 1. Lectura autorizada (completa y relativa)
        Assert.Equal("Server=DB_Pagos;", await client.GetSecretValueAsync("Pagos:ConnectionStrings:Sql"));
        Assert.Equal("Server=DB_Pagos;", await client.GetSecretValueAsync("ConnectionStrings:Sql"));

        // 2. GetFolderSecretsAsync exacto (NO trae PagosAdmin ni OtroProyecto:Pagos:Leak) y funciona incluso con CanList=false
        var folder = await client.GetFolderSecretsAsync("Pagos");
        Assert.Equal(2, folder.Count);
        Assert.Equal("Server=DB_Pagos;", folder["ConnectionStrings:Sql"]);
        Assert.Equal("jwt-pagos", folder["Jwt:Key"]);

        // 3. CanList=false deniega LIST
        await Assert.ThrowsAsync<ArcaAccessDeniedException>(() => client.ListKeysAsync());

        // 4. Sin oráculo de existencia: secreto existente en Admin vs inexistente en Admin devuelven exactamente el mismo estado AccessDenied
        var existingOther = await client.GetSecretAsync("Admin:SecretOnlyInAdmin");
        var missingOther = await client.GetSecretAsync("Admin:DoesNotExistAtAll");
        Assert.False(existingOther.Success);
        Assert.False(missingOther.Success);
        Assert.True(existingOther.IsAccessDenied);
        Assert.True(missingOther.IsAccessDenied);
        Assert.Null(existingOther.Value);
        Assert.Null(missingOther.Value);

        // 5. Dentro de su propia carpeta autorizada, clave inexistente sí devuelve NotFound
        await Assert.ThrowsAsync<ArcaSecretNotFoundException>(() => client.GetSecretValueAsync("Pagos:NoExiste"));

        // 6. Carpeta no autorizada en GetFolderSecretsAsync devuelve AccessDenied
        await Assert.ThrowsAsync<ArcaAccessDeniedException>(() => client.GetFolderSecretsAsync("PagosAdmin"));
    }

    [Fact]
    public async Task AccessLevelReadOnly_IsNotTreatedAsFullAccess()
    {
        var (rawKey, keyHash) = ApiKeyService.GenerateApiKey();

        using var server = CreateTestServer(out var pipeName);
        server.UpdateSecrets([
            new SecretEntry(Guid.NewGuid(), "PublicKey", "ok", "AppA"),
            new SecretEntry(Guid.NewGuid(), "AdminKey", "forbidden", "AppB"),
            new SecretEntry(Guid.NewGuid(), "RootKey", "forbidden-root", null)
        ]);
        server.UpdateApiKeys([
            new ApiKeyEntry(Guid.NewGuid(), "ReadOnlyKey", keyHash, null, DateTime.UtcNow, null, true,
                new ApiKeyPermissions(AccessLevel.ReadOnly, [], ["AppA:*"], CanList: true))
        ]);
        server.Start();
        await Task.Delay(100);

        using var client = CreateClient(pipeName, rawKey);

        Assert.Equal("ok", await client.GetSecretValueAsync("AppA:PublicKey"));
        await Assert.ThrowsAsync<ArcaAccessDeniedException>(() => client.GetSecretValueAsync("AppB:AdminKey"));
        await Assert.ThrowsAsync<ArcaAccessDeniedException>(() => client.GetSecretValueAsync("RootKey"));
    }

    [Fact]
    public async Task WindowsIdentityBinding_AndAuditLogging_WorkCorrectly()
    {
        var (blockedKey, blockedHash) = ApiKeyService.GenerateApiKey();
        var (allowedKey, allowedHash) = ApiKeyService.GenerateApiKey();
        var currentIdentity = OperatingSystem.IsWindows()
            ? WindowsIdentity.GetCurrent().Name
            : Environment.UserName;

        using var server = CreateTestServer(out var pipeName);
        server.UpdateSecrets([new SecretEntry(Guid.NewGuid(), "Token", "abc123", "App")]);
        server.UpdateApiKeys([
            new ApiKeyEntry(Guid.NewGuid(), "BoundToOther", blockedHash, null, DateTime.UtcNow, null, true,
                new ApiKeyPermissions(AccessLevel.Full, [], [], CanList: true, AllowedWindowsUsers: [@"IIS APPPOOL\SomeOtherPool"])),
            new ApiKeyEntry(Guid.NewGuid(), "BoundToCurrent", allowedHash, null, DateTime.UtcNow, null, true,
                new ApiKeyPermissions(AccessLevel.Full, [], [], CanList: true, AllowedWindowsUsers: [currentIdentity]))
        ]);
        server.Start();
        await Task.Delay(100);

        using var blockedClient = CreateClient(pipeName, blockedKey);
        await Assert.ThrowsAsync<ArcaAccessDeniedException>(() => blockedClient.GetSecretValueAsync("App:Token"));

        using var allowedClient = CreateClient(pipeName, allowedKey);
        Assert.Equal("abc123", await allowedClient.GetSecretValueAsync("App:Token"));

        var logs = server.AuditService.GetRecentLogs(10);
        Assert.Contains(logs, l => l.ApiKeyName == "BoundToCurrent" && l.Success && !string.IsNullOrEmpty(l.ClientIdentity));
        Assert.Contains(logs, l => l.ApiKeyName == "BoundToOther" && !l.Success);
    }

    [Fact]
    public async Task LegacyV1Client_Remains100PercentCompatibleWithHardenedServer()
    {
        var (rawKey, keyHash) = ApiKeyService.GenerateApiKey();

        using var server = CreateTestServer(out var pipeName);
        server.UpdateSecrets([
            new SecretEntry(Guid.NewGuid(), "Db", "Server=legacy;", "Portal")
        ]);
        server.UpdateApiKeys([
            new ApiKeyEntry(Guid.NewGuid(), "LegacyApp", keyHash, null, DateTime.UtcNow, null, true,
                new ApiKeyPermissions(AccessLevel.Restricted, [], ["Portal:*"], CanList: true))
        ]);
        server.Start();
        await Task.Delay(100);

        static async Task<string> SendRawV1Async(string pipe, string line)
        {
            await using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(3000);
            var req = Encoding.UTF8.GetBytes(line + "\n");
            await client.WriteAsync(req);
            await client.FlushAsync();

            var buf = new byte[4096];
            var read = await client.ReadAsync(buf);
            return Encoding.UTF8.GetString(buf, 0, read).TrimEnd('\r', '\n');
        }

        Assert.Equal("OK|UNLOCKED|0|AUTH_REQUIRED", await SendRawV1Async(pipeName, "STATUS"));
        Assert.Equal("OK|AUTHENTICATED", await SendRawV1Async(pipeName, $"AUTH|{rawKey}"));
        Assert.Equal("OK|Server=legacy;|", await SendRawV1Async(pipeName, $"GET|{rawKey}|Portal:Db"));
        Assert.Equal("OK|Portal:Db", await SendRawV1Async(pipeName, $"LIST|{rawKey}"));
        Assert.Equal("TRUE", await SendRawV1Async(pipeName, $"EXISTS|{rawKey}|Portal:Db"));
    }

    [Fact]
    public async Task NewSdk_AutoFallsBackToLegacyV1Server()
    {
        var pipeName = $"arca-legacy-sim-{Guid.NewGuid():N}";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        // Simular servidor Arca.NET v1.3.1 que solo entiende texto delimitado por '|'
        var serverTask = Task.Run(async () =>
        {
            for (int i = 0; i < 4 && !cts.IsCancellationRequested; i++)
            {
                try
                {
                    await using var pipe = new NamedPipeServerStream(
                        pipeName,
                        PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);
                    await pipe.WaitForConnectionAsync(cts.Token);

                    var buf = new byte[4096];
                    var read = await pipe.ReadAsync(buf, cts.Token);
                    var req = Encoding.UTF8.GetString(buf, 0, read).TrimEnd('\r', '\n');

                    string resp;
                    if (req.StartsWith("ARC2", StringComparison.Ordinal))
                        resp = "ERROR|Authentication required. Provide API Key.";
                    else if (req.StartsWith("GET|arca_test|Portal:Db", StringComparison.Ordinal))
                        resp = "OK|Server=FromLegacy;|Legacy desc";
                    else
                        resp = "NOTFOUND";

                    var outBytes = Encoding.UTF8.GetBytes(resp + "\n");
                    await pipe.WriteAsync(outBytes, cts.Token);
                    await pipe.FlushAsync(cts.Token);
                    if (pipe.IsConnected) pipe.Disconnect();
                }
                catch { }
            }
        }, cts.Token);

        await Task.Delay(100);

        using var sdkClient = CreateClient(pipeName, apiKey: "arca_test");
        var result = await sdkClient.GetSecretAsync("Portal:Db");

        Assert.True(result.Success);
        Assert.Equal("Server=FromLegacy;", result.Value);
        Assert.Equal("Legacy desc", result.Description);
    }

    [Fact]
    public async Task RateLimiter_BlocksExcessiveFailedAuthAttempts()
    {
        using var server = CreateTestServer(out var pipeName, opts =>
        {
            opts.MaxFailedAuthAttemptsPerWindow = 3;
            opts.RateLimitWindow = TimeSpan.FromMinutes(1);
        });
        server.Start();
        await Task.Delay(100);

        using var client = CreateClient(pipeName, apiKey: "arca_wrong_key");

        for (int i = 0; i < 3; i++)
        {
            await Assert.ThrowsAsync<ArcaAuthenticationException>(() => client.GetSecretValueAsync("Any:Key"));
        }

        var ex = await Assert.ThrowsAsync<ArcaAuthenticationException>(() => client.GetSecretValueAsync("Any:Key"));
        Assert.Contains("Too many failed", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PipeAcl_DoesNotGrantEveryoneOrBuiltinUsers()
    {
        if (!OperatingSystem.IsWindows())
            return;

        using var server = CreateTestServer(out var pipeName, opts => opts.AllowIisUsers = true);
        server.Start();
        await Task.Delay(100);

        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(3000);

        var security = PipesAclExtensions.GetAccessControl(client);
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToList();

        var worldSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var builtinUsersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var currentUserSid = WindowsIdentity.GetCurrent().User!;

        var ruleSids = new List<SecurityIdentifier>();
        foreach (var rule in rules)
        {
            if (rule.IdentityReference is SecurityIdentifier sid)
                ruleSids.Add(sid);
        }

        Assert.DoesNotContain(worldSid, ruleSids);
        Assert.DoesNotContain(builtinUsersSid, ruleSids);
        Assert.Contains(currentUserSid, ruleSids);
    }

    [Fact]
    public async Task ServerStop_ClearsMemoryAndRejectsConnections()
    {
        var (rawKey, keyHash) = ApiKeyService.GenerateApiKey();
        using var server = CreateTestServer(out var pipeName);
        server.UpdateSecrets([new SecretEntry(Guid.NewGuid(), "Db", "secret", "App")]);
        server.UpdateApiKeys([
            new ApiKeyEntry(Guid.NewGuid(), "Key", keyHash, null, DateTime.UtcNow, null, true,
                new ApiKeyPermissions(AccessLevel.Full, [], [], true))
        ]);
        server.Start();
        await Task.Delay(100);

        using var client = CreateClient(pipeName, rawKey);
        Assert.Equal("secret", await client.GetSecretValueAsync("App:Db"));

        server.Stop();
        Assert.False(server.IsRunning);
        Assert.False(await client.IsAvailableAsync());
    }

    [Fact]
    public async Task BinaryVaultRepository_HeaderTamperingFails_AndCorruptApiKeysThrowsFailClosed()
    {
        var vaultPath = Path.Combine(_tempDir, "vault.vlt");
        var keysPath = Path.ChangeExtension(vaultPath, ".keys");

        var aes = new AesGcmService();
        var kdf = new KeyDerivationService();
        var repo = new BinaryVaultRepository(aes, vaultPath);

        var salt = kdf.GenerateSalt();
        var masterKey = kdf.DeriveKey("SuperSecurePassword123!", salt);

        await repo.CreateVaultAsync(new VaultMetadata(salt, Version: 2, CreatedAt: DateTime.UtcNow), masterKey);
        await repo.SaveSecretsAsync([new SecretEntry(Guid.NewGuid(), "K1", "V1", "F1")], masterKey);

        var (_, hash) = ApiKeyService.GenerateApiKey();
        await repo.SaveApiKeysAsync([
            new ApiKeyEntry(Guid.NewGuid(), "Key1", hash, null, DateTime.UtcNow, null, true,
                new ApiKeyPermissions(AccessLevel.Full, [], [], true))
        ], masterKey);

        // Lectura válida
        var secrets = await repo.LoadSecretsAsync(masterKey);
        Assert.Single(secrets);
        Assert.Single(await repo.LoadApiKeysAsync(masterKey));

        // 1. Manipular byte de CreatedAt en cabecera del vault -> AAD debe detectar manipulación
        var vaultBytes = await File.ReadAllBytesAsync(vaultPath);
        vaultBytes[24] ^= 0xFF;
        await File.WriteAllBytesAsync(vaultPath, vaultBytes);
        await Assert.ThrowsAsync<AuthenticationTagMismatchException>(() => repo.LoadSecretsAsync(masterKey));

        // 2. Corromper vault.keys -> debe lanzar excepción (NUNCA devolver [] silenciosamente)
        await File.WriteAllBytesAsync(keysPath, [0x01, 0x02, 0x03, 0x04, 0x05]);
        await Assert.ThrowsAnyAsync<Exception>(() => repo.LoadApiKeysAsync(masterKey));
    }

    [Fact]
    public async Task BinaryVaultRepository_LoadsLegacyV1VaultAndKeysAndUpgrades()
    {
        var vaultPath = Path.Combine(_tempDir, "legacy.vlt");
        var keysPath = Path.ChangeExtension(vaultPath, ".keys");

        var aes = new AesGcmService();
        var kdf = new KeyDerivationService();
        var salt = kdf.GenerateSalt();
        var masterKey = kdf.DeriveKey("LegacyPass#2026", salt);

        // Construir vault.vlt en formato legacy v1 (sin AAD, cifrado directo con masterKey)
        var legacySecrets = new[] { new SecretEntry(Guid.NewGuid(), "OldKey", "OldValue", "OldFolder") };
        var encSecrets = aes.Encrypt(JsonSerializer.SerializeToUtf8Bytes(legacySecrets), masterKey);
        await using (var fs = new FileStream(vaultPath, FileMode.Create, FileAccess.Write))
        await using (var bw = new BinaryWriter(fs))
        {
            bw.Write("ARCA"u8.ToArray());
            bw.Write(1); // v1
            bw.Write(salt);
            bw.Write(DateTime.UtcNow.ToBinary());
            bw.Write(encSecrets.Length);
            bw.Write(encSecrets);
        }

        // Construir vault.keys en formato legacy v1 ([int32 len][encrypted])
        var (_, hash) = ApiKeyService.GenerateApiKey();
        var legacyKeys = new[]
        {
            new ApiKeyEntry(Guid.NewGuid(), "LegacyKey", hash, null, DateTime.UtcNow, null, true,
                new ApiKeyPermissions(AccessLevel.Full, [], [], true))
        };
        var encKeys = aes.Encrypt(JsonSerializer.SerializeToUtf8Bytes(legacyKeys), masterKey);
        await using (var fs = new FileStream(keysPath, FileMode.Create, FileAccess.Write))
        await using (var bw = new BinaryWriter(fs))
        {
            bw.Write(encKeys.Length);
            bw.Write(encKeys);
        }

        var repo = new BinaryVaultRepository(aes, vaultPath);
        var loadedSecrets = await repo.LoadSecretsAsync(masterKey);
        var loadedKeys = await repo.LoadApiKeysAsync(masterKey);

        Assert.Single(loadedSecrets);
        Assert.Equal("OldValue", loadedSecrets[0].Value);
        Assert.Single(loadedKeys);
        Assert.Equal("LegacyKey", loadedKeys[0].Name);

        // Al guardar, actualiza automáticamente a v2
        await repo.SaveSecretsAsync(loadedSecrets, masterKey);
        var meta = await repo.LoadMetadataAsync();
        Assert.Equal(2, meta!.Version);
    }

    [Fact]
    public async Task VaultExportService_V3AadAndVersionValidation()
    {
        var exportPath = Path.Combine(_tempDir, "backup.arcavault");
        var svc = new VaultExportService();

        var secrets = new[] { new SecretEntry(Guid.NewGuid(), "Api", "Secret|Val", "Prod") };
        await svc.ExportAsync(secrets, [], "ExportPass123!", exportPath);

        var loaded = await svc.LoadExportFileAsync(exportPath, "ExportPass123!");
        Assert.NotNull(loaded);
        Assert.Single(loaded!.Secrets);
        Assert.Equal("Secret|Val", loaded.Secrets[0].Value);

        // Alterar versión a 0 -> debe rechazarse como versión inválida
        var bytes = await File.ReadAllBytesAsync(exportPath);
        bytes[10] = 0;
        bytes[11] = 0;
        bytes[12] = 0;
        bytes[13] = 0;
        await File.WriteAllBytesAsync(exportPath, bytes);

        await Assert.ThrowsAsync<InvalidDataException>(() => svc.LoadExportFileAsync(exportPath, "ExportPass123!"));
    }

    [Fact]
    public void DpapiAutoUnseal_SealsUnsealsBindsToSaltAndRevokesCleanly()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var vaultPath = Path.Combine(_tempDir, "unseal-test.vlt");
        var kdf = new KeyDerivationService();
        var salt = kdf.GenerateSalt();
        var wrongSalt = kdf.GenerateSalt();
        var masterKey = kdf.DeriveKey("ServicePass#2026!", salt);

        Assert.False(DpapiAutoUnsealService.HasUnsealFile(vaultPath));

        DpapiAutoUnsealService.SealKey(vaultPath, masterKey, salt, UnsealScope.CurrentUser);
        Assert.True(DpapiAutoUnsealService.HasUnsealFile(vaultPath));

        // Con el salt correcto recupera la clave exacta
        var unsealed = DpapiAutoUnsealService.TryUnsealKey(vaultPath, salt);
        Assert.NotNull(unsealed);
        Assert.Equal(masterKey, unsealed);

        // Con un salt distinto (otro vault.vlt) falla el descifrado DPAPI por entropía vinculada
        Assert.Null(DpapiAutoUnsealService.TryUnsealKey(vaultPath, wrongSalt));

        // Al revocar, elimina el archivo limpiamente
        Assert.True(DpapiAutoUnsealService.RevokeUnsealFile(vaultPath));
        Assert.False(DpapiAutoUnsealService.HasUnsealFile(vaultPath));
        Assert.Null(DpapiAutoUnsealService.TryUnsealKey(vaultPath, salt));
    }

    [Fact]
    public async Task Sdk_ConnectsToWindowsServicePipe_AndFallsBackFromOfflineTargetUser()
    {
        var (rawKey, keyHash) = ApiKeyService.GenerateApiKey();

        // Levantar SecretPipeServer en el pipe oficial del Servicio 24/7 ("arca-vault-service")
        using var serviceServer = new SecretPipeServer(new PipeServerOptions
        {
            CustomPipeName = Arca.Core.Common.ArcaConstants.ServicePipeName,
            RequireAuthentication = true,
            AllowIisUsers = false,
            AuditLogDirectory = Path.Combine(_tempDir, $"svc-logs-{Guid.NewGuid():N}")
        });
        serviceServer.UpdateSecrets([new SecretEntry(Guid.NewGuid(), "Conn", "Server=Prod247;", "WebPortal")]);
        serviceServer.UpdateApiKeys([
            new ApiKeyEntry(Guid.NewGuid(), "WebPortalKey", keyHash, null, DateTime.UtcNow, null, true,
                new ApiKeyPermissions(AccessLevel.Restricted, [], ["WebPortal:*"], CanList: false))
        ]);
        serviceServer.Start();
        await Task.Delay(120);

        // 1. Cliente estándar (sin TargetUser) prioriza automáticamente arca-vault-service
        using var defaultClient = new ArcaSimpleClient(apiKey: rawKey);
        Assert.Equal("Server=Prod247;", await defaultClient.GetSecretValueAsync("WebPortal:Conn"));

        // 2. Cliente IIS legacy con TargetUser cuya sesión RDP está cerrada hace fallback seguro a arca-vault-service
        using var migratedIisClient = new ArcaSimpleClient(
            apiKey: rawKey,
            timeout: TimeSpan.FromSeconds(3),
            targetUser: "offline_rdp_user_test");
        var folderSecrets = await migratedIisClient.GetFolderSecretsAsync("WebPortal");
        Assert.Equal("Server=Prod247;", folderSecrets["Conn"]);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }
}

using Arca.Grpc;
using Grpc.Core;

namespace Arca.Daemon.Services;

/// <summary>
/// Servicio gRPC legacy deshabilitado en modo Fail-Closed.
/// El motor IPC oficial y autenticado reside en Arca.Infrastructure.Ipc.SecretPipeServer.
/// </summary>
public sealed class VaultGrpcService : VaultService.VaultServiceBase
{
    private const string DeprecatedMessage =
        "Arca.Daemon legacy gRPC endpoint is disabled for security (missing API Key authentication). Use SecretPipeServer / Arca.SDK.";

    private readonly ILogger<VaultGrpcService> _logger;

    public VaultGrpcService(VaultStateService vaultState, ILogger<VaultGrpcService> logger)
    {
        _ = vaultState;
        _logger = logger;
    }

    public override Task<StatusResponse> GetStatus(StatusRequest request, ServerCallContext context)
    {
        _logger.LogWarning("Blocked call to deprecated unauthenticated gRPC endpoint GetStatus");
        throw new RpcException(new Status(StatusCode.PermissionDenied, DeprecatedMessage));
    }

    public override Task<GetSecretResponse> GetSecret(GetSecretRequest request, ServerCallContext context)
    {
        _logger.LogWarning("Blocked call to deprecated unauthenticated gRPC endpoint GetSecret");
        throw new RpcException(new Status(StatusCode.PermissionDenied, DeprecatedMessage));
    }

    public override Task<GetSecretsResponse> GetSecrets(GetSecretsRequest request, ServerCallContext context)
    {
        _logger.LogWarning("Blocked call to deprecated unauthenticated gRPC endpoint GetSecrets");
        throw new RpcException(new Status(StatusCode.PermissionDenied, DeprecatedMessage));
    }

    public override Task<ListKeysResponse> ListKeys(ListKeysRequest request, ServerCallContext context)
    {
        _logger.LogWarning("Blocked call to deprecated unauthenticated gRPC endpoint ListKeys");
        throw new RpcException(new Status(StatusCode.PermissionDenied, DeprecatedMessage));
    }

    public override Task<KeyExistsResponse> KeyExists(KeyExistsRequest request, ServerCallContext context)
    {
        _logger.LogWarning("Blocked call to deprecated unauthenticated gRPC endpoint KeyExists");
        throw new RpcException(new Status(StatusCode.PermissionDenied, DeprecatedMessage));
    }
}

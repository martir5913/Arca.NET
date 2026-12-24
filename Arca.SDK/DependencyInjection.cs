using Arca.SDK.Clients;
using Microsoft.Extensions.DependencyInjection;

namespace Arca.SDK;

public static class DependencyInjection
{
    public static IServiceCollection AddArcaClient(
        this IServiceCollection services,
        string? apiKey = null,
        TimeSpan? timeout = null,
        string? targetUser = null,
        string? customPipeName = null)
    {
        services.AddSingleton<IArcaClient>(_ => new ArcaSimpleClient(apiKey, timeout, targetUser, customPipeName));
        return services;
    }

    public static IServiceCollection AddArcaClient(
        this IServiceCollection services,
        Action<ArcaClientOptions> configure)
    {
        var options = new ArcaClientOptions();
        configure(options);

        services.AddSingleton<IArcaClient>(_ => new ArcaSimpleClient(options));

        return services;
    }
}

public class ArcaClientOptions
{
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(5);
    public string? ApiKey { get; set; }
    public string? TargetUser { get; set; }
    public string? CustomPipeName { get; set; }

    /// <summary>
    /// Valida el SID propietario de Windows del Named Pipe antes de enviar la API Key (mitiga Pipe Squatting).
    /// Habilitado por defecto.
    /// </summary>
    public bool ValidatePipeOwner { get; set; } = true;

    /// <summary>
    /// Permite descubrir pipes activos "arca-vault*" cuando no se especifica TargetUser ni CustomPipeName.
    /// Si se especifica TargetUser o CustomPipeName, el valor por defecto efectivo es false salvo que se habilite explícitamente.
    /// </summary>
    public bool? AllowPipeAutoDiscovery { get; set; }

    /// <summary>
    /// Prioriza el pipe oficial del Servicio de Windows ("arca-vault-service") cuando no se especifica TargetUser ni CustomPipeName.
    /// Permite que apps IIS, de escritorio y microservicios funcionen 24/7 sin tener la app WPF abierta.
    /// </summary>
    public bool PreferWindowsService { get; set; } = true;
}

using AmHitz.Server.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AmHitz.Server;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds the server part. The tables must be in <typeparamref name="TContext"/>, see
    /// <see cref="ModelBuilderExtensions.AddAmHitz"/>. The context may be registered directly or through a factory.
    /// </summary>
    public static AmHitzServerBuilder AddAmHitzServer<TContext>(
        this IServiceCollection services, Action<AmHitzServerOptions>? configure = null) where TContext : DbContext
    {
        services.AddOptions<AmHitzServerOptions>();
        if (configure is not null)
            services.Configure(configure);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<HostAccess, HostAccess<TContext>>();
        services.AddSingleton<FileStore>();
        services.AddSingleton<Activity>();
        services.AddSingleton<IAmHitzEvents>(s => s.GetRequiredService<Activity>());
        services.AddSingleton<PairingCodes>();
        services.AddSingleton<DeviceService>();
        services.AddSingleton<PrintService>();
        services.AddSingleton<IPrintService>(s => s.GetRequiredService<PrintService>());
        services.AddSingleton<IPrintDevices>(s => s.GetRequiredService<PrintService>());
        services.AddSingleton<IAmHitzMaintenance, MaintenanceService>();
        services.AddHostedService<CleanupService>();
        return new AmHitzServerBuilder(services);
    }
}

public sealed class AmHitzServerBuilder(IServiceCollection services)
{
    public IServiceCollection Services { get; } = services;

    /// <summary>Required: users and groups of the application.</summary>
    public AmHitzServerBuilder AddHost<T>() where T : class, IAmHitzHost
    {
        Services.AddScoped<IAmHitzHost, T>();
        return this;
    }

    /// <summary>Optional: without a gate all changes are allowed.</summary>
    public AmHitzServerBuilder AddWriteGate<T>() where T : class, IAmHitzWriteGate
    {
        Services.AddScoped<IAmHitzWriteGate, T>();
        return this;
    }
}

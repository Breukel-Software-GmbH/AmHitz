using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AmHitz.Server.Internal;

/// <summary>
/// Everything that comes from the host application: context, active users and write gate. Each call gets a scope of its
/// own, because the services also run in the background and in long-lived scopes.
/// </summary>
internal abstract class HostAccess(IServiceScopeFactory scopes)
{
    public abstract Task<ContextLease> OpenAsync(CancellationToken ct);

    public async Task<IReadOnlySet<AmHitzIdentity>> GetActiveAsync(IReadOnlyCollection<AmHitzIdentity> identities, CancellationToken ct)
    {
        if (identities.Count == 0)
            return new HashSet<AmHitzIdentity>();

        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IAmHitzHost>().GetActiveAsync(identities, ct);
    }

    public async Task<bool> IsActiveAsync(AmHitzIdentity identity, CancellationToken ct)
        => (await GetActiveAsync([identity], ct)).Contains(identity);

    public async Task EnsureAllowedAsync(AmHitzOperation operation, CancellationToken ct)
    {
        if (await RefusalAsync(operation, ct) is { } reason)
            throw new AmHitzException(ErrorCode.WriteRefused, reason);
    }

    public async Task<bool> IsAllowedAsync(AmHitzOperation operation, CancellationToken ct)
        => await RefusalAsync(operation, ct) is null;

    protected AsyncServiceScope CreateScope() => scopes.CreateAsyncScope();

    private async Task<string?> RefusalAsync(AmHitzOperation operation, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return scope.ServiceProvider.GetService<IAmHitzWriteGate>() is { } gate ? await gate.CheckAsync(operation, ct) : null;
    }
}

internal sealed class HostAccess<TContext>(IServiceScopeFactory scopes) : HostAccess(scopes) where TContext : DbContext
{
    public override async Task<ContextLease> OpenAsync(CancellationToken ct)
    {
        var scope = CreateScope();
        try
        {
            // An application with a factory may forbid the direct use of the context.
            return scope.ServiceProvider.GetService<IDbContextFactory<TContext>>() is { } factory
                ? new ContextLease(scope, await factory.CreateDbContextAsync(ct), ownsContext: true)
                : new ContextLease(scope, scope.ServiceProvider.GetRequiredService<TContext>(), ownsContext: false);
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
    }
}

internal sealed class ContextLease : IAsyncDisposable
{
    private readonly AsyncServiceScope _scope;
    private readonly bool _ownsContext;

    public ContextLease(AsyncServiceScope scope, DbContext context, bool ownsContext)
    {
        _scope = scope;
        _ownsContext = ownsContext;
        Context = context;
        // SQLite has lost single statements outside of a transaction in some versions (dotnet/efcore#39947).
        context.Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;
    }

    public DbContext Context { get; }

    public DbSet<PrintDevice> Devices => Context.Set<PrintDevice>();

    public DbSet<PrintJob> Jobs => Context.Set<PrintJob>();

    public Task<int> SaveAsync(CancellationToken ct) => Context.SaveChangesAsync(ct);

    public async ValueTask DisposeAsync()
    {
        if (_ownsContext)
            await Context.DisposeAsync();
        await _scope.DisposeAsync();
    }
}

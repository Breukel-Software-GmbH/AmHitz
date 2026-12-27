using System.Globalization;
using System.Security.Claims;
using AmHitz.Server;
using Microsoft.EntityFrameworkCore;

namespace AmHitz.Sample.Web;

/// <summary>Tells AmHitz who is signed in and who is still active. The group is the department.</summary>
public class SampleHost(SampleDb db) : IAmHitzHost
{
    public async ValueTask<AmHitzUser?> GetUserAsync(HttpContext context, CancellationToken ct)
    {
        if (!int.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
            || await db.Employees.AsNoTracking().FirstOrDefaultAsync(e => e.Id == id && e.IsActive, ct) is not { } employee)
        {
            return null;
        }

        return new AmHitzUser(GetIdentity(employee), employee.Name, employee.Department);
    }

    public async ValueTask<IReadOnlySet<AmHitzIdentity>> GetActiveAsync(IReadOnlyCollection<AmHitzIdentity> identities, CancellationToken ct)
    {
        var active = await db.Employees.AsNoTracking().Where(e => e.IsActive).ToListAsync(ct);
        return active.Select(GetIdentity).Intersect(identities).ToHashSet();
    }

    private static AmHitzIdentity GetIdentity(Employee employee)
        => new(employee.Id.ToString(CultureInfo.InvariantCulture), employee.Department);
}

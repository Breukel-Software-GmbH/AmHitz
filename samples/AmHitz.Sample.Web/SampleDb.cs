using AmHitz.Server;
using Microsoft.EntityFrameworkCore;

namespace AmHitz.Sample.Web;

public class Employee
{
    public int Id { get; set; }

    public required string Name { get; set; }

    public required string Department { get; set; }

    public bool IsActive { get; set; } = true;
}

/// <summary>Context of the application. It contains its own tables and those of AmHitz.</summary>
public class SampleDb(DbContextOptions<SampleDb> options) : DbContext(options)
{
    public DbSet<Employee> Employees => Set<Employee>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.AddAmHitz();
        modelBuilder.Entity<Employee>().HasData(
            new Employee { Id = 1, Name = "Alex", Department = "Sales" },
            new Employee { Id = 2, Name = "Kim", Department = "Sales" },
            new Employee { Id = 3, Name = "Robin", Department = "Support" });
    }
}

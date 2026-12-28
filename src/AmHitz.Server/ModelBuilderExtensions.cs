using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace AmHitz.Server;

public sealed class AmHitzModelOptions
{
    public string DevicesTable { get; set; } = "AmHitzDevices";

    public string JobsTable { get; set; } = "AmHitzJobs";

    /// <summary>Schema of both tables; <c>null</c>: the default schema of the context.</summary>
    public string? Schema { get; set; }

    /// <summary>Column type of the user ids, for example <see cref="AmHitzKeys.Guid"/>. Default: text.</summary>
    public ValueConverter? UserIdConversion { get; set; }

    /// <summary>Column type of the group ids, for example <see cref="AmHitzKeys.Guid"/>. Default: text.</summary>
    public ValueConverter? GroupIdConversion { get; set; }
}

/// <summary>Conversions for the keys of the host application.</summary>
public static class AmHitzKeys
{
    /// <summary>The host must pass the ids in the default format of <see cref="System.Guid.ToString()"/>.</summary>
    public static ValueConverter Guid { get; } =
        new ValueConverter<string, Guid>(text => System.Guid.Parse(text), id => id.ToString());

    /// <summary>The host must pass the ids as digits without separators.</summary>
    public static ValueConverter Int32 { get; } = new ValueConverter<string, int>(
        text => int.Parse(text, System.Globalization.CultureInfo.InvariantCulture),
        id => id.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <inheritdoc cref="Int32"/>
    public static ValueConverter Int64 { get; } = new ValueConverter<string, long>(
        text => long.Parse(text, System.Globalization.CultureInfo.InvariantCulture),
        id => id.ToString(System.Globalization.CultureInfo.InvariantCulture));
}

/// <summary>The two tables, for further adjustments by the host.</summary>
public sealed record AmHitzTables(EntityTypeBuilder<PrintDevice> Devices, EntityTypeBuilder<PrintJob> Jobs);

public static class ModelBuilderExtensions
{
    private const int KeyLength = 128;

    private static readonly ValueConverter<DateTime, DateTime> Utc =
        new(time => time, time => DateTime.SpecifyKind(time, DateTimeKind.Utc));

    /// <summary>Adds the tables to the context of the host application, which also owns the migrations.</summary>
    public static AmHitzTables AddAmHitz(this ModelBuilder modelBuilder, Action<AmHitzModelOptions>? configure = null)
    {
        var options = new AmHitzModelOptions();
        configure?.Invoke(options);

        var devices = modelBuilder.Entity<PrintDevice>();
        devices.ToTable(options.DevicesTable, options.Schema);
        devices.HasKey(d => d.Id);
        Key(devices, d => d.GroupId, options.GroupIdConversion);
        Key(devices, d => d.UserId, options.UserIdConversion);
        devices.Property(d => d.Name).IsRequired().HasMaxLength(100);
        devices.Property(d => d.Platform).HasMaxLength(40);
        devices.Property(d => d.ClientVersion).HasMaxLength(40);
        // A token may only be replaced by a call that knows the current state, otherwise a former pairing could come back.
        devices.Property(d => d.TokenHash).IsRequired().HasMaxLength(64).IsConcurrencyToken();
        devices.Property(d => d.NextTokenHash).HasMaxLength(64).IsConcurrencyToken();
        devices.Property(d => d.PrintersJson).IsRequired();
        devices.HasIndex(d => new { d.GroupId, d.UserId, d.InstallationId }).IsUnique();

        var jobs = modelBuilder.Entity<PrintJob>();
        jobs.ToTable(options.JobsTable, options.Schema);
        jobs.HasKey(j => j.Id);
        Key(jobs, j => j.GroupId, options.GroupIdConversion);
        Key(jobs, j => j.UserId, options.UserIdConversion);
        jobs.Property(j => j.UserName).IsRequired().HasMaxLength(200);
        jobs.Property(j => j.DeviceName).IsRequired().HasMaxLength(100);
        jobs.Property(j => j.Printer).IsRequired().HasMaxLength(200);
        jobs.Property(j => j.Title).IsRequired().HasMaxLength(200);
        jobs.Property(j => j.FileName).IsRequired().HasMaxLength(64);
        jobs.Property(j => j.FileSha256).IsRequired().HasMaxLength(64);
        jobs.Property(j => j.Detail).HasMaxLength(500);
        // Of two simultaneous calls only one may move the job on, for example at the start of printing.
        jobs.Property(j => j.DownloadTokenHash).HasMaxLength(64).IsConcurrencyToken();
        jobs.Property(j => j.Status).IsConcurrencyToken();
        jobs.Property(j => j.PrintRunId).IsConcurrencyToken();
        jobs.Property(j => j.AcknowledgedAt).IsConcurrencyToken();
        jobs.HasIndex(j => new { j.GroupId, j.IdempotencyKey }).IsUnique();
        jobs.HasIndex(j => new { j.DeviceId, j.Status });
        jobs.HasIndex(j => new { j.UserId, j.CreatedAt });

        foreach (var property in devices.Metadata.GetProperties().Concat(jobs.Metadata.GetProperties()))
        {
            if (property.ClrType == typeof(DateTime) || property.ClrType == typeof(DateTime?))
                property.SetValueConverter(Utc);
        }

        return new AmHitzTables(devices, jobs);
    }

    private static void Key<T>(EntityTypeBuilder<T> table, Expression<Func<T, string>> column, ValueConverter? conversion)
        where T : class
    {
        var property = table.Property(column).IsRequired();
        if (conversion is null)
            property.HasMaxLength(KeyLength);
        else
            property.HasConversion(conversion);
    }
}

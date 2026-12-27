namespace AmHitz.Server;

/// <summary>Limits and settings of the server part. The defaults suit an office.</summary>
public sealed class AmHitzServerOptions
{
    /// <summary>
    /// Folder for the temporary PDF files; relative paths start at the content root. Empty: a folder of the user running
    /// the server, outside the application.
    /// </summary>
    public string? StoragePath { get; set; }

    /// <summary>Requires HTTPS for print clients. Empty: required except in the development environment.</summary>
    public bool? RequireHttps { get; set; }

    /// <summary>Accepts uploaded files without a registered <see cref="IPdfInspector"/>.</summary>
    public bool AllowUninspectedUploads { get; set; }

    public int PollIntervalSeconds { get; set; } = 4;

    public int JobLifetimeMinutes { get; set; } = 120;

    public int DownloadTokenSeconds { get; set; } = 60;

    public int MaxDownloadAttempts { get; set; } = 5;

    /// <summary>Time between start and receipt after which the outcome counts as unknown.</summary>
    public int ReceiptTimeoutMinutes { get; set; } = 5;

    public int PairingCodeMinutes { get; set; } = 10;

    public int MaxPairingAttemptsPerMinute { get; set; } = 10;

    public int DeviceTokenDays { get; set; } = 180;

    public int MaxUploadMegabytes { get; set; } = 25;

    public int MaxUploadPages { get; set; } = 500;

    public int UploadCheckSeconds { get; set; } = 10;

    /// <summary>How much the compressed parts of an uploaded PDF may contain.</summary>
    public int MaxUnpackedMegabytes { get; set; } = 64;

    public int MaxJobsPerUserAndMinute { get; set; } = 20;

    public int MaxOpenJobsPerDevice { get; set; } = 100;

    public int MaxStorageMegabytes { get; set; } = 500;

    /// <summary>A device counts as active if its last poll is at most three intervals ago.</summary>
    internal TimeSpan ActivePeriod => TimeSpan.FromSeconds(3 * PollIntervalSeconds);

    internal long MaxUploadBytes => MaxUploadMegabytes * 1024L * 1024;

    internal long MaxStorageBytes => MaxStorageMegabytes * 1024L * 1024;
}

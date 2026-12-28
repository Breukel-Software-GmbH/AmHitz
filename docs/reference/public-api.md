# Public API

The source code has the complete comments.

## Server

### Setup in the host application

Step by step: [Add printing to your application](../how-to/add-printing.md).

```csharp
builder.Services
    .AddAmHitzServer<AppDbContext>(options => builder.Configuration.Bind("AmHitz", options))
    .AddHost<AppPrintHost>()          // required
    .AddWriteGate<AppWriteGate>()     // optional, default: always allowed
    .AddPdfPigInspection();           // optional, package AmHitz.Server.PdfPig

app.MapAmHitzDevices();               // endpoints for print clients
app.MapAmHitzUsers();                 // optional endpoints for the web page
```

Both `Map…` calls return a `RouteGroupBuilder`, so the host can add filters, metadata and a prefix. The endpoints use their own JSON settings and are independent of those of the host.

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    var tables = modelBuilder.AddAmHitz(o =>
    {
        o.DevicesTable = "PrintDevices";
        o.JobsTable = "PrintJobs";
        o.UserIdConversion = AmHitzKeys.Guid;   // default: string column
        o.GroupIdConversion = AmHitzKeys.Guid;
    });

    // The host may adjust everything else, for example column names.
    tables.Jobs.Property(j => j.CreatedAt).HasColumnName("created_at");
}
```

### What the host provides

```csharp
public sealed record AmHitzIdentity(string UserId, string GroupId);

public sealed record AmHitzUser(AmHitzIdentity Identity, string DisplayName, string GroupName);

public interface IAmHitzHost
{
    /// The signed-in user of a request, or null. Used only by the user endpoints.
    ValueTask<AmHitzUser?> GetUserAsync(HttpContext context, CancellationToken ct);

    /// Which of these users and groups are still active. Called with one or many entries.
    ValueTask<IReadOnlySet<AmHitzIdentity>> GetActiveAsync(
        IReadOnlyCollection<AmHitzIdentity> identities, CancellationToken ct);
}
```

An application without groups returns the same `GroupId` for everyone.

```csharp
public enum AmHitzOperation { CreateJob, CreatePairingCode, Pair, UpdateDevice, ProcessJob, RevokeDevice, Cleanup, DeleteData }

public interface IAmHitzWriteGate
{
    /// null: allowed. Otherwise the reason; over HTTP this becomes status 423.
    ValueTask<string?> CheckAsync(AmHitzOperation operation, CancellationToken ct);
}
```

The gate is asked by the services, not by the endpoints. It therefore also covers calls from inside the process, for example from Blazor Server. A standby server refuses `Cleanup` as well and so never changes the database or deletes files on its own. `DeleteData` covers `IAmHitzMaintenance`: the gate is asked before the first deletion, and a refusal throws `writeRefused`.

### Printing from the application

```csharp
public interface IPrintService
{
    Task<IReadOnlyList<PrintTarget>> GetTargetsAsync(AmHitzIdentity user, CancellationToken ct = default);
    Task<IReadOnlyList<PrintJobInfo>> GetJobsAsync(AmHitzIdentity user, CancellationToken ct = default);

    /// The callback runs only after permission, limits and printer have been checked.
    Task<PrintJobInfo> PrintAsync(AmHitzUser user, PrintRequest request,
        Func<Stream, CancellationToken, Task> writePdf, CancellationToken ct = default);

    /// For files from users: checks size, signature and, if registered, the content.
    Task<PrintJobInfo> PrintUploadAsync(AmHitzUser user, PrintRequest request, Stream pdf, CancellationToken ct = default);

    Task<PrintJobInfo> PrintTestPageAsync(AmHitzUser user, PrintRequest request, CancellationToken ct = default);
}

public sealed record PrintRequest(Guid DeviceId, string Printer, Guid IdempotencyKey, string Title);

public interface IPrintDevices
{
    Task<PairingCode> CreatePairingCodeAsync(AmHitzUser user, CancellationToken ct = default);
    Task<IReadOnlyList<PrintDeviceInfo>> GetDevicesAsync(AmHitzIdentity user, CancellationToken ct = default);
    Task RevokeAsync(AmHitzIdentity owner, Guid deviceId, CancellationToken ct = default);
}

public interface IAmHitzMaintenance
{
    Task DeleteJobsAsync(DbContext context, string groupId, CancellationToken ct = default);    // keeps the devices
    Task DeleteGroupAsync(DbContext context, string groupId, CancellationToken ct = default);   // jobs, devices and files
    Task DeleteUserAsync(DbContext context, string userId, CancellationToken ct = default);   // devices; jobs stay as history
}

public interface IAmHitzEvents { event Action<string /* groupId */>? Changed; }
```

Deletions run in the passed context and take part in its transaction. The cleanup removes the files once the deletion is committed.

Refused operations throw `AmHitzException` with an `ErrorCode`, the same codes as in the [contract](print-contract.md).

### Checking uploads

```csharp
public interface IPdfInspector
{
    Task<PdfInspection> InspectAsync(string path, PdfLimits limits, CancellationToken ct);
}

public sealed record PdfLimits(TimeSpan Timeout, long MaxUnpackedBytes);

public sealed record PdfInspection(int PageCount, ErrorCode? Error = null);
```

Without an inspector, uploads are refused. Accepting unchecked files must be switched on explicitly with `AllowUninspectedUploads`.

### Options

`AmHitzServerOptions` contains the limits from the [concept](../explanation/concept.md#7-guarantees-and-limits), plus `StoragePath` and `RequireHttps` (default `true`, in development `false`).

## Client

```csharp
public sealed record ClientOptions
{
    public required string AppId { get; init; }        // for example "com.example.app"
    public required string AppName { get; init; }
    public string AppVersion { get; init; }            // default: version of the program
    public string? DataDirectory { get; init; }        // default: local application data / AppId
    public Uri? Server { get; init; }                  // null: chosen by the user
    public bool AllowHttp { get; init; }               // only for a fixed address
}

public interface IPrintOutput
{
    IReadOnlyList<string> GetPrinters();
    void Print(string printer, string title, byte[] pdf);   // returns when the system has accepted it;
                                                            // PrintOutputException names the reason of a failure
}

public interface ITokenProtector
{
    string Protect(string token);
    string Unprotect(string value);
}

public sealed class PrintClient : IDisposable
{
    public PrintClient(ClientOptions options, IPrintOutput output, ITokenProtector protector);
    public PrintClientState State { get; }
    public Pairing? Pairing { get; }
    public Uri? LastServer { get; }
    public IReadOnlyList<LocalJob> Jobs { get; }
    public event Action? Changed;
    public Task RunAsync(CancellationToken ct);
    public Task<Pairing> PairAsync(string code, Uri? server = null, bool allowHttp = false, CancellationToken ct = default);
    public Task<bool> UnpairAsync(CancellationToken ct = default);   // false: the server could not be told
    public void Wake();                                              // poll now
    public IReadOnlyList<PrinterShare> GetPrinters();
    public void SetSharing(string printer, PrinterSharing sharing);
}
```

`AmHitz.Client.Windows` supplies `WindowsPrintOutput` and `DpapiTokenProtector`, `AmHitz.Client.Mac` supplies `MacPrintOutput` and `KeychainTokenProtector`. A lock file prevents two programs from using the same data directory.

### Console program

```csharp
// AmHitz.Client.Terminal: Program.cs of the application's own small project
return await TerminalClient.RunAsync(args, options, new WindowsPrintOutput(), new DpapiTokenProtector());
```

Settings come from, in this order: environment (`AMHITZ_SERVER`, `AMHITZ_CODE`, `AMHITZ_DATA`), `ClientOptions`, saved settings, input by the user. The program `amhitz-print` fills the options from the optional file `amhitz.json` next to the executable.

## Shell

```csharp
// Windows: Program.cs of the application's own small project
[STAThread]
static int Main() => WindowsShell.Run(new ShellOptions
{
    AppId = "com.example.app",
    AppName = "Example",
    Server = new Uri("https://app.example.com"),   // null: chosen by the user
    AllowPagePrinting = true,
}, modules => modules.AddPrinting());
```

`MacShell.Run` has the same parameters. It must run on the first thread of the program, and it does not return when the user quits, because macOS ends the process. The icon comes from the program itself: the application icon on Windows, the bundle on macOS.

| Option | Default |
|---|---|
| `AppId`, `AppName` | required |
| `AppVersion` | version of the program |
| `Server` | `null`: the user chooses the address and can change it |
| `AllowHttp` | `false`: a fixed address needs HTTPS |
| `DataDirectory` | folder `AppId` in the local application data of the user |
| `AllowPagePrinting` | `true` |

On macOS, sign-in and cache of the page are not in `DataDirectory` but in the WebKit storage of the user, separate for each `AppId` and `DataDirectory`. In a frame, `window.print` has no effect there.

### Bundle for macOS

Publishing for `osx-arm64` creates the application bundle next to the publish folder if `AmHitzBundleId` is set:

| MSBuild property | Meaning |
|---|---|
| `AmHitzBundleId` | bundle identifier, usually the same as `AppId` |
| `AmHitzBundleName` | name of the bundle; default: assembly name |
| `AmHitzBundleIcon` | path of an `.icns` file |
| `AmHitzBundleLanguages` | default: `en;de` |
| `AmHitzBundleSign` | signing identity; default: `-` (this computer only) on a Mac, no signature elsewhere |

### Modules

```csharp
public interface IShellModule : IAsyncDisposable
{
    string Name { get; }                                  // "printing", prefix of all its methods
    IReadOnlyList<string> Methods { get; }                // reported to the page as capabilities
    IReadOnlyList<ShellCommand> Commands { get; }         // buttons and menu items, fixed after StartAsync
    ShellModuleState State { get; }                       // status text, detail, keep running in background
    event Action? StateChanged;

    Task StartAsync(IShellHost host, CancellationToken ct);
    Task<object?> InvokeAsync(string method, JsonElement data, CancellationToken ct);
    Task<bool> ServerChangingAsync(Uri newServer, CancellationToken ct);  // false: keep the server
    Task<bool> PrepareExitAsync(CancellationToken ct);    // false: the user wants to stay
}

public interface IShellHost
{
    ShellOptions Options { get; }
    Uri Server { get; }
    string DataDirectory { get; }                         // separate folder for each module
    void Raise(string eventName);                         // reaches only a connected main document
    Task<bool> ConfirmAsync(string title, string text, string action, CancellationToken ct);
    void Post(Action action);                             // runs on the window thread
}
```

- `modules.Add(module)` activates a module of your own.
- `BridgeData.Read<T>(data)` reads the data of a call strictly. A `BridgeException` reports its code to the page; any other exception becomes `failed`.
- `InvokeAsync` is cancelled when the page is left.
- `DisposeAsync` must not need the window thread.
- A module never sees a message before the shell has checked sender, version, size and format.
- The shell refuses methods that a module has not listed.
- `ConfirmAsync` is a dialog of the operating system, outside the web page.
- A scanner module fits this interface: it lists `scanning.…` methods and asks for confirmation. Transporting scanned files is not designed yet; the bridge with its 4096 characters is not meant for it. This will be settled together with scanning.

## Texts

Every package with visible texts has English resources and a German translation. The language follows the operating system for programs and `CurrentUICulture` for the server. `AmHitzText.Describe` gives the text for every error code, status and reason; an application that wants other words translates the codes itself.

# Concept

- **Status:** approved; printing and the shell are built
- **Date:** 2026-12-27

Section 9 lists the decisions settled before publication.

## 1. Goal

Any web application can become a desktop program with access to local devices.

1. **Printing:** a server part for ASP.NET Core and a client on the computer with the printer. The client also runs as a console program.
2. **Shell:** a window around the web application, with modules for device functions. Printing is the first module.

Not part of this for now: scanning, cameras, fingerprint readers, Linux, ChromeOS, report generation, and any user interface inside the web application.

## 2. Packages

```mermaid
flowchart LR
  Contracts
  Server --> Contracts
  PdfPig[Server.PdfPig] --> Server
  Client --> Contracts
  ClientOs[Client.Windows / .Mac] --> Client
  Shell --> Client
  ShellOs[Shell.Windows / .Mac] --> Shell
  ShellOs --> ClientOs
  Terminal[Client.Terminal] --> Client
  Console([Console program]) --> Terminal
  Console --> ClientOs
```

| Package | Content | Dependencies outside .NET |
|---|---|---|
| `AmHitz.Contracts` | Data types and versions of both contracts | none |
| `AmHitz.Server` | Endpoints, pairing, tokens, job flow, file store, cleanup, test page | EF Core (relational) |
| `AmHitz.Server.PdfPig` | Optional check of uploaded PDF files | PdfPig |
| `AmHitz.Client` | Polling, job flow, local store, origin boundary | none |
| `AmHitz.Client.Windows` | Print output, token protection with DPAPI | System.Drawing.Common, ProtectedData |
| `AmHitz.Client.Mac` | Print output through CUPS and PDFKit, token protection with the keychain | none |
| `AmHitz.Client.Terminal` | Console interface of the print client | Spectre.Console |
| `AmHitz.Shell` | Bridge, module interface, platform-neutral part of the print module | none |
| `AmHitz.Shell.Windows` | Window with WebView2, print window | WebView2 |
| `AmHitz.Shell.Mac` | Window with WKWebView, print window | none |

Three details:

- **The print module lives in the shell packages, not in the main window.** `AmHitz.Shell` references `AmHitz.Client` for it. Separate printing packages would add three packages and only save a scan-only application a small library. A test checks that window code never references the print module.
- **Scanning becomes a package of its own**, because its candidate library is LGPL.
- **The console interface is a package, `AmHitz.Client.Terminal`.** An application ships it as a program under its own name and icon, with a few lines of code. The program `amhitz-print` in this repository does the same and reads an optional file next to the executable for name, server address and data directory.

Repository layout: `src/` for the packages, `apps/AmHitz.PrintClient` for the console program, `samples/` for the sample application and its two shells, `tests/`, `scripts/`, `docs/`.

## 3. Frameworks

Packages target `net10.0` and `net11.0`. Programs target only the newest one.

The cost: EF Core, `Mvc.Testing` and the two Windows libraries need one version per framework, and tests run twice. EF Core 11 runs only on .NET 11, so the .NET 10 build uses EF Core 10.

## 4. Server part

Details: [public API](../reference/public-api.md), [print contract](../reference/print-contract.md).

- **Tables** live in the host's `DbContext` through `modelBuilder.AddAmHitz(...)`. Table names are options. The call returns the entity builders, so the host can also set column names, schema and indexes. Migrations belong to the host.
- **The package sets its own timestamps** and treats all stored times as UTC. It does not rely on a base class or on `SaveChanges` logic of the host.
- **The host supplies** the signed-in user and group, whether both are still active, and the finished PDF. The PDF comes through a callback that runs only after permissions, limits and printer have been checked.
- **Locks of the host**, for example a read-only mode or a standby server, connect in two places. A write gate is asked before every changing operation, whether it comes over HTTP, from inside the process or from the cleanup in the background. The mapped route groups are returned, so the host can add its own filters and metadata.
- **User endpoints refuse every request for which the host returns no user.** AmHitz has no sign-in of its own, so the protection depends on the host returning `null` for strangers. Device endpoints use the device token and nothing else.
- **The test page** is a small PDF that the package writes itself with the standard PDF fonts. Characters outside Western European languages are not possible this way.

### Keys for user and group

Applications use different key types: ASP.NET Core Identity uses strings by default, many others use GUIDs.

| Option | For | Against |
|---|---|---|
| **A. String in the API, converter to the column type (chosen)** | Fits every application. Tested with SQLite and SQL Server on EF Core 10 and 11: a string property reads and queries a GUID column. | EF Core rejects a foreign key from a string property to a GUID key. The host deletes jobs and devices through the package instead of by cascade. |
| B. GUID only | Foreign keys and cascade are possible | Excludes applications with string or number keys |
| C. Generic key type | Fits everything, allows foreign keys | `TKey` spreads through the whole public API |

## 5. Contracts

- [Print contract](../reference/print-contract.md): HTTP between server and print client.
- [Bridge contract](../reference/bridge-contract.md): messages between web page and shell.

Both use English names, strings for enums, and codes instead of sentences for errors, so that each side can translate them. Both carry a version. They are free of Windows and macOS specifics.

## 6. Shell

- **Options:** name, icon, server address (fixed or chosen by the user), data directory, app id, active modules, printing from the page allowed or not.
- **The app id separates applications on the same computer:** data directory and keychain entry derive from it, and the single instance from both the id and the data directory.
- **Page printing** (`window.print`, Ctrl+P) is allowed by default and can be switched off.
- **A fixed address must use HTTPS** unless the developer allows HTTP explicitly. For an unencrypted address typed by the user, the shell asks for confirmation.
- **Modules** may contribute bridge functions, menu commands, a status line and a window. They can ask the shell to keep running in the background and can delay its exit. Nothing else in the main window knows what a module does.
- **Without a shell** `window.amhitz` does not exist, and the page hides the device functions.

## 7. Guarantees and limits

- **Order of a print run:** store the run id, have the start confirmed, record the handover, print, store the result, acknowledge. After a crash the outcome is unknown and nothing is printed again.
- The furthest state is "handed over to the printer". Nothing ever claims "printed".
- The client polls; the server never connects to it.
- Pairing codes work once and expire. Tokens are hashed on the server, protected on the client, and never appear in the bridge, in addresses or in logs.
- The bridge answers only the main document of the configured origin. The shell checks the sender of every message.
- The user confirms a pairing outside the web page.
- HTTPS is required except for direct connections on the same computer. Behind a reverse proxy, only the scheme counts that the host accepts from a proxy it trusts. A host can switch this off for trusted networks; the client then asks the user before pairing.

| Limit | Default |
|---|---|
| Polling interval, device counts as active | 4 s, 3 intervals |
| Client back-off after errors | up to 60 s |
| Job validity | 120 min |
| Download token | 60 s, 5 attempts |
| Time for the acknowledgement | 5 min |
| Pairing code | 10 min, one per user |
| Failed pairing attempts | 10 per minute and IP address |
| Device token | 180 days, renewed 30 days before |
| Upload | 25 MB, 500 pages |
| PDF check | 10 s, 2 at a time, 64 MB unpacked |
| Jobs | 20 per minute and user, 100 open per device |
| File store | 500 MB |
| Printers per device | 50 |
| Download size accepted by the client | 512 MB |
| Bridge message | 4096 characters |

## 8. Risks

| Risk | Handling |
|---|---|
| **Several server instances.** Pairing codes, activity and rate limits live in memory, print files on the local disk. | The first release supports one active instance. Documented; no half solution. |
| **Mac parts can be compiled on Windows but not run there.** | Every step needs a run on a real Mac. Reports name what was not tested there. |
| **Intel Macs.** Native calls differ between the two processor types. | Only `osx-arm64` with macOS 15 or later is supported. Elsewhere the program refuses to start with a clear message. |
| **WebView2 pulls in a WPF reference** that causes build warning MSB3277. | `AmHitz.Shell.Windows` ships a build target that removes it. |
| **A Mac program needs a bundle** with `Info.plist`, icon and signature. A NuGet package does not create it. | `AmHitz.Shell.Mac` ships a build target that creates the bundle. The signature needs a Mac. |
| **Unsigned programs** trigger warnings on both systems. | Settled before publication. The keychain entry on the Mac may also depend on the signature; this is checked there. |
| **The origin boundary is per host, not per path.** Another application on the same host can reach the bridge. | Documented. It still cannot read the token or pair without the user's confirmation. |
| **Rate limit behind a proxy** sees only the proxy's address. | The host must configure forwarded headers, see the [example](../how-to/add-printing.md#6-https-and-reverse-proxies). |
| **Microsoft.Data.Sqlite 11.0** may lose a write that returns values (dotnet/efcore#39947). | Could not be reproduced. The package still writes inside explicit transactions. |
| **Names.** `AmHitz` was free on NuGet and GitHub on 2026-12-27. | This is not a trademark search. |

## 9. Decisions before publication

1. **Mac support:** Apple silicon with macOS 15 or later is enough. The shell is built on this assumption.
2. **Author address:** Published commits keep the current author address.
3. **Windows SDK license:** Programs for Windows contain `Microsoft.Windows.SDK.NET.dll` under the Windows SDK license. This is acceptable for shipped programs; the packages do not contain the file.

## 10. Roadmap

| Step | Done when |
|---|---|
| Printing: contracts, client, server, console, sample application | All tests pass, and the sample prints to "Microsoft Print to PDF" |
| Shell for Windows and macOS | The sample runs in both, and the tests for foreign origins, frames and secondary windows pass |
| Publication | Content, history and licenses are reviewed; signing is settled |
| Scanning | Starts with a small experiment on real scanners |

## 11. Third-party licenses

[THIRD-PARTY-NOTICES](../../THIRD-PARTY-NOTICES) contains the texts for everything that is shipped. Overview:

| Component | License | Used in |
|---|---|---|
| EF Core, System.Drawing.Common, ProtectedData | MIT | packages |
| PdfPig | Apache-2.0 | `AmHitz.Server.PdfPig` |
| WebView2 | BSD 3-clause text | `AmHitz.Shell.Windows` |
| SQLitePCLRaw | Apache-2.0 | sample application |
| Spectre.Console | MIT | console program |
| Windows SDK projection (`Microsoft.Windows.SDK.NET.dll`), C#/WinRT | Windows SDK license, MIT | programs for Windows |
| xUnit v3, Microsoft.NET.Test.Sdk, Mvc.Testing | Apache-2.0, MIT | tests only |

The WebView2 license covers the SDK. The WebView2 runtime is part of Windows or is installed by the user; AmHitz does not ship it.

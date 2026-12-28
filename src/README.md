# AmHitz

AmHitz turns any web application into a desktop program with access to local devices. Printing comes first, scanning will follow.

- **Printing:** Add the server part to an ASP.NET Core application. A print client on the computer with the printer fetches the jobs and hands them to the operating system.
- **Shell:** A window around your web application, using WebView2 on Windows and WKWebView on macOS. In a normal browser the page still works.

The client asks the server for work; the server never opens a connection to a client. After a crash, a job is reported as "outcome unknown" instead of being printed again.

## Which package?

| You want to | Package |
|---|---|
| Add printing to an ASP.NET Core application | `AmHitz.Server` |
| Check PDF files that users upload | `AmHitz.Server.PdfPig` |
| Show the application in a desktop window that can print | `AmHitz.Shell.Windows`, `AmHitz.Shell.Mac` |
| Print without a window, as a console program | `AmHitz.Client.Terminal` with `AmHitz.Client.Windows` or `AmHitz.Client.Mac` |

`AmHitz.Contracts`, `AmHitz.Client` and `AmHitz.Shell` contain the shared parts and come along automatically.

## Getting started

```powershell
dotnet add package AmHitz.Server --prerelease
```

Then follow the guide [Add printing to your application](https://github.com/Breukel-Software-GmbH/AmHitz/blob/main/docs/how-to/add-printing.md).

## Requirements

- .NET 10 or .NET 11
- Clients: Windows, or macOS 15 or later on Apple silicon

## More

- [Documentation](https://github.com/Breukel-Software-GmbH/AmHitz/blob/main/docs/README.md)
- [Sample application](https://github.com/Breukel-Software-GmbH/AmHitz/blob/main/samples/AmHitz.Sample.Web/README.md) and [sample shell](https://github.com/Breukel-Software-GmbH/AmHitz/blob/main/samples/AmHitz.Sample.Shell/README.md)
- [Issues](https://github.com/Breukel-Software-GmbH/AmHitz/issues)
- License: [MIT](https://github.com/Breukel-Software-GmbH/AmHitz/blob/main/LICENSE). Components of others: [THIRD-PARTY-NOTICES](https://github.com/Breukel-Software-GmbH/AmHitz/blob/main/THIRD-PARTY-NOTICES)

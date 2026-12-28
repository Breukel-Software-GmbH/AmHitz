# AmHitz

AmHitz turns any web application into a desktop program with access to local devices. Printing comes first, scanning will follow.

> **Status: in development.** Printing and the shell work, but the public API and the contracts may still change. The [concept](docs/explanation/concept.md) describes the whole plan.

## What it does

- **Printing:** Add the server part to an ASP.NET Core application. A print client on the computer with the printer fetches the jobs and hands them to the operating system. The client also runs without a window, as a console program.
- **Shell:** A window around your web application, using WebView2 on Windows and WKWebView on macOS. Modules give the page access to device functions. In a normal browser the shell is simply missing, and the page still works.

## Principles

- The client asks the server for work. The server never opens a connection to a client.
- No unnoticed duplicate prints. After a crash, a job is reported as "outcome unknown" instead of being printed again.
- AmHitz never claims that something was printed, only that it was handed over to the printer.
- Device tokens are stored as hashes on the server and protected by the operating system on the client.

## Platforms

Windows and macOS; on the Mac, Apple silicon with macOS 15 or later. Linux and ChromeOS are postponed, not rejected.

## Try it

With the .NET 11 SDK: start the [sample application](samples/AmHitz.Sample.Web/README.md) and print from its page. "Microsoft Print to PDF" is enough on Windows. The [sample shell](samples/AmHitz.Sample.Shell/README.md) shows the same page in a window.

## Documentation

See [docs/README.md](docs/README.md).

## Security

Please report vulnerabilities privately, see [SECURITY.md](SECURITY.md).

## License

[MIT](LICENSE). Components of others: [THIRD-PARTY-NOTICES](THIRD-PARTY-NOTICES).

---

Maintained by [Breukel Software GmbH](https://www.breukel.com/en/?utm_source=github&utm_medium=readme).

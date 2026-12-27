# AmHitz

AmHitz turns any web application into a desktop program with access to local devices. Printing comes first, scanning will follow.

> **Status: concept.** There is no code yet, and nothing can be installed. The [concept](docs/explanation/concept.md) describes what is planned.

## What it will do

- **Printing:** Add the server part to an ASP.NET Core application. A print client on the computer with the printer fetches the jobs and hands them to the operating system. The client also runs without a window, as a console program.
- **Shell:** A window around your web application, using WebView2 on Windows and WKWebView on macOS. Modules give the page access to device functions. In a normal browser the shell is simply missing, and the page still works.

## Principles

- The client asks the server for work. The server never opens a connection to a client.
- No unnoticed duplicate prints. After a crash, a job is reported as "outcome unknown" instead of being printed again.
- AmHitz never claims that something was printed, only that it was handed over to the printer.
- Device tokens are stored as hashes on the server and protected by the operating system on the client.

## Platforms

Windows and macOS. Linux and ChromeOS are postponed, not rejected.

## Documentation

See [docs/README.md](docs/README.md).

## License

[MIT](LICENSE)

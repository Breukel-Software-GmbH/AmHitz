# Sample shell

Desktop window for Windows and macOS around the [sample application](../AmHitz.Sample.Web/README.md), with printing.

1. Start the sample application:

   ```powershell
   dotnet run --project samples/AmHitz.Sample.Web
   ```

2. Start the shell in a second console, on Windows:

   ```powershell
   dotnet run --project samples/AmHitz.Sample.Shell --framework net11.0-windows10.0.19041.0
   ```

   On macOS (Apple silicon, macOS 15 or newer) use the framework `net11.0`.

3. Choose an employee, press "Pair this computer", agree in the dialog and share a printer.
4. Print the test page. With a shared printer the program keeps running after its window has been closed.

## Bundle for macOS

Publishing creates `AmHitz Sample.app` next to the publish folder. This also works on Windows:

```powershell
dotnet publish samples/AmHitz.Sample.Shell --framework net11.0 --runtime osx-arm64 --self-contained -p:PublishSingleFile=true
```

A bundle that was created on Windows still has to be made executable and signed on the Mac:

```sh
chmod +x "AmHitz Sample.app/Contents/MacOS/AmHitz.Sample.Shell"
codesign --force --sign - "AmHitz Sample.app"
```

This signature is enough only for the computer on which it was made.

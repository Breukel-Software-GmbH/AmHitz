# Sample application

An ASP.NET Core application with SQLite that uses AmHitz for printing. Three employees in two departments are created at the first start.

**Only for trying out:** users sign in without a password. The application therefore listens only on `localhost`.

1. Start the application and open <http://localhost:5080>:

   ```powershell
   dotnet run --project samples/AmHitz.Sample.Web
   ```

2. Choose an employee and create a pairing code.
3. Start the print client in a second console, enter `http://localhost:5080` and the code, and share a printer. On macOS, use the framework `net11.0`:

   ```powershell
   dotnet run --project apps/AmHitz.PrintClient --framework net11.0-windows10.0.19041.0
   ```

4. Choose the printer in the page and print the delivery note, a file or the test page. "Microsoft Print to PDF" asks for a file name on Windows, so no paper is needed.

The [desktop shell](../AmHitz.Sample.Shell/README.md) shows the same page in a window. There, the section "This computer" pairs with one click and shares the printers.

The database and the temporary print files are in the folder `data` of the application.

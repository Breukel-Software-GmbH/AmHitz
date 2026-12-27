using System.Diagnostics;
using AmHitz.Client;

namespace AmHitz.Tests;

/// <summary>The delivered console program as a process of its own.</summary>
public sealed class ProgramTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"amhitz-program-{Guid.NewGuid():N}");
    private readonly List<Process> _running = [];

    public ProgramTests() => Assert.SkipUnless(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), "Only on Windows and macOS.");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Help_NamesTheVariables()
    {
        var (code, output, _) = await RunAsync(["--help"]);
        Assert.Equal(0, code);
        Assert.Contains("AMHITZ_SERVER", output);
        Assert.Contains("AMHITZ_CODE", output);
        Assert.Contains("AMHITZ_DATA", output);
    }

    [Fact]
    public async Task WrongUse_EndsWithAnError()
    {
        var (code, output, error) = await RunAsync(["123456"]);
        Assert.Equal((2, ""), (code, output));
        Assert.Contains("AMHITZ_CODE", error);

        (code, _, error) = await RunAsync([], ("AMHITZ_SERVER", "no address"));
        Assert.Equal(1, code);
        Assert.Contains("no address", error);
    }

    [Fact]
    public async Task UnreachableServer_EndsWithAnErrorThatDoesNotContainTheCode()
    {
        // Nothing listens on port 9 of this computer.
        var (code, output, error) = await RunAsync([], ("AMHITZ_SERVER", "http://localhost:9"), ("AMHITZ_CODE", "SECRET99"));
        Assert.Equal(1, code);
        Assert.NotEmpty(error);
        Assert.DoesNotContain("SECRET99", output + error);
    }

    [Fact]
    public async Task Running_ReportsItsStateAndRefusesASecondStart()
    {
        var first = Start([]);
        Assert.False(string.IsNullOrWhiteSpace(await first.StandardOutput.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct)));

        var (code, _, error) = await RunAsync([]);
        Assert.Equal(1, code);
        Assert.NotEmpty(error);
        Assert.False(first.HasExited);

        // Windows has no signal that a test could send to a single process.
        if (OperatingSystem.IsWindows())
            return;

        using var kill = Process.Start("/bin/kill", ["-TERM", $"{first.Id}"]);
        await first.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Equal(0, first.ExitCode);
    }

    public void Dispose()
    {
        foreach (var process in _running)
        {
            if (!process.HasExited)
                process.Kill();
            process.WaitForExit();
            process.Dispose();
        }

        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    private async Task<(int Code, string Output, string Error)> RunAsync(string[] arguments, params (string Name, string Value)[] variables)
    {
        var process = Start(arguments, variables);
        var output = process.StandardOutput.ReadToEndAsync(Ct);
        var error = process.StandardError.ReadToEndAsync(Ct);
        await process.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        return (process.ExitCode, await output, await error);
    }

    private Process Start(string[] arguments, params (string Name, string Value)[] variables)
    {
        var program = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "amhitz-print.exe" : "amhitz-print");
        var start = new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var name in new[] { "AMHITZ_SERVER", "AMHITZ_CODE" })
            start.Environment.Remove(name);
        start.Environment["AMHITZ_DATA"] = _folder;
        foreach (var (name, value) in variables)
            start.Environment[name] = value;

        var process = Process.Start(start)!;
        _running.Add(process);
        return process;
    }
}

using System.Text.Json;

namespace AmHitz.Shell.Internal;

/// <param name="Server">Address chosen by the user.</param>
internal sealed record ShellSettings(Uri? Server = null, WindowBounds? Window = null);

internal sealed record WindowBounds(int X, int Y, int Width, int Height, bool Maximized);

/// <summary>What the shell itself remembers. Modules have their own folders.</summary>
internal sealed class ShellStore
{
    private const string FileName = "shell.json";

    private readonly string _file;

    public ShellStore(string directory)
    {
        DataDirectory = Directory.CreateDirectory(directory).FullName;
        _file = Path.Combine(DataDirectory, FileName);
        try
        {
            Settings = JsonSerializer.Deserialize<ShellSettings>(File.ReadAllBytes(_file)) ?? new ShellSettings();
        }
        catch (Exception ex) when (ex is FileNotFoundException or JsonException)
        {
            // Then the program starts as for the first time.
            Settings = new ShellSettings();
        }
    }

    public string DataDirectory { get; }

    public ShellSettings Settings { get; private set; }

    public void Save(ShellSettings settings)
    {
        var draft = _file + ".new";
        File.WriteAllBytes(draft, JsonSerializer.SerializeToUtf8Bytes(settings));
        File.Move(draft, _file, overwrite: true);
        Settings = settings;
    }
}

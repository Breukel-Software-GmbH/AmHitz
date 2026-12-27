using System.Runtime.InteropServices;
using AmHitz.Shell.Internal;
using AmHitz.Shell.Mac.Native;
using static AmHitz.Shell.Mac.Native.Cocoa;

namespace AmHitz.Shell.Mac;

/// <summary>Stores files of the page in the folder "Downloads" without overwriting an existing one.</summary>
/// <param name="folder">Target folder.</param>
/// <param name="finished">Gets the path of the file, after an error <c>null</c>.</param>
internal sealed class Downloads(string folder, Action<string?> finished)
{
    private static readonly unsafe nint Type = Callback.CreateClass("AmHitzDownloads",
        ("download:decideDestinationUsingResponse:suggestedFilename:completionHandler:", "v@:@@@@?", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, nint, void>)&DestinationRequested),
        ("downloadDidFinish:", "v@:@", (nint)(delegate* unmanaged<nint, nint, nint, void>)&Finished),
        ("download:didFailWithError:resumeData:", "v@:@@@", (nint)(delegate* unmanaged<nint, nint, nint, nint, nint, void>)&Failed));

    private readonly Dictionary<nint, string> _running = [];
    private nint _receiver;

    public static string DefaultFolder { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    public void Take(nint download)
    {
        if (_receiver == 0)
            _receiver = Callback.CreateObject(Type, this);
        download.Send("setDelegate:", _receiver);
    }

    /// <summary>Shows the file in the Finder.</summary>
    public static void Show(string file)
        => Class("NSWorkspace").Send("sharedWorkspace").Send("activateFileViewerSelectingURLs:", List(FileUrl(file)));

    private string FindFreePath(string suggestion)
    {
        var name = Path.GetFileName(suggestion) is { Length: > 0 } valid ? valid : ShellText.Get("Download_Name");
        var path = Path.Combine(folder, name);
        for (var i = 2; File.Exists(path) || _running.ContainsValue(path); i++)
            path = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(name)}-{i}{Path.GetExtension(name)}");
        return path;
    }

    private void Finish(nint download, bool successful)
    {
        if (!_running.Remove(download, out var path) || !successful)
        {
            finished(null);
            return;
        }

        // Makes the folder in the Dock bounce, as after a download in Safari.
        Class("NSDistributedNotificationCenter").Send("defaultCenter")
            .Send("postNotificationName:object:", String("com.apple.DownloadFileFinished"), String(path));
        finished(path);
    }

    [UnmanagedCallersOnly]
    private static void DestinationRequested(nint self, nint method, nint download, nint response, nint suggestion, nint answer)
    {
        var downloads = Callback.Get<Downloads>(self);
        var path = downloads.FindFreePath(suggestion.Text());
        downloads._running[download] = path;
        Callback.Invoke(answer, FileUrl(path));
    }

    [UnmanagedCallersOnly]
    private static void Finished(nint self, nint method, nint download) => Callback.Get<Downloads>(self).Finish(download, successful: true);

    [UnmanagedCallersOnly]
    private static void Failed(nint self, nint method, nint download, nint error, nint rest)
        => Callback.Get<Downloads>(self).Finish(download, successful: false);
}

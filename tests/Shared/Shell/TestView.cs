using AmHitz.Shell.Internal;

namespace AmHitz.Tests;

/// <summary>Main window without a window. The answers to questions are set by the test.</summary>
internal sealed class TestView : IShellView, IShellDialogs
{
    public IShellDialogs Dialogs => this;

    public List<string> Sent { get; } = [];

    /// <summary>Titles and texts of all questions.</summary>
    public List<string> Questions { get; } = [];

    public List<string> Messages { get; } = [];

    /// <summary>Texts the user types, one after the other; then the user cancels.</summary>
    public Queue<string> Inputs { get; } = new();

    public Func<Task<bool>> Confirm { get; set; } = () => Task.FromResult(true);

    public void ShowWindow()
    {
    }

    public void Send(string json)
    {
        lock (Sent)
            Sent.Add(json);
    }

    public void Post(Action action) => action();

    public Task<bool> ConfirmAsync(string title, string text, string action)
    {
        Questions.Add($"{title}\n{text}");
        return Confirm();
    }

    public Task ShowMessageAsync(string title, string text)
    {
        Messages.Add($"{title}\n{text}");
        return Task.CompletedTask;
    }

    public Task<string?> AskTextAsync(string title, string hint, string value, string action) => Task.FromResult(Inputs.TryDequeue(out var input) ? input : null);
}

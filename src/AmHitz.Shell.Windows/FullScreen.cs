namespace AmHitz.Shell.Windows;

/// <summary>Borderless window over the whole screen as long as the page asks for it.</summary>
internal sealed class FullScreen(Form window)
{
    private (FormBorderStyle Border, FormWindowState State)? _before;

    public void Set(bool fullScreen)
    {
        if (fullScreen == _before is not null)
            return;

        if (fullScreen)
        {
            _before = (window.FormBorderStyle, window.WindowState);
            window.WindowState = FormWindowState.Normal;
            window.FormBorderStyle = FormBorderStyle.None;
            window.WindowState = FormWindowState.Maximized;
        }
        else if (_before is { } before)
        {
            _before = null;
            window.WindowState = FormWindowState.Normal;
            window.FormBorderStyle = before.Border;
            window.WindowState = before.State;
        }
    }
}

using AmHitz.Shell;
using AmHitz.Shell.Internal;

namespace AmHitz.Tests;

public sealed class OriginBoundaryTests
{
    public static TheoryData<string?, string> Addresses => new()
    {
        { "https://app.example.com/", "Here" },
        { "https://app.example.com:443/login?ReturnUrl=%2F#top", "Here" },
        { "HTTPS://APP.EXAMPLE.COM/settings", "Here" },
        { "about:blank", "Here" },
        { "http://app.example.com/", "DefaultBrowser" },
        { "https://app.example.com:8443/", "DefaultBrowser" },
        { "https://app.example.com.evil.example/", "DefaultBrowser" },
        { "https://evil.example/app.example.com/", "DefaultBrowser" },
        { "https://app.example.com@evil.example/", "DefaultBrowser" },
        { "https://user@app.example.com/", "DefaultBrowser" },
        { "https://app.example.com./", "DefaultBrowser" },
        { "https://app.ex\u0430mple.com/", "DefaultBrowser" }, // Cyrillic letter
        { "mailto:info@example.com", "DefaultBrowser" },
        { "about:srcdoc", "Nowhere" },
        { "data:text/html,<script></script>", "Nowhere" },
        { "blob:https://app.example.com/1b2c", "Nowhere" },
        { "file:///C:/Windows/win.ini", "Nowhere" },
        { "ms-settings:printers", "Nowhere" },
        { "javascript:alert(1)", "Nowhere" },
        { "/settings", "Nowhere" },
        { "", "Nowhere" },
        { null, "Nowhere" },
    };

    [Theory]
    [MemberData(nameof(Addresses))]
    public void Address_BelongsToTheApplicationOnlyWithTheSameOrigin(string? address, string target)
    {
        var boundary = new OriginBoundary(new Uri("https://app.example.com/"));

        Assert.Equal(target, boundary.GetTarget(address).ToString());
        Assert.Equal(target == "Here" && address != OriginBoundary.BlankPage, boundary.IsAllowed(address));
    }

    [Theory]
    [InlineData("https://app.example.com/path/", "https://app.example.com")]
    [InlineData("https://app.example.com:8443/", "https://app.example.com:8443")]
    [InlineData("http://localhost:5080/", "http://localhost:5080")]
    [InlineData("http://[::1]:5080/", "http://[::1]:5080")]
    [InlineData("https://b\u00fccher.example/", "https://xn--bcher-kva.example")]
    public void Origin_LooksAsInTheBrowser(string server, string origin) => Assert.Equal(origin, new OriginBoundary(new Uri(server)).Origin);

    [Fact]
    public void Options_RefuseAFixedAddressWithoutHttps()
    {
        var options = new ShellOptions { AppId = "com.example.app", AppName = "Example", Server = new Uri("http://app.example.com") };

        Assert.Throws<ArgumentException>(options.Validate);
        Assert.Equal("http://app.example.com/", (options with { AllowHttp = true }).Validate().Server!.ToString());
        Assert.Equal("http://localhost:5080/", (options with { Server = new Uri("http://localhost:5080") }).Validate().Server!.ToString());
        Assert.EndsWith("com.example.app", (options with { Server = null }).Validate().DataDirectory);
        Assert.Throws<ArgumentException>((options with { AppId = "../other" }).Validate);
    }

    [Fact]
    public async Task UnencryptedAddress_NeedsAConfirmation()
    {
        var view = new TestView { Confirm = () => Task.FromResult(false) };
        foreach (var input in new[] { "ftp://app.example.com", "http://app.example.com", "app.example.com" })
            view.Inputs.Enqueue(input);

        Assert.Equal(new Uri("https://app.example.com/"), await ServerPrompt.AskAsync(view, "Example", null));
        Assert.Single(view.Messages);
        Assert.Contains("not encrypted", Assert.Single(view.Questions));

        view.Confirm = () => Task.FromResult(true);
        view.Inputs.Enqueue("http://app.example.com");
        Assert.Equal(new Uri("http://app.example.com/"), await ServerPrompt.AskAsync(view, "Example", null));
        Assert.Null(await ServerPrompt.AskAsync(view, "Example", null));
    }
}

using System.Runtime.InteropServices;
using AmHitz.Shell.Internal;
using AmHitz.Shell.Mac;

namespace AmHitz.Tests;

/// <summary>Needs no Mac: the decision is made before the first call to macOS.</summary>
public sealed class RequirementTests
{
    [Theory]
    [InlineData(Architecture.Arm64, "14.7.1", "Mac_Version")]
    [InlineData(Architecture.Arm64, "15.0", null)]
    [InlineData(Architecture.Arm64, "27.3.1", null)]
    [InlineData(Architecture.X64, "15.0", "Mac_Processor")]
    public void UnsuitableMac_IsRefusedWithAText(Architecture processor, string system, string? text)
    {
        Assert.Equal(text, MacShell.GetRefusal(processor, Version.Parse(system)));
        if (text is not null)
            Assert.Contains("Example", ShellText.Get(text, "Example"));
    }
}

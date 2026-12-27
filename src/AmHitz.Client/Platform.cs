using System.Globalization;

namespace AmHitz.Client;

/// <summary>Printers of the computer. There is one implementation for each operating system.</summary>
public interface IPrintOutput
{
    /// <summary>Names of the printers that are set up; empty if the print system of the computer is not running.</summary>
    IReadOnlyList<string> GetPrinters();

    /// <summary>
    /// Prints without a dialog and returns as soon as the print system of the computer has accepted the whole document.
    /// Nobody learns whether paper comes out.
    /// </summary>
    /// <exception cref="PrintOutputException">With the reason. Every other exception counts as an unknown outcome.</exception>
    void Print(string printer, string title, byte[] pdf);
}

/// <param name="detail">For example the message of the operating system.</param>
public sealed class PrintOutputException(JobFailureReason reason, string? detail = null, Exception? inner = null)
    : Exception(AmHitzText.Describe(reason, detail), inner)
{
    public JobFailureReason Reason { get; } = reason;

    public string? Detail { get; } = detail;

    /// <summary>The print system may already have output pages while the others were still being created.</summary>
    public static PrintOutputException StoppedAfterPage(long page, long pages, Exception inner)
        => new(JobFailureReason.OutcomeUnknown, string.Format(CultureInfo.CurrentCulture, ClientText.Get("StoppedAfterPage"), page, pages), inner);
}

/// <summary>Encrypts the device token so that only the signed-in user of this computer can read it.</summary>
public interface ITokenProtector
{
    /// <exception cref="System.Security.Cryptography.CryptographicException">The user or the system refuses.</exception>
    string Protect(string token);

    /// <exception cref="System.Security.Cryptography.CryptographicException">From another user or computer, or damaged.</exception>
    string Unprotect(string value);
}

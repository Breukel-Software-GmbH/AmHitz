using System.Globalization;
using System.Resources;

namespace AmHitz;

/// <summary>
/// Texts for the values of the contract in the current UI language, English or German. An application with other
/// languages or wording translates the values itself.
/// </summary>
public static class AmHitzText
{
    private static readonly ResourceManager Texts = new("AmHitz.Texts", typeof(AmHitzText).Assembly);

    public static string Describe(ErrorCode code) => Get("Error", code);

    public static string Describe(JobStatus status) => Get("Status", status);

    public static string Describe(JobFailureReason reason) => Get("Reason", reason);

    public static string Describe(PrinterSharing sharing) => Get("Sharing", sharing);

    /// <summary>The reason with its detail, for example the message of the operating system.</summary>
    public static string? Describe(JobFailureReason? reason, string? detail)
        => (reason, detail) switch
        {
            (null, _) => detail,
            (JobFailureReason.Other, { Length: > 0 }) => detail,
            ({ } r, { Length: > 0 }) => $"{Describe(r)} ({detail})",
            ({ } r, _) => Describe(r),
        };

    /// <summary>
    /// Text from the other side for display: no control or direction characters, limited in length. They could change
    /// what a console or page shows.
    /// </summary>
    public static string Clean(string? text, int maxLength = 300)
    {
        var clean = new string((text ?? string.Empty)
            .Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format)
            .ToArray()).Trim();
        return clean.Length <= maxLength ? clean : clean[..maxLength].TrimEnd();
    }

    private static string Get<T>(string kind, T value) where T : struct, Enum
        => Texts.GetString($"{kind}_{value}", CultureInfo.CurrentUICulture) ?? value.ToString();
}

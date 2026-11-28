namespace Zoe.Application.Services.ActivityRules;

/// <summary>
/// Suggests a default title fragment when creating a title-based correction rule.
/// For browsers, strips the trailing " - &lt;Browser Name&gt;" suffix (from the last " - " onward).
/// </summary>
public static class TitleFragmentSuggester
{
    private static readonly string[] BrowserProcessNames =
    [
        "chrome",
        "msedge",
        "firefox",
        "brave",
        "opera",
        "vivaldi"
    ];

    public static string Suggest(string? application, string? windowTitle)
    {
        if (string.IsNullOrWhiteSpace(windowTitle))
        {
            return string.Empty;
        }

        var trimmed = windowTitle.Trim();
        if (IsBrowser(application))
        {
            var lastSeparator = trimmed.LastIndexOf(" - ", StringComparison.Ordinal);
            if (lastSeparator > 0)
            {
                var beforeSeparator = trimmed[..lastSeparator].Trim();
                if (beforeSeparator.Length > 0)
                {
                    return beforeSeparator;
                }
            }
        }

        return trimmed;
    }

    public static bool IsBrowser(string? application)
    {
        if (string.IsNullOrWhiteSpace(application))
        {
            return false;
        }

        var trimmed = application.Trim();
        foreach (var browser in BrowserProcessNames)
        {
            if (string.Equals(trimmed, browser, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

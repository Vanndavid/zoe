using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.ActivityRules;

/// <summary>
/// The rules Zoe starts with: the app lists the services used to hard-code.
/// </summary>
public static class DefaultClassificationRules
{
    private static readonly string[] WorkApps = ["devenv", "Code", "cursor", "WindowsTerminal", "powershell", "cmd", "notepad++"];
    private static readonly string[] DistractionApps = ["Discord", "Steam"];
    private static readonly string[] LeisureApps = ["Spotify"];
    private static readonly string[] Browsers = ["chrome", "msedge", "firefox"];
    private static readonly string[] WorkSites = ["github", "stackoverflow", "docs"];
    private static readonly string[] DistractionSites = ["reddit", "youtube"];

    public static IReadOnlyList<ClassificationRule> Create(DateTimeOffset createdAt)
    {
        var rules = new List<ClassificationRule>();

        void Add(string app, string? title, ActivityCategory category) =>
            rules.Add(new ClassificationRule
            {
                Order = rules.Count,
                AppPattern = app,
                TitlePattern = title,
                Category = category,
                Source = RuleSource.Seed,
                CreatedAt = createdAt
            });

        foreach (var app in WorkApps) Add(app, null, ActivityCategory.Work);
        foreach (var app in DistractionApps) Add(app, null, ActivityCategory.Distraction);
        foreach (var app in LeisureApps) Add(app, null, ActivityCategory.Leisure);

        // Any other page in a browser stays Unclassified rather than counting against the user.
        foreach (var browser in Browsers)
        {
            foreach (var site in WorkSites) Add(browser, site, ActivityCategory.Work);
            foreach (var site in DistractionSites) Add(browser, site, ActivityCategory.Distraction);
        }

        return rules;
    }
}

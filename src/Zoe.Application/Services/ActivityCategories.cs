using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services;

public static class ActivityCategories
{
    public static bool IsAligned(ActivityCategory category) => category is ActivityCategory.Work or ActivityCategory.Learning;

    // Spans store the category as text; anything missing or unknown is Unclassified.
    public static ActivityCategory Parse(string? category) =>
        Enum.TryParse<ActivityCategory>(category, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : ActivityCategory.Unclassified;

    public static ActivityCategory Of(ActivitySpan span) => Parse(span.Category);
}

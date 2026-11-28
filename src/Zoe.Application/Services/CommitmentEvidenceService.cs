using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services;

/// <summary>
/// Compares a goal-linked commitment against active spans observed for that goal on the
/// commitment's local date, stopping at now or the commitment's due time, whichever is earlier.
/// </summary>
public sealed class CommitmentEvidenceService : ICommitmentEvidenceService
{
    private readonly ISpanService _spanService;
    private readonly TimeProvider _clock;

    public CommitmentEvidenceService(ISpanService spanService, TimeProvider clock)
    {
        _spanService = spanService ?? throw new ArgumentNullException(nameof(spanService));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public async Task<CommitmentEvidence?> GetAsync(Commitment commitment, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(commitment);

        if (commitment.GoalId is not { } goalId)
        {
            return null;
        }

        var spans = await _spanService.GetSpansAsync(commitment.LocalDate, ct);
        var now = _clock.GetUtcNow();
        var cutoff = now < commitment.DueAt ? now : commitment.DueAt;

        var observed = TimeSpan.Zero;
        var matching = new List<ActivitySpan>();

        foreach (var span in spans)
        {
            if (span.Kind != SpanKind.Active ||
                span.LocalDate != commitment.LocalDate ||
                span.GoalId != goalId ||
                span.Start >= cutoff)
            {
                continue;
            }

            var effectiveEnd = span.End <= cutoff ? span.End : cutoff;
            var duration = effectiveEnd - span.Start;
            if (duration <= TimeSpan.Zero)
            {
                continue;
            }

            observed += duration;
            matching.Add(effectiveEnd == span.End ? span : ClipEnd(span, effectiveEnd));
        }

        matching.Sort((left, right) => left.Start.CompareTo(right.Start));
        return new CommitmentEvidence(observed, commitment.TargetMinutes, matching);
    }

    public static string FormatDuration(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            return "0m";
        }

        if (duration < TimeSpan.FromMinutes(1))
        {
            return "<1m";
        }

        var totalMinutes = (int)Math.Round(duration.TotalMinutes, MidpointRounding.AwayFromZero);
        var hours = totalMinutes / 60;
        var minutes = totalMinutes % 60;

        if (hours > 0 && minutes > 0)
        {
            return $"{hours}h {minutes}m";
        }

        return hours > 0 ? $"{hours}h" : $"{minutes}m";
    }

    private static ActivitySpan ClipEnd(ActivitySpan span, DateTimeOffset end) =>
        new()
        {
            Id = span.Id,
            LocalDate = span.LocalDate,
            Start = span.Start,
            End = end,
            Kind = span.Kind,
            Application = span.Application,
            WindowTitle = span.WindowTitle,
            Category = span.Category,
            GoalId = span.GoalId,
            SessionId = span.SessionId
        };
}

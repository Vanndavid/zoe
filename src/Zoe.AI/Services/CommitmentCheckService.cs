using System.Text.Json;
using Microsoft.Extensions.Logging;
using Zoe.AI.Interfaces;
using Zoe.AI.Prompts;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.AI.Services;

/// <summary>
/// Checks a morning commitment for clarity and realism using deterministic same-weekday span
/// capacity (last 4 weeks, skipped with fewer than 2 recorded days) plus Claude for wording.
/// </summary>
public sealed class CommitmentCheckService : ICommitmentCheckService
{
    public const int CapacityLookbackWeeks = 4;
    public const int MinimumCapacitySampleDays = 2;

    private const int MaxSuggestionLength = 500;
    private const int MaxIfThenLength = 1000;

    private static readonly CommitmentCheck OkResult = new(CommitmentVerdict.Ok, null, null);

    private readonly ISpanService _spanService;
    private readonly ICommitmentRepository _commitmentRepository;
    private readonly IGoalRepository _goalRepository;
    private readonly ISettingsRepository _settingsRepository;
    private readonly ILlmClient _llmClient;
    private readonly ILogger<CommitmentCheckService> _logger;
    private readonly ICalendarService? _calendarService;
    private readonly TimeProvider _timeProvider;

    public CommitmentCheckService(
        ISpanService spanService,
        ICommitmentRepository commitmentRepository,
        IGoalRepository goalRepository,
        ISettingsRepository settingsRepository,
        ILlmClient llmClient,
        ILogger<CommitmentCheckService> logger,
        ICalendarService? calendarService = null,
        TimeProvider? timeProvider = null)
    {
        _spanService = spanService ?? throw new ArgumentNullException(nameof(spanService));
        _commitmentRepository = commitmentRepository ?? throw new ArgumentNullException(nameof(commitmentRepository));
        _goalRepository = goalRepository ?? throw new ArgumentNullException(nameof(goalRepository));
        _settingsRepository = settingsRepository ?? throw new ArgumentNullException(nameof(settingsRepository));
        _llmClient = llmClient ?? throw new ArgumentNullException(nameof(llmClient));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _calendarService = calendarService;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<CommitmentCheck> CheckAsync(Commitment commitment, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(commitment);

        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();
        var goals = await _goalRepository.GetAllAsync(ct);
        var todaysCommitments = await _commitmentRepository.GetForDateAsync(commitment.LocalDate, ct);
        var otherCommitments = todaysCommitments
            .Where(item => item.Id != commitment.Id && item.Status != CommitmentStatus.Renegotiated)
            .OrderBy(item => item.CreatedAt)
            .ToList();

        var meetings = await GetMeetingsSummaryAsync(commitment.LocalDate, ct);
        var capacity = await CalculateWeekdayCapacityAsync(commitment.LocalDate, meetings, ct);
        var request = PromptBuilder.BuildCommitmentCheckRequest(
            settings,
            goals,
            commitment,
            otherCommitments,
            capacity,
            meetings);

        var response = await _llmClient.CompleteAsync(request, ct);
        if (response.IsFallback || string.IsNullOrWhiteSpace(response.Text))
        {
            return OkResult;
        }

        return ParseResponse(response.Text, commitment.Id);
    }

    /// <summary>
    /// Computes the average active time on the same weekday over the last 4 weeks from spans,
    /// subtracting today's scheduled non-all-day meeting time when a calendar is configured.
    /// Returns null when fewer than 2 such days have recorded active spans.
    /// </summary>
    public async Task<WeekdayCapacity?> CalculateWeekdayCapacityAsync(DateOnly date, CancellationToken ct = default)
    {
        var meetings = await GetMeetingsSummaryAsync(date, ct);
        return await CalculateWeekdayCapacityAsync(date, meetings, ct);
    }

    private async Task<WeekdayCapacity?> CalculateWeekdayCapacityAsync(
        DateOnly date,
        DayMeetingSummary meetings,
        CancellationToken ct)
    {
        long totalActiveTicks = 0;
        var sampleDays = 0;

        for (var week = 1; week <= CapacityLookbackWeeks; week++)
        {
            var sampleDate = date.AddDays(-7 * week);
            var spans = await _spanService.GetSpansAsync(sampleDate, ct);

            long dayActiveTicks = 0;
            foreach (var span in spans)
            {
                if (span.Kind == SpanKind.Active && span.Duration > TimeSpan.Zero)
                {
                    dayActiveTicks += span.Duration.Ticks;
                }
            }

            if (dayActiveTicks > 0)
            {
                totalActiveTicks += dayActiveTicks;
                sampleDays++;
            }
        }

        if (sampleDays < MinimumCapacitySampleDays)
        {
            return null;
        }

        return new WeekdayCapacity(
            date.DayOfWeek,
            TimeSpan.FromTicks(totalActiveTicks / sampleDays),
            sampleDays,
            meetings.MeetingCount,
            meetings.TotalBusyTime);
    }

    private async Task<DayMeetingSummary> GetMeetingsSummaryAsync(DateOnly date, CancellationToken ct)
    {
        if (_calendarService is null)
        {
            return new DayMeetingSummary(0, TimeSpan.Zero);
        }

        try
        {
            var blocks = await _calendarService.GetBusyAsync(date, ct);
            return CalendarBusySummary.Summarize(blocks, date, _timeProvider.LocalTimeZone);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Calendar lookup failed during commitment check ({ErrorType}); continuing without meetings", ex.GetType().Name);
            return new DayMeetingSummary(0, TimeSpan.Zero);
        }
    }

    private CommitmentCheck ParseResponse(string text, Guid commitmentId)
    {
        try
        {
            using var document = JsonDocument.Parse(text.Trim());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                _logger.LogWarning("Commitment check for {CommitmentId} returned non-object JSON; treating as ok", commitmentId);
                return OkResult;
            }

            if (!TryGetPropertyIgnoreCase(root, "verdict", out var verdictElement) ||
                verdictElement.ValueKind != JsonValueKind.String ||
                !TryParseVerdict(verdictElement.GetString(), out var verdict))
            {
                _logger.LogWarning("Commitment check for {CommitmentId} returned an invalid verdict; treating as ok", commitmentId);
                return OkResult;
            }

            if (!TryReadOptionalString(root, "suggestion", out var rawSuggestion) ||
                !TryReadOptionalString(root, "ifThen", out var rawIfThen))
            {
                _logger.LogWarning("Commitment check for {CommitmentId} returned invalid field types; treating as ok", commitmentId);
                return OkResult;
            }

            if (verdict == CommitmentVerdict.Ok)
            {
                return OkResult;
            }

            var suggestion = NormalizeAndTruncate(rawSuggestion, MaxSuggestionLength);
            if (suggestion is null)
            {
                _logger.LogWarning(
                    "Commitment check for {CommitmentId} returned verdict {Verdict} without a suggestion; treating as ok",
                    commitmentId,
                    verdict);
                return OkResult;
            }

            var ifThen = NormalizeAndTruncate(rawIfThen, MaxIfThenLength);
            return new CommitmentCheck(verdict, suggestion, ifThen);
        }
        catch (JsonException)
        {
            _logger.LogWarning("Commitment check for {CommitmentId} returned malformed JSON; treating as ok", commitmentId);
            return OkResult;
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var property in obj.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool TryReadOptionalString(JsonElement obj, string name, out string? value)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var element))
        {
            value = null;
            return true;
        }

        if (element.ValueKind == JsonValueKind.Null)
        {
            value = null;
            return true;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            value = element.GetString();
            return true;
        }

        value = null;
        return false;
    }

    private static bool TryParseVerdict(string? value, out CommitmentVerdict verdict)
    {
        if (string.Equals(value, "ok", StringComparison.OrdinalIgnoreCase))
        {
            verdict = CommitmentVerdict.Ok;
            return true;
        }

        if (string.Equals(value, "vague", StringComparison.OrdinalIgnoreCase))
        {
            verdict = CommitmentVerdict.Vague;
            return true;
        }

        if (string.Equals(value, "overloaded", StringComparison.OrdinalIgnoreCase))
        {
            verdict = CommitmentVerdict.Overloaded;
            return true;
        }

        verdict = CommitmentVerdict.Ok;
        return false;
    }

    private static string? NormalizeAndTruncate(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength].TrimEnd();
    }
}

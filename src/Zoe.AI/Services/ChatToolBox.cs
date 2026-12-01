using System.Globalization;
using System.Text.Json;
using Zoe.AI.Interfaces;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.AI.Services;

/// <summary>
/// Implements all read-only and proposal chat tools with privacy filtering and outbound text
/// redaction on every result. Proposal tools never mutate data directly.
/// </summary>
public sealed class ChatToolBox
{
    public const int MaxSpansPerDay = 200;
    public const string ProposalPendingMessage = "Proposed; waiting for the user to confirm";

    public const string GetGoalsTool = "get_goals";
    public const string GetTimeByGoalTool = "get_time_by_goal";
    public const string GetSpansTool = "get_spans";
    public const string GetCommitmentsTool = "get_commitments";
    public const string GetReflectionsTool = "get_reflections";
    public const string SearchJournalTool = "search_journal";
    public const string GetMemoriesTool = "get_memories";
    public const string ProposeGoalUpdateTool = "propose_goal_update";
    public const string ProposeCommitmentTool = "propose_commitment";
    public const string ProposeRenegotiationTool = "propose_renegotiation";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly IGoalRepository _goalRepository;
    private readonly IGoalProgressService _goalProgressService;
    private readonly ISpanService _spanService;
    private readonly ICommitmentRepository _commitmentRepository;
    private readonly IReflectionRepository _reflectionRepository;
    private readonly IJournalService _journalService;
    private readonly IMemoryRepository _memoryRepository;
    private readonly IPrivacyFilter _privacyFilter;
    private readonly IOutboundRedactor _redactor;

    public ChatToolBox(
        IGoalRepository goalRepository,
        IGoalProgressService goalProgressService,
        ISpanService spanService,
        ICommitmentRepository commitmentRepository,
        IReflectionRepository reflectionRepository,
        IJournalService journalService,
        IMemoryRepository memoryRepository,
        IPrivacyFilter privacyFilter,
        IOutboundRedactor redactor)
    {
        _goalRepository = goalRepository ?? throw new ArgumentNullException(nameof(goalRepository));
        _goalProgressService = goalProgressService ?? throw new ArgumentNullException(nameof(goalProgressService));
        _spanService = spanService ?? throw new ArgumentNullException(nameof(spanService));
        _commitmentRepository = commitmentRepository ?? throw new ArgumentNullException(nameof(commitmentRepository));
        _reflectionRepository = reflectionRepository ?? throw new ArgumentNullException(nameof(reflectionRepository));
        _journalService = journalService ?? throw new ArgumentNullException(nameof(journalService));
        _memoryRepository = memoryRepository ?? throw new ArgumentNullException(nameof(memoryRepository));
        _privacyFilter = privacyFilter ?? throw new ArgumentNullException(nameof(privacyFilter));
        _redactor = redactor ?? throw new ArgumentNullException(nameof(redactor));
    }

    public sealed record ToolSpec(
        string Name,
        string Description,
        string InputSchemaJson);

    public static IReadOnlyList<ToolSpec> Specifications { get; } =
    [
        new(
            GetGoalsTool,
            "List the user's goals (active, archived, and completed) with why, life area, horizon, and weekly hour targets.",
            """{"type":"object","properties":{},"required":[],"additionalProperties":false}"""),
        new(
            GetTimeByGoalTool,
            "Get total tracked hours per goal across an inclusive local date range (yyyy-MM-dd).",
            """{"type":"object","properties":{"from":{"type":"string","description":"Start date in yyyy-MM-dd format"},"to":{"type":"string","description":"End date in yyyy-MM-dd format"}},"required":["from","to"],"additionalProperties":false}"""),
        new(
            GetSpansTool,
            "Get up to 200 privacy-filtered activity spans for a single local date (yyyy-MM-dd).",
            """{"type":"object","properties":{"date":{"type":"string","description":"Local date in yyyy-MM-dd format"}},"required":["date"],"additionalProperties":false}"""),
        new(
            GetCommitmentsTool,
            "Get daily commitments and their outcomes across an inclusive local date range (yyyy-MM-dd).",
            """{"type":"object","properties":{"from":{"type":"string","description":"Start date in yyyy-MM-dd format"},"to":{"type":"string","description":"End date in yyyy-MM-dd format"}},"required":["from","to"],"additionalProperties":false}"""),
        new(
            GetReflectionsTool,
            "Get saved reflections (evening, weekly, monthly, quarterly, one-line) across an inclusive local date range (yyyy-MM-dd).",
            """{"type":"object","properties":{"from":{"type":"string","description":"Start date in yyyy-MM-dd format"},"to":{"type":"string","description":"End date in yyyy-MM-dd format"}},"required":["from","to"],"additionalProperties":false}"""),
        new(
            SearchJournalTool,
            "Search commitments and reflections in the journal by text.",
            """{"type":"object","properties":{"text":{"type":"string","description":"Search query"}},"required":["text"],"additionalProperties":false}"""),
        new(
            GetMemoriesTool,
            "Get distilled long-term memories with their evidence and confidence.",
            """{"type":"object","properties":{},"required":[],"additionalProperties":false}"""),
        new(
            ProposeGoalUpdateTool,
            "Propose updating a goal's why, weeklyHoursTarget, horizon, or archiving it. Does not change data until the user confirms.",
            """{"type":"object","properties":{"goalId":{"type":"string","description":"Goal GUID"},"why":{"type":["string","null"],"description":"Optional updated why"},"weeklyHoursTarget":{"type":["number","null"],"description":"Optional updated weekly hours target"},"horizon":{"type":["string","null"],"description":"Optional GoalHorizon: Week, Quarter, Year, or Someday"},"archive":{"type":["boolean","null"],"description":"Set true to propose archiving the goal"}},"required":["goalId","why","weeklyHoursTarget","horizon","archive"],"additionalProperties":false}"""),
        new(
            ProposeCommitmentTool,
            "Propose adding a new commitment for a local date (yyyy-MM-dd). Does not create it until the user confirms.",
            """{"type":"object","properties":{"text":{"type":"string","description":"Commitment text"},"date":{"type":"string","description":"Local date in yyyy-MM-dd format"},"goalName":{"type":["string","null"],"description":"Optional name of an active goal to link"}},"required":["text","date","goalName"],"additionalProperties":false}"""),
        new(
            ProposeRenegotiationTool,
            "Propose moving an existing open commitment to a new local date (yyyy-MM-dd). Does not change it until the user confirms.",
            """{"type":"object","properties":{"commitmentId":{"type":"string","description":"Commitment GUID"},"newDate":{"type":"string","description":"New local date in yyyy-MM-dd format"},"reason":{"type":["string","null"],"description":"Optional reason for moving"}},"required":["commitmentId","newDate","reason"],"additionalProperties":false}""")
    ];

    public async Task<string> ExecuteAsync(
        string toolName,
        IReadOnlyDictionary<string, JsonElement> input,
        IList<ChatProposal> collectedProposals,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(collectedProposals);

        string rawResult = toolName switch
        {
            GetGoalsTool => await GetGoalsAsync(ct),
            GetTimeByGoalTool => await GetTimeByGoalAsync(input, ct),
            GetSpansTool => await GetSpansAsync(input, ct),
            GetCommitmentsTool => await GetCommitmentsAsync(input, ct),
            GetReflectionsTool => await GetReflectionsAsync(input, ct),
            SearchJournalTool => await SearchJournalAsync(input, ct),
            GetMemoriesTool => await GetMemoriesAsync(ct),
            ProposeGoalUpdateTool => await ProposeGoalUpdateAsync(input, collectedProposals, ct),
            ProposeCommitmentTool => ProposeCommitment(input, collectedProposals),
            ProposeRenegotiationTool => await ProposeRenegotiationAsync(input, collectedProposals, ct),
            _ => Serialize(new { error = $"Unknown tool '{toolName}'." })
        };

        return _redactor.RedactText(rawResult);
    }

    private async Task<string> GetGoalsAsync(CancellationToken ct)
    {
        var goals = await _goalRepository.GetAllAsync(ct);
        var items = goals.Select(g => new
        {
            id = g.Id.ToString(),
            name = g.Name,
            why = g.Why,
            lifeArea = g.LifeArea.ToString(),
            horizon = g.Horizon.ToString(),
            weeklyHoursTarget = g.WeeklyHoursTarget,
            priority = g.Priority,
            isActive = g.IsActive,
            completedAt = g.CompletedAt?.ToString("O")
        });

        return Serialize(new { goals = items });
    }

    private async Task<string> GetTimeByGoalAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (!TryGetDate(input, "from", out var from) || !TryGetDate(input, "to", out var to))
        {
            return Serialize(new { error = "Parameters 'from' and 'to' must be valid yyyy-MM-dd dates." });
        }

        if (to < from)
        {
            (from, to) = (to, from);
        }

        var goals = await _goalRepository.GetAllAsync(ct);
        var goalsById = goals.ToDictionary(g => g.Id);
        var spans = await _spanService.GetSpansAsync(from, to, ct);

        var durationsByGoal = new Dictionary<Guid, TimeSpan>();
        foreach (var goal in goals.Where(g => g.IsActive))
        {
            durationsByGoal[goal.Id] = TimeSpan.Zero;
        }

        foreach (var span in spans)
        {
            if (span.Kind != SpanKind.Active || span.Duration <= TimeSpan.Zero)
            {
                continue;
            }

            if (_privacyFilter.IsExcluded(span.Application ?? string.Empty, span.WindowTitle))
            {
                continue;
            }

            if (span.GoalId is { } goalId && goalsById.ContainsKey(goalId))
            {
                durationsByGoal[goalId] = durationsByGoal.GetValueOrDefault(goalId) + span.Duration;
            }
        }

        var result = durationsByGoal
            .Select(pair =>
            {
                var goal = goalsById[pair.Key];
                return new
                {
                    goalId = goal.Id.ToString(),
                    goalName = goal.Name,
                    hours = Math.Round(pair.Value.TotalHours, 2),
                    weeklyHoursTarget = goal.WeeklyHoursTarget,
                    lifeArea = goal.LifeArea.ToString()
                };
            })
            .OrderByDescending(x => x.hours)
            .ThenBy(x => x.goalName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Serialize(new
        {
            from = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            to = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            goals = result
        });
    }

    private async Task<string> GetSpansAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (!TryGetDate(input, "date", out var date))
        {
            return Serialize(new { error = "Parameter 'date' must be a valid yyyy-MM-dd date." });
        }

        var allSpans = await _spanService.GetSpansAsync(date, ct);
        var ordered = allSpans.OrderBy(s => s.Start).ToList();
        var truncated = ordered.Count > MaxSpansPerDay;

        var items = ordered
            .Take(MaxSpansPerDay)
            .Select(span =>
            {
                var isExcluded = span.Kind == SpanKind.Active
                    && _privacyFilter.IsExcluded(span.Application ?? string.Empty, span.WindowTitle);

                var activity = span.Kind != SpanKind.Active
                    ? span.Kind.ToString()
                    : isExcluded
                        ? _privacyFilter.Describe(span.Application ?? string.Empty, span.WindowTitle)
                        : _privacyFilter.Describe(span.Application ?? string.Empty, span.WindowTitle);

                return new
                {
                    start = span.Start.ToString("O"),
                    end = span.End.ToString("O"),
                    minutes = Math.Round(span.Duration.TotalMinutes, 1),
                    kind = span.Kind.ToString(),
                    activity,
                    category = isExcluded ? "Private" : span.Category,
                    goalId = isExcluded ? null : span.GoalId?.ToString()
                };
            })
            .ToList();

        return Serialize(new
        {
            date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            totalSpans = ordered.Count,
            truncated,
            spans = items
        });
    }

    private async Task<string> GetCommitmentsAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (!TryGetDate(input, "from", out var from) || !TryGetDate(input, "to", out var to))
        {
            return Serialize(new { error = "Parameters 'from' and 'to' must be valid yyyy-MM-dd dates." });
        }

        if (to < from)
        {
            (from, to) = (to, from);
        }

        var commitments = await _commitmentRepository.GetRangeAsync(from, to, ct);
        var items = commitments
            .Where(c => c.LocalDate >= from && c.LocalDate <= to)
            .OrderBy(c => c.LocalDate)
            .ThenBy(c => c.CreatedAt)
            .Select(c => new
            {
                id = c.Id.ToString(),
                localDate = c.LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                text = c.Text,
                status = c.Status.ToString(),
                goalId = c.GoalId?.ToString(),
                source = c.Source.ToString(),
                ifThenPlan = c.IfThenPlan,
                outcomeReason = c.OutcomeReason
            })
            .ToList();

        return Serialize(new
        {
            from = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            to = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            commitments = items
        });
    }

    private async Task<string> GetReflectionsAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (!TryGetDate(input, "from", out var from) || !TryGetDate(input, "to", out var to))
        {
            return Serialize(new { error = "Parameters 'from' and 'to' must be valid yyyy-MM-dd dates." });
        }

        if (to < from)
        {
            (from, to) = (to, from);
        }

        var reflections = await _reflectionRepository.GetRangeAsync(from, to, ct: ct);
        var items = reflections
            .Where(r => r.LocalDate >= from && r.LocalDate <= to)
            .OrderBy(r => r.LocalDate)
            .ThenBy(r => r.CreatedAt)
            .Select(r => new
            {
                id = r.Id.ToString(),
                localDate = r.LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                kind = r.Kind.ToString(),
                prompt = r.Prompt,
                text = r.Text
            })
            .ToList();

        return Serialize(new
        {
            from = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            to = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            reflections = items
        });
    }

    private async Task<string> SearchJournalAsync(IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        var query = GetOptionalString(input, "text");
        if (string.IsNullOrWhiteSpace(query))
        {
            return Serialize(new { error = "Parameter 'text' must be non-empty." });
        }

        var days = await _journalService.SearchAsync(query.Trim(), limit: 20, ct);
        var items = days.Select(day => new
        {
            date = day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            commitments = day.Commitments.Select(c => new
            {
                id = c.Id.ToString(),
                text = c.Text,
                status = c.Status.ToString(),
                outcomeReason = c.OutcomeReason
            }),
            reflections = day.Reflections.Select(r => new
            {
                id = r.Id.ToString(),
                kind = r.Kind.ToString(),
                prompt = r.Prompt,
                text = r.Text
            })
        });

        return Serialize(new { query = query.Trim(), days = items });
    }

    private async Task<string> GetMemoriesAsync(CancellationToken ct)
    {
        var memories = await _memoryRepository.GetAllAsync(ct);
        var items = memories
            .OrderByDescending(m => m.Confidence)
            .ThenByDescending(m => m.LastConfirmedAt)
            .Select(m => new
            {
                id = m.Id.ToString(),
                category = m.Category,
                statement = m.Statement,
                evidence = m.Evidence,
                confidence = Math.Round(m.Confidence, 3),
                lastConfirmedAt = m.LastConfirmedAt.ToString("O")
            });

        return Serialize(new { memories = items });
    }

    private async Task<string> ProposeGoalUpdateAsync(
        IReadOnlyDictionary<string, JsonElement> input,
        IList<ChatProposal> collectedProposals,
        CancellationToken ct)
    {
        var rawGoalId = GetOptionalString(input, "goalId");
        if (!Guid.TryParse(rawGoalId, out var goalId))
        {
            return Serialize(new { error = "Parameter 'goalId' must be a valid GUID." });
        }

        var existing = await _goalRepository.GetByIdAsync(goalId, ct);
        if (existing is null)
        {
            return Serialize(new { error = $"Goal '{goalId}' was not found." });
        }

        var why = GetOptionalString(input, "why");
        var weeklyHoursTarget = GetOptionalDouble(input, "weeklyHoursTarget");
        var archive = GetOptionalBool(input, "archive");

        GoalHorizon? horizon = null;
        var rawHorizon = GetOptionalString(input, "horizon");
        if (!string.IsNullOrWhiteSpace(rawHorizon))
        {
            if (!Enum.TryParse<GoalHorizon>(rawHorizon, ignoreCase: true, out var parsedHorizon)
                || !Enum.IsDefined(parsedHorizon))
            {
                return Serialize(new { error = $"Invalid horizon '{rawHorizon}'. Use Week, Quarter, Year, or Someday." });
            }

            horizon = parsedHorizon;
        }

        var changes = new List<string>();
        if (archive == true)
        {
            changes.Add("archive goal");
        }
        else
        {
            if (why is not null)
            {
                changes.Add($"set why to \"{why}\"");
            }

            if (weeklyHoursTarget.HasValue)
            {
                changes.Add($"set weekly target to {weeklyHoursTarget.Value:0.#}h");
            }

            if (horizon.HasValue)
            {
                changes.Add($"change horizon to {horizon.Value}");
            }
        }

        var summary = changes.Count > 0
            ? $"Update goal \"{existing.Name}\": {string.Join(", ", changes)}"
            : $"Update goal \"{existing.Name}\"";

        collectedProposals.Add(new ChatProposal(
            Id: Guid.NewGuid(),
            Kind: ChatProposalKind.GoalUpdate,
            Summary: summary,
            GoalId: existing.Id,
            Why: why,
            WeeklyHoursTarget: weeklyHoursTarget,
            Horizon: horizon,
            Archive: archive));

        return ProposalPendingMessage;
    }

    private static string ProposeCommitment(
        IReadOnlyDictionary<string, JsonElement> input,
        IList<ChatProposal> collectedProposals)
    {
        var text = GetOptionalString(input, "text");
        if (string.IsNullOrWhiteSpace(text))
        {
            return Serialize(new { error = "Parameter 'text' must be non-empty." });
        }

        if (!TryGetDate(input, "date", out var date))
        {
            return Serialize(new { error = "Parameter 'date' must be a valid yyyy-MM-dd date." });
        }

        var goalName = GetOptionalString(input, "goalName");
        var goalSuffix = string.IsNullOrWhiteSpace(goalName) ? string.Empty : $" (goal: {goalName.Trim()})";
        var summary = string.Format(
            CultureInfo.InvariantCulture,
            "Add commitment for {0:yyyy-MM-dd}: \"{1}\"{2}",
            date,
            text.Trim(),
            goalSuffix);

        collectedProposals.Add(new ChatProposal(
            Id: Guid.NewGuid(),
            Kind: ChatProposalKind.Commitment,
            Summary: summary,
            CommitmentText: text.Trim(),
            CommitmentDate: date,
            GoalName: string.IsNullOrWhiteSpace(goalName) ? null : goalName.Trim()));

        return ProposalPendingMessage;
    }

    private async Task<string> ProposeRenegotiationAsync(
        IReadOnlyDictionary<string, JsonElement> input,
        IList<ChatProposal> collectedProposals,
        CancellationToken ct)
    {
        var rawId = GetOptionalString(input, "commitmentId");
        if (!Guid.TryParse(rawId, out var commitmentId))
        {
            return Serialize(new { error = "Parameter 'commitmentId' must be a valid GUID." });
        }

        if (!TryGetDate(input, "newDate", out var newDate))
        {
            return Serialize(new { error = "Parameter 'newDate' must be a valid yyyy-MM-dd date." });
        }

        var existing = await _commitmentRepository.GetByIdAsync(commitmentId, ct);
        if (existing is null)
        {
            return Serialize(new { error = $"Commitment '{commitmentId}' was not found." });
        }

        var reason = GetOptionalString(input, "reason");
        var reasonSuffix = string.IsNullOrWhiteSpace(reason) ? string.Empty : $" — {reason.Trim()}";
        var summary = string.Format(
            CultureInfo.InvariantCulture,
            "Move commitment \"{0}\" to {1:yyyy-MM-dd}{2}",
            existing.Text,
            newDate,
            reasonSuffix);

        collectedProposals.Add(new ChatProposal(
            Id: Guid.NewGuid(),
            Kind: ChatProposalKind.Renegotiation,
            Summary: summary,
            CommitmentId: existing.Id,
            NewDate: newDate,
            Reason: string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()));

        return ProposalPendingMessage;
    }

    private static bool TryGetDate(IReadOnlyDictionary<string, JsonElement> input, string key, out DateOnly date)
    {
        date = default;
        var raw = GetOptionalString(input, key);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        return DateOnly.TryParseExact(raw.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static string? GetOptionalString(IReadOnlyDictionary<string, JsonElement> input, string key)
    {
        if (!input.TryGetValue(key, out var element) || element.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return element.GetString();
    }

    private static double? GetOptionalDouble(IReadOnlyDictionary<string, JsonElement> input, string key)
    {
        if (!input.TryGetValue(key, out var element) || element.ValueKind != JsonValueKind.Number)
        {
            return null;
        }

        return element.TryGetDouble(out var value) ? value : null;
    }

    private static bool? GetOptionalBool(IReadOnlyDictionary<string, JsonElement> input, string key)
    {
        if (!input.TryGetValue(key, out var element))
        {
            return null;
        }

        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static string Serialize(object value) => JsonSerializer.Serialize(value, JsonOptions);
}

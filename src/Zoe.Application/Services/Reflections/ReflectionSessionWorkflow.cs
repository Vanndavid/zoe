using Zoe.Application.Interfaces;
using Zoe.Application.Services.CheckIns;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.Reflections;

/// <summary>
/// Persists reflection answers for a <see cref="ReflectionSession"/> and, only after explicit user
/// confirmation, creates commitments for the session's proposed date and source.
/// </summary>
public sealed class ReflectionSessionWorkflow
{
    private readonly IReflectionService _reflectionService;
    private readonly ICommitmentService _commitmentService;
    private readonly ISettingsRepository _settingsRepository;
    private readonly TimeProvider _clock;

    public ReflectionSessionWorkflow(
        IReflectionService reflectionService,
        ICommitmentService commitmentService,
        ISettingsRepository settingsRepository,
        TimeProvider clock)
    {
        _reflectionService = reflectionService ?? throw new ArgumentNullException(nameof(reflectionService));
        _commitmentService = commitmentService ?? throw new ArgumentNullException(nameof(commitmentService));
        _settingsRepository = settingsRepository ?? throw new ArgumentNullException(nameof(settingsRepository));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public async Task<ReflectionSaveResult> SaveAnswersAsync(
        ReflectionSession session,
        IReadOnlyList<(string Question, string Answer)> answers,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(answers);

        var answered = new List<(string Question, string Answer)>();
        var saved = new List<Reflection>();

        foreach (var (question, answer) in answers)
        {
            if (string.IsNullOrWhiteSpace(answer))
            {
                continue;
            }

            var trimmedAnswer = answer.Trim();
            var prompt = string.IsNullOrWhiteSpace(question) ? null : question.Trim();
            var reflection = await _reflectionService.SaveAsync(
                localDate: session.LocalDate,
                kind: session.Kind,
                text: trimmedAnswer,
                prompt: prompt,
                draft: session.Draft.Draft,
                ct: ct);

            saved.Add(reflection);
            answered.Add((prompt ?? string.Empty, trimmedAnswer));
        }

        if (answered.Count == 0 || session.ProposeCommitments is null)
        {
            return new ReflectionSaveResult(saved, []);
        }

        var proposals = await session.ProposeCommitments(answered, ct);
        return new ReflectionSaveResult(saved, proposals ?? []);
    }

    public async Task<IReadOnlyList<Commitment>> CreateConfirmedCommitmentsAsync(
        ReflectionSession session,
        IReadOnlyList<ProposedCommitment> confirmed,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(confirmed);

        if (confirmed.Count == 0)
        {
            return [];
        }

        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();
        var dueAt = session.ProposedSource == CommitmentSource.Review
            ? CheckInSchedule.ScheduledAt(
                settings,
                CheckInKind.Weekly,
                CheckInSchedule.WeeklyReviewDate(settings, session.ProposedDate),
                _clock.LocalTimeZone)
            : CheckInSchedule.ScheduledAt(
                settings,
                CheckInKind.Evening,
                session.ProposedDate,
                _clock.LocalTimeZone);

        var created = new List<Commitment>();
        foreach (var proposal in confirmed)
        {
            if (string.IsNullOrWhiteSpace(proposal.Text))
            {
                continue;
            }

            var commitment = await _commitmentService.CreateAsync(
                text: proposal.Text.Trim(),
                localDate: session.ProposedDate,
                dueAt: dueAt,
                source: session.ProposedSource,
                goalId: proposal.GoalId,
                ct: ct);
            created.Add(commitment);
        }

        return created;
    }
}

public sealed record ReflectionSaveResult(
    IReadOnlyList<Reflection> SavedReflections,
    IReadOnlyList<ProposedCommitment> ProposedCommitments);

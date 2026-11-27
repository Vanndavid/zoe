using Microsoft.Extensions.Logging;
using Zoe.AI.Interfaces;
using Zoe.AI.Prompts;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Domain.Entities;

namespace Zoe.AI.Services;

public sealed class RuleBasedLlmClient : ILlmClient
{
    public Task<LlmResponse> CompleteAsync(
        LlmRequest request,
        CancellationToken ct = default)
    {
        // Offline fallback when no API key is configured.
        var response = request.Job switch
        {
            LlmJob.WeeklyReview =>
                "This week showed consistent focus periods with some distraction spikes. Your best days aligned with deep work blocks. Next week, try protecting your first 2 hours each morning for your highest-priority goal.",
            LlmJob.DailyReflection =>
                "Today you maintained reasonable focus with identifiable distraction windows. Your productive apps dominated the timeline. Tomorrow, watch for early-afternoon drift and pre-commit to a 25-minute focus block after lunch.",
            LlmJob.EveningReflection =>
                "You wrapped up the day with clear focus stretches and a few detours. Take note of what pulled you off track and pick one concrete priority to start with tomorrow.",
            LlmJob.MorningCheckIn =>
                "Pick one concrete commitment that moves your top goal forward today, and protect the first block of work for it.",
            LlmJob.CommitmentCheck =>
                "Check in on your commitment for today — if it's slipping, shrink the next step to 15 minutes and start now.",
            LlmJob.PeriodReview =>
                "Over this period your strongest output came from uninterrupted focus blocks. Keep reducing context switching around your main priority.",
            LlmJob.MemoryDistill =>
                "Consistent morning focus blocks correlate with higher goal alignment; afternoon browser drift remains the primary distraction pattern.",
            LlmJob.Chat =>
                "Claude is currently offline, so I'm using fallback responses. Configure an API key in Settings to chat with Zoe live.",
            LlmJob.ConnectionTest =>
                "Offline fallback active (no Claude API client configured).",
            _ =>
                "Based on your current activity, you're drifting from your stated goals. The evidence shows lower alignment right now — consider switching back to your primary task."
        };

        return Task.FromResult(new LlmResponse(response, Usage: null, IsFallback: true));
    }
}

public sealed class CoachService : ICoachService
{
    private readonly IContextService _contextService;
    private readonly IRuleEngine _ruleEngine;
    private readonly IDecisionEngine _decisionEngine;
    private readonly IStatisticsService _statisticsService;
    private readonly IMemoryService _memoryService;
    private readonly ISettingsRepository _settingsRepository;
    private readonly ILlmClient _llmClient;
    private readonly IPrivacyFilter _privacyFilter;
    private readonly ILogger<CoachService> _logger;

    public CoachService(
        IContextService contextService,
        IRuleEngine ruleEngine,
        IDecisionEngine decisionEngine,
        IStatisticsService statisticsService,
        IMemoryService memoryService,
        ISettingsRepository settingsRepository,
        ILlmClient llmClient,
        ILogger<CoachService> logger,
        IPrivacyFilter? privacyFilter = null)
    {
        _contextService = contextService;
        _ruleEngine = ruleEngine;
        _decisionEngine = decisionEngine;
        _statisticsService = statisticsService;
        _memoryService = memoryService;
        _settingsRepository = settingsRepository;
        _llmClient = llmClient;
        _logger = logger;
        _privacyFilter = privacyFilter ?? PrivacyFilter.CreateDefault();
    }

    public async Task<Intervention?> EvaluateInterventionAsync(CancellationToken cancellationToken = default)
    {
        var settings = await _settingsRepository.GetAsync(cancellationToken) ?? new UserSettings();
        var context = await _contextService.GetCurrentContextAsync(cancellationToken);
        var ruleResult = _ruleEngine.Evaluate(context, settings);
        var decision = await _decisionEngine.DecideAsync(context, ruleResult, settings, cancellationToken);

        if (decision is null)
        {
            return null;
        }

        var memories = await _memoryService.GetRelevantMemoriesAsync(cancellationToken: cancellationToken);
        var response = await _llmClient.CompleteAsync(
            new LlmRequest(
                LlmJob.Nudge,
                LlmEffort.Low,
                PromptBuilder.BuildCoachingSystemPrompt(settings),
                PromptBuilder.BuildInterventionPrompt(context, ruleResult, memories, _privacyFilter)),
            cancellationToken);

        // Delivery (and recording it) is the caller's job — see IInterventionDeliveryService.
        var intervention = new Intervention
        {
            Action = decision.Action,
            Message = response.Text,
            Evidence = decision.Evidence,
            Confidence = decision.Confidence,
            WasDelivered = false
        };

        _logger.LogInformation("Intervention generated: {Action}", intervention.Action);
        return intervention;
    }

    public async Task<string> GenerateDailyReflectionAsync(
        DateOnly date,
        CancellationToken cancellationToken = default)
    {
        var settings = await _settingsRepository.GetAsync(cancellationToken) ?? new UserSettings();
        var summary = await _statisticsService.GetDailySummaryAsync(date, cancellationToken);

        var response = await _llmClient.CompleteAsync(
            new LlmRequest(
                LlmJob.DailyReflection,
                LlmEffort.Medium,
                PromptBuilder.BuildCoachingSystemPrompt(settings),
                PromptBuilder.BuildDailyReflectionPrompt(summary, settings, _privacyFilter)),
            cancellationToken);

        return response.Text;
    }

    public async Task<string> GenerateWeeklyReviewAsync(
        DateOnly weekStart,
        CancellationToken cancellationToken = default)
    {
        var settings = await _settingsRepository.GetAsync(cancellationToken) ?? new UserSettings();
        var summary = await _statisticsService.GetWeeklySummaryAsync(weekStart, cancellationToken);

        var response = await _llmClient.CompleteAsync(
            new LlmRequest(
                LlmJob.WeeklyReview,
                LlmEffort.High,
                PromptBuilder.BuildCoachingSystemPrompt(settings),
                PromptBuilder.BuildWeeklyReviewPrompt(summary, settings)),
            cancellationToken);

        return response.Text;
    }
}

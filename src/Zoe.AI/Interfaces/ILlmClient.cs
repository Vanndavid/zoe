namespace Zoe.AI.Interfaces;

public enum LlmJob
{
    Nudge,
    DailyReflection,
    WeeklyReview,
    MorningCheckIn,
    CommitmentCheck,
    EveningReflection,
    Chat,
    MemoryDistill,
    PeriodReview,
    ConnectionTest
}

public enum LlmEffort
{
    Low,
    Medium,
    High
}

public sealed record LlmRequest(
    LlmJob Job,
    LlmEffort Effort,
    string StablePrefix,
    string Prompt,
    string? JsonSchema = null,
    int MaxTokens = 2000);

public sealed record LlmUsage(
    string Model,
    int InputTokens,
    int OutputTokens,
    int CacheReadTokens,
    int CacheWriteTokens);

public sealed record LlmResponse(
    string Text,
    LlmUsage? Usage,
    bool IsFallback);

public interface ILlmClient
{
    Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default);
}

public interface IOutboundRedactor
{
    LlmRequest Redact(LlmRequest request);

    string RedactText(string text);
}

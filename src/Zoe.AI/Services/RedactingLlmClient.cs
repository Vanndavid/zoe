using Zoe.AI.Interfaces;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;

namespace Zoe.AI.Services;

public sealed class RedactingLlmClient : ILlmClient
{
    private readonly ILlmClient _inner;
    private readonly IOutboundRedactor _redactor;
    private readonly IOutboundLogRepository _logRepository;
    private readonly TimeProvider _timeProvider;

    public RedactingLlmClient(
        ILlmClient inner,
        IOutboundRedactor redactor,
        IOutboundLogRepository logRepository,
        TimeProvider timeProvider)
    {
        _inner = inner;
        _redactor = redactor;
        _logRepository = logRepository;
        _timeProvider = timeProvider;
    }

    public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
    {
        var redactedRequest = _redactor.Redact(request);

        var entry = new OutboundLogEntry
        {
            Id = Guid.NewGuid(),
            At = _timeProvider.GetUtcNow(),
            Job = redactedRequest.Job.ToString(),
            StablePrefix = redactedRequest.StablePrefix,
            Prompt = redactedRequest.Prompt,
            IsFallback = false
        };

        await _logRepository.AddAsync(entry, ct);

        var response = await _inner.CompleteAsync(redactedRequest, ct);

        var completed = new OutboundLogEntry
        {
            Id = entry.Id,
            At = entry.At,
            Job = entry.Job,
            Model = response.Usage?.Model,
            StablePrefix = entry.StablePrefix,
            Prompt = entry.Prompt,
            ResponseText = response.Text,
            InputTokens = response.Usage?.InputTokens,
            OutputTokens = response.Usage?.OutputTokens,
            CacheReadTokens = response.Usage?.CacheReadTokens,
            CacheWriteTokens = response.Usage?.CacheWriteTokens,
            CostUsd = entry.CostUsd,
            IsFallback = response.IsFallback
        };

        await _logRepository.UpdateAsync(completed, ct);

        return response;
    }
}

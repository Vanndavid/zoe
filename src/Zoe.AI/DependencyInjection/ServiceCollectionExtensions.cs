using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Zoe.AI.Interfaces;
using Zoe.AI.Prompts;
using Zoe.AI.Services;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.Secrets;

namespace Zoe.AI.DependencyInjection;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddZoeAi(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        // Hosts with Credential Manager (the WPF app) register their own store.
        services.TryAddSingleton<ISecretStore, InMemorySecretStore>();
        services.AddSingleton<IOutboundRedactor, OutboundRedactor>();
        services.AddSingleton<RuleBasedLlmClient>();
        services.AddSingleton(provider => new ClaudeLlmClient(
            provider.GetRequiredService<ISecretStore>(),
            provider.GetRequiredService<RuleBasedLlmClient>(),
            provider.GetRequiredService<ILogger<ClaudeLlmClient>>(),
            provider.GetService<IConfiguration>()?[ClaudeRequestFactory.ModelConfigKey]));
        services.AddSingleton<IUsageLedger>(provider => new UsageLedger(
            provider.GetRequiredService<IOutboundLogRepository>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<UsageLedger>>(),
            UsageLedger.LoadPricing(provider.GetService<IConfiguration>())));
        services.AddSingleton<ILlmClient>(provider => new RedactingLlmClient(
            provider.GetRequiredService<ClaudeLlmClient>(),
            provider.GetRequiredService<IOutboundRedactor>(),
            provider.GetRequiredService<IOutboundLogRepository>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<IUsageLedger>(),
            provider.GetService<ISettingsRepository>(),
            provider.GetRequiredService<RuleBasedLlmClient>(),
            provider.GetService<IEventBus>(),
            provider.GetService<INotificationService>(),
            provider.GetService<IServiceScopeFactory>()));
        services.AddScoped<ICoachingContextBuilder, CoachingContextBuilder>();
        services.AddScoped<ICoachService, CoachService>();
        services.AddScoped<IMorningCheckInSummaryService, MorningCheckInSummaryService>();
        services.AddScoped<ICommitmentCheckService, CommitmentCheckService>();
        services.AddScoped<IEveningReflectionService, EveningReflectionService>();
        services.AddScoped<IMemoryDistillationService, MemoryDistillationService>();
        services.AddScoped<IWeeklyReviewDraftService, WeeklyReviewDraftService>();
        services.AddScoped<IPeriodReviewDraftService, PeriodReviewDraftService>();
        services.AddScoped<ChatToolBox>();
        services.AddScoped<IChatAgent>(provider => new ChatAgent(
            provider.GetRequiredService<IChatRepository>(),
            provider.GetRequiredService<ChatToolBox>(),
            provider.GetRequiredService<IGoalRepository>(),
            provider.GetRequiredService<ISettingsRepository>(),
            provider.GetRequiredService<IOutboundRedactor>(),
            provider.GetRequiredService<IOutboundLogRepository>(),
            provider.GetRequiredService<IUsageLedger>(),
            provider.GetRequiredService<ISecretStore>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<ChatAgent>>(),
            provider.GetService<IConfiguration>()?[ClaudeRequestFactory.ModelConfigKey]));
        return services;
    }
}

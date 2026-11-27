using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Zoe.AI.Interfaces;
using Zoe.AI.Services;
using Zoe.Application.Interfaces;

namespace Zoe.AI.DependencyInjection;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddZoeAi(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IOutboundRedactor, OutboundRedactor>();
        services.AddSingleton<RuleBasedLlmClient>();
        services.AddSingleton<ILlmClient>(provider => new RedactingLlmClient(
            provider.GetRequiredService<RuleBasedLlmClient>(),
            provider.GetRequiredService<IOutboundRedactor>(),
            provider.GetRequiredService<IOutboundLogRepository>(),
            provider.GetRequiredService<TimeProvider>()));
        services.AddScoped<ICoachService, CoachService>();
        return services;
    }
}

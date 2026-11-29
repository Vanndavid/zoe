using Zoe.Application.Interfaces;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Default reflection window presenter for non-UI hosts. The WPF app replaces it with a window
/// that displays the reflection draft, questions, and commitment confirmation step.
/// </summary>
public sealed class NullReflectionWindowService : IReflectionWindowService
{
    public Task ShowAsync(ReflectionSession session, CancellationToken ct = default) => Task.CompletedTask;
}

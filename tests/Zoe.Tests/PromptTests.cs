using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Zoe.Application.Interfaces;
using Zoe.Domain.Enums;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Services;

namespace Zoe.Tests;

public class PromptDispatcherTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 4, 15, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task DispatchAsync_RoutesByKindAndPublishesPromptAnsweredWithoutText()
    {
        var morningHandler = new RecordingPromptHandler("checkin.morning");
        var eveningHandler = new RecordingPromptHandler("checkin.evening");
        var eventBus = new CapturingEventBus();
        var clock = new TestTimeProvider(FixedNow);

        using var provider = BuildProvider(services =>
        {
            services.AddScoped<IPromptResponseHandler>(_ => morningHandler);
            services.AddScoped<IPromptResponseHandler>(_ => eveningHandler);
        });

        var dispatcher = new PromptDispatcher(
            provider.GetRequiredService<IServiceScopeFactory>(),
            eventBus,
            clock,
            NullLogger<PromptDispatcher>.Instance);

        var secretAnswer = "Finish the authentication design doc before lunch";
        var response = new PromptResponse(
            Kind: "checkin.morning",
            ReferenceId: "2026-04-15",
            ButtonId: "commit",
            Text: secretAnswer,
            AnsweredAt: FixedNow.AddSeconds(-5));

        await dispatcher.DispatchAsync(response);

        Assert.Single(morningHandler.Received);
        Assert.Equal(response, morningHandler.Received[0]);
        Assert.Empty(eveningHandler.Received);

        var published = Assert.Single(eventBus.Published);
        Assert.Equal(EventType.PromptAnswered, published.Type);
        Assert.Equal(FixedNow, published.Timestamp);
        Assert.Equal("checkin.morning", published.Payload.Get("kind"));
        Assert.Equal("2026-04-15", published.Payload.Get("referenceId"));
        Assert.Equal("commit", published.Payload.Get("buttonId"));
        Assert.Equal("true", published.Payload.Get("hasText"));
        Assert.Equal(4, published.Payload.Data.Count);
        Assert.DoesNotContain(published.Payload.Data.Values, value => value.Contains(secretAnswer, StringComparison.Ordinal));
    }

    [Fact]
    public async Task DispatchAsync_PublishesPromptAnsweredBeforeInvokingHandlers()
    {
        var eventBus = new CapturingEventBus();
        var eventsSeenByHandler = -1;
        var handler = new DelegatePromptHandler("checkin.morning", (_, _) =>
        {
            eventsSeenByHandler = eventBus.Published.Count;
            return Task.CompletedTask;
        });

        using var provider = BuildProvider(services =>
        {
            services.AddScoped<IPromptResponseHandler>(_ => handler);
        });

        var dispatcher = new PromptDispatcher(
            provider.GetRequiredService<IServiceScopeFactory>(),
            eventBus,
            new TestTimeProvider(FixedNow),
            NullLogger<PromptDispatcher>.Instance);

        await dispatcher.DispatchAsync(new PromptResponse("checkin.morning", "2026-04-15", "skip", null, FixedNow));

        Assert.Equal(1, eventsSeenByHandler);
    }

    [Fact]
    public async Task DispatchAsync_RecordsEmptyButtonIdAndFalseHasTextForBodyClick()
    {
        var handler = new RecordingPromptHandler("debug.test");
        var eventBus = new CapturingEventBus();

        using var provider = BuildProvider(services =>
        {
            services.AddScoped<IPromptResponseHandler>(_ => handler);
        });

        var dispatcher = new PromptDispatcher(
            provider.GetRequiredService<IServiceScopeFactory>(),
            eventBus,
            new TestTimeProvider(FixedNow),
            NullLogger<PromptDispatcher>.Instance);

        await dispatcher.DispatchAsync(new PromptResponse("debug.test", "ref-1", null, "   ", FixedNow));

        var published = Assert.Single(eventBus.Published);
        Assert.Equal(EventType.PromptAnswered, published.Type);
        Assert.Equal(string.Empty, published.Payload.Get("buttonId"));
        Assert.Equal("false", published.Payload.Get("hasText"));
        var handled = Assert.Single(handler.Received);
        Assert.Null(handled.ButtonId);
    }

    [Fact]
    public async Task DispatchAsync_CarriesOnPastThrowingHandler()
    {
        var failingHandler = new ThrowingPromptHandler("checkin.evening");
        var succeedingHandler = new RecordingPromptHandler("checkin.evening");
        var eventBus = new CapturingEventBus();
        var logger = new CapturingLogger<PromptDispatcher>();

        using var provider = BuildProvider(services =>
        {
            services.AddScoped<IPromptResponseHandler>(_ => failingHandler);
            services.AddScoped<IPromptResponseHandler>(_ => succeedingHandler);
        });

        var dispatcher = new PromptDispatcher(
            provider.GetRequiredService<IServiceScopeFactory>(),
            eventBus,
            new TestTimeProvider(FixedNow),
            logger);

        var response = new PromptResponse("checkin.evening", "commit-1", "kept", null, FixedNow);

        await dispatcher.DispatchAsync(response);

        Assert.Single(succeedingHandler.Received);
        Assert.Contains(logger.Entries, entry => entry.Level == LogLevel.Error && entry.Exception is InvalidOperationException);
    }

    [Fact]
    public async Task DispatchAsync_WarnsOnUnknownKindAndStillPublishesEvent()
    {
        var handler = new RecordingPromptHandler("checkin.morning");
        var eventBus = new CapturingEventBus();
        var logger = new CapturingLogger<PromptDispatcher>();

        using var provider = BuildProvider(services =>
        {
            services.AddScoped<IPromptResponseHandler>(_ => handler);
        });

        var dispatcher = new PromptDispatcher(
            provider.GetRequiredService<IServiceScopeFactory>(),
            eventBus,
            new TestTimeProvider(FixedNow),
            logger);

        await dispatcher.DispatchAsync(new PromptResponse("unknown.kind", "ref-99", "ok", null, FixedNow));

        Assert.Empty(handler.Received);
        Assert.Single(eventBus.Published);
        Assert.Equal(EventType.PromptAnswered, eventBus.Published[0].Type);
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Warning &&
            entry.Message.Contains("unknown.kind", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DispatchAsync_CreatesFreshScopePerDispatch()
    {
        var observedScopes = new List<Guid>();
        using var provider = BuildProvider(services =>
        {
            services.AddScoped<ScopedToken>();
            services.AddScoped<IPromptResponseHandler>(sp =>
            {
                var token = sp.GetRequiredService<ScopedToken>();
                return new DelegatePromptHandler("debug.test", (_, _) =>
                {
                    observedScopes.Add(token.Id);
                    return Task.CompletedTask;
                });
            });
        });

        var dispatcher = new PromptDispatcher(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new CapturingEventBus(),
            new TestTimeProvider(FixedNow),
            NullLogger<PromptDispatcher>.Instance);

        await dispatcher.DispatchAsync(new PromptResponse("debug.test", "1", "yes", null, FixedNow));
        await dispatcher.DispatchAsync(new PromptResponse("debug.test", "2", "yes", null, FixedNow));

        Assert.Equal(2, observedScopes.Count);
        Assert.NotEqual(observedScopes[0], observedScopes[1]);
    }

    private static ServiceProvider BuildProvider(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        configure(services);
        return services.BuildServiceProvider();
    }

    private sealed class ScopedToken
    {
        public Guid Id { get; } = Guid.NewGuid();
    }
}

public class ConsolePromptServiceTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 4, 15, 8, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task ShowAsync_PublishesPromptShownEvent()
    {
        var eventBus = new CapturingEventBus();
        var logger = new CapturingLogger<ConsolePromptService>();
        var service = new ConsolePromptService(eventBus, new TestTimeProvider(FixedNow), logger);

        var request = new PromptRequest(
            Kind: "checkin.morning",
            ReferenceId: "2026-04-15",
            Title: "Morning check-in",
            BodyLines: ["What is your main commitment today?"],
            Buttons: [new PromptButton("commit", "Commit"), new PromptButton("skip", "Skip")],
            TextBoxPlaceholder: "Write your commitment");

        await service.ShowAsync(request);

        var published = Assert.Single(eventBus.Published);
        Assert.Equal(EventType.PromptShown, published.Type);
        Assert.Equal(FixedNow, published.Timestamp);
        Assert.Equal("checkin.morning", published.Payload.Get("kind"));
        Assert.Equal("2026-04-15", published.Payload.Get("referenceId"));
        Assert.Contains(logger.Entries, entry =>
            entry.Level == LogLevel.Information &&
            entry.Message.Contains("checkin.morning", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AddZoeInfrastructure_RegistersPromptServicesAndDebugHandler()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"zoe-prompt-di-{Guid.NewGuid():N}.db");
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:ZoeDatabase"] = $"Data Source={databasePath}"
                })
                .Build();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddZoeInfrastructure(configuration);

            await using var provider = services.BuildServiceProvider();
            await provider.MigrateZoeDatabaseAsync();

            var promptService = provider.GetRequiredService<IPromptService>();
            var dispatcher = provider.GetRequiredService<IPromptDispatcher>();
            var timeProvider = provider.GetRequiredService<TimeProvider>();

            Assert.IsType<ConsolePromptService>(promptService);
            Assert.IsType<PromptDispatcher>(dispatcher);
            Assert.Same(TimeProvider.System, timeProvider);

            await promptService.ShowAsync(new PromptRequest(
                DebugPromptResponseHandler.PromptKind,
                "test-ref",
                "Test",
                ["Body"],
                [new PromptButton("yes", "Yes")]));

            await dispatcher.DispatchAsync(new PromptResponse(
                DebugPromptResponseHandler.PromptKind,
                "test-ref",
                "yes",
                "hello",
                timeProvider.GetUtcNow()));

            using var scope = provider.CreateScope();
            var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
            var shown = await eventStore.GetByTypeAsync(EventType.PromptShown);
            var answered = await eventStore.GetByTypeAsync(EventType.PromptAnswered);

            Assert.Single(shown);
            Assert.Equal("debug.test", shown[0].Payload.Get("kind"));
            Assert.Single(answered);
            Assert.Equal("debug.test", answered[0].Payload.Get("kind"));
            Assert.Equal("yes", answered[0].Payload.Get("buttonId"));
            Assert.Equal("true", answered[0].Payload.Get("hasText"));
            Assert.DoesNotContain(answered[0].Payload.Data.Values, v => v.Contains("hello", StringComparison.Ordinal));
        }
        finally
        {
            TestDatabase.Delete(databasePath);
        }
    }
}

internal sealed class RecordingPromptHandler : IPromptResponseHandler
{
    public RecordingPromptHandler(string kind) => Kind = kind;

    public string Kind { get; }

    public List<PromptResponse> Received { get; } = [];

    public Task HandleAsync(PromptResponse response, CancellationToken ct = default)
    {
        Received.Add(response);
        return Task.CompletedTask;
    }
}

internal sealed class DelegatePromptHandler : IPromptResponseHandler
{
    private readonly Func<PromptResponse, CancellationToken, Task> _handler;

    public DelegatePromptHandler(string kind, Func<PromptResponse, CancellationToken, Task> handler)
    {
        Kind = kind;
        _handler = handler;
    }

    public string Kind { get; }

    public Task HandleAsync(PromptResponse response, CancellationToken ct = default) =>
        _handler(response, ct);
}

internal sealed class ThrowingPromptHandler : IPromptResponseHandler
{
    public ThrowingPromptHandler(string kind) => Kind = kind;

    public string Kind { get; }

    public Task HandleAsync(PromptResponse response, CancellationToken ct = default) =>
        throw new InvalidOperationException("Handler failed");
}

internal sealed class TestTimeProvider : TimeProvider
{
    private DateTimeOffset _utcNow;

    public TestTimeProvider(DateTimeOffset utcNow) => _utcNow = utcNow;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan delta) => _utcNow += delta;
}

internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        Entries.Add((logLevel, formatter(state, exception), exception));
    }
}

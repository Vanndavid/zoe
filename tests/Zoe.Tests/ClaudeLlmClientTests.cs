using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Zoe.AI.DependencyInjection;
using Zoe.AI.Interfaces;
using Zoe.AI.Services;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.Secrets;
using Zoe.Infrastructure.DependencyInjection;

namespace Zoe.Tests;

public class ClaudeLlmClientTests
{
    private const string Schema = """
        {"type":"object","properties":{"message":{"type":"string"}},"required":["message"],"additionalProperties":false}
        """;

    private static LlmRequest Request(
        LlmEffort effort = LlmEffort.Medium,
        string? jsonSchema = null,
        LlmJob job = LlmJob.DailyReflection) =>
        new(job, effort, "You are Zoe, a mentor.", "How did today go?", jsonSchema, MaxTokens: 3000);

    // The JSON body the SDK will send, so the tests check the wire format rather than SDK wrappers.
    private static JsonElement Body(LlmRequest request, string model = ClaudeRequestFactory.DefaultModel) =>
        JsonSerializer.SerializeToElement(ClaudeRequestFactory.Build(request, model).RawBodyData);

    [Fact]
    public void Build_UsesTheGivenModelMaxTokensAndOneUserMessage()
    {
        var body = Body(Request(), "claude-opus-5-5");

        Assert.Equal("claude-opus-5-5", body.GetProperty("model").GetString());
        Assert.Equal(3000, body.GetProperty("max_tokens").GetInt32());

        var message = Assert.Single(body.GetProperty("messages").EnumerateArray());
        Assert.Equal("user", message.GetProperty("role").GetString());
        Assert.Equal("How did today go?", message.GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(LlmEffort.Low, "low")]
    [InlineData(LlmEffort.Medium, "medium")]
    [InlineData(LlmEffort.High, "high")]
    public void Build_AlwaysSetsEffortExplicitly(LlmEffort effort, string expected)
    {
        var body = Body(Request(effort));

        Assert.Equal(expected, body.GetProperty("output_config").GetProperty("effort").GetString());
    }

    [Fact]
    public void Build_CachesTheStablePrefixAsTheSystemBlock()
    {
        var body = Body(Request());

        var system = Assert.Single(body.GetProperty("system").EnumerateArray());
        Assert.Equal("text", system.GetProperty("type").GetString());
        Assert.Equal("You are Zoe, a mentor.", system.GetProperty("text").GetString());
        Assert.Equal("ephemeral", system.GetProperty("cache_control").GetProperty("type").GetString());
    }

    [Fact]
    public void Build_LeavesThinkingUnsetAndAsksForServerSideFallbacks()
    {
        var parameters = ClaudeRequestFactory.Build(Request(), ClaudeRequestFactory.DefaultModel);
        var body = JsonSerializer.SerializeToElement(parameters.RawBodyData);

        Assert.False(body.TryGetProperty("thinking", out _));
        Assert.False(body.TryGetProperty("tool_choice", out _));
        Assert.Equal("default", body.GetProperty("fallbacks").GetString());
        Assert.Contains("server-side-fallback-2026-07-01", parameters.Betas!.Select(beta => beta.Raw()));
    }

    [Fact]
    public void Build_WithoutSchema_SendsNoFormat()
    {
        var body = Body(Request());

        Assert.False(body.GetProperty("output_config").TryGetProperty("format", out var format) &&
                     format.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public void Build_MapsTheJsonSchemaToOutputFormat()
    {
        var body = Body(Request(jsonSchema: Schema));

        var format = body.GetProperty("output_config").GetProperty("format");
        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        var schema = format.GetProperty("schema");
        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.Equal("message", Assert.Single(schema.GetProperty("required").EnumerateArray()).GetString());
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
    }

    [Fact]
    public void Build_RejectsASchemaThatIsNotAnObject()
    {
        Assert.ThrowsAny<Exception>(() => ClaudeRequestFactory.Build(Request(jsonSchema: "[1,2]"), "m"));
    }

    [Theory]
    [InlineData(LlmEffort.Low, 60)]
    [InlineData(LlmEffort.Medium, 60)]
    [InlineData(LlmEffort.High, 180)]
    public void TimeoutFor_GivesHighEffortLonger(LlmEffort effort, int seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), ClaudeRequestFactory.TimeoutFor(effort));
    }

    [Theory]
    [InlineData(LlmJob.DailyReflection)]
    [InlineData(LlmJob.ConnectionTest)]
    [InlineData(LlmJob.Nudge)]
    public async Task CompleteAsync_WithNoKey_ReturnsOfflineTextWithoutThrowing(LlmJob job)
    {
        var client = CreateClient(new InMemorySecretStore(), environmentKey: null);
        var offline = await new RuleBasedLlmClient().CompleteAsync(Request(job: job));

        var response = await client.CompleteAsync(Request(job: job));

        Assert.True(response.IsFallback);
        Assert.Null(response.Usage);
        Assert.Equal(offline.Text, response.Text);
        Assert.False(client.HasApiKey);
        Assert.NotNull(client.LastError);
    }

    [Fact]
    public void ApiKey_ComesFromTheStoreAndTheEnvironmentVariableOverridesIt()
    {
        var store = new InMemorySecretStore();
        Assert.False(CreateClient(store, environmentKey: null).HasApiKey);
        Assert.False(CreateClient(store, environmentKey: "   ").HasApiKey);
        Assert.True(CreateClient(store, environmentKey: "sk-ant-from-env").HasApiKey);

        store.Set(SecretNames.AnthropicApiKey, "sk-ant-stored");
        Assert.True(CreateClient(store, environmentKey: null).HasApiKey);

        store.Delete(SecretNames.AnthropicApiKey);
        Assert.False(CreateClient(store, environmentKey: null).HasApiKey);
    }

    [Fact]
    public void ApiKey_IsCheckedOnEveryCall()
    {
        var store = new InMemorySecretStore();
        var client = CreateClient(store, environmentKey: null);
        Assert.False(client.HasApiKey);

        store.Set(SecretNames.AnthropicApiKey, "sk-ant-added-later");

        Assert.True(client.HasApiKey);
    }

    [Fact]
    public void ApiKey_UnreadableStoreCountsAsNoKey()
    {
        var client = CreateClient(new ThrowingSecretStore(), environmentKey: null);

        Assert.False(client.HasApiKey);
    }

    [Fact]
    public void Model_DefaultsToOpus55AndCanBeConfigured()
    {
        Assert.Equal("claude-opus-5-5", CreateClient(new InMemorySecretStore(), null).Model);
        Assert.Equal("claude-opus-5", CreateClient(new InMemorySecretStore(), null, model: " claude-opus-5 ").Model);
    }

    [Fact]
    public async Task AddZoeAi_RoutesThroughTheRedactorToClaudeAndLogsOfflineFallback()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"zoe-claude-{Guid.NewGuid():N}.db");
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:ZoeDatabase"] = $"Data Source={databasePath}",
                    ["Claude:Model"] = "claude-opus-5"
                })
                .Build();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddZoeInfrastructure(configuration);
            services.AddZoeAi();
            await using var provider = services.BuildServiceProvider();
            await provider.MigrateZoeDatabaseAsync();

            Assert.IsType<InMemorySecretStore>(provider.GetRequiredService<ISecretStore>());
            var claude = provider.GetRequiredService<ClaudeLlmClient>();
            Assert.Equal("claude-opus-5", claude.Model);

            if (claude.HasApiKey)
            {
                // ANTHROPIC_API_KEY is set on this machine; don't spend real tokens in a unit test.
                return;
            }

            var response = await provider.GetRequiredService<ILlmClient>().CompleteAsync(Request());

            Assert.IsType<RedactingLlmClient>(provider.GetRequiredService<ILlmClient>());
            Assert.True(response.IsFallback);
            var entry = Assert.Single(await provider.GetRequiredService<IOutboundLogRepository>().GetRecentAsync());
            Assert.True(entry.IsFallback);
        }
        finally
        {
            TestDatabase.Delete(databasePath);
        }
    }

    private static ClaudeLlmClient CreateClient(ISecretStore store, string? environmentKey, string? model = null) =>
        new(
            store,
            new RuleBasedLlmClient(),
            NullLogger<ClaudeLlmClient>.Instance,
            model,
            name => name == ClaudeLlmClient.ApiKeyEnvironmentVariable ? environmentKey : null);

    private sealed class ThrowingSecretStore : ISecretStore
    {
        public string? Get(string name) => throw new InvalidOperationException("Credential Manager is unavailable.");

        public void Set(string name, string value) => throw new InvalidOperationException();

        public void Delete(string name) => throw new InvalidOperationException();
    }
}

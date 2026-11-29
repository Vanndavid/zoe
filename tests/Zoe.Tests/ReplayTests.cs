using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Zoe.AI.Interfaces;
using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Replay;

namespace Zoe.Tests;

public class ReplayTests : IDisposable
{
    private static readonly DateOnly WeekFrom = new(2026, 6, 8);
    private static readonly DateOnly WeekTo = new(2026, 6, 14);
    private static readonly Guid StudyGoalId = Guid.Parse("10000000-0000-0000-0000-000000000002");

    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"zoe-replay-tests-{Guid.NewGuid():N}");

    public ReplayTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    private static string FixturePath =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "replay-week.json");

    [Fact]
    public async Task ReplayFixtureWeek_ProducesIdenticalOutputOnEveryRun()
    {
        var engine = new ReplayEngine();
        var options = new ReplayOptions
        {
            EventsPath = FixturePath,
            From = WeekFrom,
            To = WeekTo
        };

        var run1 = await engine.RunAsync(options);
        var run2 = await engine.RunAsync(options);

        var dir1 = Path.Combine(_tempRoot, "run1");
        var dir2 = Path.Combine(_tempRoot, "run2");
        await ReplayStorage.WriteAsync(dir1, run1);
        await ReplayStorage.WriteAsync(dir2, run2);

        Assert.Equal(7, run1.Days.Count);
        Assert.False(run1.CalledClaude);
        Assert.Equal("UTC", run1.TimeZone);

        // Every output file (7 day JSONs + summary.md) must be byte-for-byte identical.
        var files1 = Directory.GetFiles(dir1).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToList();
        var files2 = Directory.GetFiles(dir2).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToList();
        Assert.Equal(8, files1.Count);
        Assert.Equal(files1, files2);

        foreach (var fileName in files1)
        {
            var bytes1 = await File.ReadAllBytesAsync(Path.Combine(dir1, fileName!));
            var bytes2 = await File.ReadAllBytesAsync(Path.Combine(dir2, fileName!));
            Assert.Equal(bytes1, bytes2);
        }

        // Verify spans, categories, nudges, and prompts were actually built for the fixture week.
        var monday = run1.Days.Single(d => d.Date == WeekFrom);
        Assert.NotEmpty(monday.Spans);
        Assert.Contains(monday.Categories, c => c.Category == "Work" && c.Minutes > 100);
        Assert.Contains(monday.Categories, c => c.Category == "Distraction" && c.Minutes >= 40);
        Assert.Contains(monday.Categories, c => c.Category == "Unclassified" && Math.Abs(c.Minutes - 40) < 0.01);
        Assert.True(monday.IdleMinutes >= 40);

        Assert.NotEmpty(monday.Nudges);
        Assert.All(monday.Nudges, nudge =>
        {
            Assert.Contains("DriftFromCommitment", nudge.TriggeredRules);
            Assert.Null(nudge.Prompt.ResponseText);
            Assert.Contains("Ship Widget Compiler v2", nudge.Prompt.StablePrefix);
            Assert.Contains("Implement lexer token tests for Widget Compiler", nudge.Prompt.Prompt);
        });

        Assert.Equal("DailyReflection", monday.DailyReflectionPrompt.Job);
        Assert.Null(monday.DailyReflectionPrompt.ResponseText);
        Assert.Contains("Ship Widget Compiler v2", monday.DailyReflectionPrompt.StablePrefix);
        Assert.Contains("Implement lexer token tests for Widget Compiler", monday.DailyReflectionPrompt.Prompt);

        // Comparing two identical runs reports zero differences.
        var comparison = await ReplayComparer.CompareDirectoriesAsync(dir1, dir2);
        Assert.False(comparison.HasDifferences);
        Assert.Empty(comparison.CategoryDiffs);
        Assert.Equal(0, comparison.TotalNudgeDelta);
        Assert.Empty(comparison.PromptDiffs);
    }

    [Fact]
    public async Task Compare_DetectsChangedClassificationRule_ForCategoriesNudgesAndPrompts()
    {
        var engine = new ReplayEngine();

        var baseline = await engine.RunAsync(new ReplayOptions
        {
            EventsPath = FixturePath,
            From = WeekFrom,
            To = WeekTo
        });

        var baselineDir = Path.Combine(_tempRoot, "baseline");
        await ReplayStorage.WriteAsync(baselineDir, baseline);

        // Change 1: classify NebulaReader as Learning linked to the study goal.
        var learningRun = await engine.RunAsync(new ReplayOptions
        {
            EventsPath = FixturePath,
            From = WeekFrom,
            To = WeekTo,
            ConfigureDatabaseAsync = async (services, ct) =>
            {
                var ruleRepo = services.GetRequiredService<IClassificationRuleRepository>();
                await ruleRepo.AddAsync(new ClassificationRule
                {
                    Order = 0,
                    AppPattern = "NebulaReader",
                    Category = ActivityCategory.Learning,
                    GoalId = StudyGoalId,
                    Source = RuleSource.User,
                    CreatedAt = new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.Zero)
                }, ct);
            }
        });

        var learningDir = Path.Combine(_tempRoot, "learning-rule");
        await ReplayStorage.WriteAsync(learningDir, learningRun);

        var learningDiff = await ReplayComparer.CompareDirectoriesAsync(baselineDir, learningDir);
        Assert.True(learningDiff.HasDifferences);

        // NebulaReader was used for 35-50 minutes on Mon, Tue, Wed, Fri, and Sat.
        Assert.Contains(learningDiff.CategoryDiffs, d =>
            d.Date == new DateOnly(2026, 6, 8) && d.Category == "Learning" && Math.Abs(d.DeltaMinutes - 40) < 0.01);
        Assert.Contains(learningDiff.CategoryDiffs, d =>
            d.Date == new DateOnly(2026, 6, 8) && d.Category == "Unclassified" && Math.Abs(d.DeltaMinutes + 40) < 0.01);
        Assert.Contains(learningDiff.CategoryDiffs, d =>
            d.Date == new DateOnly(2026, 6, 10) && d.Category == "Learning" && Math.Abs(d.DeltaMinutes - 50) < 0.01);

        // Marking NebulaReader as aligned Learning removes the drift nudges during NebulaReader blocks.
        Assert.True(learningDiff.TotalNudgeDelta < 0);
        Assert.Contains(learningDiff.NudgeCountDiffs, d => d.Date == new DateOnly(2026, 6, 8) && d.Delta < 0);

        // Reflection and nudge prompts must reflect the updated Learning time and goal progress.
        Assert.Contains(learningDiff.PromptDiffs, p =>
            p.Date == new DateOnly(2026, 6, 8) && p.Kind == "DailyReflection" && p.ChangeKind == "Modified");
        Assert.Contains(learningDiff.PromptDiffs, p =>
            p.Date == new DateOnly(2026, 6, 8) && p.Kind == "Nudge");

        var report = ReplayComparer.FormatReport(learningDiff);
        Assert.Contains("Learning", report);
        Assert.Contains("Unclassified", report);
        Assert.Contains("DailyReflection", report);

        // Change 2: classify NebulaReader as Distraction -> shifts Unclassified to Distraction and escalates nudges.
        var distractionRun = await engine.RunAsync(new ReplayOptions
        {
            EventsPath = FixturePath,
            From = WeekFrom,
            To = WeekTo,
            ConfigureDatabaseAsync = async (services, ct) =>
            {
                var ruleRepo = services.GetRequiredService<IClassificationRuleRepository>();
                await ruleRepo.AddAsync(new ClassificationRule
                {
                    Order = 0,
                    AppPattern = "NebulaReader",
                    Category = ActivityCategory.Distraction,
                    Source = RuleSource.User,
                    CreatedAt = new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.Zero)
                }, ct);
            }
        });

        var distractionDir = Path.Combine(_tempRoot, "distraction-rule");
        await ReplayStorage.WriteAsync(distractionDir, distractionRun);

        var distractionDiff = await ReplayComparer.CompareDirectoriesAsync(baselineDir, distractionDir);
        Assert.True(distractionDiff.HasDifferences);
        Assert.Contains(distractionDiff.CategoryDiffs, d =>
            d.Date == new DateOnly(2026, 6, 8) && d.Category == "Distraction" && Math.Abs(d.DeltaMinutes - 40) < 0.01);
        Assert.Contains(distractionDiff.PromptDiffs, p => p.Date == new DateOnly(2026, 6, 8) && p.Kind == "Nudge");
    }

    [Fact]
    public void Compare_OnlyReportsCategoryDifferencesGreaterThanFiveMinutes()
    {
        var date = new DateOnly(2026, 6, 8);
        var prompt = new ReplayPrompt("DailyReflection", "Medium", "prefix", "prompt");

        var baseline = new ReplayResult(date, date, "UTC", false, [
            new ReplayDayResult(
                date,
                "UTC",
                100,
                0,
                [new ReplayCategoryTotal("Work", 60), new ReplayCategoryTotal("Learning", 40)],
                [],
                [],
                prompt)
        ]);

        var withinThreshold = new ReplayResult(date, date, "UTC", false, [
            new ReplayDayResult(
                date,
                "UTC",
                100,
                0,
                [new ReplayCategoryTotal("Work", 65), new ReplayCategoryTotal("Learning", 35)],
                [],
                [],
                prompt)
        ]);

        var overThreshold = new ReplayResult(date, date, "UTC", false, [
            new ReplayDayResult(
                date,
                "UTC",
                100,
                0,
                [new ReplayCategoryTotal("Work", 65.1), new ReplayCategoryTotal("Learning", 34.9)],
                [],
                [],
                prompt)
        ]);

        var diffWithin = ReplayComparer.Compare(baseline, withinThreshold);
        Assert.False(diffWithin.HasDifferences);
        Assert.Empty(diffWithin.CategoryDiffs);

        var diffOver = ReplayComparer.Compare(baseline, overThreshold);
        Assert.True(diffOver.HasDifferences);
        Assert.Equal(2, diffOver.CategoryDiffs.Count);
    }

    [Fact]
    public async Task Replay_CallsLlmOnlyWhenCallClaudeIsEnabled()
    {
        var engine = new ReplayEngine();
        var recordingClient = new RecordingLlmClient();

        var withoutClaude = await engine.RunAsync(new ReplayOptions
        {
            EventsPath = FixturePath,
            From = WeekFrom,
            To = WeekFrom,
            CallClaude = false,
            LlmClientOverride = recordingClient
        });

        Assert.Empty(recordingClient.Requests);
        Assert.False(withoutClaude.CalledClaude);
        Assert.Null(withoutClaude.Days[0].DailyReflectionPrompt.ResponseText);
        Assert.All(withoutClaude.Days[0].Nudges, n => Assert.Null(n.Prompt.ResponseText));

        var withClaude = await engine.RunAsync(new ReplayOptions
        {
            EventsPath = FixturePath,
            From = WeekFrom,
            To = WeekFrom,
            CallClaude = true,
            LlmClientOverride = recordingClient
        });

        Assert.True(withClaude.CalledClaude);
        Assert.Equal(withClaude.Days[0].Nudges.Count + 1, recordingClient.Requests.Count);
        Assert.Equal("stub-DailyReflection", withClaude.Days[0].DailyReflectionPrompt.ResponseText);
        Assert.All(withClaude.Days[0].Nudges, n => Assert.Equal("stub-Nudge", n.Prompt.ResponseText));
    }

    [Fact]
    public async Task ReplayCli_RunsEndToEndAndSupportsCompareAndValidation()
    {
        var out1 = Path.Combine(_tempRoot, "cli-run1");
        var out2 = Path.Combine(_tempRoot, "cli-run2");

        var stdout1 = new StringWriter();
        var stderr1 = new StringWriter();
        var exit1 = await ReplayCli.RunAsync(
            ["--events", FixturePath, "--from", "2026-06-08", "--to", "2026-06-10", "--out", out1],
            stdout1,
            stderr1);

        Assert.Equal(0, exit1);
        Assert.Equal(string.Empty, stderr1.ToString());
        Assert.Contains("Replayed 3 day(s)", stdout1.ToString());
        Assert.True(File.Exists(Path.Combine(out1, "day-2026-06-08.json")));
        Assert.True(File.Exists(Path.Combine(out1, "day-2026-06-09.json")));
        Assert.True(File.Exists(Path.Combine(out1, "day-2026-06-10.json")));
        Assert.True(File.Exists(Path.Combine(out1, "summary.md")));

        var stdout2 = new StringWriter();
        var stderr2 = new StringWriter();
        var exit2 = await ReplayCli.RunAsync(
            ["--events", FixturePath, "--from", "2026-06-08", "--to", "2026-06-10", "--out", out2, "--compare", out1],
            stdout2,
            stderr2);

        Assert.Equal(0, exit2);
        Assert.Contains("No differences detected.", stdout2.ToString());
        var summary2 = await File.ReadAllTextAsync(Path.Combine(out2, "summary.md"));
        Assert.Contains("## Comparison vs", summary2);
        Assert.Contains("No differences detected.", summary2);

        // Invalid arguments fail cleanly with usage.
        var badOut = new StringWriter();
        var badErr = new StringWriter();
        var badExit = await ReplayCli.RunAsync(["--from", "2026-06-10", "--to", "2026-06-08"], badOut, badErr);
        Assert.Equal(1, badExit);
        Assert.Contains("Usage:", badErr.ToString());

        // --help succeeds with usage.
        var helpOut = new StringWriter();
        var helpErr = new StringWriter();
        var helpExit = await ReplayCli.RunAsync(["--help"], helpOut, helpErr);
        Assert.Equal(0, helpExit);
        Assert.Contains("Usage:", helpOut.ToString());
    }

    [Fact]
    public async Task Replay_LoadsSimpleEventsJsonFormat()
    {
        var simplePath = Path.Combine(_tempRoot, "simple-export.json");
        var sessionId = Guid.Parse("70000000-0000-0000-0000-000000000001");
        var doc = new
        {
            timeZone = "UTC",
            goals = new[]
            {
                new { name = "Ship Docs", why = "Unblock onboarding", weeklyHoursTarget = 4.0, priority = 1 }
            },
            commitments = new[]
            {
                new { text = "Finish quickstart guide", localDate = "2026-06-08", status = "Open" }
            },
            Events = new object[]
            {
                new
                {
                    type = "MonitoringStarted",
                    timestamp = "2026-06-08T09:00:00Z",
                    sessionId,
                    payload = new Dictionary<string, string> { ["sessionId"] = sessionId.ToString() }
                },
                new
                {
                    type = "WindowChanged",
                    timestamp = "2026-06-08T09:00:00Z",
                    sessionId,
                    payload = new Dictionary<string, string> { ["application"] = "Code", ["windowTitle"] = "Quickstart.md" }
                },
                new
                {
                    type = "WindowChanged",
                    timestamp = "2026-06-08T10:00:00Z",
                    sessionId,
                    payload = new Dictionary<string, string> { ["application"] = "chrome", ["windowTitle"] = "YouTube - Funny Cats" }
                },
                new
                {
                    type = "MonitoringStopped",
                    timestamp = "2026-06-08T10:30:00Z",
                    sessionId,
                    payload = new Dictionary<string, string> { ["sessionId"] = sessionId.ToString() }
                }
            }
        };

        await File.WriteAllTextAsync(simplePath, JsonSerializer.Serialize(doc));

        var result = await new ReplayEngine().RunAsync(new ReplayOptions
        {
            EventsPath = simplePath,
            From = new DateOnly(2026, 6, 8),
            To = new DateOnly(2026, 6, 8)
        });

        var day = Assert.Single(result.Days);
        Assert.Contains(day.Categories, c => c.Category == "Work" && Math.Abs(c.Minutes - 60) < 0.01);
        Assert.Contains(day.Categories, c => c.Category == "Distraction" && Math.Abs(c.Minutes - 30) < 0.01);
        Assert.NotEmpty(day.Nudges);
        Assert.Contains("Finish quickstart guide", day.DailyReflectionPrompt.Prompt);
    }

    [Fact]
    public async Task Replay_HandlesDstSpringForwardDayCleanly()
    {
        var dstZone = LocalDayTests.CreateDstZone();
        var springForwardDay = new DateOnly(2026, 3, 8);
        var sessionId = Guid.Parse("70000000-0000-0000-0000-000000000002");

        var startWork = LocalDay.At(springForwardDay, new TimeOnly(9, 0), dstZone);
        var endWork = LocalDay.At(springForwardDay, new TimeOnly(11, 0), dstZone);

        var simplePath = Path.Combine(_tempRoot, "dst-export.json");
        var doc = new
        {
            Events = new object[]
            {
                new
                {
                    type = "MonitoringStarted",
                    timestamp = startWork.ToString("O", CultureInfo.InvariantCulture),
                    sessionId,
                    payload = new Dictionary<string, string> { ["sessionId"] = sessionId.ToString() }
                },
                new
                {
                    type = "WindowChanged",
                    timestamp = startWork.ToString("O", CultureInfo.InvariantCulture),
                    sessionId,
                    payload = new Dictionary<string, string> { ["application"] = "Code", ["windowTitle"] = "DstTest.cs" }
                },
                new
                {
                    type = "MonitoringStopped",
                    timestamp = endWork.ToString("O", CultureInfo.InvariantCulture),
                    sessionId,
                    payload = new Dictionary<string, string> { ["sessionId"] = sessionId.ToString() }
                }
            }
        };

        await File.WriteAllTextAsync(simplePath, JsonSerializer.Serialize(doc));

        var result = await new ReplayEngine().RunAsync(new ReplayOptions
        {
            EventsPath = simplePath,
            From = springForwardDay,
            To = springForwardDay,
            TimeZone = dstZone
        });

        var day = Assert.Single(result.Days);
        Assert.Equal(dstZone.Id, day.TimeZone);
        Assert.Equal(120, day.ActiveMinutes);
        Assert.Contains(day.Categories, c => c.Category == "Work" && Math.Abs(c.Minutes - 120) < 0.01);
    }

    private sealed class RecordingLlmClient : ILlmClient
    {
        public List<LlmRequest> Requests { get; } = [];

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(new LlmResponse($"stub-{request.Job}", Usage: null, IsFallback: false));
        }
    }
}

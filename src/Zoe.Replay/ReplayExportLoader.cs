using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure.Services;

namespace Zoe.Replay;

/// <summary>
/// Loads exported activity data into a temporary replay database. Supports both the full
/// <see cref="DataExportService"/> JSON / encrypted format and a lightweight JSON document
/// containing an <c>Events</c> array.
/// </summary>
internal static class ReplayExportLoader
{
    public static async Task<TimeZoneInfo?> TryReadTimeZoneAsync(
        string filePath,
        string? password,
        CancellationToken ct)
    {
        var contents = await File.ReadAllBytesAsync(filePath, ct);
        var json = DataExportService.IsEncrypted(contents)
            ? DataExportService.Decrypt(
                contents,
                password ?? throw new InvalidOperationException("This export is encrypted. Provide --password to replay it."))
            : contents;

        var document = JsonNode.Parse(json) as JsonObject;
        var tzId = GetPropertyCaseInsensitive(document, "timeZone")?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(tzId))
        {
            return null;
        }

        return ResolveTimeZone(tzId);
    }

    public static TimeZoneInfo ResolveTimeZone(string id)
    {
        if (string.Equals(id, "UTC", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(id, "Etc/UTC", StringComparison.OrdinalIgnoreCase))
        {
            return TimeZoneInfo.Utc;
        }

        return TimeZoneInfo.FindSystemTimeZoneById(id);
    }

    public static async Task ImportAsync(
        IServiceProvider serviceProvider,
        string filePath,
        string? password,
        CancellationToken ct)
    {
        var contents = await File.ReadAllBytesAsync(filePath, ct);
        if (DataExportService.IsEncrypted(contents))
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var exportService = scope.ServiceProvider.GetRequiredService<IDataExportService>();
            await exportService.ImportAsync(filePath, password, ct);
            return;
        }

        JsonObject document;
        try
        {
            document = JsonNode.Parse(contents)?.AsObject()
                ?? throw new InvalidDataException("Export file must be a JSON object.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or InvalidDataException)
        {
            throw new InvalidDataException($"Could not parse export file '{filePath}'.", ex);
        }

        if (document["format"]?.GetValue<string>() == DataExportService.FormatName &&
            document["tables"] is JsonObject)
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            var exportService = scope.ServiceProvider.GetRequiredService<IDataExportService>();
            await exportService.ImportAsync(filePath, password, ct);
            return;
        }

        if (GetPropertyCaseInsensitive(document, "events") is JsonArray eventsArray)
        {
            await ImportSimpleExportAsync(serviceProvider, document, eventsArray, ct);
            return;
        }

        throw new InvalidDataException(
            $"Export file '{filePath}' is neither a '{DataExportService.FormatName}' export nor a JSON document with an 'Events' array.");
    }

    private static async Task ImportSimpleExportAsync(
        IServiceProvider serviceProvider,
        JsonObject document,
        JsonArray eventsArray,
        CancellationToken ct)
    {
        await using var scope = serviceProvider.CreateAsyncScope();
        var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
        var goalRepository = scope.ServiceProvider.GetRequiredService<IGoalRepository>();
        var commitmentRepository = scope.ServiceProvider.GetRequiredService<ICommitmentRepository>();
        var ruleRepository = scope.ServiceProvider.GetRequiredService<IClassificationRuleRepository>();
        var settingsRepository = scope.ServiceProvider.GetRequiredService<ISettingsRepository>();
        var clock = scope.ServiceProvider.GetRequiredService<TimeProvider>();

        foreach (var node in eventsArray)
        {
            if (node is not JsonObject obj)
            {
                continue;
            }

            var typeRaw = GetPropertyCaseInsensitive(obj, "type")?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(typeRaw) || !Enum.TryParse<EventType>(typeRaw, ignoreCase: true, out var eventType))
            {
                throw new InvalidDataException($"Unknown event type '{typeRaw}' in export.");
            }

            var timestampRaw = GetPropertyCaseInsensitive(obj, "timestamp")?.GetValue<string>()
                ?? throw new InvalidDataException("Event is missing a 'timestamp' field.");
            var timestamp = DateTimeOffset.Parse(timestampRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
            var source = GetPropertyCaseInsensitive(obj, "source")?.GetValue<string>() ?? "ReplayExport";
            var sessionId = TryParseGuid(GetPropertyCaseInsensitive(obj, "sessionId")?.GetValue<string>());
            var correlationId = TryParseGuid(GetPropertyCaseInsensitive(obj, "correlationId")?.GetValue<string>());
            var eventId = TryParseGuid(GetPropertyCaseInsensitive(obj, "eventId")?.GetValue<string>()) ?? Guid.NewGuid();
            var confidence = GetPropertyCaseInsensitive(obj, "confidence")?.GetValue<double>() ?? 1.0;

            var payloadDict = ReadStringDictionary(GetPropertyCaseInsensitive(obj, "payload"));
            var metadataDict = ReadStringDictionary(GetPropertyCaseInsensitive(obj, "metadata"));

            var activityEvent = new ActivityEvent
            {
                EventId = eventId,
                Timestamp = timestamp,
                Source = source,
                Type = eventType,
                Payload = EventPayload.FromDictionary(payloadDict),
                Confidence = confidence,
                SessionId = sessionId,
                CorrelationId = correlationId,
                Metadata = EventMetadata.FromDictionary(metadataDict)
            };

            await eventStore.AppendAsync(activityEvent, ct);
        }

        if (GetPropertyCaseInsensitive(document, "goals") is JsonArray goalsArray)
        {
            foreach (var node in goalsArray)
            {
                if (node is not JsonObject obj)
                {
                    continue;
                }

                var goal = new Goal
                {
                    Id = TryParseGuid(GetPropertyCaseInsensitive(obj, "id")?.GetValue<string>()) ?? Guid.NewGuid(),
                    Name = GetPropertyCaseInsensitive(obj, "name")?.GetValue<string>() ?? string.Empty,
                    Description = GetPropertyCaseInsensitive(obj, "description")?.GetValue<string>() ?? string.Empty,
                    Why = GetPropertyCaseInsensitive(obj, "why")?.GetValue<string>() ?? string.Empty,
                    LifeArea = ParseEnum(GetPropertyCaseInsensitive(obj, "lifeArea")?.GetValue<string>(), LifeArea.Other),
                    Horizon = ParseEnum(GetPropertyCaseInsensitive(obj, "horizon")?.GetValue<string>(), GoalHorizon.Quarter),
                    WeeklyHoursTarget = GetPropertyCaseInsensitive(obj, "weeklyHoursTarget")?.GetValue<double?>(),
                    Priority = GetPropertyCaseInsensitive(obj, "priority")?.GetValue<int>() ?? 1,
                    IsActive = GetPropertyCaseInsensitive(obj, "isActive")?.GetValue<bool>() ?? true,
                    CreatedAt = TryParseDateTimeOffset(GetPropertyCaseInsensitive(obj, "createdAt")?.GetValue<string>()) ?? clock.GetUtcNow()
                };

                await goalRepository.AddAsync(goal, ct);
            }
        }

        if (GetPropertyCaseInsensitive(document, "commitments") is JsonArray commitmentsArray)
        {
            foreach (var node in commitmentsArray)
            {
                if (node is not JsonObject obj)
                {
                    continue;
                }

                var localDateRaw = GetPropertyCaseInsensitive(obj, "localDate")?.GetValue<string>()
                    ?? throw new InvalidDataException("Commitment is missing 'localDate'.");
                var localDate = DateOnly.Parse(localDateRaw, CultureInfo.InvariantCulture);
                var dueAt = TryParseDateTimeOffset(GetPropertyCaseInsensitive(obj, "dueAt")?.GetValue<string>())
                    ?? new DateTimeOffset(localDate.ToDateTime(new TimeOnly(17, 0)), TimeSpan.Zero);

                var commitment = new Commitment
                {
                    Id = TryParseGuid(GetPropertyCaseInsensitive(obj, "id")?.GetValue<string>()) ?? Guid.NewGuid(),
                    Text = GetPropertyCaseInsensitive(obj, "text")?.GetValue<string>() ?? string.Empty,
                    LocalDate = localDate,
                    DueAt = dueAt,
                    Source = ParseEnum(GetPropertyCaseInsensitive(obj, "source")?.GetValue<string>(), CommitmentSource.Manual),
                    GoalId = TryParseGuid(GetPropertyCaseInsensitive(obj, "goalId")?.GetValue<string>()),
                    TargetMinutes = GetPropertyCaseInsensitive(obj, "targetMinutes")?.GetValue<int?>(),
                    Verification = ParseEnum(GetPropertyCaseInsensitive(obj, "verification")?.GetValue<string>(), VerificationMode.SelfReport),
                    IfThenPlan = GetPropertyCaseInsensitive(obj, "ifThenPlan")?.GetValue<string>(),
                    Status = ParseEnum(GetPropertyCaseInsensitive(obj, "status")?.GetValue<string>(), CommitmentStatus.Open),
                    CreatedAt = TryParseDateTimeOffset(GetPropertyCaseInsensitive(obj, "createdAt")?.GetValue<string>()) ?? clock.GetUtcNow(),
                    OutcomeAt = TryParseDateTimeOffset(GetPropertyCaseInsensitive(obj, "outcomeAt")?.GetValue<string>()),
                    OutcomeReason = GetPropertyCaseInsensitive(obj, "outcomeReason")?.GetValue<string>()
                };

                await commitmentRepository.AddAsync(commitment, ct);
            }
        }

        if (GetPropertyCaseInsensitive(document, "classificationRules") is JsonArray rulesArray && rulesArray.Count > 0)
        {
            var order = 0;
            foreach (var node in rulesArray)
            {
                if (node is not JsonObject obj)
                {
                    continue;
                }

                var rule = new ClassificationRule
                {
                    Id = TryParseGuid(GetPropertyCaseInsensitive(obj, "id")?.GetValue<string>()) ?? Guid.NewGuid(),
                    Order = GetPropertyCaseInsensitive(obj, "order")?.GetValue<int>() ?? order,
                    AppPattern = GetPropertyCaseInsensitive(obj, "appPattern")?.GetValue<string>(),
                    TitlePattern = GetPropertyCaseInsensitive(obj, "titlePattern")?.GetValue<string>(),
                    Category = ParseEnum(GetPropertyCaseInsensitive(obj, "category")?.GetValue<string>(), ActivityCategory.Unclassified),
                    GoalId = TryParseGuid(GetPropertyCaseInsensitive(obj, "goalId")?.GetValue<string>()),
                    Source = ParseEnum(GetPropertyCaseInsensitive(obj, "source")?.GetValue<string>(), RuleSource.User),
                    CreatedAt = TryParseDateTimeOffset(GetPropertyCaseInsensitive(obj, "createdAt")?.GetValue<string>()) ?? clock.GetUtcNow()
                };

                await ruleRepository.AddAsync(rule, ct);
                order++;
            }
        }

        if (GetPropertyCaseInsensitive(document, "userSettings") is JsonObject settingsObj ||
            GetPropertyCaseInsensitive(document, "settings") is JsonObject settingsObjAlt && (settingsObj = settingsObjAlt) is not null)
        {
            var defaults = new UserSettings();
            var settings = new UserSettings
            {
                Id = TryParseGuid(GetPropertyCaseInsensitive(settingsObj, "id")?.GetValue<string>()) ?? defaults.Id,
                MonitoringEnabled = GetPropertyCaseInsensitive(settingsObj, "monitoringEnabled")?.GetValue<bool>() ?? defaults.MonitoringEnabled,
                WorkDayStart = TryParseTimeOnly(GetPropertyCaseInsensitive(settingsObj, "workDayStart")?.GetValue<string>()) ?? defaults.WorkDayStart,
                WorkDayEnd = TryParseTimeOnly(GetPropertyCaseInsensitive(settingsObj, "workDayEnd")?.GetValue<string>()) ?? defaults.WorkDayEnd,
                LifeProfile = GetPropertyCaseInsensitive(settingsObj, "lifeProfile")?.GetValue<string>() ?? defaults.LifeProfile,
                InterventionCooldownMinutes = GetPropertyCaseInsensitive(settingsObj, "interventionCooldownMinutes")?.GetValue<int>() ?? defaults.InterventionCooldownMinutes,
                MaxInterventionsPerHour = GetPropertyCaseInsensitive(settingsObj, "maxInterventionsPerHour")?.GetValue<int>() ?? defaults.MaxInterventionsPerHour,
                QuietHoursStart = TryParseTimeOnly(GetPropertyCaseInsensitive(settingsObj, "quietHoursStart")?.GetValue<string>()),
                QuietHoursEnd = TryParseTimeOnly(GetPropertyCaseInsensitive(settingsObj, "quietHoursEnd")?.GetValue<string>()),
                CoachTone = ParseEnum(GetPropertyCaseInsensitive(settingsObj, "coachTone")?.GetValue<string>(), defaults.CoachTone),
                UpdatedAt = clock.GetUtcNow()
            };

            await settingsRepository.SaveAsync(settings, ct);
        }
    }

    private static JsonNode? GetPropertyCaseInsensitive(JsonObject? obj, string name)
    {
        if (obj is null)
        {
            return null;
        }

        if (obj.TryGetPropertyValue(name, out var exact))
        {
            return exact;
        }

        foreach (var pair in obj)
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private static Dictionary<string, string> ReadStringDictionary(JsonNode? node)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node is not JsonObject obj)
        {
            return result;
        }

        foreach (var (key, value) in obj)
        {
            if (value is not null)
            {
                result[key] = value.ToString();
            }
        }

        return result;
    }

    private static Guid? TryParseGuid(string? value) =>
        Guid.TryParse(value, out var parsed) ? parsed : null;

    private static DateTimeOffset? TryParseDateTimeOffset(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed
            : null;

    private static TimeOnly? TryParseTimeOnly(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        TimeOnly.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : null;

    private static TEnum ParseEnum<TEnum>(string? value, TEnum fallback) where TEnum : struct, Enum =>
        !string.IsNullOrWhiteSpace(value) && Enum.TryParse<TEnum>(value, ignoreCase: true, out var parsed)
            ? parsed
            : fallback;
}

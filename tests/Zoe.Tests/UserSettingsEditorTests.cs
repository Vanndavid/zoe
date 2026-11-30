using System.Reflection;
using Microsoft.Extensions.Time.Testing;
using Zoe.Application.Services;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Tests;

public class UserSettingsEditorTests
{
    private static UserSettings CreatePopulatedSettings() => new()
    {
        Id = Guid.Parse("11111111-2222-3333-4444-555555555555"),
        MonitoringEnabled = false,
        AutoStartWithWindows = false,
        WorkDayStart = new TimeOnly(7, 15),
        WorkDayEnd = new TimeOnly(19, 45),
        LifeProfile = "Focus on deep engineering work",
        InterventionCooldownMinutes = 42,
        CheckInsEnabled = false,
        MorningCheckInTime = new TimeOnly(8, 15),
        EveningCheckInTime = new TimeOnly(19, 30),
        CheckInDays = CheckInDays.Monday | CheckInDays.Wednesday | CheckInDays.Friday,
        WeeklyReviewEnabled = false,
        WeeklyReviewDay = DayOfWeek.Friday,
        WeeklyReviewTime = new TimeOnly(16, 30),
        MonthlyReviewEnabled = false,
        QuarterlyReviewEnabled = false,
        MaxInterventionsPerHour = 7,
        QuietHoursStart = new TimeOnly(21, 30),
        QuietHoursEnd = new TimeOnly(6, 30),
        RawEventRetentionDays = 90,
        CompactedThrough = new DateOnly(2026, 1, 31),
        LastVacuumAt = new DateTimeOffset(2026, 4, 1, 3, 0, 0, TimeSpan.Zero),
        MonthlyBudgetUsd = 25m,
        CoachTone = CoachTone.Blunt,
        NudgeBaselineRate = 0.55,
        NudgeBaselineWeek = new DateOnly(2026, 4, 6),
        NudgeThresholdOffset = 10,
        UpdatedAt = new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero)
    };

    [Fact]
    public void Apply_WithNoEdits_PreservesEveryPropertyOfUserSettings()
    {
        var current = CreatePopulatedSettings();

        var updated = UserSettingsEditor.Apply(current, new SettingsEdits());

        AssertAllPropertiesMatchExcept(current, updated);
    }

    [Fact]
    public void Apply_SingleFieldEdits_PreserveEveryOtherProperty()
    {
        var current = CreatePopulatedSettings();

        var cases = new (string EditedProperty, SettingsEdits Edits, object? ExpectedValue)[]
        {
            (nameof(UserSettings.MonitoringEnabled), new SettingsEdits { MonitoringEnabled = true }, true),
            (nameof(UserSettings.AutoStartWithWindows), new SettingsEdits { AutoStartWithWindows = true }, true),
            (nameof(UserSettings.WorkDayStart), new SettingsEdits { WorkDayStart = new TimeOnly(8, 0) }, new TimeOnly(8, 0)),
            (nameof(UserSettings.WorkDayEnd), new SettingsEdits { WorkDayEnd = new TimeOnly(18, 0) }, new TimeOnly(18, 0)),
            (nameof(UserSettings.LifeProfile), new SettingsEdits { LifeProfile = "Updated profile" }, "Updated profile"),
            (nameof(UserSettings.InterventionCooldownMinutes), new SettingsEdits { InterventionCooldownMinutes = 30 }, 30),
            (nameof(UserSettings.CheckInsEnabled), new SettingsEdits { CheckInsEnabled = true }, true),
            (nameof(UserSettings.MorningCheckInTime), new SettingsEdits { MorningCheckInTime = new TimeOnly(9, 15) }, new TimeOnly(9, 15)),
            (nameof(UserSettings.EveningCheckInTime), new SettingsEdits { EveningCheckInTime = new TimeOnly(18, 45) }, new TimeOnly(18, 45)),
            (nameof(UserSettings.CheckInDays), new SettingsEdits { CheckInDays = CheckInDays.Everyday }, CheckInDays.Everyday),
            (nameof(UserSettings.WeeklyReviewEnabled), new SettingsEdits { WeeklyReviewEnabled = true }, true),
            (nameof(UserSettings.WeeklyReviewDay), new SettingsEdits { WeeklyReviewDay = DayOfWeek.Saturday }, DayOfWeek.Saturday),
            (nameof(UserSettings.WeeklyReviewTime), new SettingsEdits { WeeklyReviewTime = new TimeOnly(18, 0) }, new TimeOnly(18, 0)),
            (nameof(UserSettings.MonthlyReviewEnabled), new SettingsEdits { MonthlyReviewEnabled = true }, true),
            (nameof(UserSettings.QuarterlyReviewEnabled), new SettingsEdits { QuarterlyReviewEnabled = true }, true),
            (nameof(UserSettings.MaxInterventionsPerHour), new SettingsEdits { MaxInterventionsPerHour = 4 }, 4),
            (nameof(UserSettings.QuietHoursStart), new SettingsEdits { QuietHoursStart = new TimeOnly(22, 0) }, new TimeOnly(22, 0)),
            (nameof(UserSettings.QuietHoursEnd), new SettingsEdits { QuietHoursEnd = new TimeOnly(7, 0) }, new TimeOnly(7, 0)),
            (nameof(UserSettings.RawEventRetentionDays), new SettingsEdits { RawEventRetentionDays = 0 }, 0),
            (nameof(UserSettings.CompactedThrough), new SettingsEdits { CompactedThrough = new DateOnly(2026, 2, 28) }, new DateOnly(2026, 2, 28)),
            (nameof(UserSettings.LastVacuumAt), new SettingsEdits { LastVacuumAt = new DateTimeOffset(2026, 5, 1, 3, 0, 0, TimeSpan.Zero) }, new DateTimeOffset(2026, 5, 1, 3, 0, 0, TimeSpan.Zero)),
            (nameof(UserSettings.MonthlyBudgetUsd), new SettingsEdits { MonthlyBudgetUsd = 40m }, 40m),
            (nameof(UserSettings.CoachTone), new SettingsEdits { CoachTone = CoachTone.Gentle }, CoachTone.Gentle),
            (nameof(UserSettings.NudgeBaselineRate), new SettingsEdits { NudgeBaselineRate = 0.72 }, 0.72),
            (nameof(UserSettings.NudgeBaselineWeek), new SettingsEdits { NudgeBaselineWeek = new DateOnly(2026, 5, 4) }, new DateOnly(2026, 5, 4)),
            (nameof(UserSettings.NudgeThresholdOffset), new SettingsEdits { NudgeThresholdOffset = 20 }, 20),
            (nameof(UserSettings.UpdatedAt), new SettingsEdits { UpdatedAt = new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.Zero) }, new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.Zero))
        };

        var allEditableProperties = typeof(UserSettings)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.Name != nameof(UserSettings.Id))
            .Select(p => p.Name)
            .OrderBy(n => n)
            .ToArray();

        // Guard against future UserSettings fields being missed in this test and in Apply().
        Assert.Equal(allEditableProperties, cases.Select(c => c.EditedProperty).OrderBy(n => n).ToArray());

        foreach (var (editedProperty, edits, expectedValue) in cases)
        {
            var updated = UserSettingsEditor.Apply(current, edits);

            var actualEditedValue = typeof(UserSettings).GetProperty(editedProperty)!.GetValue(updated);
            Assert.Equal(expectedValue, actualEditedValue);
            AssertAllPropertiesMatchExcept(current, updated, editedProperty);
        }
    }

    [Fact]
    public void Apply_ClearQuietHours_ClearsOnlyQuietHoursAndPreservesAllOtherFields()
    {
        var current = CreatePopulatedSettings();

        var updated = UserSettingsEditor.Apply(current, new SettingsEdits { ClearQuietHours = true });

        Assert.Null(updated.QuietHoursStart);
        Assert.Null(updated.QuietHoursEnd);
        AssertAllPropertiesMatchExcept(
            current,
            updated,
            nameof(UserSettings.QuietHoursStart),
            nameof(UserSettings.QuietHoursEnd));
    }

    [Fact]
    public void Apply_WithTimeProvider_UpdatesUpdatedAtFromClockAndPreservesOtherFields()
    {
        var current = CreatePopulatedSettings();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 7, 10, 14, 30, 0, TimeSpan.Zero));

        var updated = UserSettingsEditor.Apply(current, new SettingsEdits { MaxInterventionsPerHour = 5 }, clock);

        Assert.Equal(5, updated.MaxInterventionsPerHour);
        Assert.Equal(clock.GetUtcNow(), updated.UpdatedAt);
        AssertAllPropertiesMatchExcept(
            current,
            updated,
            nameof(UserSettings.MaxInterventionsPerHour),
            nameof(UserSettings.UpdatedAt));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(15)]
    [InlineData(240)]
    public void Apply_ValidCooldownBounds_Succeeds(int cooldownMinutes)
    {
        var updated = UserSettingsEditor.Apply(
            new UserSettings(),
            new SettingsEdits { InterventionCooldownMinutes = cooldownMinutes });

        Assert.Equal(cooldownMinutes, updated.InterventionCooldownMinutes);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(241)]
    public void Apply_InvalidCooldownBounds_ThrowsArgumentOutOfRangeException(int cooldownMinutes)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            UserSettingsEditor.Apply(
                new UserSettings(),
                new SettingsEdits { InterventionCooldownMinutes = cooldownMinutes }));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(10)]
    public void Apply_ValidMaxInterventionsPerHourBounds_Succeeds(int maxPerHour)
    {
        var updated = UserSettingsEditor.Apply(
            new UserSettings(),
            new SettingsEdits { MaxInterventionsPerHour = maxPerHour });

        Assert.Equal(maxPerHour, updated.MaxInterventionsPerHour);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(11)]
    public void Apply_InvalidMaxInterventionsPerHourBounds_ThrowsArgumentOutOfRangeException(int maxPerHour)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            UserSettingsEditor.Apply(
                new UserSettings(),
                new SettingsEdits { MaxInterventionsPerHour = maxPerHour }));
    }

    [Fact]
    public void Apply_QuietHoursValidation_RejectsHalfSetEqualOrContradictoryClear()
    {
        var defaults = new UserSettings();

        Assert.Throws<ArgumentException>(() =>
            UserSettingsEditor.Apply(defaults, new SettingsEdits { QuietHoursStart = new TimeOnly(22, 0) }));

        Assert.Throws<ArgumentException>(() =>
            UserSettingsEditor.Apply(defaults, new SettingsEdits { QuietHoursEnd = new TimeOnly(7, 0) }));

        Assert.Throws<ArgumentException>(() =>
            UserSettingsEditor.Apply(defaults, new SettingsEdits
            {
                QuietHoursStart = new TimeOnly(12, 0),
                QuietHoursEnd = new TimeOnly(12, 0)
            }));

        Assert.Throws<ArgumentException>(() =>
            UserSettingsEditor.Apply(defaults, new SettingsEdits
            {
                ClearQuietHours = true,
                QuietHoursStart = new TimeOnly(22, 0),
                QuietHoursEnd = new TimeOnly(7, 0)
            }));
    }

    [Fact]
    public void Apply_EqualWorkDayStartAndEnd_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() =>
            UserSettingsEditor.Apply(new UserSettings(), new SettingsEdits
            {
                WorkDayStart = new TimeOnly(9, 0),
                WorkDayEnd = new TimeOnly(9, 0)
            }));
    }

    [Fact]
    public void TryBuildEdits_ValidInputWithQuietHours_ParsesAllFields()
    {
        var input = new SettingsFormInput(
            MonitoringEnabled: true,
            AutoStartWithWindows: false,
            LifeProfile: "Ship cleanly",
            WorkDayStart: "08:30",
            WorkDayEnd: "17:45",
            InterventionCooldownMinutes: "20",
            MaxInterventionsPerHour: "5",
            QuietHoursStart: "22:00",
            QuietHoursEnd: "07:00");

        var ok = UserSettingsEditor.TryBuildEdits(input, out var edits, out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.NotNull(edits);
        Assert.Equal(new TimeOnly(8, 30), edits.WorkDayStart);
        Assert.Equal(new TimeOnly(17, 45), edits.WorkDayEnd);
        Assert.Equal(20, edits.InterventionCooldownMinutes);
        Assert.Equal(5, edits.MaxInterventionsPerHour);
        Assert.Equal(new TimeOnly(22, 0), edits.QuietHoursStart);
        Assert.Equal(new TimeOnly(7, 0), edits.QuietHoursEnd);
        Assert.False(edits.ClearQuietHours);
    }

    [Fact]
    public void TryBuildEdits_BlankQuietHours_SetsClearQuietHours()
    {
        var input = new SettingsFormInput(
            MonitoringEnabled: true,
            AutoStartWithWindows: true,
            LifeProfile: "",
            WorkDayStart: "09:00",
            WorkDayEnd: "17:00",
            InterventionCooldownMinutes: "15",
            MaxInterventionsPerHour: "3",
            QuietHoursStart: "   ",
            QuietHoursEnd: "");

        var ok = UserSettingsEditor.TryBuildEdits(input, out var edits, out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.NotNull(edits);
        Assert.True(edits.ClearQuietHours);
        Assert.Null(edits.QuietHoursStart);
        Assert.Null(edits.QuietHoursEnd);
    }

    [Theory]
    [InlineData("9:00", "17:00", "15", "3", "", "")]
    [InlineData("09:00", "25:00", "15", "3", "", "")]
    [InlineData("09:00", "09:00", "15", "3", "", "")]
    [InlineData("09:00", "17:00", "4", "3", "", "")]
    [InlineData("09:00", "17:00", "241", "3", "", "")]
    [InlineData("09:00", "17:00", "abc", "3", "", "")]
    [InlineData("09:00", "17:00", "15", "0", "", "")]
    [InlineData("09:00", "17:00", "15", "11", "", "")]
    [InlineData("09:00", "17:00", "15", "3", "22:00", "")]
    [InlineData("09:00", "17:00", "15", "3", "", "07:00")]
    [InlineData("09:00", "17:00", "15", "3", "22:00", "22:00")]
    [InlineData("09:00", "17:00", "15", "3", "bad", "07:00")]
    public void TryBuildEdits_InvalidInputs_ReturnFalseWithError(
        string workStart,
        string workEnd,
        string cooldown,
        string maxPerHour,
        string quietStart,
        string quietEnd)
    {
        var input = new SettingsFormInput(
            true,
            true,
            string.Empty,
            workStart,
            workEnd,
            cooldown,
            maxPerHour,
            quietStart,
            quietEnd);

        var ok = UserSettingsEditor.TryBuildEdits(input, out var edits, out var error);

        Assert.False(ok);
        Assert.Null(edits);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    [InlineData(12.5)]
    [InlineData(1000)]
    public void Apply_ValidMonthlyBudgetBounds_Succeeds(decimal budget)
    {
        var updated = UserSettingsEditor.Apply(
            new UserSettings(),
            new SettingsEdits { MonthlyBudgetUsd = budget });

        Assert.Equal(budget, updated.MonthlyBudgetUsd);
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(-10)]
    [InlineData(1000.01)]
    public void Apply_InvalidMonthlyBudgetBounds_ThrowsArgumentOutOfRangeException(decimal budget)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            UserSettingsEditor.Apply(
                new UserSettings(),
                new SettingsEdits { MonthlyBudgetUsd = budget }));
    }

    [Theory]
    [InlineData("25", 25)]
    [InlineData("$12.50", 12.50)]
    [InlineData("0", 0)]
    public void TryBuildEdits_ValidMonthlyBudget_ParsesBudget(string budgetText, decimal expected)
    {
        var input = new SettingsFormInput(
            true, true, string.Empty, "09:00", "17:00", "15", "3", "", "", "", budgetText);

        var ok = UserSettingsEditor.TryBuildEdits(input, out var edits, out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.NotNull(edits);
        Assert.Equal(expected, edits.MonthlyBudgetUsd);
    }

    [Theory]
    [InlineData("-5")]
    [InlineData("1001")]
    [InlineData("abc")]
    public void TryBuildEdits_InvalidMonthlyBudget_ReturnsFalseWithError(string budgetText)
    {
        var input = new SettingsFormInput(
            true, true, string.Empty, "09:00", "17:00", "15", "3", "", "", "", budgetText);

        var ok = UserSettingsEditor.TryBuildEdits(input, out var edits, out var error);

        Assert.False(ok);
        Assert.Null(edits);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void NewSettings_DefaultCoachToneIsStraight()
    {
        Assert.Equal(CoachTone.Straight, new UserSettings().CoachTone);
    }

    [Fact]
    public void Apply_InvalidCoachTone_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            UserSettingsEditor.Apply(new UserSettings(), new SettingsEdits { CoachTone = (CoachTone)999 }));
    }

    [Fact]
    public void NewSettings_DefaultWeeklyReviewSettingsMatchSpec()
    {
        var defaults = new UserSettings();
        Assert.True(defaults.WeeklyReviewEnabled);
        Assert.Equal(DayOfWeek.Sunday, defaults.WeeklyReviewDay);
        Assert.Equal(new TimeOnly(17, 0), defaults.WeeklyReviewTime);
    }

    [Fact]
    public void Apply_InvalidWeeklyReviewDay_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            UserSettingsEditor.Apply(new UserSettings(), new SettingsEdits { WeeklyReviewDay = (DayOfWeek)99 }));
    }

    [Fact]
    public void TryBuildEdits_WeeklyReviewFields_ValidatesAndParses()
    {
        var validInput = new SettingsFormInput(
            true, true, string.Empty, "09:00", "17:00", "15", "3", "", "",
            WeeklyReviewEnabled: false,
            WeeklyReviewDay: DayOfWeek.Saturday,
            WeeklyReviewTime: "16:45");

        var ok = UserSettingsEditor.TryBuildEdits(validInput, out var edits, out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.NotNull(edits);
        Assert.False(edits.WeeklyReviewEnabled);
        Assert.Equal(DayOfWeek.Saturday, edits.WeeklyReviewDay);
        Assert.Equal(new TimeOnly(16, 45), edits.WeeklyReviewTime);

        var badTimeInput = validInput with { WeeklyReviewTime = "25:00" };
        Assert.False(UserSettingsEditor.TryBuildEdits(badTimeInput, out _, out var timeError));
        Assert.False(string.IsNullOrWhiteSpace(timeError));
    }

    private static void AssertAllPropertiesMatchExcept(
        UserSettings expected,
        UserSettings actual,
        params string[] excludedProperties)
    {
        var excluded = new HashSet<string>(excludedProperties, StringComparer.Ordinal);
        foreach (var property in typeof(UserSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (excluded.Contains(property.Name))
            {
                continue;
            }

            Assert.Equal(property.GetValue(expected), property.GetValue(actual));
        }
    }
}

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Zoe.Application.Services;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;

namespace Zoe.Infrastructure.Persistence;

public sealed class ZoeDbContext : DbContext
{
    public ZoeDbContext(DbContextOptions<ZoeDbContext> options)
        : base(options)
    {
    }

    public DbSet<ActivityEventRecord> ActivityEvents => Set<ActivityEventRecord>();

    public DbSet<Goal> Goals => Set<Goal>();

    public DbSet<UserSettings> UserSettings => Set<UserSettings>();

    public DbSet<Memory> Memories => Set<Memory>();

    public DbSet<MemoryTombstone> MemoryTombstones => Set<MemoryTombstone>();

    public DbSet<Reflection> Reflections => Set<Reflection>();

    public DbSet<Commitment> Commitments => Set<Commitment>();

    public DbSet<CommitmentSuggestion> CommitmentSuggestions => Set<CommitmentSuggestion>();

    public DbSet<ActivitySpan> ActivitySpans => Set<ActivitySpan>();

    public DbSet<PrivacyRule> PrivacyRules => Set<PrivacyRule>();

    public DbSet<OutboundLogEntry> OutboundLog => Set<OutboundLogEntry>();

    public DbSet<ClassificationRule> ClassificationRules => Set<ClassificationRule>();

    public DbSet<SpanOverride> SpanOverrides => Set<SpanOverride>();

    public DbSet<ChatConversation> ChatConversations => Set<ChatConversation>();

    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var payloadConverter = new ValueConverter<EventPayload, string>(
            payload => JsonSerializer.Serialize(payload.Data, (JsonSerializerOptions?)null),
            json => EventPayload.FromDictionary(
                JsonSerializer.Deserialize<Dictionary<string, string>>(json, (JsonSerializerOptions?)null)
                ?? new Dictionary<string, string>()));

        var metadataConverter = new ValueConverter<EventMetadata, string>(
            metadata => JsonSerializer.Serialize(metadata.Tags, (JsonSerializerOptions?)null),
            json => EventMetadata.FromDictionary(
                JsonSerializer.Deserialize<Dictionary<string, string>>(json, (JsonSerializerOptions?)null)
                ?? new Dictionary<string, string>()));

        var dateTimeOffsetConverter = new ValueConverter<DateTimeOffset, long>(
            timestamp => timestamp.UtcTicks,
            ticks => new DateTimeOffset(ticks, TimeSpan.Zero));

        var nullableDateTimeOffsetConverter = new ValueConverter<DateTimeOffset?, long?>(
            timestamp => timestamp.HasValue ? timestamp.Value.UtcTicks : null,
            ticks => ticks.HasValue ? new DateTimeOffset(ticks.Value, TimeSpan.Zero) : null);

        var timeOnlyConverter = new ValueConverter<TimeOnly, long>(
            time => time.Ticks,
            ticks => TimeOnly.FromTimeSpan(TimeSpan.FromTicks(ticks)));

        var nullableTimeOnlyConverter = new ValueConverter<TimeOnly?, long?>(
            time => time.HasValue ? time.Value.Ticks : null,
            ticks => ticks.HasValue ? TimeOnly.FromTimeSpan(TimeSpan.FromTicks(ticks.Value)) : null);

        var stringListConverter = new ValueConverter<IReadOnlyList<string>, string>(
            list => JsonSerializer.Serialize(list ?? Array.Empty<string>(), (JsonSerializerOptions?)null),
            json => DeserializeStringList(json));

        var stringListComparer = new ValueComparer<IReadOnlyList<string>>(
            (left, right) => left != null && right != null && left.SequenceEqual(right, StringComparer.Ordinal),
            list => list.Aggregate(0, (hash, item) => HashCode.Combine(hash, StringComparer.Ordinal.GetHashCode(item))),
            list => list.ToArray());
        modelBuilder.Entity<ActivityEventRecord>(entity =>
        {
            entity.ToTable("ActivityEvents");
            entity.HasKey(record => record.EventId);
            entity.Property(record => record.Timestamp).HasConversion(dateTimeOffsetConverter);
            entity.HasIndex(record => record.Timestamp);
            entity.HasIndex(record => record.Type);
            entity.HasIndex(record => record.SessionId);
            entity.Property(record => record.Source).HasMaxLength(128).IsRequired();
            entity.Property(record => record.Type).HasConversion<string>().HasMaxLength(64).IsRequired();
            entity.Property(record => record.Payload).HasConversion(payloadConverter).IsRequired();
            entity.Property(record => record.Metadata).HasConversion(metadataConverter).IsRequired();
        });

        modelBuilder.Entity<Goal>(entity =>
        {
            entity.ToTable("Goals");
            entity.HasKey(goal => goal.Id);
            entity.Property(goal => goal.Name).HasMaxLength(256).IsRequired();
            entity.Property(goal => goal.Description).HasMaxLength(2000).IsRequired();
            entity.Property(goal => goal.Why).HasMaxLength(2000).IsRequired();
            entity.Property(goal => goal.LifeArea).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(goal => goal.Horizon).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(goal => goal.WeeklyHoursTarget);
            entity.Property(goal => goal.CreatedAt).HasConversion(dateTimeOffsetConverter);
            entity.Property(goal => goal.CompletedAt).HasConversion(nullableDateTimeOffsetConverter);
            entity.HasIndex(goal => goal.IsActive);
        });

        modelBuilder.Entity<UserSettings>(entity =>
        {
            entity.ToTable("UserSettings");
            entity.HasKey(settings => settings.Id);
            entity.Property(settings => settings.LifeProfile).HasMaxLength(4000).IsRequired();
            entity.Property(settings => settings.WorkDayStart).HasConversion(timeOnlyConverter);
            entity.Property(settings => settings.WorkDayEnd).HasConversion(timeOnlyConverter);
            entity.Property(settings => settings.CheckInsEnabled)
                .HasDefaultValue(true)
                .ValueGeneratedNever();
            entity.Property(settings => settings.MorningCheckInTime)
                .HasConversion(timeOnlyConverter)
                .HasDefaultValue(new TimeOnly(9, 0))
                .ValueGeneratedNever();
            entity.Property(settings => settings.EveningCheckInTime)
                .HasConversion(timeOnlyConverter)
                .HasDefaultValue(new TimeOnly(18, 0))
                .ValueGeneratedNever();
            entity.Property(settings => settings.CheckInDays)
                .HasDefaultValue(CheckInDays.Weekdays)
                .ValueGeneratedNever();
            entity.Property(settings => settings.WeeklyReviewEnabled)
                .HasDefaultValue(true)
                .ValueGeneratedNever();
            entity.Property(settings => settings.WeeklyReviewDay)
                .HasConversion<string>()
                .HasMaxLength(16)
                .HasDefaultValue(DayOfWeek.Sunday)
                .ValueGeneratedNever();
            entity.Property(settings => settings.WeeklyReviewTime)
                .HasConversion(timeOnlyConverter)
                .HasDefaultValue(new TimeOnly(17, 0))
                .ValueGeneratedNever();
            entity.Property(settings => settings.MonthlyReviewEnabled)
                .HasDefaultValue(true)
                .ValueGeneratedNever();
            entity.Property(settings => settings.QuarterlyReviewEnabled)
                .HasDefaultValue(true)
                .ValueGeneratedNever();
            entity.Property(settings => settings.MaxInterventionsPerHour)
                .HasDefaultValue(3)
                .ValueGeneratedNever();
            entity.Property(settings => settings.QuietHoursStart).HasConversion(nullableTimeOnlyConverter);
            entity.Property(settings => settings.QuietHoursEnd).HasConversion(nullableTimeOnlyConverter);
            entity.Property(settings => settings.RawEventRetentionDays)
                .HasDefaultValue(180)
                .ValueGeneratedNever();
            entity.Property(settings => settings.LastVacuumAt).HasConversion(nullableDateTimeOffsetConverter);
            entity.Property(settings => settings.MonthlyBudgetUsd)
                .HasDefaultValue(15m)
                .ValueGeneratedNever();
            entity.Property(settings => settings.CoachTone)
                .HasConversion<string>()
                .HasMaxLength(32)
                .HasDefaultValue(CoachTone.Straight)
                .ValueGeneratedNever();
            entity.Property(settings => settings.NudgeBaselineRate);
            entity.Property(settings => settings.NudgeBaselineWeek);
            entity.Property(settings => settings.NudgeThresholdOffset)
                .HasDefaultValue(0)
                .ValueGeneratedNever();
            entity.Property(settings => settings.UpdatedAt).HasConversion(dateTimeOffsetConverter);
        });

        modelBuilder.Entity<Memory>(entity =>
        {
            entity.ToTable("Memories");
            entity.HasKey(memory => memory.Id);
            entity.Property(memory => memory.Category).HasMaxLength(128).IsRequired();
            entity.Property(memory => memory.Statement).HasMaxLength(2000).IsRequired();
            entity.Property(memory => memory.Evidence)
                .HasConversion(stringListConverter, stringListComparer)
                .HasDefaultValueSql("'[]'")
                .IsRequired();
            entity.Property(memory => memory.Confidence)
                .HasDefaultValue(0.5)
                .ValueGeneratedNever();
            entity.Property(memory => memory.CreatedAt).HasConversion(dateTimeOffsetConverter);
            entity.Property(memory => memory.LastConfirmedAt).HasConversion(dateTimeOffsetConverter);
            entity.Property(memory => memory.LastReferencedAt).HasConversion(nullableDateTimeOffsetConverter);
            entity.Property(memory => memory.IsUserEdited)
                .HasDefaultValue(false)
                .ValueGeneratedNever();
            entity.HasIndex(memory => memory.Category);
        });

        modelBuilder.Entity<MemoryTombstone>(entity =>
        {
            entity.ToTable("MemoryTombstones");
            entity.HasKey(tombstone => tombstone.Id);
            entity.Property(tombstone => tombstone.StatementHash).HasMaxLength(64).IsRequired();
            entity.Property(tombstone => tombstone.DeletedAt).HasConversion(dateTimeOffsetConverter);
            entity.HasIndex(tombstone => tombstone.StatementHash).IsUnique();
        });

        modelBuilder.Entity<Reflection>(entity =>
        {
            entity.ToTable("Reflections");
            entity.HasKey(reflection => reflection.Id);
            entity.Property(reflection => reflection.LocalDate).IsRequired();
            entity.Property(reflection => reflection.Kind).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(reflection => reflection.Prompt).HasMaxLength(2000);
            entity.Property(reflection => reflection.Text).HasMaxLength(8000).IsRequired();
            entity.Property(reflection => reflection.Draft).HasMaxLength(8000);
            entity.Property(reflection => reflection.CreatedAt).HasConversion(dateTimeOffsetConverter);
            entity.Property(reflection => reflection.UpdatedAt).HasConversion(dateTimeOffsetConverter);
            entity.HasIndex(reflection => reflection.LocalDate);
            entity.HasIndex(reflection => reflection.Kind);
        });

        modelBuilder.Entity<Commitment>(entity =>
        {
            entity.ToTable("Commitments");
            entity.HasKey(commitment => commitment.Id);
            entity.Property(commitment => commitment.Text).HasMaxLength(500).IsRequired();
            entity.Property(commitment => commitment.DueAt).HasConversion(dateTimeOffsetConverter);
            entity.Property(commitment => commitment.Source).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(commitment => commitment.Verification).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(commitment => commitment.IfThenPlan).HasMaxLength(1000);
            entity.Property(commitment => commitment.Status).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(commitment => commitment.CreatedAt).HasConversion(dateTimeOffsetConverter);
            entity.Property(commitment => commitment.OutcomeAt).HasConversion(nullableDateTimeOffsetConverter);
            entity.Property(commitment => commitment.OutcomeReason).HasMaxLength(1000);
            entity.HasIndex(commitment => commitment.LocalDate);
            entity.HasIndex(commitment => commitment.Status);
        });

        modelBuilder.Entity<ActivitySpan>(entity =>
        {
            entity.ToTable("ActivitySpans");
            entity.HasKey(span => span.Id);
            entity.Property(span => span.Start).HasConversion(dateTimeOffsetConverter);
            entity.Property(span => span.End).HasConversion(dateTimeOffsetConverter);
            entity.Property(span => span.Kind).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(span => span.Application).HasMaxLength(256);
            entity.Property(span => span.WindowTitle).HasMaxLength(2000);
            entity.Property(span => span.Category).HasMaxLength(128);
            entity.Ignore(span => span.Duration);
            entity.HasIndex(span => span.LocalDate);
        });

        modelBuilder.Entity<PrivacyRule>(entity =>
        {
            entity.ToTable("PrivacyRules");
            entity.HasKey(rule => rule.Id);
            entity.Property(rule => rule.Kind).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(rule => rule.Pattern).HasMaxLength(256).IsRequired();
            entity.Property(rule => rule.CreatedAt).HasConversion(dateTimeOffsetConverter);
            entity.HasIndex(rule => new { rule.Kind, rule.Pattern });
            entity.HasData(DefaultPrivacyRules.Seed);
        });

        modelBuilder.Entity<OutboundLogEntry>(entity =>
        {
            entity.ToTable("OutboundLog");
            entity.HasKey(entry => entry.Id);
            entity.Property(entry => entry.At).HasConversion(dateTimeOffsetConverter);
            entity.Property(entry => entry.Job).HasMaxLength(64).IsRequired();
            entity.Property(entry => entry.Model).HasMaxLength(128);
            entity.Property(entry => entry.StablePrefix).IsRequired();
            entity.Property(entry => entry.Prompt).IsRequired();
            entity.HasIndex(entry => entry.At);
        });

        modelBuilder.Entity<ClassificationRule>(entity =>
        {
            entity.ToTable("ClassificationRules");
            entity.HasKey(rule => rule.Id);
            entity.Property(rule => rule.AppPattern).HasMaxLength(256);
            entity.Property(rule => rule.TitlePattern).HasMaxLength(512);
            entity.Property(rule => rule.Category).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(rule => rule.Source).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(rule => rule.CreatedAt).HasConversion(dateTimeOffsetConverter);
            entity.HasIndex(rule => rule.Order);
        });

        modelBuilder.Entity<SpanOverride>(entity =>
        {
            entity.ToTable("SpanOverrides");
            entity.HasKey(item => new { item.SpanStart, item.Application });
            entity.Property(item => item.SpanStart).HasConversion(dateTimeOffsetConverter);
            entity.Property(item => item.Application).HasMaxLength(256).IsRequired();
            entity.Property(item => item.Category).HasConversion<string>().HasMaxLength(32).IsRequired();
            entity.Property(item => item.UpdatedAt).HasConversion(dateTimeOffsetConverter);
            entity.HasIndex(item => item.SpanStart);
        });

        modelBuilder.Entity<CommitmentSuggestion>(entity =>
        {
            entity.ToTable("CommitmentSuggestions");
            entity.HasKey(item => item.CommitmentId);
            entity.Property(item => item.Suggestion).HasMaxLength(500).IsRequired();
            entity.Property(item => item.IfThen).HasMaxLength(1000);
            entity.Property(item => item.CreatedAt).HasConversion(dateTimeOffsetConverter);
        });

        modelBuilder.Entity<ChatConversation>(entity =>
        {
            entity.ToTable("ChatConversations");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Title).HasMaxLength(256).IsRequired();
            entity.Property(item => item.CreatedAt).HasConversion(dateTimeOffsetConverter);
            entity.Property(item => item.UpdatedAt).HasConversion(dateTimeOffsetConverter);
            entity.HasIndex(item => item.UpdatedAt);
        });

        modelBuilder.Entity<ChatMessage>(entity =>
        {
            entity.ToTable("ChatMessages");
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Role).HasMaxLength(32).IsRequired();
            entity.Property(item => item.Text).IsRequired();
            entity.Property(item => item.CreatedAt).HasConversion(dateTimeOffsetConverter);
            entity.HasIndex(item => new { item.ConversationId, item.CreatedAt });
            entity.HasIndex(item => item.CreatedAt);
            entity.HasOne<ChatConversation>()
                .WithMany()
                .HasForeignKey(item => item.ConversationId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }

    private static IReadOnlyList<string> DeserializeStringList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json, (JsonSerializerOptions?)null) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

public sealed class ActivityEventRecord
{
    public Guid EventId { get; set; }

    public DateTimeOffset Timestamp { get; set; }

    public string Source { get; set; } = string.Empty;

    public EventType Type { get; set; }

    public EventPayload Payload { get; set; } = EventPayload.Empty;

    public double Confidence { get; set; }

    public Guid? SessionId { get; set; }

    public Guid? CorrelationId { get; set; }

    public EventMetadata Metadata { get; set; } = EventMetadata.Empty;

    public static ActivityEventRecord FromDomain(ActivityEvent activityEvent) =>
        new()
        {
            EventId = activityEvent.EventId,
            Timestamp = activityEvent.Timestamp,
            Source = activityEvent.Source,
            Type = activityEvent.Type,
            Payload = activityEvent.Payload,
            Confidence = activityEvent.Confidence,
            SessionId = activityEvent.SessionId,
            CorrelationId = activityEvent.CorrelationId,
            Metadata = activityEvent.Metadata
        };

    public ActivityEvent ToDomain() =>
        new()
        {
            EventId = EventId,
            Timestamp = Timestamp,
            Source = Source,
            Type = Type,
            Payload = Payload,
            Confidence = Confidence,
            SessionId = SessionId,
            CorrelationId = CorrelationId,
            Metadata = Metadata
        };
}

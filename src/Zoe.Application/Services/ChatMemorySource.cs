using System.Globalization;
using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Entities;

namespace Zoe.Application.Services;

/// <summary>
/// Feeds the past week's chat messages into weekly memory distillation (<see cref="IMemorySource"/>).
/// </summary>
public sealed class ChatMemorySource : IMemorySource
{
    public const string SourceName = "chat";
    public const int MaxCharacters = 6000;

    private readonly IChatRepository _chatRepository;
    private readonly TimeProvider _clock;

    public ChatMemorySource(IChatRepository chatRepository, TimeProvider clock)
    {
        _chatRepository = chatRepository ?? throw new ArgumentNullException(nameof(chatRepository));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public string Name => SourceName;

    public async Task<string?> DescribeWeekAsync(DateOnly weekStart, CancellationToken ct = default)
    {
        var monday = LocalDay.WeekStart(weekStart);
        var sunday = monday.AddDays(6);
        var zone = _clock.LocalTimeZone;

        var from = LocalDay.Range(monday, zone).Start;
        var to = LocalDay.Range(sunday, zone).End;

        var messages = await _chatRepository.GetMessagesInRangeAsync(from, to, ct);
        if (messages.Count == 0)
        {
            return null;
        }

        var lines = new List<string>(messages.Count);
        var totalLength = 0;

        foreach (var message in messages)
        {
            if (string.IsNullOrWhiteSpace(message.Text))
            {
                continue;
            }

            var date = LocalDay.Of(message.CreatedAt, zone);
            var speaker = string.Equals(message.Role, ChatMessage.UserRole, StringComparison.OrdinalIgnoreCase)
                ? "User"
                : "Zoe";
            var singleLine = string.Join(' ', message.Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            var line = string.Format(
                CultureInfo.InvariantCulture,
                "[{0:yyyy-MM-dd}] {1}: {2}",
                date,
                speaker,
                singleLine);

            if (totalLength + line.Length + 1 > MaxCharacters)
            {
                break;
            }

            lines.Add(line);
            totalLength += line.Length + 1;
        }

        return lines.Count == 0 ? null : string.Join("\n", lines);
    }
}

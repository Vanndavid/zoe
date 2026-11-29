using System.Security.Cryptography;
using System.Text;
using Zoe.Domain.Entities;

namespace Zoe.Application.Services;

public static class MemoryRelevance
{
    public const double HalfLifeDays = 30.0;
    public const double MinimumPromptRelevance = 0.1;

    public static double EffectiveRelevance(Memory memory, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(memory);
        return EffectiveRelevance(memory.Confidence, memory.LastConfirmedAt, now);
    }

    public static double EffectiveRelevance(double confidence, DateTimeOffset lastConfirmedAt, DateTimeOffset now)
    {
        var clampedConfidence = Math.Clamp(confidence, 0.0, 1.0);
        var elapsedDays = Math.Max(0.0, (now - lastConfirmedAt).TotalDays);
        return clampedConfidence * Math.Pow(0.5, elapsedDays / HalfLifeDays);
    }
}

public static class MemoryStatementNormalizer
{
    public static string Normalize(string? statement)
    {
        if (string.IsNullOrWhiteSpace(statement))
        {
            return string.Empty;
        }

        var collapsed = string.Join(
            ' ',
            statement.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        return collapsed.TrimEnd('.', '!', '?').ToLowerInvariant();
    }

    public static string ComputeHash(string? statement)
    {
        var normalized = Normalize(statement);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}

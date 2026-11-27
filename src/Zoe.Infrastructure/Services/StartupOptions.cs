namespace Zoe.Infrastructure.Services;

public sealed record StartupOptions(bool StartMinimized)
{
    public static StartupOptions Parse(IEnumerable<string> args)
    {
        var minimized = args.Any(arg =>
            string.Equals(arg, "--minimized", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "--minimised", StringComparison.OrdinalIgnoreCase));

        return new StartupOptions(minimized);
    }
}

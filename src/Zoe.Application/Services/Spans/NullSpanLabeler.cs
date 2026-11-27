using Zoe.Application.Interfaces;

namespace Zoe.Application.Services.Spans;

public sealed class NullSpanLabeler : ISpanLabeler
{
    public static NullSpanLabeler Instance { get; } = new();

    public SpanLabel Label(string application, string? windowTitle) => new(null, null);
}

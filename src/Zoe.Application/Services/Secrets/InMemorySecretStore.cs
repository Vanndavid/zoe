using System.Collections.Concurrent;
using Zoe.Application.Interfaces;

namespace Zoe.Application.Services.Secrets;

/// <summary>
/// Keeps secrets in memory only. Used in tests and on hosts without Credential Manager.
/// </summary>
public sealed class InMemorySecretStore : ISecretStore
{
    private readonly ConcurrentDictionary<string, string> _secrets = new(StringComparer.Ordinal);

    public string? Get(string name) => _secrets.TryGetValue(name, out var value) ? value : null;

    public void Set(string name, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrEmpty(value);
        _secrets[name] = value;
    }

    public void Delete(string name) => _secrets.TryRemove(name, out _);
}

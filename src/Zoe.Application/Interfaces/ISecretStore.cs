namespace Zoe.Application.Interfaces;

/// <summary>
/// Stores secrets such as API keys outside the database. On Windows this is Credential Manager.
/// </summary>
public interface ISecretStore
{
    string? Get(string name);

    void Set(string name, string value);

    void Delete(string name);
}

public static class SecretNames
{
    public const string AnthropicApiKey = "anthropic-api-key";
    public const string CalendarIcsUrl = "calendar-ics-url";
}

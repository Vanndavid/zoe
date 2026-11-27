namespace Zoe.Application.Interfaces;

public interface IPrivacyFilter
{
    bool IsExcluded(string application, string? windowTitle);

    string Describe(string application, string? windowTitle);
}

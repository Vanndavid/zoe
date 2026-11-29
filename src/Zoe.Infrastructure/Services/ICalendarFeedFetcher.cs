using System.Net;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Fetches raw iCalendar (.ics) text from a feed URL. Abstracted so tests can supply local fixtures.
/// </summary>
public interface ICalendarFeedFetcher
{
    Task<string> FetchAsync(string url, CancellationToken ct = default);
}

public sealed class HttpCalendarFeedFetcher : ICalendarFeedFetcher, IDisposable
{
    private const int MaxFeedBytes = 20 * 1024 * 1024;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;

    public HttpCalendarFeedFetcher(HttpClient? httpClient = null)
    {
        if (httpClient is not null)
        {
            _httpClient = httpClient;
            _ownsClient = false;
        }
        else
        {
            _httpClient = new HttpClient
            {
                Timeout = DefaultTimeout
            };
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Zoe/1.0");
            _ownsClient = true;
        }
    }

    public async Task<string> FetchAsync(string url, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);

        using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new CalendarFeedFetchException(
                $"Server returned HTTP {(int)response.StatusCode} ({response.StatusCode}).",
                response.StatusCode);
        }

        if (response.Content.Headers.ContentLength is > MaxFeedBytes)
        {
            throw new CalendarFeedFetchException("Calendar feed is larger than the 20 MB limit.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var memory = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int bytesRead;
        while ((bytesRead = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (memory.Length + bytesRead > MaxFeedBytes)
            {
                throw new CalendarFeedFetchException("Calendar feed is larger than the 20 MB limit.");
            }

            memory.Write(buffer, 0, bytesRead);
        }

        memory.Position = 0;
        using var reader = new StreamReader(memory);
        return await reader.ReadToEndAsync(ct);
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }
}

public sealed class CalendarFeedFetchException : Exception
{
    public CalendarFeedFetchException(string message, HttpStatusCode? statusCode = null, Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode? StatusCode { get; }
}

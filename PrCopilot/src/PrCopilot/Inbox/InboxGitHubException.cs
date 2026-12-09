// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal sealed class InboxGitHubException : Exception
{
    public InboxGitHubException(string message, int? statusCode = null, DateTimeOffset? retryAt = null,
        IReadOnlyDictionary<string, string>? rateLimitHeaders = null, bool isRateLimit = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        RetryAt = retryAt;
        RateLimitHeaders = rateLimitHeaders ?? new Dictionary<string, string>();
        IsRateLimit = isRateLimit;
    }

    public int? StatusCode { get; }
    public DateTimeOffset? RetryAt { get; }
    public IReadOnlyDictionary<string, string> RateLimitHeaders { get; }
    public bool IsRateLimit { get; }
}

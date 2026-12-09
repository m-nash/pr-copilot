// Licensed under the MIT License.

using System.Text.Json;

namespace PrCopilot.Inbox;

/// <summary>Re-reads options.json when it changes, so editing it pauses or reshapes auto review without a restart.</summary>
internal sealed class InboxAutoReviewSettings(InboxAutoReviewOptions initial, string? path = null)
{
    private readonly InboxAutoReviewOptions _initial = initial;
    private readonly object _gate = new();
    private InboxAutoReviewOptions _current = initial;
    private (DateTime WrittenAt, long Length)? _stamp;

    public string? Error { get; private set; }

    public InboxAutoReviewOptions Current
    {
        get
        {
            if (path == null)
                return _initial;
            lock (_gate)
            {
                var file = new FileInfo(path);
                if (!file.Exists)
                    return _initial;
                var stamp = (file.LastWriteTimeUtc, file.Length);
                if (_stamp == stamp)
                    return _current;
                try
                {
                    var options = InboxJson.Deserialize<InboxOptions>(File.ReadAllText(path));
                    options.Validate();
                    _current = options.AutoReview;
                    Error = null;
                }
                catch (IOException)
                {
                    // Likely mid-save; keep the last good options and read again next time.
                    return _current;
                }
                catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
                {
                    _current = _current with { Enabled = false };
                    Error = $"options.json is invalid, so auto review is paused: {ex.Message}";
                }
                _stamp = stamp;
                return _current;
            }
        }
    }
}

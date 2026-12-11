// Licensed under the MIT License.

using System.Text.Json;

namespace PrCopilot.Inbox;

/// <summary>
/// Re-reads options.json when it changes, so editing its rules or autoReview settings applies without a restart.
/// An invalid file pauses auto review and every rule until it is fixed.
/// </summary>
internal sealed class InboxAutoReviewSettings(InboxAutoReviewOptions initial, string? path = null, IReadOnlyList<InboxRule>? rules = null)
{
    private readonly InboxAutoReviewOptions _initial = initial;
    private readonly object _gate = new();
    private InboxAutoReviewOptions _current = initial;
    private IReadOnlyList<InboxRule> _rules = rules ?? [];
    private (DateTime WrittenAt, long Length)? _stamp;

    public string? Error { get; private set; }

    /// <summary>Every top-level rule, whatever its action.</summary>
    public IReadOnlyList<InboxRule> Rules
    {
        get
        {
            _ = Current;
            lock (_gate)
                return _rules;
        }
    }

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
                    _current = options.EffectiveAutoReview();
                    _rules = options.Rules;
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
                    _rules = [];
                    Error = $"options.json is invalid, so auto review and rules are paused: {ex.Message}";
                }
                _stamp = stamp;
                return _current;
            }
        }
    }
}

// Licensed under the MIT License.

namespace PrCopilot.Inbox;

internal static class InboxSignalBodies
{
    // Generous enough to preserve real single-mention context; still bounds the worst case
    // (defense in depth — the actual fix is Deduplicate, below).
    public const int MaxBodyLength = 8000;

    /// <summary>
    /// Mentions extracted from the same source content (e.g. one PR body @-mentioning several
    /// teams) each got their own signal, but they all carry an identical copy of that content's
    /// full body — multiplying storage by the mention count for zero added information. Keep the
    /// body on exactly one signal per shared revision (the alphabetically-first by Id, for
    /// determinism) and cap every signal's body length. Idempotent: re-running on already
    /// deduplicated/capped signals is a no-op.
    /// </summary>
    public static List<InboxSignal> Deduplicate(IReadOnlyList<InboxSignal> signals)
    {
        var kept = new HashSet<string>(StringComparer.Ordinal);
        var ordered = signals.OrderBy(signal => signal.Id, StringComparer.Ordinal).ToList();
        var result = new List<InboxSignal>(ordered.Count);
        foreach (var signal in ordered)
        {
            var isMention = signal.Kind is InboxSignalKind.PersonalMention or InboxSignalKind.TeamMention
                or InboxSignalKind.Uncertain;
            var body = signal.Body;
            if (isMention && !string.IsNullOrEmpty(body) && !kept.Add(signal.Revision))
                body = "";
            if (body.Length > MaxBodyLength)
                body = body[..MaxBodyLength];
            result.Add(ReferenceEquals(body, signal.Body) ? signal : signal with { Body = body });
        }
        return result;
    }
}

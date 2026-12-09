// Licensed under the MIT License.

namespace PrCopilot.Tests;

internal sealed class InboxTestClock : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.Parse("2026-01-01T12:00:00Z");
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan interval) => _now += interval;
}

// Licensed under the MIT License.

namespace PrCopilot.Tests;

internal sealed class InboxGitHubClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = InboxGitHubFixtures.Time(0);
    public override DateTimeOffset GetUtcNow() => Now;
}

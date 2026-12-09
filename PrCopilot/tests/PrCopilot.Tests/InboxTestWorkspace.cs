// Licensed under the MIT License.

namespace PrCopilot.Tests;

internal sealed class InboxTestWorkspace : IDisposable
{
    public string DirectoryPath { get; } = Path.Combine(
        Environment.GetEnvironmentVariable("INBOX_TEST_ROOT") ?? Path.GetTempPath(),
        "pr-copilot-inbox-tests", Guid.NewGuid().ToString("N"));

    public InboxTestWorkspace() => Directory.CreateDirectory(DirectoryPath);

    public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
}

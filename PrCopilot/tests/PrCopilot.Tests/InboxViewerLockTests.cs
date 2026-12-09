// Licensed under the MIT License.

using PrCopilot.Viewer;

namespace PrCopilot.Tests;

public class InboxViewerLockTests
{
    [Fact]
    public void AProfileAllowsOnlyOneActiveViewerHandle()
    {
        var root = NewDirectory();
        try
        {
            using var first = new InboxViewerLock(root);
            var error = Assert.Throws<IOException>(() => new InboxViewerLock(root));
            Assert.Contains("Another viewer may already be open", error.Message);
            Assert.True(File.Exists(Path.Combine(root, "viewer.lock")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void StaleFileAndReusedPidDoNotPreventAcquiringAnUnheldLock()
    {
        var root = NewDirectory();
        try
        {
            File.WriteAllText(Path.Combine(root, "viewer.lock"), Environment.ProcessId.ToString());
            using (var first = new InboxViewerLock(root))
            {
                Assert.Throws<IOException>(() => new InboxViewerLock(root));
            }
            using var reopened = new InboxViewerLock(root);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DifferentProfilesHaveIndependentViewerLocks()
    {
        var root = NewDirectory();
        try
        {
            using var first = new InboxViewerLock(Path.Combine(root, "first"));
            using var second = new InboxViewerLock(Path.Combine(root, "second"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string NewDirectory()
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("INBOX_TEST_ROOT") ?? Path.GetTempPath(),
            "viewer-lock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }
}

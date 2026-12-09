// Licensed under the MIT License.

namespace PrCopilot.Viewer;

internal sealed class InboxViewerLock : IDisposable
{
    private readonly FileStream _handle;

    public InboxViewerLock(string profileDirectory)
    {
        Directory.CreateDirectory(profileDirectory);
        var path = Path.Combine(profileDirectory, "viewer.lock");
        try
        {
            _handle = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException error)
        {
            throw new IOException($"Cannot acquire the inbox viewer lock for {profileDirectory}. " +
                "Another viewer may already be open; a leftover file alone does not hold the lock.", error);
        }
    }

    public void Dispose() => _handle.Dispose();
}

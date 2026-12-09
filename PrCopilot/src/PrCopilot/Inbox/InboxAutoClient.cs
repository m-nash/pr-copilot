// Licensed under the MIT License.

using System.IO.Pipes;

namespace PrCopilot.Inbox;

internal static class InboxAutoClient
{
    public static async Task<InboxAutoResponse> SendAsync(string profileDirectory, InboxAutoRequest request,
        CancellationToken cancellationToken)
    {
        using var pipe = new NamedPipeClientStream(".", InboxPaths.AutoPipeName(InboxPaths.ValidateProfile(profileDirectory)),
            PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(5000, cancellationToken);
        await InboxPipeFrames.WriteAsync(pipe, request, cancellationToken);
        return await InboxPipeFrames.ReadAsync<InboxAutoResponse>(pipe, cancellationToken);
    }
}

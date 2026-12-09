// Licensed under the MIT License.

using System.IO.Pipes;

namespace PrCopilot.Inbox;

internal sealed class InboxRpcClient(string profileDirectory)
{
    public async Task<InboxRpcResponse> SendAsync(InboxRpcRequest request, CancellationToken cancellationToken)
    {
        using var pipe = new NamedPipeClientStream(".", InboxPaths.PipeName(profileDirectory),
            PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(5000, cancellationToken);
        await InboxPipeFrames.WriteAsync(pipe, request, cancellationToken);
        return await InboxPipeFrames.ReadAsync<InboxRpcResponse>(pipe, cancellationToken);
    }
}

// Licensed under the MIT License.

using System.Buffers.Binary;
using System.Text.Json;

namespace PrCopilot.Inbox;

internal static class InboxPipeFrames
{
    internal const int MaximumBytes = 8 * 1024 * 1024;

    public static async Task<T> ReadAsync<T>(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[sizeof(int)];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > MaximumBytes)
            throw new InvalidDataException("Invalid inbox IPC frame length.");
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        return JsonSerializer.Deserialize<T>(bytes, InboxJson.Options)
            ?? throw new InvalidDataException("Inbox IPC returned a null document.");
    }

    public static async Task WriteAsync<T>(Stream stream, T value, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, InboxJson.Options);
        if (bytes.Length > MaximumBytes)
            throw new InvalidDataException("Inbox response is too large. Request a smaller page or open the source item.");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(bytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }
}

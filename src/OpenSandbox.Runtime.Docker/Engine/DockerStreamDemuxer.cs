using System.Buffers.Binary;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;

namespace OpenSandbox.Runtime.Docker.Engine;

/// <summary>
/// Demultiplexes Docker Engine's 8-byte framed stream format ([type, 0, 0, 0, length(BE)][payload]).
/// Stream types: 0 = stdin, 1 = stdout, 2 = stderr.
/// </summary>
internal static class DockerStreamDemuxer
{
    public static async IAsyncEnumerable<(string StreamType, string Data)> StreamDemuxedChunksAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var header = new byte[8];
        var buffer = new byte[8192];

        while (!cancellationToken.IsCancellationRequested)
        {
            var headerRead = await ReadExactOrEofAsync(stream, header, cancellationToken);
            if (headerRead == 0)
            {
                yield break;
            }

            if (headerRead < 8 || !IsValidFrameHeader(header))
            {
                yield return ("stdout", Encoding.UTF8.GetString(header, 0, headerRead));
                while (!cancellationToken.IsCancellationRequested)
                {
                    var rawRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                    if (rawRead <= 0)
                    {
                        yield break;
                    }

                    yield return ("stdout", Encoding.UTF8.GetString(buffer, 0, rawRead));
                }

                yield break;
            }

            var streamType = header[0] == 2 ? "stderr" : "stdout";
            var frameLength = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4, 4));
            if (frameLength <= 0)
            {
                continue;
            }

            using var frameMem = new MemoryStream(frameLength);
            var remaining = frameLength;
            while (remaining > 0)
            {
                var toRead = Math.Min(remaining, buffer.Length);
                var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken);
                if (read <= 0)
                {
                    break;
                }

                frameMem.Write(buffer, 0, read);
                remaining -= read;
            }

            if (frameMem.Length > 0)
            {
                yield return (streamType, Encoding.UTF8.GetString(frameMem.GetBuffer(), 0, (int)frameMem.Length));
            }
        }
    }
    public static async Task<(string StdOut, string StdErr)> DemuxAsync(Stream stream, CancellationToken cancellationToken)
    {
        var stdOut = new MemoryStream();
        var stdErr = new MemoryStream();
        var header = new byte[8];
        var buffer = new byte[8192];

        while (true)
        {
            var headerRead = await ReadExactOrEofAsync(stream, header, cancellationToken);
            if (headerRead == 0)
            {
                break;
            }

            if (headerRead < 8 || !IsValidFrameHeader(header))
            {
                // Fallback for non-multiplexed / raw stream responses
                stdOut.Write(header, 0, headerRead);
                await stream.CopyToAsync(stdOut, cancellationToken);
                break;
            }

            var streamType = header[0];
            var frameLength = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4, 4));
            if (frameLength < 0)
            {
                break;
            }

            var target = streamType == 2 ? stdErr : stdOut;
            var remaining = frameLength;
            while (remaining > 0)
            {
                var toRead = Math.Min(remaining, buffer.Length);
                var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken);
                if (read <= 0)
                {
                    break;
                }

                target.Write(buffer, 0, read);
                remaining -= read;
            }
        }

        return (
            Encoding.UTF8.GetString(stdOut.GetBuffer(), 0, (int)stdOut.Length),
            Encoding.UTF8.GetString(stdErr.GetBuffer(), 0, (int)stdErr.Length));
    }

    public static async Task<IReadOnlyList<string>> DemuxLogsToLinesAsync(Stream stream, bool isTty, CancellationToken cancellationToken)
    {
        string combined;
        if (isTty)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
            combined = await reader.ReadToEndAsync(cancellationToken);
        }
        else
        {
            var output = new MemoryStream();
            var header = new byte[8];
            var buffer = new byte[8192];

            while (true)
            {
                var headerRead = await ReadExactOrEofAsync(stream, header, cancellationToken);
                if (headerRead == 0)
                {
                    break;
                }

                if (headerRead < 8 || !IsValidFrameHeader(header))
                {
                    output.Write(header, 0, headerRead);
                    await stream.CopyToAsync(output, cancellationToken);
                    break;
                }

                var frameLength = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4, 4));
                var remaining = frameLength;
                while (remaining > 0)
                {
                    var toRead = Math.Min(remaining, buffer.Length);
                    var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken);
                    if (read <= 0)
                    {
                        break;
                    }

                    output.Write(buffer, 0, read);
                    remaining -= read;
                }
            }

            combined = Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
        }

        return combined
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .ToList();
    }

    public static async Task PumpLogsToWebSocketAsync(Stream stream, bool isTty, WebSocket webSocket, CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        if (isTty)
        {
            while (!cancellationToken.IsCancellationRequested && webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                if (read <= 0)
                {
                    break;
                }

                await webSocket.SendAsync(buffer.AsMemory(0, read), WebSocketMessageType.Text, true, cancellationToken);
            }

            return;
        }

        var header = new byte[8];
        while (!cancellationToken.IsCancellationRequested && webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            var headerRead = await ReadExactOrEofAsync(stream, header, cancellationToken);
            if (headerRead == 0)
            {
                break;
            }

            if (headerRead < 8 || !IsValidFrameHeader(header))
            {
                await webSocket.SendAsync(header.AsMemory(0, headerRead), WebSocketMessageType.Text, true, cancellationToken);
                while (!cancellationToken.IsCancellationRequested && webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    var rawRead = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                    if (rawRead <= 0)
                    {
                        break;
                    }

                    await webSocket.SendAsync(buffer.AsMemory(0, rawRead), WebSocketMessageType.Text, true, cancellationToken);
                }

                break;
            }

            var frameLength = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(4, 4));
            var remaining = frameLength;
            while (remaining > 0 && !cancellationToken.IsCancellationRequested && webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                var toRead = Math.Min(remaining, buffer.Length);
                var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken);
                if (read <= 0)
                {
                    return;
                }

                await webSocket.SendAsync(buffer.AsMemory(0, read), WebSocketMessageType.Text, true, cancellationToken);
                remaining -= read;
            }
        }
    }

    private static bool IsValidFrameHeader(ReadOnlySpan<byte> header)
    {
        return header[0] <= 2 && header[1] == 0 && header[2] == 0 && header[3] == 0;
    }

    private static async Task<int> ReadExactOrEofAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken);
            if (read == 0)
            {
                return total;
            }

            total += read;
        }

        return total;
    }
}

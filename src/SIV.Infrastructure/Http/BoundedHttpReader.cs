using System.Buffers;
using System.Text;

namespace SIV.Infrastructure;

public static class BoundedHttpReader
{
    private const int CopyBufferSize = 16_384;

    public static async Task<byte[]> ReadBytesAsync(HttpContent content, long maxBytes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(maxBytes, 0);

        if (content.Headers.ContentLength is { } contentLength && contentLength > maxBytes)
            throw new InvalidDataException($"HTTP response length ({contentLength} bytes) exceeds maximum allowed size ({maxBytes} bytes).");

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var initialCapacity = content.Headers.ContentLength is > 0 and <= 1_048_576
            ? (int)content.Headers.ContentLength.Value
            : 4096;

        using var ms = new MemoryStream(initialCapacity);
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
        try
        {
            long totalRead = 0;

            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, CopyBufferSize), ct).ConfigureAwait(false);
                if (read == 0)
                    break;

                totalRead += read;
                if (totalRead > maxBytes)
                    throw new InvalidDataException($"HTTP response stream exceeded maximum allowed size ({maxBytes} bytes).");

                ms.Write(buffer, 0, read);
            }

            return ms.ToArray();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static async Task<string> ReadStringAsync(HttpContent content, long maxBytes, CancellationToken ct = default)
    {
        var bytes = await ReadBytesAsync(content, maxBytes, ct).ConfigureAwait(false);
        var encoding = ResolveEncoding(content.Headers.ContentType?.CharSet);
        return encoding.GetString(bytes);
    }

    public static async Task<string?> TryReadStringAsync(HttpContent content, long maxBytes, CancellationToken ct = default)
    {
        try
        {
            return await ReadStringAsync(content, maxBytes, ct).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    public static async Task<string> GetStringBoundedAsync(HttpClient http, string url, long maxBytes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await ReadStringAsync(response.Content, maxBytes, ct).ConfigureAwait(false);
    }

    private static Encoding ResolveEncoding(string? charSet)
    {
        if (!string.IsNullOrWhiteSpace(charSet))
        {
            try
            {
                return Encoding.GetEncoding(charSet.Trim().Trim('"'));
            }
            catch (ArgumentException)
            {
            }
        }

        return Encoding.UTF8;
    }
}

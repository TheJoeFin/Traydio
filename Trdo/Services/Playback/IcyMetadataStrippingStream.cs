using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Trdo.Services.Metadata;

namespace Trdo.Services.Playback;

/// <summary>
/// Reads a Shoutcast/Icecast response body that has ICY metadata interleaved every
/// <c>icy-metaint</c> bytes, and returns only the audio. The titles it finds are raised through
/// <see cref="TitleChanged"/>. A renderer that is handed the interleaved stream plays the metadata
/// as a burst of noise (or refuses the stream), so the relay strips it and keeps the titles for itself.
/// With a metaint of zero the stream passes through untouched.
/// </summary>
public sealed class IcyMetadataStrippingStream : Stream
{
    private const string TitleMarker = "StreamTitle='";

    private readonly Stream _inner;
    private readonly int _metaInt;
    private int _untilMetadata;
    private string? _lastTitle;

    public IcyMetadataStrippingStream(Stream inner, int metaInt)
    {
        _inner = inner;
        _metaInt = Math.Max(0, metaInt);
        _untilMetadata = _metaInt;
    }

    /// <summary>Raised on the reading thread when the stream announces a different, non-empty title.</summary>
    public event Action<string>? TitleChanged;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_metaInt == 0 || buffer.Length == 0)
        {
            return await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        if (_untilMetadata == 0)
        {
            if (!await ReadMetadataBlockAsync(cancellationToken).ConfigureAwait(false))
            {
                return 0;
            }

            _untilMetadata = _metaInt;
        }

        int read = await _inner.ReadAsync(buffer[..Math.Min(buffer.Length, _untilMetadata)], cancellationToken).ConfigureAwait(false);
        _untilMetadata -= read;
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <summary>False when the stream ended before a whole metadata block could be read.</summary>
    private async Task<bool> ReadMetadataBlockAsync(CancellationToken cancellationToken)
    {
        byte[] lengthByte = new byte[1];
        if (!await ReadFullyAsync(lengthByte, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        int length = lengthByte[0] * 16;
        if (length == 0)
        {
            return true;
        }

        byte[] block = new byte[length];
        if (!await ReadFullyAsync(block, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        if (ParseTitle(block) is { } title && !string.Equals(title, _lastTitle, StringComparison.Ordinal))
        {
            _lastTitle = title;
            TitleChanged?.Invoke(title);
        }

        return true;
    }

    private async Task<bool> ReadFullyAsync(byte[] buffer, CancellationToken cancellationToken)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await _inner.ReadAsync(buffer.AsMemory(total), cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                return false;
            }

            total += read;
        }

        return true;
    }

    /// <summary>The StreamTitle out of a metadata block (zero-padded to a multiple of 16 bytes), or null when it has none or it is empty.</summary>
    public static string? ParseTitle(byte[] block)
    {
        int length = block.Length;
        while (length > 0 && block[length - 1] == 0)
        {
            length--;
        }

        if (length == 0)
        {
            return null;
        }

        string text = IcyTextDecoder.Decode(block[..length]);
        int start = text.IndexOf(TitleMarker, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        start += TitleMarker.Length;

        // A title can hold apostrophes, so the closing quote is the one followed by ';' when there is one.
        int end = text.IndexOf("';", start, StringComparison.Ordinal);
        if (end < 0)
        {
            end = text.LastIndexOf('\'');
        }

        if (end < start)
        {
            return null;
        }

        string title = IcyTextDecoder.UnescapeUnicode(text[start..end]).Trim();
        return title.Length == 0 ? null : title;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }
}

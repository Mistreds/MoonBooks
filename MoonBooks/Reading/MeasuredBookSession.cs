using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MoonBooks.Core.Content;
using MoonBooks.Core.Parsing;
using SkiaSharp;

namespace MoonBooks.Reading;

/// <summary>
/// Caches image header sizes. Pixel buffers are not kept, and compressed bytes are read only on a cache miss.
/// </summary>
public sealed class MeasuredBookSession : IBookSession
{
    private readonly IBookSession _inner;
    private readonly Dictionary<string, (int Width, int Height)> _sizes = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();

    public MeasuredBookSession(IBookSession inner) => _inner = inner;

    public BookMetadata Metadata => _inner.Metadata;
    public IReadOnlyList<ChapterMeta> Chapters => _inner.Chapters;
    public IReadOnlyList<TocEntry> Toc => _inner.Toc;
    public FootnoteMap Footnotes => _inner.Footnotes;
    public int TotalChars => _inner.TotalChars;

    public ValueTask<ChapterContent> GetChapterAsync(int index, CancellationToken ct) =>
        _inner.GetChapterAsync(index, ct);

    public ValueTask<byte[]?> GetResourceBytesAsync(string resourceId, CancellationToken ct) =>
        _inner.GetResourceBytesAsync(resourceId, ct);

    public (int Width, int Height)? TryGetCachedImageSize(string resourceId)
    {
        lock (_gate)
        {
            if (_sizes.TryGetValue(resourceId, out var size))
                return size;
        }

        return _inner.TryGetCachedImageSize(resourceId);
    }

    public async ValueTask<(int Width, int Height)?> GetImageSizeAsync(string resourceId, CancellationToken ct)
    {
        if (TryGetCachedImageSize(resourceId) is { } cached)
            return cached;
        var bytes = await _inner.GetResourceBytesAsync(resourceId, ct);
        if (bytes is not { Length: > 0 })
            return null;
        var measured = ReadSize(bytes);
        if (measured is { } size)
        {
            lock (_gate)
                _sizes[resourceId] = size;
        }

        return measured;
    }

    public ValueTask DisposeAsync() => _inner.DisposeAsync();

    private static (int Width, int Height)? ReadSize(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var codec = SKCodec.Create(stream);
            if (codec is null || codec.Info.Width <= 0 || codec.Info.Height <= 0)
                return null;
            return (codec.Info.Width, codec.Info.Height);
        }
        catch (Exception)
        {
            return null;
        }
    }
}

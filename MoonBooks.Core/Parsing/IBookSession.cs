using MoonBooks.Core.Content;

namespace MoonBooks.Core.Parsing;

public sealed record ChapterMeta(int Index, string Title, int PlainTextLength);

/// <summary>
/// Open book handle. Chapter text and image bytes are loaded on demand and are not all resident at once.
/// </summary>
public interface IBookSession : IAsyncDisposable
{
    BookMetadata Metadata { get; }
    IReadOnlyList<ChapterMeta> Chapters { get; }
    IReadOnlyList<TocEntry> Toc { get; }
    FootnoteMap Footnotes { get; }
    int TotalChars { get; }
    ValueTask<ChapterContent> GetChapterAsync(int index, CancellationToken ct);
    ValueTask<byte[]?> GetResourceBytesAsync(string resourceId, CancellationToken ct);
    ValueTask<(int Width, int Height)?> GetImageSizeAsync(string resourceId, CancellationToken ct);
    (int Width, int Height)? TryGetCachedImageSize(string resourceId);
}

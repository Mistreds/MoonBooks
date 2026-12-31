using MoonBooks.Core.Content;

namespace MoonBooks.Core.Parsing;

public sealed class MemoryBookSession : IBookSession
{
    private readonly IReadOnlyList<ChapterContent> _chapters;
    private readonly Dictionary<string, byte[]> _resources;

    public MemoryBookSession(
        IReadOnlyList<ChapterContent> chapters,
        BookMetadata? metadata = null,
        IReadOnlyList<TocEntry>? toc = null,
        FootnoteMap? footnotes = null,
        IReadOnlyDictionary<string, byte[]>? resources = null)
    {
        _chapters = chapters;
        _resources = resources is null
            ? new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, byte[]>(resources, StringComparer.OrdinalIgnoreCase);
        Metadata = metadata ?? new BookMetadata { Title = chapters.FirstOrDefault()?.Title ?? "Книга" };
        Chapters = chapters.Select((chapter, index) => new ChapterMeta(index, chapter.Title, chapter.PlainTextLength)).ToList();
        Toc = toc ?? Chapters.Select(chapter => new TocEntry(chapter.Title, chapter.Index, 0)).ToList();
        Footnotes = footnotes ?? new FootnoteMap();
        TotalChars = Chapters.Sum(chapter => chapter.PlainTextLength);
    }

    public BookMetadata Metadata { get; }
    public IReadOnlyList<ChapterMeta> Chapters { get; }
    public IReadOnlyList<TocEntry> Toc { get; }
    public FootnoteMap Footnotes { get; }
    public int TotalChars { get; }

    public ValueTask<ChapterContent> GetChapterAsync(int index, CancellationToken ct) =>
        ValueTask.FromResult(_chapters[index]);

    public ValueTask<byte[]?> GetResourceBytesAsync(string resourceId, CancellationToken ct) =>
        ValueTask.FromResult(_resources.TryGetValue(resourceId, out var bytes) ? bytes : null);

    public ValueTask<(int Width, int Height)?> GetImageSizeAsync(string resourceId, CancellationToken ct) =>
        ValueTask.FromResult<(int, int)?>(null);

    public (int Width, int Height)? TryGetCachedImageSize(string resourceId) => null;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

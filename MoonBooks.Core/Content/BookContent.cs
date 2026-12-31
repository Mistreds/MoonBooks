namespace MoonBooks.Core.Content;

public sealed record TocEntry(string Title, int ChapterIndex, int CharOffset);

public sealed record BookResource(string Id, string MediaType, byte[] Data);

public sealed class ChapterContent
{
    public required string Title { get; init; }
    public required IReadOnlyList<ContentBlock> Blocks { get; init; }
    public int PlainTextLength { get; init; }

    public string PlainText => global::MoonBooks.Core.Content.PlainText.FromBlocks(Blocks);

    public static ChapterContent Create(string title, IReadOnlyList<ContentBlock> blocks)
    {
        return new ChapterContent
        {
            Title = string.IsNullOrWhiteSpace(title) ? "Глава" : title.Trim(),
            Blocks = blocks,
            PlainTextLength = global::MoonBooks.Core.Content.PlainText.Measure(blocks),
        };
    }
}

public sealed class BookContent
{
    public IReadOnlyList<ChapterContent> Chapters { get; init; } = [];
    public IReadOnlyList<TocEntry> Toc { get; init; } = [];
    public IReadOnlyDictionary<string, BookResource> Resources { get; init; } =
        new Dictionary<string, BookResource>(StringComparer.OrdinalIgnoreCase);
    public FootnoteMap Footnotes { get; init; } = new();

    public int TotalChars => Chapters.Sum(chapter => chapter.PlainTextLength);

    public static BookContent FromLengths(IReadOnlyList<global::MoonBooks.Core.Parsing.ChapterMeta> chapters, IReadOnlyList<TocEntry> toc, FootnoteMap footnotes)
    {
        var list = new List<ChapterContent>(chapters.Count);
        foreach (var chapter in chapters)
        {
            list.Add(new ChapterContent
            {
                Title = chapter.Title,
                Blocks = [],
                PlainTextLength = chapter.PlainTextLength,
            });
        }

        return new BookContent
        {
            Chapters = list,
            Toc = toc,
            Footnotes = footnotes,
        };
    }
}

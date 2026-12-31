using Fb2.Document;
using Fb2.Document.Models;
using MoonBooks.Core.Content;
using MoonBooks.Core.Parsing;

namespace MoonBooks.Fb2Parser;

public sealed class Fb2BookSession : IBookSession
{
    private readonly Fb2Document _document;
    private readonly List<Func<IReadOnlyList<ContentBlock>>> _builders;
    private readonly ChapterCache _cache = new();

    internal Fb2BookSession(Fb2Document document)
    {
        _document = document;
        Metadata = Fb2BookParser.ReadMetadata(document);
        Footnotes = ReadNotes(document);
        (_builders, Chapters, Toc, TotalChars) = Describe(document);
    }

    public BookMetadata Metadata { get; }
    public IReadOnlyList<ChapterMeta> Chapters { get; }
    public IReadOnlyList<TocEntry> Toc { get; }
    public FootnoteMap Footnotes { get; }
    public int TotalChars { get; }

    public ValueTask<ChapterContent> GetChapterAsync(int index, CancellationToken ct)
    {
        if (_builders.Count == 0)
            return ValueTask.FromResult(ChapterContent.Create(Metadata.Title, []));
        if ((uint)index >= (uint)_builders.Count)
            throw new ArgumentOutOfRangeException(nameof(index));
        return _cache.GetAsync(index, (i, _) => Task.FromResult(ChapterContent.Create(Chapters[i].Title, _builders[i]())), ct);
    }

    public ValueTask<byte[]?> GetResourceBytesAsync(string resourceId, CancellationToken ct) =>
        ValueTask.FromResult(ReadBinary(_document, resourceId));

    public ValueTask<(int Width, int Height)?> GetImageSizeAsync(string resourceId, CancellationToken ct) =>
        ValueTask.FromResult<(int, int)?>(null);

    public (int Width, int Height)? TryGetCachedImageSize(string resourceId) => null;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static FootnoteMap ReadNotes(Fb2Document document)
    {
        var footnotes = new FootnoteMap();
        var notes = document.Bodies.FirstOrDefault(Fb2BookParser.IsNotes);
        if (notes is null)
            return footnotes;
        foreach (var section in notes.GetChildren<BodySection>())
        {
            var id = section.TryGetAttribute("id", out var idAttr) && idAttr is not null ? idAttr.Value : string.Empty;
            if (string.IsNullOrWhiteSpace(id))
                continue;
            footnotes.Add(id, Fb2BookParser.SectionTitle(section), Fb2BookParser.ReadSectionBlocks(section, nestedHeadings: true));
        }

        return footnotes;
    }

    private static (List<Func<IReadOnlyList<ContentBlock>>> Builders, List<ChapterMeta> Chapters, List<TocEntry> Toc, int TotalChars) Describe(Fb2Document document)
    {
        var builders = new List<Func<IReadOnlyList<ContentBlock>>>();
        var chapters = new List<ChapterMeta>();
        var toc = new List<TocEntry>();
        var total = 0;
        var main = document.Bodies.FirstOrDefault(body => !Fb2BookParser.IsNotes(body)) ?? document.Bodies.FirstOrDefault();
        if (main is null)
        {
            chapters.Add(new ChapterMeta(0, "Книга", 0));
            return (builders, chapters, toc, 0);
        }

        var sections = main.GetChildren<BodySection>().ToList();
        if (sections.Count == 0)
        {
            var title = Fb2BookParser.TextOf(document.Title?.GetFirstChild<BookTitle>()) ?? "Книга";
            var blocks = Fb2BookParser.ReadContainerBlocks(main, 1);
            var length = PlainText.Measure(blocks);
            builders.Add(() => Fb2BookParser.ReadContainerBlocks(main, 1));
            chapters.Add(new ChapterMeta(0, title, length));
            return (builders, chapters, toc, length);
        }

        for (var i = 0; i < sections.Count; i++)
        {
            var section = sections[i];
            var title = Fb2BookParser.SectionTitle(section);
            var blocks = Fb2BookParser.ReadSectionBlocks(section, nestedHeadings: true);
            var length = PlainText.Measure(blocks);
            builders.Add(() => Fb2BookParser.ReadSectionBlocks(section, nestedHeadings: true));
            chapters.Add(new ChapterMeta(i, title, length));
            toc.Add(new TocEntry(title, i, 0));
            total += length;
        }

        return (builders, chapters, toc, total);
    }

    private static byte[]? ReadBinary(Fb2Document document, string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        var binary = document.BinaryImages.FirstOrDefault(item =>
            item.TryGetAttribute("id", out var attr) && attr is not null && string.Equals(attr.Value, id, StringComparison.OrdinalIgnoreCase));
        if (binary is null || string.IsNullOrWhiteSpace(binary.Content))
            return null;
        try
        {
            return Convert.FromBase64String(Fb2BookParser.StripWhitespace(binary.Content));
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

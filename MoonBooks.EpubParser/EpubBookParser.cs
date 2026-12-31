using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp;
using AngleSharp.Dom;
using MoonBooks.Core.Content;
using MoonBooks.Core.Domain;
using MoonBooks.Core.Parsing;
using VersOne.Epub;

namespace MoonBooks.EpubParser;

public sealed partial class EpubBookParser : IBookParser
{
    private static readonly IReadOnlyDictionary<string, BookResource> NoResources =
        new Dictionary<string, BookResource>(StringComparer.OrdinalIgnoreCase);

    public bool CanParse(string path) =>
        path.EndsWith(".epub", StringComparison.OrdinalIgnoreCase);

    public async Task<BookMetadata> ReadMetadataAsync(Stream stream, CancellationToken ct)
    {
        var book = await EpubReader.OpenBookAsync(new NonClosingStream(stream));
        try
        {
            var cover = await book.ReadCoverAsync();
            return CreateMetadata(book.Title, book.AuthorList, book.Schema, cover);
        }
        finally
        {
            book.Dispose();
        }
    }

    public async Task<BookContent> ReadContentAsync(Stream stream, CancellationToken ct)
    {
        var book = await EpubReader.OpenBookAsync(new NonClosingStream(stream));
        var session = await EpubBookSession.CreateAsync(book, ct);
        await using (session)
        {
            var chapters = new List<ChapterContent>(session.Chapters.Count);
            for (var i = 0; i < session.Chapters.Count; i++)
                chapters.Add(await session.GetChapterAsync(i, ct));
            return new BookContent
            {
                Chapters = chapters,
                Toc = session.Toc,
                Footnotes = session.Footnotes,
            };
        }
    }

    public async Task<IBookSession> OpenSessionAsync(string path, CancellationToken ct)
    {
        var book = await EpubReader.OpenBookAsync(path);
        return await EpubBookSession.CreateAsync(book, ct);
    }

    internal static BookMetadata CreateMetadata(string? title, IReadOnlyList<string>? authors, EpubSchema schema, byte[]? cover)
    {
        var metadata = schema.Package.Metadata;
        var genres = new List<string>();
        foreach (var subject in metadata.Subjects)
        {
            foreach (var part in subject.Subject.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                genres.Add(TitleCaseFirst(part));
        }

        string? series = null;
        double? seriesIndex = null;
        foreach (var meta in metadata.MetaItems)
        {
            if (string.Equals(meta.Name, "calibre:series", StringComparison.OrdinalIgnoreCase)
                || string.Equals(meta.Property, "belongs-to-collection", StringComparison.OrdinalIgnoreCase))
                series = meta.Content;
            if (string.Equals(meta.Name, "calibre:series_index", StringComparison.OrdinalIgnoreCase)
                && double.TryParse(meta.Content, NumberStyles.Float, CultureInfo.InvariantCulture, out var index))
                seriesIndex = index;
        }

        var description = metadata.Descriptions.FirstOrDefault()?.Description;
        return new BookMetadata
        {
            Title = string.IsNullOrWhiteSpace(title) ? "Без названия" : title.Trim(),
            Authors = authors?.Where(author => !string.IsNullOrWhiteSpace(author)).Select(author => author.Trim()).ToList() ?? [],
            Series = series,
            SeriesIndex = seriesIndex,
            Genres = genres,
            Annotation = string.IsNullOrWhiteSpace(description) ? null : StripTags(description),
            Language = metadata.Languages.FirstOrDefault()?.Language,
            CoverBytes = cover,
            Format = BookFormat.Epub,
        };
    }

    internal static (List<ContentBlock> Blocks, List<Footnote> Notes) ParseHtml(string html, string chapterKey)
    {
        var blocks = new List<ContentBlock>();
        var notes = new List<Footnote>();
        if (string.IsNullOrWhiteSpace(html))
            return (blocks, notes);

        var context = BrowsingContext.New(Configuration.Default);
        var document = context.OpenAsync(req => req.Content(NormalizeXhtml(html))).GetAwaiter().GetResult();
        var body = document.Body;
        if (body is null)
            return (blocks, notes);

        foreach (var child in body.Children)
            AppendElement(child, blocks, notes, chapterKey);
        return (blocks, notes);
    }

    internal static string? FirstHeading(IReadOnlyList<ContentBlock> blocks)
    {
        var heading = blocks.OfType<HeadingBlock>().FirstOrDefault();
        if (heading is null)
            return null;
        var text = string.Concat(heading.Inlines.Select(run => run.Text)).Trim();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    internal static int IndexOfSpine(IReadOnlyList<EpubLocalTextContentFileRef> spine, string? path)
    {
        path = CleanPath(path);
        if (string.IsNullOrWhiteSpace(path))
            return -1;
        var file = Path.GetFileName(path);
        for (var i = 0; i < spine.Count; i++)
        {
            var key = CleanPath(spine[i].Key);
            var filePath = CleanPath(spine[i].FilePath);
            if (string.Equals(key, path, StringComparison.OrdinalIgnoreCase)
                || string.Equals(filePath, path, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(key), file, StringComparison.OrdinalIgnoreCase)
                || string.Equals(Path.GetFileName(filePath), file, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        return -1;
    }

    internal static string? CleanPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        var hash = path.IndexOf('#');
        if (hash >= 0)
            path = path[..hash];
        return path.Replace('\\', '/').Trim();
    }

    internal static string NormalizeXhtml(string html) => EmptyTagRegex().Replace(html, "<$1$2></$1>");

    private static void AppendElement(
        IElement element,
        List<ContentBlock> blocks,
        List<Footnote> notes,
        string chapterKey)
    {
        if (IsFootnote(element))
        {
            var id = element.Id ?? string.Empty;
            var inner = new List<ContentBlock>();
            foreach (var child in element.Children)
                AppendElement(child, inner, notes, chapterKey);
            if (inner.Count == 0 && !string.IsNullOrWhiteSpace(element.TextContent))
                inner.Add(new ParagraphBlock([new TextRun(element.TextContent.Trim())]));
            notes.Add(new Footnote(id, id, inner));
            return;
        }

        var name = element.LocalName.ToLowerInvariant();
        switch (name)
        {
            case "p":
                if (HasClass(element, "empty-line"))
                    blocks.Add(new EmptyLineBlock());
                else if (HasClassPrefix(element, "subtitle"))
                    blocks.Add(new HeadingBlock(3, ReadHtmlInlines(element)));
                else
                    blocks.Add(new ParagraphBlock(ReadHtmlInlines(element)));
                break;
            case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
                blocks.Add(new HeadingBlock(name[1] - '0', ReadHtmlInlines(element)));
                break;
            case "img":
            case "image":
                blocks.Add(new ImageBlock(ResolveImage(Href(element), chapterKey), element.GetAttribute("alt")));
                break;
            case "svg":
                foreach (var child in element.Children)
                    AppendElement(child, blocks, notes, chapterKey);
                break;
            case "blockquote":
                var quote = new List<ContentBlock>();
                foreach (var child in element.Children)
                    AppendElement(child, quote, notes, chapterKey);
                blocks.Add(new EpigraphBlock(quote));
                break;
            case "pre":
                var lines = element.TextContent.Replace("\r", "").Split('\n').Select(line => (ContentBlock)new ParagraphBlock([new TextRun(line)])).ToList();
                blocks.Add(new PoemBlock(lines));
                break;
            case "br":
                blocks.Add(new EmptyLineBlock());
                break;
            case "div" when HasClassPrefix(element, "title"):
                blocks.Add(new HeadingBlock(HasClass(element, "title") ? 1 : 2, ReadHtmlInlines(element)));
                break;
            default:
                foreach (var child in element.Children)
                    AppendElement(child, blocks, notes, chapterKey);
                if (element.Children.Length == 0 && !string.IsNullOrWhiteSpace(element.TextContent) && name is "div" or "span" or "li")
                    blocks.Add(new ParagraphBlock([new TextRun(Collapse(element.TextContent))]));
                break;
        }
    }

    private static List<TextRun> ReadHtmlInlines(IElement element)
    {
        var runs = new List<TextRun>();
        foreach (var node in element.ChildNodes)
        {
            switch (node)
            {
                case IText text:
                    var value = text.Text;
                    if (!string.IsNullOrEmpty(value))
                        runs.Add(new TextRun(NormalizeSpaces(value)));
                    break;
                case IElement child:
                    var style = child.LocalName.ToLowerInvariant() switch
                    {
                        "em" or "i" => InlineStyle.Emphasis,
                        "strong" or "b" => InlineStyle.Strong,
                        _ => InlineStyle.None,
                    };
                    if (IsNoteRef(child))
                    {
                        var href = child.GetAttribute("href") ?? string.Empty;
                        var id = href.Contains('#') ? href[(href.IndexOf('#') + 1)..] : href;
                        var label = Collapse(child.TextContent);
                        runs.Add(new TextRun(string.IsNullOrWhiteSpace(label) ? id : label, style, id));
                    }
                    else if (child.LocalName.Equals("img", StringComparison.OrdinalIgnoreCase)
                        || child.LocalName.Equals("image", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    else
                    {
                        foreach (var nested in ReadHtmlInlines(child))
                            runs.Add(nested with { Style = nested.Style | style });
                    }
                    break;
            }
        }

        return runs;
    }

    private static bool IsFootnote(IElement element)
    {
        var type = EpubType(element);
        return type.Contains("footnote", StringComparison.OrdinalIgnoreCase)
            && !type.Contains("noteref", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNoteRef(IElement element)
    {
        var type = EpubType(element);
        return type.Contains("noteref", StringComparison.OrdinalIgnoreCase)
            || string.Equals(element.GetAttribute("role"), "doc-noteref", StringComparison.OrdinalIgnoreCase);
    }

    private static string EpubType(IElement element)
    {
        foreach (var attribute in element.Attributes)
        {
            if (attribute.Name.Equals("epub:type", StringComparison.OrdinalIgnoreCase)
                || attribute.LocalName.Equals("type", StringComparison.OrdinalIgnoreCase) && attribute.Name.Contains("type", StringComparison.OrdinalIgnoreCase))
                return attribute.Value;
        }

        return element.GetAttribute("epub:type")
            ?? element.GetAttribute("type")
            ?? string.Empty;
    }

    private static string? Href(IElement element)
    {
        var href = element.GetAttribute("href")
            ?? element.GetAttribute("src")
            ?? element.GetAttribute("xlink:href");
        if (!string.IsNullOrWhiteSpace(href))
            return href;
        foreach (var attribute in element.Attributes)
        {
            if (attribute.LocalName.Equals("href", StringComparison.OrdinalIgnoreCase))
                return attribute.Value;
        }

        return null;
    }

    private static bool HasClass(IElement element, string className) =>
        ClassNames(element).Any(name => name.Equals(className, StringComparison.OrdinalIgnoreCase));

    private static bool HasClassPrefix(IElement element, string prefix) =>
        ClassNames(element).Any(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> ClassNames(IElement element)
    {
        var value = element.GetAttribute("class");
        if (string.IsNullOrWhiteSpace(value))
            yield break;
        foreach (var part in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            yield return part;
    }

    private static string ResolveImage(string? src, string chapterKey)
    {
        if (string.IsNullOrWhiteSpace(src))
            return string.Empty;
        if (NoResources.ContainsKey(src))
            return src;
        var directory = Path.GetDirectoryName(chapterKey)?.Replace('\\', '/');
        if (!string.IsNullOrEmpty(directory) && !src.Contains('/') && !src.Contains('\\'))
            return directory + "/" + src;
        return src.Replace('\\', '/');
    }

    private static string TitleCaseFirst(string value)
    {
        if (value.Length == 0)
            return value;
        return char.ToUpper(value[0], CultureInfo.CurrentCulture) + value[1..];
    }

    private static string StripTags(string html) => Collapse(TagRegex().Replace(html, " "));

    private static string Collapse(string value) =>
        string.Join(' ', value.Split((char[])null!, StringSplitOptions.RemoveEmptyEntries));

    private static string NormalizeSpaces(string value) => value.Replace('\u00A0', ' ');

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"<(title|image|p)(\s[^>]*?)?\s*/>", RegexOptions.IgnoreCase)]
    private static partial Regex EmptyTagRegex();

    private sealed class NonClosingStream : Stream
    {
        private readonly Stream _inner;

        public NonClosingStream(Stream inner) => _inner = inner;

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer, cancellationToken);

        protected override void Dispose(bool disposing)
        {
        }
    }
}

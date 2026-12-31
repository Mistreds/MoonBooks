using System.Text;
using System.Text.RegularExpressions;
using MoonBooks.Core.Content;
using MoonBooks.Core.Domain;

namespace MoonBooks.Core.Parsing;

public sealed partial class TextBookParser : IBookParser
{
    private const int ChapterLimit = 48000;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    [GeneratedRegex(@"^(?:глава|часть|книга|chapter|part)\s+(?:\d+|[ivxlcdm]+|[а-яё]+)(?:$|[.:\s—-])|^(?:пролог|эпилог|prologue|epilogue)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Heading();

    public bool CanParse(string path) => path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);

    public async Task<IBookSession> OpenSessionAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var content = await ReadContentAsync(stream, ct);
        return new MemoryBookSession(content.Chapters,
            new BookMetadata { Format = BookFormat.Txt, Title = Path.GetFileNameWithoutExtension(path) });
    }

    public async Task<BookMetadata> ReadMetadataAsync(Stream stream, CancellationToken ct)
    {
        var content = await ReadContentAsync(stream, ct);
        var first = content.Chapters[0].Blocks[0].ToPlainText();
        return new BookMetadata { Format = BookFormat.Txt, Title = first.Length <= 120 ? first : "Текст" };
    }

    public async Task<BookContent> ReadContentAsync(Stream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        buffer.Position = 0;
        string text;
        try
        {
            using var reader = new StreamReader(buffer, StrictUtf8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            text = await reader.ReadToEndAsync(ct);
        }
        catch (DecoderFallbackException)
        {
            text = CodePagesEncodingProvider.Instance.GetEncoding(1251)!.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        if (string.IsNullOrWhiteSpace(text) || text.Contains('\0'))
            throw new InvalidDataException("Пустой или двоичный файл TXT.");

        List<ChapterContent> chapters = [];
        List<ContentBlock> blocks = [];
        var title = "Начало";
        var length = 0;
        void Flush()
        {
            while (blocks.LastOrDefault() is EmptyLineBlock) blocks.RemoveAt(blocks.Count - 1);
            if (blocks.Count == 0) return;
            chapters.Add(ChapterContent.Create(title, blocks));
            blocks = [];
            length = 0;
        }

        using var lines = new StringReader(text);
        while (lines.ReadLine() is { } raw)
        {
            ct.ThrowIfCancellationRequested();
            var value = raw.TrimEnd();
            if (value.Length == 0)
            {
                if (blocks.Count > 0) blocks.Add(new EmptyLineBlock());
                continue;
            }
            if (value.Length <= 120 && Heading().IsMatch(value.Trim()))
            {
                Flush();
                title = value.Trim();
                blocks.Add(new HeadingBlock(1, [new TextRun(title)]));
                length = title.Length;
                continue;
            }
            while (value.Length > 0)
            {
                if (length >= ChapterLimit)
                {
                    Flush();
                    title = $"Раздел {chapters.Count + 1}";
                }
                var take = Math.Min(value.Length, ChapterLimit);
                if (take < value.Length)
                {
                    var space = value.LastIndexOf(' ', take);
                    if (space > ChapterLimit / 2) take = space;
                    if (char.IsHighSurrogate(value[take - 1])) take--;
                }
                blocks.Add(new ParagraphBlock([new TextRun(value[..take])]));
                length += take + 1;
                value = value[take..].TrimStart();
            }
        }
        Flush();
        return new BookContent
        {
            Chapters = chapters,
            Toc = chapters.Select((c, i) => new TocEntry(c.Title, i, 0)).ToList()
        };
    }
}

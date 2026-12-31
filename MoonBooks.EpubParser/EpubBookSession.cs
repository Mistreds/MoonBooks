using MoonBooks.Core.Content;
using MoonBooks.Core.Parsing;
using VersOne.Epub;

namespace MoonBooks.EpubParser;

public sealed class EpubBookSession : IBookSession
{
    private readonly EpubBookRef _book;
    private readonly EpubLocalTextContentFileRef[] _spine;
    private readonly List<EpubLocalByteContentFileRef> _images;
    private readonly ChapterCache _chapters = new();
    private readonly SemaphoreSlim _zip = new(1, 1);
    private bool _disposed;

    private EpubBookSession(EpubBookRef book, EpubLocalTextContentFileRef[] spine, List<EpubLocalByteContentFileRef> images)
    {
        _book = book;
        _spine = spine;
        _images = images;
    }

    public BookMetadata Metadata { get; private set; } = new();
    public IReadOnlyList<ChapterMeta> Chapters { get; private set; } = [];
    public IReadOnlyList<TocEntry> Toc { get; private set; } = [];
    public FootnoteMap Footnotes { get; } = new();
    public int TotalChars { get; private set; }

    public static async Task<EpubBookSession> CreateAsync(EpubBookRef book, CancellationToken ct)
    {
        try
        {
            var spine = (await book.GetReadingOrderAsync()).ToArray();
            var images = book.Content.Images?.Local?.ToList() ?? [];
            var session = new EpubBookSession(book, spine, images);
            await session.InitializeAsync(ct);
            return session;
        }
        catch
        {
            book.Dispose();
            throw;
        }
    }

    public ValueTask<ChapterContent> GetChapterAsync(int index, CancellationToken ct)
    {
        if (_spine.Length == 0)
            return ValueTask.FromResult(ChapterContent.Create(Metadata.Title, []));
        if ((uint)index >= (uint)_spine.Length)
            throw new ArgumentOutOfRangeException(nameof(index));
        return _chapters.GetAsync(index, LoadChapterAsync, ct);
    }

    public async ValueTask<byte[]?> GetResourceBytesAsync(string resourceId, CancellationToken ct)
    {
        var file = FindImage(resourceId);
        if (file is null)
            return null;
        await _zip.WaitAsync(ct);
        try
        {
            return await file.ReadContentAsync();
        }
        finally
        {
            _zip.Release();
        }
    }

    public ValueTask<(int Width, int Height)?> GetImageSizeAsync(string resourceId, CancellationToken ct) =>
        ValueTask.FromResult<(int, int)?>(null);

    public (int Width, int Height)? TryGetCachedImageSize(string resourceId) => null;

    public ValueTask DisposeAsync()
    {
        if (_disposed)
            return ValueTask.CompletedTask;
        _disposed = true;
        _book.Dispose();
        _zip.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task InitializeAsync(CancellationToken ct)
    {
        var cover = await _book.ReadCoverAsync();
        Metadata = EpubBookParser.CreateMetadata(_book.Title, _book.AuthorList, _book.Schema, cover);
        var titles = await ReadTocTitlesAsync();
        var metas = new List<ChapterMeta>(_spine.Length);
        var toc = new List<TocEntry>();
        var total = 0;
        for (var i = 0; i < _spine.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (blocks, notes) = await ReadBlocksAsync(i, ct);
            foreach (var note in notes)
                Footnotes.Add(note.Id, note.Title, note.Blocks);
            var title = titles.TryGetValue(i, out var fromToc) && !string.IsNullOrWhiteSpace(fromToc)
                ? fromToc
                : EpubBookParser.FirstHeading(blocks) ?? Path.GetFileNameWithoutExtension(EpubBookParser.CleanPath(_spine[i].Key) ?? _spine[i].Key);
            var length = PlainText.Measure(blocks);
            metas.Add(new ChapterMeta(i, string.IsNullOrWhiteSpace(title) ? "Глава" : title.Trim(), length));
            total += length;
        }

        if (metas.Count == 0)
        {
            metas.Add(new ChapterMeta(0, Metadata.Title, 0));
        }

        foreach (var pair in titles.OrderBy(pair => pair.Key))
            toc.Add(new TocEntry(pair.Value, pair.Key, 0));

        Chapters = metas;
        Toc = toc;
        TotalChars = total;
    }

    private async Task<Dictionary<int, string>> ReadTocTitlesAsync()
    {
        var titles = new Dictionary<int, string>();
        var navigation = await _book.GetNavigationAsync();
        if (navigation is null)
            return titles;
        Walk(navigation);
        return titles;

        void Walk(IEnumerable<EpubNavigationItemRef> items)
        {
            foreach (var item in items)
            {
                var path = item.Link?.ContentFilePath ?? item.HtmlContentFileRef?.FilePath ?? item.HtmlContentFileRef?.Key;
                var index = EpubBookParser.IndexOfSpine(_spine, path);
                if (index >= 0 && !string.IsNullOrWhiteSpace(item.Title) && !titles.ContainsKey(index))
                    titles[index] = item.Title.Trim();
                if (item.NestedItems is { Count: > 0 })
                    Walk(item.NestedItems);
            }
        }
    }

    private async Task<ChapterContent> LoadChapterAsync(int index, CancellationToken ct)
    {
        var (blocks, _) = await ReadBlocksAsync(index, ct);
        var title = index < Chapters.Count ? Chapters[index].Title : "Глава";
        return ChapterContent.Create(title, blocks);
    }

    private async Task<(List<ContentBlock> Blocks, List<Footnote> Notes)> ReadBlocksAsync(int index, CancellationToken ct)
    {
        string html;
        string key;
        await _zip.WaitAsync(ct);
        try
        {
            var file = _spine[index];
            key = file.Key;
            html = await file.ReadContentAsTextAsync() ?? string.Empty;
        }
        finally
        {
            _zip.Release();
        }

        return await Task.Run(() => EpubBookParser.ParseHtml(html, key), ct);
    }

    private EpubLocalByteContentFileRef? FindImage(string resourceId)
    {
        if (string.IsNullOrWhiteSpace(resourceId))
            return null;
        var wanted = EpubBookParser.CleanPath(resourceId) ?? resourceId;
        var fileName = Path.GetFileName(wanted);
        EpubLocalByteContentFileRef? byName = null;
        foreach (var image in _images)
        {
            var key = EpubBookParser.CleanPath(image.Key);
            var path = EpubBookParser.CleanPath(image.FilePath);
            if (string.Equals(key, wanted, StringComparison.OrdinalIgnoreCase)
                || string.Equals(path, wanted, StringComparison.OrdinalIgnoreCase)
                || (key is not null && key.EndsWith(wanted, StringComparison.OrdinalIgnoreCase))
                || (path is not null && path.EndsWith(wanted, StringComparison.OrdinalIgnoreCase)))
                return image;
            if (byName is null
                && (string.Equals(Path.GetFileName(key), fileName, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(Path.GetFileName(path), fileName, StringComparison.OrdinalIgnoreCase)))
                byName = image;
        }

        return byName;
    }
}

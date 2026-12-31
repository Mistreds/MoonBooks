using MoonBooks.Core.Content;
using MoonBooks.Core.Parsing;
using MoonBooks.Reading;
using MoonBooks.Services;
using MoonBooks.Testing;

namespace MoonBooks.Tests;

public class PageLayoutTests
{
    public PageLayoutTests() => AvaloniaTestHost.Ensure();

    [Theory]
    [InlineData(400)]
    [InlineData(500)]
    [InlineData(760)]
    public async Task Word_boundary_regression_preserves_every_character(int width)
    {
        var text = string.Join(' ', Enumerable.Repeat("Пример длинного абзаца для проверки разметки.", 120));
        var chapter = ChapterContent.Create("Тест", [new ParagraphBlock([new TextRun(text)])]);
        var engine = new PageLayoutEngine();
        var request = new PageLayoutRequest { Settings = new ReaderSettings(), ColumnWidth = width, PageHeight = 500 };
        var pages = await Task.Run(() => engine.LayoutChapter(0, chapter, request)).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(pages.Count > 1);
        var cursor = 0;
        foreach (var page in pages)
        {
            Assert.Equal(cursor, page.StartCharOffset);
            Assert.True(page.EndCharOffset > cursor);
            cursor = page.EndCharOffset;
        }
        Assert.Equal(text.Length, cursor);
        Assert.Equal(text, string.Concat(pages.SelectMany(p => p.Fragments).Select(f => f.Text)).TrimStart());
    }

    [Fact]
    public void Selection_maps_indent_and_soft_hyphens_back_to_the_original_across_pages()
    {
        var text = string.Join(" ", Enumerable.Repeat("превосходительство", 60));
        var chapter = ChapterContent.Create("Глава", [new ParagraphBlock([new TextRun(text)])]);
        var pages = new PageLayoutEngine().LayoutChapter(0, chapter, new PageLayoutRequest
        {
            Settings = new ReaderSettings { Hyphenation = true }, ColumnWidth = 250, PageHeight = 140
        });
        var fragments = pages.SelectMany(p => p.Fragments).ToList();
        Assert.True(pages.Count > 1);
        Assert.Contains(fragments, f => f.Text.Contains('\u00AD'));
        var source = 0;
        foreach (var fragment in fragments)
        {
            Assert.Equal(source, fragment.StartCharOffset);
            for (var i = 0; i < fragment.Text.Length; i++)
            {
                Assert.Equal(source, fragment.OffsetAt(i));
                var c = fragment.Text[i];
                if (c is not ('\u00AD' or '\u2003'))
                    Assert.Equal(text[source++], c);
            }
            Assert.Equal(source, fragment.OffsetAt(fragment.Text.Length));
        }
        Assert.Equal(text.Length, source);
    }

    [Fact]
    public void Long_paragraph_splits_across_pages_without_hanging()
    {
        var text = string.Join(' ', Enumerable.Repeat("оченьдлинноеслово", 2500));
        var chapter = ChapterContent.Create("Глава", [new ParagraphBlock([new TextRun(text)])]);
        var engine = new PageLayoutEngine();
        var request = new PageLayoutRequest
        {
            Settings = new ReaderSettings
            {
                FontSize = 18,
                Alignment = ReaderAlignment.Justify,
                Hyphenation = false,
            },
            ColumnWidth = 280,
            PageHeight = 220,
        };

        var started = DateTime.UtcNow;
        var pages = engine.LayoutChapter(0, chapter, request);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
        Assert.True(pages.Count > 5);
        Assert.Equal(0, pages[0].StartCharOffset);
        for (var i = 1; i < pages.Count; i++)
            Assert.True(pages[i].StartCharOffset >= pages[i - 1].EndCharOffset - 1);
        Assert.True(pages[^1].EndCharOffset <= text.Length);
        Assert.Equal(pages.Count, engine.CountChapterPages(0, chapter, request));
    }

    [Fact]
    public void Hyphenated_paragraph_still_finishes()
    {
        var text = string.Join(' ', Enumerable.Repeat("превосходительство", 400));
        var chapter = ChapterContent.Create("Глава", [new ParagraphBlock([new TextRun(text)])]);
        var engine = new PageLayoutEngine();
        var request = new PageLayoutRequest
        {
            Settings = new ReaderSettings { FontSize = 16, Hyphenation = true, Alignment = ReaderAlignment.Left },
            ColumnWidth = 240,
            PageHeight = 180,
        };

        var pages = engine.LayoutChapter(0, chapter, request);
        Assert.True(pages.Count > 1);
        Assert.Equal(pages.Count, engine.CountChapterPages(0, chapter, request));
    }

    [Fact]
    public async Task Background_page_count_is_exact_and_cached()
    {
        var chapters = new List<ChapterContent>();
        for (var i = 0; i < 3; i++)
        {
            var text = string.Join(' ', Enumerable.Repeat("абзац " + i, 180));
            chapters.Add(ChapterContent.Create("Глава " + (i + 1), [new ParagraphBlock([new TextRun(text)])]));
        }

        await using var session = new MemoryBookSession(chapters);
        var cache = Path.Combine(Path.GetTempPath(), "moonbooks-pages-" + Guid.NewGuid().ToString("N"));
        var request = new PageLayoutRequest
        {
            Settings = new ReaderSettings { FontSize = 18, Hyphenation = false },
            ColumnWidth = 360,
            PageHeight = 280,
        };

        using var first = new BookPaginator();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        first.Updated += () =>
        {
            if (first.IsComplete)
                done.TrySetResult();
        };
        first.Restart(session, "abc123", request, spread: false, cache);
        await done.Task.WaitAsync(TimeSpan.FromSeconds(20));

        var expected = new PageLayoutEngine();
        var counts = new int[chapters.Count];
        for (var i = 0; i < chapters.Count; i++)
        {
            counts[i] = first.ChapterPageCount(i);
            Assert.Equal(expected.CountChapterPages(i, chapters[i], request), counts[i]);
            Assert.True(counts[i] > 0);
        }

        Assert.Equal(counts.Sum(), first.TotalPages);
        Assert.Equal(counts[0], first.KnownPagesBefore(1));

        using var second = new BookPaginator();
        var cached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        second.Updated += () =>
        {
            if (second.IsComplete)
                cached.TrySetResult();
        };
        second.Restart(session, "abc123", request, spread: false, cache);
        await cached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (var i = 0; i < counts.Length; i++)
            Assert.Equal(counts[i], second.ChapterPageCount(i));

        try
        {
            if (Directory.Exists(cache))
                Directory.Delete(cache, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Larger_line_spacing_creates_more_pages()
    {
        var text = string.Join(' ', Enumerable.Repeat("строка книги", 800));
        var chapter = ChapterContent.Create("Глава", [new ParagraphBlock([new TextRun(text)])]);
        var tight = Layout(chapter, lineSpacing: 1.0, paragraphSpacing: 0);
        var loose = Layout(chapter, lineSpacing: 2.2, paragraphSpacing: 0);
        Assert.True(loose.Count > tight.Count);
    }

    [Fact]
    public void Paragraph_spacing_creates_more_pages()
    {
        var blocks = Enumerable.Range(0, 24)
            .Select(index => (ContentBlock)new ParagraphBlock([new TextRun("Абзац номер " + index + ".")]))
            .ToArray();
        var chapter = ChapterContent.Create("Глава", blocks);
        var tight = Layout(chapter, lineSpacing: 1.2, paragraphSpacing: 0);
        var loose = Layout(chapter, lineSpacing: 1.2, paragraphSpacing: 1.5);
        Assert.True(loose.Count > tight.Count);
    }

    [Fact]
    public void Reader_snap_stays_inside_step_and_range()
    {
        Assert.Equal(1.55, ReaderSettings.Snap(1.53, 1, 2.4, 0.05));
        Assert.Equal(1, ReaderSettings.Snap(0.2, 1, 2.4, 0.05));
        Assert.Equal(16, ReaderSettings.Snap(1, 16, 120, 4));
        Assert.Equal(35, ReaderSettings.Snap(80, 5, 35, 1));
    }

    private static IReadOnlyList<PageSlice> Layout(ChapterContent chapter, double lineSpacing, double paragraphSpacing)
    {
        var engine = new PageLayoutEngine();
        return engine.LayoutChapter(0, chapter, new PageLayoutRequest
        {
            Settings = new ReaderSettings
            {
                FontSize = 18,
                LineSpacingFactor = lineSpacing,
                ParagraphSpacingFactor = paragraphSpacing,
                Hyphenation = false,
                Alignment = ReaderAlignment.Left,
            },
            ColumnWidth = 320,
            PageHeight = 220,
        });
    }
}

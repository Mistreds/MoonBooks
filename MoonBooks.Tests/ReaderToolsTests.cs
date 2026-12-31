using MoonBooks.Core.Content;
using MoonBooks.Core.Parsing;
using MoonBooks.Core.Reading;
using MoonBooks.Reading;
using MoonBooks.Services;

namespace MoonBooks.Tests;

public class ReaderToolsTests
{
    private static ChapterContent Chapter(string text) => ChapterContent.Create("Глава",
        [new ParagraphBlock([new TextRun(text)])]);

    [Fact]
    public async Task Installed_windows_voice_synthesizes_text_to_memory_without_speaker_output()
    {
        if (!OperatingSystem.IsWindows())
            return;
        using var buffer = new MemoryStream();
        using (var player = new SpeechPlayer(buffer))
        {
            var voices = player.Voices("ru");
            if (voices.Count == 0)
                return;
            var done = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            player.Finished += error => done.TrySetResult(error);
            player.Play("Ветер с моря. Проверка чтения.", voices[0], rate: 1);
            Assert.Null(await done.Task.WaitAsync(TimeSpan.FromSeconds(15)));
        }
        var audio = buffer.ToArray();
        Assert.True(audio.Length > 1024);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(audio, 0, 4));
    }

    [Fact]
    public async Task Search_ignores_case_but_returns_original_text_and_offsets_in_chapter_order()
    {
        await using var book = new MemoryBookSession([Chapter("Маяк и маяк"), Chapter("Нет"), Chapter("На МАЯК!")]);
        var hits = await ReaderTools.SearchAsync(book, "  маяк  ", default);
        Assert.Equal([new BookPosition(0, 0), new(0, 7), new(2, 3)], hits.Select(hit => hit.Position));
        Assert.All(hits, hit => Assert.Equal(4, hit.Length));
        Assert.Contains("МАЯК!", hits.Last().Title);
        Assert.Empty(await ReaderTools.SearchAsync(book, " ", default));
        Assert.Empty(await ReaderTools.SearchAsync(book, "парус", default));
    }

    [Fact]
    public async Task Search_is_cancellable_and_limits_common_matches()
    {
        await using var book = new MemoryBookSession([Chapter(new string('я', 1000))]);
        var hits = await ReaderTools.SearchAsync(book, "я", default);
        Assert.Equal(ReaderTools.ResultLimit, hits.Count);
        Assert.Equal(ReaderTools.ResultLimit - 1, hits.Last().Position.CharOffset);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => ReaderTools.SearchAsync(book, "я", new CancellationToken(canceled: true)));
    }

    [Fact]
    public void Highlights_are_bound_to_book_chapter_and_unchanged_quotation()
    {
        LocalNote Note(long book = 1, int chapter = 0, int offset = 3, string quote = "море") =>
            new() { BookId = book, ChapterIndex = chapter, CharOffset = offset, Quote = quote, Color = HighlightColor.Rose };
        var marks = ReaderTools.MarksFor("На море",
            [Note(), Note(2), Note(chapter: 1), Note(offset: -1), Note(offset: int.MaxValue), Note(quote: "горе")], 1, 0);
        Assert.Equal(new TextMark(3, 4, HighlightColor.Rose), Assert.Single(marks));
    }
}

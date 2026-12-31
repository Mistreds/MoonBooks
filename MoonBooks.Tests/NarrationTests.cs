using System.Text.Json;
using MoonBooks.Core.Content;
using MoonBooks.Core.Parsing;
using MoonBooks.Narration;

namespace MoonBooks.Tests;

public sealed class NarrationTests
{
    private const string Sample = "Над рекой вставало солнце.\r\n— Уже светает! — заметила Нина. — Видишь?\n— Вижу, — ответил Павел.";
    private static ScriptChapter Split() => ScriptChapter.Split(0, "Река", Sample);

    [Fact]
    public void Dialogue_keeps_author_asides_and_exact_utf16_offsets()
    {
        var lines = Split().Lines;
        Assert.Equal(["Над рекой вставало солнце.", "Уже светает!", "заметила Нина.", "Видишь?", "Вижу,", "ответил Павел."],
            lines.Select(l => l.Text));
        Assert.Equal([false, true, false, true, true, false], lines.Select(l => l.Dialogue));
        Assert.All(lines, l => Assert.Equal(l.Text, Sample.Substring(l.Offset, l.Text.Length)));
        Assert.Equal(SpeechLine.Narrator, lines[2].Role);
    }

    [Fact]
    public void Speech_in_quotes_is_distinct_from_book_titles_and_ordinary_dashes()
    {
        var chapter = ScriptChapter.Split(0, "", "📚 Роман «Река» — мой любимый.\nОна сказала: «Пора домой!»\n— Это — правда.");
        Assert.Equal(["Пора домой!", "Это — правда."], chapter.Lines.Where(l => l.Dialogue).Select(l => l.Text));
        Assert.Equal("Она сказала:", chapter.Lines[1].Text);
    }

    [Fact]
    public void Chat_task_has_context_but_no_file_paths_and_late_import_preserves_manual_role()
    {
        var chapter = Split();
        var cues = CodexRoles.Cues([chapter]).ToArray();
        using var task = JsonDocument.Parse(CodexRoles.Prompt(cues, []));
        Assert.Equal(3, task.RootElement.GetProperty("cues").GetArrayLength());
        Assert.Equal("заметила Нина.", cues[0].After);
        Assert.False(task.RootElement.TryGetProperty("directory", out _));
        chapter.Lines[1].Role = "Ирина";
        var roles = cues.Select((cue, i) => new { id = cue.Id, role = i < 2 ? "Нина" : "Павел" });
        var count = CodexRoles.Apply(JsonSerializer.Serialize(new { assignments = roles }), [chapter]);
        Assert.Equal(2, count);
        Assert.Equal(["Ирина", "Нина", "Павел"], CodexRoles.Cast([chapter]));
        Assert.Equal(2, CodexRoles.Cues([chapter]).Count());
        chapter.Lines[1].Reset();
        Assert.Equal(3, CodexRoles.Cues([chapter]).Count());
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("duplicate")]
    [InlineData("badName")]
    [InlineData("missing")]
    public void Invalid_codex_batch_never_partially_applies(string failure)
    {
        var chapter = Split();
        var cues = CodexRoles.Cues([chapter]).ToArray();
        var entries = cues.Select(c => new CodexRoles.Reply(c.Id, "Мария")).ToList();
        if (failure == "foreign") entries[^1] = new("other", "Марк");
        if (failure == "duplicate") entries[^1] = entries[0];
        if (failure == "badName") entries[^1] = new(entries[^1].Id, "../file");
        if (failure == "missing") entries.RemoveAt(2);
        var json = JsonSerializer.Serialize(new { assignments = entries });
        Assert.Throws<InvalidDataException>(() => CodexRoles.Apply(json, [chapter], cues));
        Assert.Empty(CodexRoles.Cast([chapter]));
    }

    [Fact]
    public async Task Assignments_are_local_per_book_and_changed_text_invalidates_stale_roles()
    {
        var dir = Directory.CreateTempSubdirectory("moonbooks-lines-");
        try
        {
            static ChapterContent Chapter(string text) => ChapterContent.Create("Река",
                [new ParagraphBlock([new TextRun(text)])]);
            await using var a = new MemoryBookSession([Chapter(Sample)]);
            var book = new NarrationProject(a, 0, dir.FullName, "a");
            var lines = await book.LoadAsync(0, default);
            lines.Lines[1].Role = "Нина";
            lines.Lines[4].Assign("Павел", false);
            book.Save(lines);
            var reloaded = await book.LoadAsync(0, default);
            Assert.Equal("Нина", reloaded.Lines[1].Role);
            Assert.True(reloaded.Lines[1].Locked);
            Assert.False(reloaded.Lines[4].Locked);
            Assert.Equal("Павел", reloaded.Lines[4].Role);
            Assert.DoesNotContain("светает", await File.ReadAllTextAsync(Directory.GetFiles(book.DirectoryPath).Single()));
            var other = new NarrationProject(a, 0, dir.FullName, "b");
            Assert.Empty(CodexRoles.Cast([await other.LoadAsync(0, default)]));
            await using var b = new MemoryBookSession([Chapter(Sample.Replace("светает", "темнеет"))]);
            var edited = await new NarrationProject(b, 0, dir.FullName, "a").LoadAsync(0, default);
            Assert.Equal(SpeechLine.Unknown, edited.Lines[1].Role);
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void Job_can_be_sent_to_offline_python_with_no_source_path_or_reactive_state()
    {
        var chapter = Split();
        chapter.Lines[1].Role = "Павел";
        var job = new NarrationJob("render", "output", [chapter]);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(job, JsonSerializerOptions.Web));
        var entry = json.RootElement.GetProperty("chapters")[0].GetProperty("lines")[1];
        Assert.Equal("Павел", entry.GetProperty("role").GetString());
        Assert.True(entry.GetProperty("locked").GetBoolean());
        Assert.Equal(4, entry.EnumerateObject().Count());
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "Narration", "worker.py")));
    }

    [Fact]
    public void Windows_role_preview_and_export_produce_playable_nonempty_pcm()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var voice = new System.Speech.Synthesis.SpeechSynthesizer();
        if (voice.GetInstalledVoices().Count == 0) return;
        Assert.Equal(1d, WindowsNarrator.Speed(SpeechLine.Narrator, 100));
        Assert.Equal(WindowsNarrator.Speed("Павел", 60), WindowsNarrator.Speed(" павел ", 60));
        Assert.NotEqual(WindowsNarrator.Speed("Нина", 60), WindowsNarrator.Speed("Павел", 60));
        var dir = Directory.CreateTempSubdirectory("moonbooks-testwav-");
        try
        {
            var c = Split();
            c.Lines[1].Role = c.Lines[3].Role = "Нина";
            c.Lines[4].Role = "Павел";
            foreach (var action in new[] { "preview", "render" })
            {
                WindowsNarrator.Render(new(action, dir.FullName, [c]), new Progress<WorkerEvent>(), default);
                var path = Path.Combine(dir.FullName, action == "preview" ? "preview.wav" : "0001.wav");
                var wave = File.ReadAllBytes(path);
                Assert.True(wave.Length > 44000);
                Assert.True(wave.AsSpan().StartsWith("RIFF"u8));
                Assert.Equal(wave.Length - 44, BitConverter.ToInt32(wave, 40));
                Assert.True(wave.AsSpan(44).ContainsAnyExcept((byte)0));
                if (Environment.GetEnvironmentVariable("MOONBOOKS_TEST_OUTPUT") is { } folder)
                    File.Copy(path, Path.Combine(folder, Path.GetFileName(path)), true);
            }
            Assert.Throws<OperationCanceledException>(() =>
            {
                if (OperatingSystem.IsWindows()) WindowsNarrator.Render(
                    new("render", dir.FullName, [c]), new Progress<WorkerEvent>(), new CancellationToken(true));
            });
            Assert.Empty(Directory.GetFiles(dir.FullName, "*.tmp"));
        }
        finally { dir.Delete(true); }
    }
}

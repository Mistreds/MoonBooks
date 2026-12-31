using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Threading;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using MoonBooks.Services;
using MoonBooks.Narration;
using MoonBooks.ViewModels;
using MoonBooks.Tests;
using MoonBooks.Views;
using ReactiveUI.Avalonia;
using Xunit;

namespace MoonBooks.UiTests;

public class ReaderInteractionTests
{
    // A separate test process keeps the Avalonia dispatcher and ReactiveUI schedulers
    // isolated from the unit tests that measure text using the native platform.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
        .WithInterFont().UseReactiveUI(_ => { });

    [Fact]
    public async Task Read_select_annotate_search_scroll_and_reopen_in_a_temporary_library()
    {
        var dir = Directory.CreateTempSubdirectory("moonbooks-ui-");
        try
        {
            await Task.Run(() =>
            {
                BuildAvaloniaApp().SetupWithoutStarting();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(35));
                var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Dispatcher.UIThread.Post(async () =>
                {
                    try
                    {
                        await ExerciseReaderAsync(new AppPaths(dir.FullName, Path.Combine(dir.FullName, "library")));
                        finished.TrySetResult();
                    }
                    catch (Exception ex) { finished.TrySetException(ex); }
                    finally { timeout.Cancel(); }
                });
                Dispatcher.UIThread.MainLoop(timeout.Token);
                if (!finished.Task.IsCompleted)
                    throw new TimeoutException("Reader UI did not finish in time.");
                return finished.Task;
            }).WaitAsync(TimeSpan.FromSeconds(40));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            dir.Delete(recursive: true);
        }
    }

    private static async Task ExerciseReaderAsync(AppPaths paths)
    {
        using var host = App.CreateHost(paths);
        var shell = host.Services.GetRequiredService<ShellViewModel>();
        var settings = host.Services.GetRequiredService<ISettingsService>();
        await settings.UpdateAsync(s => s.WatchLibrary = false);
        var window = new MainWindow { DataContext = shell, Width = 1200, Height = 800 };
        window.Show();
        try
        {
            await shell.InitializeAsync();
            var body = string.Concat(Enumerable.Repeat("<p>Ветер с моря гнал над городом тонкие белые облака.</p>", 60));
            var file = Path.Combine(paths.DefaultLibraryPath, "Маяк.fb2");
            await File.WriteAllTextAsync(file, $"""
                <FictionBook xmlns="http://www.gribuser.ru/xml/fictionbook/2.0">
                  <description><title-info><book-title>Маяк</book-title><lang>ru</lang></title-info></description>
                  <body><section><title><p>Порт</p></title><p>— Слышишь? — спросила Нина.</p><p>— Слышу, — ответил Павел.</p>{body}</section>
                  <section><title><p>Берег</p></title><p>Корабль</p>{body}</section></body>
                </FictionBook>
                """);
            await shell.Library.ImportPathsAsync([file]);
            await shell.Library.SetViewModeCommand.Execute(LibraryViewMode.Shelves).FirstAsync();
            var card = Assert.Single(shell.Library.Books);
            Assert.Contains(shell.Library.ShelfRows, row => row.Books.Any(c => c.Id == card.Id));
            shell.Library.SearchText = "Нет совпадений";
            await UntilAsync(() => shell.Library.IsSearchMiss);
            Assert.Empty(shell.Library.ShelfRows);
            shell.Library.SearchText = "";
            await UntilAsync(() => shell.Library.Books.Count == 1);

            await shell.OpenBookAsync(card.Id);
            var reader = Assert.IsType<ReaderViewModel>(shell.CurrentPage);
            await UntilAsync(() => reader.Spread && window.GetVisualDescendants().OfType<ReaderView>().Any());
            var view = window.GetVisualDescendants().OfType<ReaderView>().Single();
            window.UpdateLayout();
            view.Focus();
            Press(Key.F11);
            Assert.Equal(WindowState.FullScreen, window.WindowState);
            Press(Key.Escape);
            Assert.Equal(WindowState.Normal, window.WindowState);
            Press(Key.L, RawInputModifiers.Control);
            Assert.True(reader.ShowRuler);
            reader.RulerIndex = (int)ReadingRuler.Focus;
            reader.Warmth = 35;
            Assert.True(view.FindControl<Border>("RulerTop")!.IsVisible);
            var band = view.FindControl<Border>("RulerBand")!;
            var y = band.Margin.Top;
            Press(Key.Down, RawInputModifiers.Alt);
            Assert.True(band.Margin.Top > y);
            Press(Key.R, RawInputModifiers.Control | RawInputModifiers.Shift);
            await UntilAsync(() => window.OwnedWindows.OfType<NarrationWindow>().Any());
            var studio = window.OwnedWindows.OfType<NarrationWindow>().Single();
            var list = studio.FindControl<ListBox>("Lines")!;
            await UntilAsync(() => list.Items.Count > 0 && list.IsEffectivelyEnabled);
            var cue = list.Items.OfType<SpeechLine>().First(l => l.Dialogue);
            Assert.Equal("Слышишь?", cue.Text);
            cue.Role = "Нина";
            studio.FindControl<CheckBox>("WholeBook")!.IsChecked = true;
            await UntilAsync(() => studio.FindControl<ComboBox>("ChapterPicker")!.ItemCount == 2 && list.IsEffectivelyEnabled);
            Assert.Equal("Нина", list.Items.OfType<SpeechLine>().First(l => l.Dialogue).Role);
            studio.UpdateLayout();
            if (Environment.GetEnvironmentVariable("MOONBOOKS_TEST_OUTPUT") is { } folder)
            {
                using var screenshot = studio.CaptureRenderedFrame();
                screenshot?.Save(Path.Combine(folder, "studio.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
            }
            studio.Close();
            await UntilAsync(() => !window.OwnedWindows.OfType<NarrationWindow>().Any());
            view.Focus();
            if (OperatingSystem.IsWindows())
            {
                Press(Key.R, RawInputModifiers.Control);
                Assert.True(reader.IsSpeechPanel);
                Press(Key.Escape);
                Assert.False(reader.IsSpeechPanel);
            }
            Press(Key.D, RawInputModifiers.Control);
            await UntilAsync(() => reader.IsBookmarked);

            var text = view.GetVisualDescendants().OfType<SelectableTextBlock>()
                .First(t => t.IsEffectivelyVisible && t.Text?.Contains("Ветер") == true);
            var start = text.Text!.IndexOf("Ветер", StringComparison.Ordinal);
            const string phrase = "Ветер с моря";
            Point At(int index)
            {
                var rect = text.TextLayout.HitTestTextPosition(index);
                return text.TranslatePoint(new Point(rect.Left + 0.1, rect.Center.Y), window)!.Value;
            }
            window.MouseMove(At(start));
            window.MouseDown(At(start), MouseButton.Left);
            window.MouseMove(At(start + phrase.Length), RawInputModifiers.LeftMouseButton);
            window.MouseUp(At(start + phrase.Length), MouseButton.Left);
            Assert.True(view.FindControl<Border>("SelectionBar")!.IsVisible);
            Click("Выделить и записать");
            Assert.Equal(phrase, reader.Quote);
            reader.NoteText = "Начало главы";
            reader.Color = HighlightColor.Mint;
            Click("Сохранить выделение");
            await UntilAsync(() => !reader.HasPanel && reader.Marks.Count == 1);
            Assert.Equal(HighlightColor.Mint, reader.Marks[0].Color);
            Press(Key.N, RawInputModifiers.Control);
            Assert.True(reader.IsNight);

            window.Width = 780;
            await UntilAsync(() => !reader.Spread);
            Press(Key.F, RawInputModifiers.Control);
            Assert.True(reader.IsSearch);
            reader.Query = "корабль";
            await UntilAsync(() => reader.Links.Count == 1);
            reader.Navigate(Assert.Single(reader.Links));
            await UntilAsync(() => reader.ChapterTitle == "Берег");
            Assert.Equal(1, reader.ChapterIndex);
            reader.AutoScrollSpeed = 100;
            reader.AutoModeIndex = (int)AutoScrollMode.Line;
            reader.StartAutoScroll();
            await UntilAsync(() => reader.CharOffset > 0);
            Press(Key.Space);
            Assert.False(reader.AutoScrolling);
            Assert.False(reader.ScrollMode);
            var position = (reader.ChapterIndex, reader.CharOffset);
            await shell.ShowLibraryAsync();
            await shell.OpenBookAsync(card.Id);
            var restored = Assert.IsType<ReaderViewModel>(shell.CurrentPage);
            Assert.Equal(position, (restored.ChapterIndex, restored.CharOffset));
            Assert.True(restored.IsNight);
            var saved = new SettingsService(paths).Current;
            Assert.Equal(ReadingRuler.Focus, saved.Reader.Ruler);
            Assert.Equal(35, saved.Reader.Warmth);
            Assert.Equal(AutoScrollMode.Line, saved.Reader.AutoScrollMode);
            Assert.Single(saved.Bookmarks);
            Assert.Equal(phrase, Assert.Single(saved.Notes).Quote);
            Assert.Equal("Начало главы", saved.Notes[0].Text);
            restored.Panel = ReaderPanel.Notes;
            Assert.True(restored.CanExportNotes);
            Assert.Contains("> Ветер с моря", MoonBooks.Reading.ReaderTools.NotesMarkdown(restored.Title, restored.Links));
            await restored.RemoveLinkAsync(Assert.Single(restored.Links));
            Assert.False(restored.CanExportNotes);
            Assert.Empty(new SettingsService(paths).Current.Notes);

            await shell.ShowLibraryAsync();
            var epubFile = EpubSamples.WriteSampleEpub(Path.Combine(paths.DefaultLibraryPath, "note.epub"));
            await shell.Library.ImportPathsAsync([epubFile]);
            var epub = shell.Library.Books.Single(c => c.Format == "EPUB");
            await shell.OpenBookAsync(epub.Id);
            var epubReader = Assert.IsType<ReaderViewModel>(shell.CurrentPage);
            await UntilAsync(() => epubReader.CurrentChapterText.Contains("Hello paragraph.") &&
                window.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "1")));
            Click("1");
            Assert.True(epubReader.HasFootnote);
            Assert.Contains("A note.", epubReader.Footnote);
            Click("Закрыть");
            Assert.False(epubReader.HasFootnote);
        }
        finally
        {
            await shell.ShutdownAsync();
            window.Close();
        }

        void Press(Key key, RawInputModifiers modifiers = RawInputModifiers.None)
        {
            window.KeyPress(key, modifiers, PhysicalKey.None, null);
            window.KeyRelease(key, modifiers, PhysicalKey.None, null);
        }

        void Click(string caption)
        {
            window.UpdateLayout();
            var target = window.GetVisualDescendants().OfType<Button>()
                .Single(b => b.IsEffectivelyVisible && Equals(b.Content, caption));
            var point = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), window)!.Value;
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
        }
    }

    private static async Task UntilAsync(Func<bool> ready, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(ready))] string? condition = null)
    {
        var deadline = Environment.TickCount64 + 8000;
        while (!ready() && Environment.TickCount64 < deadline)
            await Task.Delay(20);
        Assert.True(ready(), condition);
    }
}

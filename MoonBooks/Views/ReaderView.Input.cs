using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MoonBooks.Reading;
using MoonBooks.ViewModels;

namespace MoonBooks.Views;

public partial class ReaderView
{
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(15) };
    private WindowState _beforeFullscreen;
    private Point? _pressed;
    private double _initialBrightness;
    private bool _changingBrightness;
    private SelectableTextBlock? _selection;
    private int _selectionStart;
    private int _selectionLength;
    private string _selectedText = "";

    private void Unsubscribe()
    {
        if (_subscribed is null)
            return;
        _subscribed.PropertyChanged -= OnViewModelPropertyChanged;
        _subscribed = null;
    }

    private static bool IsButton(object? source) =>
        source is Button || source is Visual v && v.FindAncestorOfType<Button>() is not null;

    private void Surface_OnPointerMoved(object? sender, PointerEventArgs e)
    {
        var point = e.GetPosition(Surface);
        if (_subscribed is not { } vm || vm.HasPanel)
            return;
        if (vm.ShowRuler && point.X > 36 && point.Y >= 58 && point.Y <= Bounds.Height - 95)
            PlaceRuler(point.Y);
        if (_pressed is { X: < 36 } start && e.GetCurrentPoint(Surface).Properties.IsLeftButtonPressed &&
            Math.Abs(point.Y - start.Y) > 5)
        {
            _changingBrightness = true;
            vm.Brightness = _initialBrightness + 100 * (start.Y - point.Y) / Math.Max(1, Bounds.Height);
            e.Handled = true;
        }
        else if (!vm.AutoScrolling && (point.Y < 58 || point.Y > Bounds.Height - 100))
            ShowBars();
    }

    private void Reading_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _pressed = null;
        if (_subscribed is not { } vm || IsButton(e.Source) || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        if (vm.AutoScrolling)
        {
            vm.StopAutoScroll();
            ShowBars();
            e.Handled = true;
            return;
        }
        if (vm.HasFootnote)
        {
            vm.CloseFootnoteCommand.Execute().Subscribe();
            e.Handled = true;
            return;
        }
        ClearSelection();
        _pressed = e.GetPosition(Surface);
        _changingBrightness = false;
        _initialBrightness = vm.Brightness;
    }

    private void Reading_OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_subscribed is not { } vm || _pressed is not { } start)
            return;
        _pressed = null;
        if (_changingBrightness || IsButton(e.Source))
            return;
        var end = e.GetPosition(Surface);
        var delta = end - start;
        if (e.Pointer.Type != PointerType.Mouse && Math.Abs(delta.X) > 60 && Math.Abs(delta.X) > Math.Abs(delta.Y) * 1.5)
        {
            if (vm.ScrollMode)
                vm.ChangeChapter(delta.X < 0 ? 1 : -1);
            else
                RequestTurn(delta.X < 0 ? 1 : -1);
            e.Handled = true;
            return;
        }
        var block = e.Source as SelectableTextBlock ?? (e.Source as Visual)?.FindAncestorOfType<SelectableTextBlock>();
        if (block is not null && ShowSelection(block, vm))
            return;
        if (Math.Abs(delta.X) > 6 || Math.Abs(delta.Y) > 6)
            return;
        Focus();
        if (!vm.ScrollMode && start.X <= vm.TapZonePixels)
            RequestTurn(vm.ReverseTapZones ? 1 : -1);
        else if (!vm.ScrollMode && start.X >= Bounds.Width - vm.TapZonePixels)
            RequestTurn(vm.ReverseTapZones ? -1 : 1);
        else if (vm.BarsVisible)
            vm.BarsVisible = false;
        else
            ShowBars();
        e.Handled = true;
    }

    private bool ShowSelection(SelectableTextBlock block, ReaderViewModel vm)
    {
        var first = Math.Min(block.SelectionStart, block.SelectionEnd);
        var last = Math.Max(block.SelectionStart, block.SelectionEnd);
        if (first == last)
            return false;
        if (block.Tag is PageFragment fragment)
        {
            first = fragment.OffsetAt(first);
            last = fragment.OffsetAt(last);
        }
        if (first < 0 || last <= first || last > vm.CurrentChapterText.Length)
            return false;
        _selectedText = vm.CurrentChapterText[first..last];
        if (string.IsNullOrWhiteSpace(_selectedText))
            return false;
        _selection = block;
        _selectionStart = first;
        _selectionLength = last - first;
        SelectionBar.IsVisible = true;
        return true;
    }

    private void ClearSelection()
    {
        SelectionBar.IsVisible = false;
        _selection?.ClearSelection();
        _selection = null;
        _selectedText = "";
    }

    private void ClearSelection_OnClick(object? sender, RoutedEventArgs e) => ClearSelection();

    private async void Copy_OnClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(_selectedText);
        ClearSelection();
    }

    private void Annotate_OnClick(object? sender, RoutedEventArgs e)
    {
        _subscribed?.EditNote(_selectionStart, _selectionLength);
        ClearSelection();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_subscribed is not { } vm)
            return;
        if (e.Key == Key.Escape)
        {
            if (vm.HasPanel) vm.Panel = ReaderPanel.None;
            else if (SelectionBar.IsVisible) ClearSelection();
            else if (vm.HasFootnote) vm.CloseFootnoteCommand.Execute().Subscribe();
            else if (vm.AutoScrolling) vm.StopAutoScroll();
            else if (vm.Speaking) vm.StopSpeech();
            else if (TopLevel.GetTopLevel(this) is Window { WindowState: WindowState.FullScreen }) ToggleFullscreen();
            else ShowBars();
        }
        else if (e.Key == Key.F11) ToggleFullscreen();
        else if (e.Key == Key.F && e.KeyModifiers.HasFlag(KeyModifiers.Control)) vm.Panel = ReaderPanel.Search;
        else if (e.Key == Key.R && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift)) OpenNarration();
        else if (vm.HasPanel) return;
        else if (e.Key == Key.L && e.KeyModifiers.HasFlag(KeyModifiers.Control)) vm.ShowRuler = !vm.ShowRuler;
        else if (vm.ShowRuler && e.KeyModifiers.HasFlag(KeyModifiers.Alt) && e.Key is Key.Up or Key.Down)
            PlaceRuler((_rulerY ?? Bounds.Height / 2) + vm.FontSize * vm.LineSpacingFactor * (e.Key == Key.Up ? -1 : 1));
        else if (e.Key == Key.N && e.KeyModifiers.HasFlag(KeyModifiers.Control)) vm.ToggleNight();
        else if (e.Key == Key.D && e.KeyModifiers.HasFlag(KeyModifiers.Control)) vm.ToggleBookmarkCommand.Execute().Subscribe();
        else if (e.Key == Key.R && e.KeyModifiers.HasFlag(KeyModifiers.Control) && vm.SupportsSpeech) vm.OpenSpeech();
        else if (e.Key == Key.Space && vm.Speaking) vm.PauseSpeech();
        else if (e.Key == Key.Space && vm.AutoScrolling) { vm.StopAutoScroll(); ShowBars(); }
        else if (e.Key is Key.OemPlus or Key.Add) vm.FontSize++;
        else if (e.Key is Key.OemMinus or Key.Subtract) vm.FontSize--;
        else if (e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.Key is Key.Left or Key.Right)
            vm.ChangeChapter(e.Key == Key.Left ? -1 : 1);
        else if (e.Key is Key.Right or Key.PageDown or Key.Space) Advance(1);
        else if (e.Key is Key.Left or Key.PageUp) Advance(-1);
        else return;
        e.Handled = true;
    }

    private void Surface_OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (_subscribed is not { } vm || vm.HasPanel || e.Delta.Y == 0)
            return;
        var direction = e.Delta.Y < 0 ? 1 : -1;
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
            vm.FontSize -= direction;
        else if (!vm.ScrollMode)
            RequestTurn(direction);
        else if (AtBoundary(direction))
            vm.ChangeChapter(direction, atEnd: direction < 0);
        else
            return;
        e.Handled = true;
    }

    private void Panel_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_subscribed is not { } vm || sender is not Button { Tag: string value } || !Enum.TryParse<ReaderPanel>(value, out var panel))
            return;
        vm.Panel = panel;
        if (panel == ReaderPanel.Contents)
            Dispatcher.UIThread.Post(() => LinkList.ScrollIntoView(vm.ChapterIndex));
    }

    private void Options_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_subscribed is not { } vm) return;
        vm.Panel = ReaderPanel.Appearance;
        Dispatcher.UIThread.Post(() => OptionsScroll.Offset = new Vector(0, ColumnsSection.Bounds.Y), DispatcherPriority.Background);
    }

    private void Dismiss_OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_subscribed is { } vm) vm.Panel = ReaderPanel.None;
        e.Handled = true;
    }

    private void ClosePanel_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_subscribed is { } vm) vm.Panel = ReaderPanel.None;
    }

    private void Link_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ReaderLink link }) _subscribed?.Navigate(link);
    }

    private void EditLink_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ReaderLink { Note: { } note } }) _subscribed?.EditNote(0, 0, note);
    }

    private async void RemoveLink_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ReaderLink link } && _subscribed is { } vm)
            await vm.RemoveLinkAsync(link);
    }

    private async void SaveNote_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_subscribed is { } vm) await vm.SaveNoteAsync();
    }

    private void Speech_OnClick(object? sender, RoutedEventArgs e) => _subscribed?.OpenSpeech();

    private async void ExportNotes_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_subscribed is not { CanExportNotes: true } vm || TopLevel.GetTopLevel(this) is not { } owner)
            return;
        var text = ReaderTools.NotesMarkdown(vm.Title, vm.Links);
        try
        {
            var file = await owner.StorageProvider.SaveFilePickerAsync(new()
            {
                Title = "Экспорт заметок", SuggestedFileName = "Заметки.md", DefaultExtension = "md",
                FileTypeChoices = [new FilePickerFileType("Markdown") { Patterns = ["*.md"] }]
            });
            if (file == null) return;
            await using var stream = await file.OpenWriteAsync();
            if (stream.CanSeek) stream.SetLength(0);
            await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(text));
            vm.SetNotesHint("Заметки сохранены.");
        }
        catch (Exception ex) { vm.SetNotesHint(ex.Message); }
    }

    private void Narration_OnClick(object? sender, RoutedEventArgs e) => OpenNarration();

    private async void OpenNarration()
    {
        if (_subscribed is not { } vm || vm.CreateNarrationProject() is not { } project ||
            TopLevel.GetTopLevel(this) is not Window owner)
            return;
        vm.StopSpeech();
        vm.StopAutoScroll();
        vm.Panel = ReaderPanel.None;
        await new NarrationWindow(project, vm.Title).ShowDialog(owner);
        Focus();
        ShowBars();
    }

    private void SpeakSelection_OnClick(object? sender, RoutedEventArgs e)
    {
        _subscribed?.OpenSpeech(_selectedText);
        ClearSelection();
    }

    private async void StartSpeech_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_subscribed is { } vm)
            await vm.StartSpeechAsync();
    }

    private void PauseSpeech_OnClick(object? sender, RoutedEventArgs e) => _subscribed?.PauseSpeech();
    private void StopSpeech_OnClick(object? sender, RoutedEventArgs e) => _subscribed?.StopSpeech();

    private void PreviousChapter_OnClick(object? sender, RoutedEventArgs e) => _subscribed?.ChangeChapter(-1);
    private void NextChapter_OnClick(object? sender, RoutedEventArgs e) => _subscribed?.ChangeChapter(1);
    private void Night_OnClick(object? sender, RoutedEventArgs e) => _subscribed?.ToggleNight();

    private void ScrollMode_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_subscribed is not { } vm) return;
        if (vm.AutoScrolling) vm.StopAutoScroll();
        else vm.ScrollMode = !vm.ScrollMode;
    }

    private void Bar_OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!IsButton(e.Source) && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed &&
            TopLevel.GetTopLevel(this) is Window window && window.WindowState != WindowState.FullScreen)
            window.BeginMoveDrag(e);
    }

    private void Fullscreen_OnClick(object? sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
        if (TopLevel.GetTopLevel(this) is not Window window) return;
        if (window.WindowState == WindowState.FullScreen)
            window.WindowState = _beforeFullscreen;
        else
        {
            _beforeFullscreen = window.WindowState;
            window.WindowState = WindowState.FullScreen;
        }
    }

    private void Window_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || TopLevel.GetTopLevel(this) is not Window window)
            return;
        switch (button.Tag)
        {
            case "Close": window.Close(); break;
            case "Minimize": window.WindowState = WindowState.Minimized; break;
            case "Maximize": window.WindowState = window.WindowState == WindowState.Normal ? WindowState.Maximized : WindowState.Normal; break;
        }
    }
}

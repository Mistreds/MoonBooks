using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using MoonBooks.Reading;
using MoonBooks.Services;
using MoonBooks.ViewModels;

namespace MoonBooks.Views;

public partial class ReaderView
{
    private readonly DispatcherTimer _autoTimer = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private long _lastTick;
    private double _distance;
    private int _scrollVersion;
    private bool _restoringScroll;
    private bool _waitingForChapter;
    private long _atEndSince;

    private void RestoreScroll(int offset)
    {
        if (_subscribed is not { ScrollMode: true } vm)
            return;
        var version = ++_scrollVersion;
        _atEndSince = 0;
        _restoringScroll = true;
        var text = vm.CurrentChapterText;
        FlowText.FontFamily = new FontFamily(Typography.ResolveFont(vm.FontFamily));
        FlowText.LineHeight = vm.FontSize * vm.LineSpacingFactor;
        FlowText.TextAlignment = vm.Alignment == ReaderAlignment.Left ? TextAlignment.Left : TextAlignment.Justify;
        FlowText.Inlines!.Clear();
        var cursor = 0;
        foreach (var mark in vm.Marks.OrderBy(m => m.Start))
        {
            var start = Math.Max(cursor, mark.Start);
            var end = Math.Min(text.Length, mark.Start + mark.Length);
            if (start >= end)
                continue;
            if (cursor < start)
                FlowText.Inlines.Add(new Run(text[cursor..start]));
            var run = new Run(text[start..end]);
            PagePresenter.Highlight(run, mark.Color);
            FlowText.Inlines.Add(run);
            cursor = end;
        }
        if (cursor < text.Length)
            FlowText.Inlines.Add(new Run(text[cursor..]));
        Dispatcher.UIThread.Post(() =>
        {
            if (version != _scrollVersion || _subscribed != vm)
                return;
            ScrollHost.UpdateLayout();
            var y = FlowText.TextLayout.HitTestTextPosition(Math.Clamp(offset, 0, text.Length)).Y;
            ScrollHost.Offset = new Vector(0, y);
            _waitingForChapter = false;
            _restoringScroll = false;
        }, DispatcherPriority.Background);
    }

    private void Scroll_OnChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (_restoringScroll || _subscribed is not { ScrollMode: true } vm || e.OffsetDelta.Y == 0)
            return;
        var y = ScrollHost.Offset.Y;
        var lines = FlowText.TextLayout.TextLines;
        if (lines.Count == 0) return;
        var line = Math.Clamp((int)(y / Math.Max(1, FlowText.LineHeight)), 0, lines.Count - 1);
        vm.SetScrollPosition(AtBoundary(1) ? vm.CurrentChapterText.Length : lines[line].FirstTextSourceIndex);
    }

    private bool AtBoundary(int direction) => direction > 0
        ? ScrollHost.Offset.Y >= ScrollHost.Extent.Height - ScrollHost.Viewport.Height - 0.5
        : ScrollHost.Offset.Y <= 0.5;

    private void Advance(int direction)
    {
        if (_subscribed is not { ScrollMode: true } vm)
            RequestTurn(direction);
        else if (AtBoundary(direction))
            vm.ChangeChapter(direction, atEnd: direction < 0);
        else
            ScrollHost.Offset += new Vector(0, direction * ScrollHost.Viewport.Height * 0.9);
    }

    private void Auto_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_subscribed is not { } vm) return;
        if (vm.AutoScrolling)
            vm.StopAutoScroll();
        else
            vm.Panel = ReaderPanel.AutoScroll;
    }

    private void StartAuto_OnClick(object? sender, RoutedEventArgs e)
    {
        _waitingForChapter = false;
        _distance = 0;
        _subscribed?.StartAutoScroll();
        Focus();
    }

    private void Auto_OnTick(object? sender, EventArgs e)
    {
        var now = Environment.TickCount64;
        var elapsed = Math.Clamp(now - _lastTick, 0, 100);
        _lastTick = now;
        if (_subscribed is not { AutoScrolling: true } vm || vm.HasPanel || _restoringScroll || _waitingForChapter
            || ScrollHost.Viewport.Height <= 0 || !vm.ScrollMode || FlowText.Inlines!.Count == 0 && vm.CurrentChapterText.Length > 0)
            return;
        if (AtBoundary(1))
        {
            // Leave time to read the last screen, including chapters shorter than it.
            if (_atEndSince == 0)
                _atEndSince = now;
            var visible = Math.Min(ScrollHost.Viewport.Height, FlowText.Bounds.Height);
            if (now - _atEndSince < Math.Max(1200, 1000 * visible / vm.AutoScrollSpeed))
                return;
            if (vm.CanGoForward)
            {
                _waitingForChapter = true;
                vm.ChangeChapter(1);
            }
            else
            {
                vm.SetScrollPosition(vm.CurrentChapterText.Length);
                vm.StopAutoScroll();
                ShowBars();
            }
            return;
        }
        _atEndSince = 0;
        _distance += vm.AutoScrollSpeed * elapsed / 1000;
        var line = Math.Max(1, FlowText.LineHeight);
        var screen = line * Math.Max(1, Math.Floor(ScrollHost.Viewport.Height / line) - 1);
        var step = vm.Settings.AutoScrollMode switch
        {
            AutoScrollMode.Line => line,
            AutoScrollMode.HalfScreen => line * Math.Max(1, Math.Floor(screen / line / 2)),
            AutoScrollMode.Screen => screen,
            AutoScrollMode.Paragraph => ParagraphDistance(vm, line, screen),
            _ => 1
        };
        if (_distance < step)
            return;
        var pixels = step == 1 ? Math.Floor(_distance) : step;
        _distance -= pixels;
        ScrollHost.Offset += new Vector(0, pixels);
    }

    private double ParagraphDistance(ReaderViewModel vm, double line, double screen)
    {
        var offset = vm.CurrentChapterText.IndexOf('\n', Math.Min(vm.CharOffset, vm.CurrentChapterText.Length));
        if (offset < 0) return screen;
        var next = FlowText.TextLayout.HitTestTextPosition(offset + 1).Y;
        return Math.Clamp(next - ScrollHost.Offset.Y, line, screen);
    }
}

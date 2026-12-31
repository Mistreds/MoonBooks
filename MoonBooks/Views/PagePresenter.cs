using System;
using System.Collections.Generic;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MoonBooks.Core.Content;
using MoonBooks.Reading;
using MoonBooks.Services;

namespace MoonBooks.Views;

public class PagePresenter : UserControl
{
    public static readonly StyledProperty<PageSlice?> SliceProperty =
        AvaloniaProperty.Register<PagePresenter, PageSlice?>(nameof(Slice));

    public static readonly StyledProperty<ReaderSettings?> ReaderSettingsProperty =
        AvaloniaProperty.Register<PagePresenter, ReaderSettings?>(nameof(ReaderSettings));

    public static readonly StyledProperty<IReadOnlyDictionary<string, byte[]>?> ImagesProperty =
        AvaloniaProperty.Register<PagePresenter, IReadOnlyDictionary<string, byte[]>?>(nameof(Images));

    public static readonly StyledProperty<IReadOnlyList<TextMark>?> MarksProperty =
        AvaloniaProperty.Register<PagePresenter, IReadOnlyList<TextMark>?>(nameof(Marks));

    public IReadOnlyList<TextMark>? Marks
    {
        get => GetValue(MarksProperty);
        set => SetValue(MarksProperty, value);
    }

    private readonly StackPanel _panel = new() { Spacing = 10 };
    private readonly List<Bitmap> _bitmaps = [];

    public PagePresenter()
    {
        ClipToBounds = true;
        Content = _panel;
    }

    public event EventHandler<string>? FootnoteInvoked;

    public PageSlice? Slice
    {
        get => GetValue(SliceProperty);
        set => SetValue(SliceProperty, value);
    }

    public ReaderSettings? ReaderSettings
    {
        get => GetValue(ReaderSettingsProperty);
        set => SetValue(ReaderSettingsProperty, value);
    }

    public IReadOnlyDictionary<string, byte[]>? Images
    {
        get => GetValue(ImagesProperty);
        set => SetValue(ImagesProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SliceProperty || change.Property == ReaderSettingsProperty || change.Property == ImagesProperty || change.Property == MarksProperty)
            Rebuild();
    }

    protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        ReleaseBitmaps();
    }

    private void Rebuild()
    {
        ReleaseBitmaps();
        _panel.Children.Clear();
        var slice = Slice;
        var settings = ReaderSettings ?? new ReaderSettings();
        if (slice is null)
            return;
        _panel.Spacing = settings.FontSize * settings.ParagraphSpacingFactor;
        foreach (var fragment in slice.Fragments)
            _panel.Children.Add(Build(fragment, settings));
    }

    private Control Build(PageFragment fragment, ReaderSettings settings)
    {
        var font = Typography.ResolveFont(settings.FontFamily);
        var align = settings.Alignment == ReaderAlignment.Justify ? TextAlignment.Justify : TextAlignment.Left;
        if (fragment.Source is ImageBlock image)
            return BuildImage(image);

        var block = new SelectableTextBlock
        {
            Tag = fragment,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = font,
            FontSize = fragment.Source is HeadingBlock ? settings.FontSize * 1.35 : settings.FontSize,
            LineHeight = settings.FontSize * settings.LineHeightFactor * (fragment.Source is HeadingBlock ? 1.35 : 1),
            TextAlignment = fragment.Source is HeadingBlock or PoemBlock ? TextAlignment.Left : align,
            FontStyle = fragment.Source is EpigraphBlock ? FontStyle.Italic : FontStyle.Normal,
            Margin = fragment.Source is EpigraphBlock ? new Thickness(24, 0, 0, 0) : new Thickness(0),
        };

        var text = fragment.Text;
        var marks = Marks?.Where(m => m.Start < fragment.EndCharOffset && m.Start + m.Length > fragment.StartCharOffset).ToArray() ?? [];
        var runs = fragment.Source is ParagraphBlock p ? p.Inlines : [];
        if (marks.Length == 0 && !settings.Bionic && runs.All(r => r.Style == InlineStyle.None && r.FootnoteId is null))
        {
            block.Text = text;
            return block;
        }

        // Split runs at style and highlight boundaries without duplicating footnote labels.
        var start = 0;
        var runIndex = 0;
        var runEnd = runs.Count > 0 ? runs[0].Text.Length : int.MaxValue;
        var bold = settings.Bionic && fragment.Source is not HeadingBlock ? Typography.BionicPieces(text) : null;
        var piece = 0;
        var pieceEnd = bold?.FirstOrDefault().Text?.Length ?? int.MaxValue;
        while (start < text.Length)
        {
            var offset = fragment.OffsetAt(start);
            while (runIndex < runs.Count && offset - fragment.BlockStartOffset >= runEnd)
            {
                runIndex++;
                if (runIndex < runs.Count) runEnd += runs[runIndex].Text.Length;
            }
            if (start >= pieceEnd && bold is not null && piece + 1 < bold.Count)
                pieceEnd += bold[++piece].Text.Length;
            var run = runIndex < runs.Count ? runs[runIndex] : null;
            var end = Math.Min(pieceEnd, text.Length);
            var limit = run is null ? int.MaxValue : fragment.BlockStartOffset + runEnd;
            HighlightColor? color = null;
            foreach (var mark in marks)
            {
                if (offset < mark.Start) limit = Math.Min(limit, mark.Start);
                else if (offset < mark.Start + mark.Length)
                {
                    limit = Math.Min(limit, mark.Start + mark.Length);
                    color = mark.Color;
                }
            }
            if (limit < fragment.EndCharOffset)
            {
                var i = start + 1;
                while (i < end && fragment.OffsetAt(i) < limit) i++;
                end = i;
            }
            var part = text[start..end];
            var style = run?.Style ?? InlineStyle.None;
            var inline = new Run(part)
            {
                FontStyle = style.HasFlag(InlineStyle.Emphasis) || fragment.Source is EpigraphBlock ? FontStyle.Italic : FontStyle.Normal,
                FontWeight = (bold is not null && bold[piece].Bold) || style.HasFlag(InlineStyle.Strong) ? FontWeight.Bold : FontWeight.Normal
            };
            if (color.HasValue)
                Highlight(inline, color.Value);
            if (run?.FootnoteId is { Length: > 0 } id)
            {
                var link = new Button { Content = part, Padding = new Thickness(0), MinHeight = 0, MinWidth = 0,
                    Foreground = Brushes.Teal, FontSize = settings.FontSize * 0.8, VerticalAlignment = VerticalAlignment.Top };
                link.Click += (_, _) => FootnoteInvoked?.Invoke(this, id);
                block.Inlines!.Add(new InlineUIContainer { Child = link });
            }
            else
                block.Inlines!.Add(inline);
            start = end;
        }
        return block;
    }

    internal static void Highlight(Run run, HighlightColor color)
    {
        run.Background = Brush.Parse(color switch
        {
            HighlightColor.Mint => "#A6E5C5",
            HighlightColor.Rose => "#FFC3D2",
            _ => "#FFE087",
        });
        run.Foreground = Brush.Parse("#222725");
    }

    private Control BuildImage(ImageBlock image)
    {
        if (Images is null || !Images.TryGetValue(image.ResourceId, out var bytes))
            return new Border { Height = 24 };
        try
        {
            var width = (int)Math.Clamp(Bounds.Width > 1 ? Bounds.Width : 760, 240, 1200);
            var bitmap = Bitmap.DecodeToWidth(new MemoryStream(bytes), width);
            _bitmaps.Add(bitmap);
            return new Image
            {
                Source = bitmap,
                Stretch = Stretch.Uniform,
                MaxHeight = 520,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
        }
        catch (Exception)
        {
            return new Border { Height = 24 };
        }
    }

    private void ReleaseBitmaps()
    {
        if (_bitmaps.Count == 0)
            return;
        var pending = _bitmaps.ToArray();
        _bitmaps.Clear();
        foreach (var child in _panel.Children)
        {
            if (child is Image image)
                image.Source = null;
        }

        // Disposing a bitmap that is still in the current frame blanks the whole window.
        Dispatcher.UIThread.Post(() =>
        {
            foreach (var bitmap in pending)
                bitmap.Dispose();
        }, DispatcherPriority.Background);
    }
}

using System;
using System.Collections.Generic;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using MoonBooks.Core.Content;
using MoonBooks.Services;

namespace MoonBooks.Reading;

public sealed class PageLayoutRequest
{
    public required ReaderSettings Settings { get; init; }
    public double ColumnWidth { get; init; }
    public double PageHeight { get; init; }
    public Func<string, (int Width, int Height)?>? ImageSize { get; init; }
}

/// <summary>
/// Packs chapter blocks into pages in one pass over <see cref="TextLayout.TextLines"/>.
/// A page is a <see cref="PageSlice"/> of character offsets, never a stored page number.
/// </summary>
public sealed class PageLayoutEngine
{
    private const int MaxPages = 100_000;

    public IReadOnlyList<PageSlice> LayoutChapter(int chapterIndex, ChapterContent chapter, PageLayoutRequest request)
    {
        var pages = new List<PageSlice>();
        Walk(chapterIndex, chapter, request, pages);
        return pages;
    }

    public int CountChapterPages(int chapterIndex, ChapterContent chapter, PageLayoutRequest request) =>
        Walk(chapterIndex, chapter, request, sink: null);

    public static int PageIndexFor(IReadOnlyList<PageSlice> pages, int charOffset)
    {
        if (pages.Count == 0)
            return 0;
        for (var i = 0; i < pages.Count; i++)
        {
            if (charOffset < pages[i].EndCharOffset || i == pages.Count - 1)
                return i;
        }

        return 0;
    }

    private static int Walk(int chapterIndex, ChapterContent chapter, PageLayoutRequest request, List<PageSlice>? sink)
    {
        var spans = Spans(chapter);
        var fragments = sink is null ? null : new List<PageFragment>();
        double used = 0;
        var items = 0;
        var pageStart = spans.Count == 0 ? 0 : spans[0].Start;
        var pageCount = 0;

        void Close()
        {
            if (items == 0)
                return;
            if (sink is not null && fragments is not null)
            {
                sink.Add(new PageSlice
                {
                    ChapterIndex = chapterIndex,
                    StartCharOffset = pageStart,
                    EndCharOffset = fragments.Count == 0 ? pageStart : fragments[^1].EndCharOffset,
                    Fragments = fragments.ToList(),
                });
                fragments.Clear();
            }

            pageCount++;
            items = 0;
            used = 0;
            if (pageCount > MaxPages)
                throw new InvalidOperationException("Верстка главы превысила предел страниц.");
        }

        void Add(PageFragment? fragment, int start)
        {
            if (items == 0)
                pageStart = start;
            items++;
            fragments?.Add(fragment!);
        }

        foreach (var span in spans)
        {
            if (items > 0 && used >= request.PageHeight)
                Close();

            if (span.Block is ImageBlock image)
            {
                var height = ImageHeight(image, request);
                var large = height > request.PageHeight * 0.65;
                if (items > 0 && (large || used + height > request.PageHeight))
                    Close();
                Add(sink is null ? null : new PageFragment
                {
                    Source = span.Block,
                    Text = string.Empty,
                    StartCharOffset = span.Start,
                    EndCharOffset = span.End,
                }, span.Start);
                used += height;
                if (large)
                    Close();
                continue;
            }

            var display = DisplayText(span, request.Settings);
            var lines = MeasureLines(display, request, span.Block);
            var fullHeight = 0d;
            foreach (var line in lines)
                fullHeight += line.Height;
            if (fullHeight <= 0)
                fullHeight = request.Settings.FontSize;

            if (used + fullHeight <= request.PageHeight || (items == 0 && fullHeight <= request.PageHeight))
            {
                Add(sink is null ? null : Fragment(span, display, span.Start, span.End, partial: false), span.Start);
                used += fullHeight + Spacing(request);
                continue;
            }

            var map = sink is null ? null : BuildSourceMap(span.Text, display);
            var lineIndex = 0;
            while (lineIndex < lines.Length)
            {
                // Close a short tail first, then always consume at least one measured
                // line. Never round a source offset back to the same word boundary.
                var lineHeight = Math.Max(1, lines[lineIndex].Height);
                if (items > 0 && request.PageHeight - used < lineHeight * 2)
                    Close();

                var room = Math.Max(lineHeight, request.PageHeight - used);
                var startLine = lineIndex++;
                var chunk = lineHeight;
                while (lineIndex < lines.Length && chunk + lines[lineIndex].Height <= room)
                {
                    chunk += lines[lineIndex].Height;
                    lineIndex++;
                }

                if (sink is null || map is null)
                {
                    Add(null, span.Start);
                }
                else
                {
                    var displayStart = Math.Clamp(lines[startLine].Start, 0, display.Length);
                    var last = lines[lineIndex - 1];
                    var displayEnd = Math.Clamp(last.Start + last.Length, displayStart, display.Length);
                    var srcStart = span.Start + map[displayStart];
                    var srcEnd = span.Start + map[displayEnd];
                    if (srcEnd < srcStart)
                        srcEnd = srcStart;
                    var shown = displayStart < displayEnd ? display[displayStart..displayEnd] : string.Empty;
                    var partial = srcStart != span.Start || srcEnd != span.End;
                    Add(Fragment(span, shown, srcStart, srcEnd, partial, map, displayStart), srcStart);
                }

                used += chunk;
                if (lineIndex < lines.Length)
                    Close();
            }

            used += Spacing(request);
        }

        Close();
        if (pageCount == 0)
        {
            sink?.Add(new PageSlice
            {
                ChapterIndex = chapterIndex,
                StartCharOffset = 0,
                EndCharOffset = 0,
                Fragments = [],
            });
            pageCount = 1;
        }

        return pageCount;
    }

    private static List<BlockSpan> Spans(ChapterContent chapter)
    {
        var spans = new List<BlockSpan>();
        var cursor = 0;
        for (var i = 0; i < chapter.Blocks.Count; i++)
        {
            var text = chapter.Blocks[i].ToPlainText();
            spans.Add(new BlockSpan
            {
                Block = chapter.Blocks[i],
                Text = text,
                Start = cursor,
                End = cursor + text.Length,
            });
            cursor += text.Length;
            if (i < chapter.Blocks.Count - 1)
                cursor++;
        }

        return spans;
    }

    private static PageFragment Fragment(BlockSpan span, string display, int start, int end, bool partial,
        int[]? map = null, int displayStart = 0)
    {
        int[]? offsets = null;
        if (display.Length != end - start)
        {
            map ??= BuildSourceMap(span.Text, display);
            offsets = new int[display.Length + 1];
            for (var i = 0; i < offsets.Length; i++)
                offsets[i] = span.Start + map[displayStart + i];
        }
        return new PageFragment
        {
            Source = span.Block,
            Text = display,
            StartCharOffset = start,
            EndCharOffset = end,
            BlockStartOffset = span.Start,
            Partial = partial,
            SourceOffsets = offsets,
        };
    }

    private static string DisplayText(BlockSpan span, ReaderSettings settings) =>
        DisplayText(span.Text, span.Block, settings);

    private static string DisplayText(string text, ContentBlock block, ReaderSettings settings)
    {
        if (block is HeadingBlock)
            return text;
        if (block is not ParagraphBlock)
            return text;
        return Typography.PrepareParagraph(text, settings.Hyphenation, indent: true);
    }

    private static double Spacing(PageLayoutRequest request) =>
        request.Settings.FontSize * request.Settings.ParagraphSpacingFactor;

    private readonly record struct MeasuredLine(int Start, int Length, double Height);

    private static MeasuredLine[] MeasureLines(string text, PageLayoutRequest request, ContentBlock block)
    {
        if (string.IsNullOrEmpty(text))
            return [new MeasuredLine(0, 0, request.Settings.FontSize)];
        try
        {
            using var layout = CreateLayout(text, request, block);
            if (layout.TextLines is { Count: > 0 } lines && !double.IsNaN(layout.Height) && layout.Height > 0)
            {
                var result = new MeasuredLine[lines.Count];
                for (var i = 0; i < lines.Count; i++)
                {
                    var length = Math.Max(0, lines[i].Length);
                    var start = Math.Clamp(lines[i].FirstTextSourceIndex, 0, text.Length);
                    if (start + length > text.Length)
                        length = text.Length - start;
                    result[i] = new MeasuredLine(start, length, Math.Max(1, lines[i].Height));
                }

                return result;
            }
        }
        catch (Exception)
        {
        }

        return EstimateLines(text, request, block);
    }

    private static TextLayout CreateLayout(string text, PageLayoutRequest request, ContentBlock block)
    {
        var fontSize = block is HeadingBlock ? request.Settings.FontSize * 1.35 : request.Settings.FontSize;
        var alignment = request.Settings.Alignment == ReaderAlignment.Justify ? TextAlignment.Justify : TextAlignment.Left;
        var typeface = new Typeface(Typography.ResolveFont(request.Settings.FontFamily));
        return new TextLayout(
            text,
            typeface,
            fontSize,
            Brushes.Black,
            alignment,
            TextWrapping.Wrap,
            TextTrimming.None,
            textDecorations: null,
            FlowDirection.LeftToRight,
            Math.Max(40, request.ColumnWidth),
            double.PositiveInfinity,
            fontSize * request.Settings.LineHeightFactor);
    }

    private static MeasuredLine[] EstimateLines(string text, PageLayoutRequest request, ContentBlock block)
    {
        var fontSize = block is HeadingBlock ? request.Settings.FontSize * 1.35 : request.Settings.FontSize;
        var height = Math.Max(1, fontSize * request.Settings.LineHeightFactor);
        var charsPerLine = Math.Max(8, (int)(request.ColumnWidth / (fontSize * 0.5)));
        var lines = new List<MeasuredLine>();
        var index = 0;
        while (index < text.Length)
        {
            var length = Math.Min(charsPerLine, text.Length - index);
            if (index + length < text.Length)
            {
                var space = text.LastIndexOf(' ', index + length - 1, length);
                if (space > index + 8)
                    length = space + 1 - index;
            }

            length = Math.Max(1, length);
            lines.Add(new MeasuredLine(index, length, height));
            index += length;
        }

        return lines.Count == 0 ? [new MeasuredLine(0, 0, height)] : lines.ToArray();
    }

    private static int[] BuildSourceMap(string source, string display)
    {
        var map = new int[display.Length + 1];
        var sourceIndex = 0;
        for (var displayIndex = 0; displayIndex < display.Length; displayIndex++)
        {
            map[displayIndex] = sourceIndex;
            if (display[displayIndex] == '\u00AD' && (sourceIndex >= source.Length || source[sourceIndex] != '\u00AD'))
                continue;
            if (sourceIndex < source.Length && CharsMatch(display[displayIndex], source[sourceIndex]))
                sourceIndex++;
        }

        map[display.Length] = source.Length;
        return map;
    }

    private static bool CharsMatch(char displayed, char source) =>
        displayed == source || (displayed == '\u00A0' && source == ' ');

    private static double ImageHeight(ImageBlock image, PageLayoutRequest request)
    {
        var size = request.ImageSize?.Invoke(image.ResourceId);
        if (size is not { Width: > 0, Height: > 0 })
            return request.PageHeight * 0.4;
        return request.ColumnWidth * size.Value.Height / size.Value.Width;
    }
}

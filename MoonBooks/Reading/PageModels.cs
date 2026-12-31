using MoonBooks.Core.Content;

namespace MoonBooks.Reading;

public sealed class PageSlice
{
    public int ChapterIndex { get; init; }
    public int StartCharOffset { get; init; }
    public int EndCharOffset { get; init; }
    public IReadOnlyList<PageFragment> Fragments { get; init; } = [];
}

public sealed class PageFragment
{
    public required ContentBlock Source { get; init; }
    public required string Text { get; init; }
    public int StartCharOffset { get; init; }
    public int EndCharOffset { get; init; }
    public int BlockStartOffset { get; init; }
    public bool Partial { get; init; }
    // Display text may include indentation and discretionary hyphens.
    public int[]? SourceOffsets { get; init; }
    public int OffsetAt(int index) => SourceOffsets is null
        ? Math.Clamp(StartCharOffset + index, StartCharOffset, EndCharOffset)
        : SourceOffsets[Math.Clamp(index, 0, SourceOffsets.Length - 1)];
}

public sealed class BlockSpan
{
    public required ContentBlock Block { get; init; }
    public required string Text { get; init; }
    public int Start { get; init; }
    public int End { get; init; }
}

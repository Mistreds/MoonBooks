using MoonBooks.Core.Parsing;
using MoonBooks.Core.Reading;
using MoonBooks.Services;

namespace MoonBooks.Reading;

public sealed record ReaderLink(string Caption, string Title, BookPosition Position, int Length = 0,
    LocalBookmark? Bookmark = null, LocalNote? Note = null, bool IsCurrent = false)
{
    public bool CanRemove => Bookmark is not null || Note is not null;
    public bool CanEdit => Note is not null;
}

public readonly record struct TextMark(int Start, int Length, HighlightColor Color);

public static class ReaderTools
{
    public const int ResultLimit = 200;

    public static string NotesMarkdown(string title, IEnumerable<ReaderLink> links)
    {
        static string Escape(string value) => value.Replace("\\", "\\\\").Replace("<", "&lt;")
            .Replace("[", "\\[").Replace("*", "\\*").Replace("_", "\\_");
        var text = new System.Text.StringBuilder("# ").AppendLine(Escape(title)).AppendLine();
        int? current = null;
        foreach (var link in links)
        {
            if (link.Note is not { } note) continue;
            if (current != note.ChapterIndex)
            {
                text.Append("## ").AppendLine(Escape(link.Caption)).AppendLine();
                current = note.ChapterIndex;
            }
            text.Append("> ").AppendLine(Escape(note.Quote).ReplaceLineEndings("\n> ")).AppendLine();
            if (!string.IsNullOrWhiteSpace(note.Text))
                text.AppendLine(Escape(note.Text)).AppendLine();
        }
        return text.ToString();
    }

    public static string Excerpt(string text, int offset, int context = 0)
    {
        var start = Math.Clamp(offset - context, 0, text.Length);
        var end = Math.Min(text.Length, start + 120);
        return (start > 0 ? "…" : "") + text[start..end].Replace('\n', ' ').Trim() + (end < text.Length ? "…" : "");
    }

    public static async Task<IReadOnlyList<ReaderLink>> SearchAsync(IBookSession session, string query, CancellationToken ct)
    {
        query = query.Trim();
        if (query.Length == 0)
            return [];
        var hits = new List<ReaderLink>();
        for (var index = 0; index < session.Chapters.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var chapter = await session.GetChapterAsync(index, ct).ConfigureAwait(false);
            var text = chapter.PlainText;
            var from = 0;
            while (from < text.Length)
            {
                ct.ThrowIfCancellationRequested();
                var offset = text.IndexOf(query, from, StringComparison.OrdinalIgnoreCase);
                if (offset < 0)
                    break;
                hits.Add(new ReaderLink(chapter.Title, Excerpt(text, offset, 40), new BookPosition(index, offset), query.Length));
                if (hits.Count == ResultLimit)
                    return hits;
                from = offset + query.Length;
            }
        }
        return hits;
    }

    public static IReadOnlyList<TextMark> MarksFor(string text, IEnumerable<LocalNote> notes, long bookId, int chapter)
    {
        // A replaced edition can retain the same local ID. Never mark unrelated text.
        return notes.Where(n => n.BookId == bookId && n.ChapterIndex == chapter &&
                    !string.IsNullOrEmpty(n.Quote) && n.CharOffset >= 0 && n.CharOffset <= text.Length - n.Quote.Length &&
                    text.AsSpan(n.CharOffset, n.Quote.Length).SequenceEqual(n.Quote))
            .Select(n => new TextMark(n.CharOffset, n.Quote.Length, n.Color)).OrderBy(n => n.Start).ToList();
    }
}

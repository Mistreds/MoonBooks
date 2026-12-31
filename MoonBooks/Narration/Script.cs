using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MoonBooks.Core.Parsing;
using ReactiveUI;

namespace MoonBooks.Narration;

public sealed class SpeechLine(string text, int offset, bool dialogue) : ReactiveObject
{
    public const string Narrator = "Рассказчик";
    public const string Unknown = "Реплика";
    public string Text { get; } = text;
    [JsonIgnore] public int Offset { get; } = offset;
    public bool Dialogue { get; } = dialogue;
    private string _role = dialogue ? Unknown : Narrator;
    public bool Locked { get; private set; }

    public string Role
    {
        get => _role;
        set
        {
            if (value != _role) Assign(value ?? "", true);
        }
    }

    public void Assign(string name, bool manual)
    {
        if (Locked && !manual) return;
        this.RaiseAndSetIfChanged(ref _role, name, nameof(Role));
        Locked = manual;
        this.RaisePropertyChanged(nameof(Locked));
    }

    public void Reset()
    {
        Locked = false;
        Assign(Dialogue ? Unknown : Narrator, false);
    }
}

public sealed record ScriptChapter(int Index, [property:JsonIgnore] string Title, List<SpeechLine> Lines)
{
    public override string ToString() => $"{Index + 1}. {Title}";

    // Preserve UTF-16 offsets into the reader's normalized chapter text, including CRLF.
    public static ScriptChapter Split(int index, string title, string text)
    {
        List<SpeechLine> lines = [];
        void Add(int from, int to, bool dialogue)
        {
            while (from < to && char.IsWhiteSpace(text[from])) from++;
            while (from < to && char.IsWhiteSpace(text[to - 1])) to--;
            if (from < to && text[from..to].Any(char.IsLetterOrDigit))
                lines.Add(new(text[from..to], from, dialogue));
        }

        foreach (var range in text.AsSpan().Split('\n'))
        {
            var (start, length) = range.GetOffsetAndLength(text.Length);
            var end = start + length;
            while (start < end && char.IsWhiteSpace(text[start])) start++;
            if (start >= end) continue;
            if (text[start] is '—' or '–' or '-' && start + 1 < end && !char.IsDigit(text[start + 1]))
            {
                var dialogue = true;
                var cursor = start + 1;
                // Within a line, only punctuation followed by a dash starts/stops an aside.
                for (var i = cursor; i + 1 < end; i++)
                {
                    if (text[i] is not ('—' or '–' or '-') || !char.IsWhiteSpace(text[i + 1])) continue;
                    var prior = i - 1;
                    while (prior >= cursor && char.IsWhiteSpace(text[prior])) prior--;
                    if (prior < cursor || !".!?,…:»".Contains(text[prior])) continue;
                    Add(cursor, i, dialogue);
                    cursor = i + 1;
                    dialogue = !dialogue;
                }
                Add(cursor, end, dialogue);
                continue;
            }

            var previous = start;
            for (var i = start; i < end; i++)
            {
                var close = text[i] switch { '«' => '»', '“' => '”', '„' => '“', '"' => '"', _ => '\0' };
                if (close == '\0') continue;
                var stop = text.IndexOf(close, i + 1, end - i - 1);
                if (stop < 0) break;
                if (i != start && !text.AsSpan(start, i - start).TrimEnd().EndsWith(":"))
                    continue;
                Add(previous, i, false);
                Add(i + 1, stop, true);
                previous = stop + 1;
                i = stop;
            }
            Add(previous, end, false);
        }
        return new(index, title, lines);
    }
}

public sealed record Assignment(string Name, bool Manual);

public sealed class NarrationProject(IBookSession session, int current, string root, string hash)
{
    public string DirectoryPath { get; } = Path.Combine(root, "audiobooks", Fingerprint(hash)[..20]);
    public int Current => current;
    public int Count => session.Chapters.Count;
    private string FileName(int index) => Path.Combine(DirectoryPath, $"{index + 1:D4}.roles.json");
    private static string Fingerprint(string data) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data)));
    public static string Key(int index, SpeechLine line) => $"{index}.{line.Offset}.{Fingerprint(line.Text)[..12]}";

    public async Task<ScriptChapter> LoadAsync(int index, CancellationToken token)
    {
        var chapter = await session.GetChapterAsync(index, token).ConfigureAwait(false);
        var script = ScriptChapter.Split(index, chapter.Title, chapter.PlainText);
        var file = FileName(index);
        if (!File.Exists(file)) return script;
        var data = await File.ReadAllTextAsync(file, token).ConfigureAwait(false);
        var saved = JsonSerializer.Deserialize<Dictionary<string, Assignment>>(data);
        foreach (var line in script.Lines)
            if (saved?.TryGetValue(Key(index, line), out var item) == true && !string.IsNullOrWhiteSpace(item.Name))
                line.Assign(item.Name, item.Manual);
        return script;
    }

    public void Save(ScriptChapter chapter)
    {
        var file = FileName(chapter.Index);
        var data = chapter.Lines.Where(l => !string.IsNullOrWhiteSpace(l.Role) &&
            (l.Locked || l.Role != (l.Dialogue ? SpeechLine.Unknown : SpeechLine.Narrator)))
            .ToDictionary(l => Key(chapter.Index, l), l => new Assignment(l.Role.Trim(), l.Locked));
        if (data.Count == 0 && !File.Exists(file)) return;
        Directory.CreateDirectory(DirectoryPath);
        File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(data));
        File.Move(file + ".tmp", file, true);
    }
}

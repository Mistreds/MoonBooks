using MoonBooks.Core.Content;
using MoonBooks.Core.Reading;
using MoonBooks.Reading;
using MoonBooks.Services;
using ReactiveUI;

namespace MoonBooks.ViewModels;

public enum ReaderPanel { None, Contents, Bookmarks, Notes, Search, Appearance, Editor, AutoScroll, Speech }

public sealed partial class ReaderViewModel
{
    private ReaderPanel _panel;
    private CancellationTokenSource? _search;
    private string _query = "";
    private string _hint = "";
    private IReadOnlyList<ReaderLink> _links = [];
    private IReadOnlyList<TextMark> _marks = [];
    private ReaderLink? _match;
    private LocalNote? _editing;
    private int _quoteOffset;
    private string _quote = "";
    private string _noteText = "";
    private HighlightColor _color;
    private bool _autoScrolling;
    private bool _returnToPages;

    public bool CanGoBack => ChapterIndex > 0;
    public bool CanGoForward => _session is not null && ChapterIndex + 1 < _session.Chapters.Count;
    public string ChapterLabel => $"{ChapterIndex + 1} / {_session?.Chapters.Count ?? 0}";
    public string Percentage => $"{Percent:0.#}%";
    public string ThemeAction => IsNight ? "День" : "Ночь";
    public bool IsNight => Theme is ReaderThemeKind.Black or ReaderThemeKind.Ink;
    public bool IsSageTheme { get => Theme == ReaderThemeKind.Sage; set { if (value) Theme = ReaderThemeKind.Sage; } }
    public bool IsInkTheme { get => Theme == ReaderThemeKind.Ink; set { if (value) Theme = ReaderThemeKind.Ink; } }
    public string ViewAction => ScrollMode ? "Страницы" : "Прокрутка";
    public string AutoAction => AutoScrolling ? "Пауза" : "Авточтение";
    public double DimOpacity => (100 - Brightness) / 100;
    public string BrightnessLabel => $"Яркость страницы   {Brightness:0}%";
    public string WarmthLabel => $"Тёплый фильтр   {Warmth:0}%";
    public double WarmthOpacity => Warmth * 0.003;
    public double Warmth
    {
        get => Settings.Warmth;
        set => SetSnapped(value, 0, 100, 1, (s, n) => s.Warmth = n, Warmth, false);
    }

    public bool ShowRuler
    {
        get => Settings.ShowRuler;
        set { if (ShowRuler != value) MutateReader(s => s.ShowRuler = value, false); }
    }
    public string[] Rulers { get; } = ["Подчёркивание", "Одна строка", "Две строки", "Три строки", "Пять строк", "Фокус"];
    public int RulerIndex
    {
        get => (int)Settings.Ruler;
        set
        {
            if (value >= 0 && value < Rulers.Length && value != RulerIndex)
                MutateReader(s => s.Ruler = (ReadingRuler)value, false);
        }
    }
    public string[] ScrollModes { get; } = ["Плавно", "По строкам", "По пол-экрана", "По экрану", "По абзацам"];
    public int AutoModeIndex
    {
        get => (int)Settings.AutoScrollMode;
        set
        {
            if (value >= 0 && value < ScrollModes.Length && value != AutoModeIndex)
                MutateReader(s => s.AutoScrollMode = (AutoScrollMode)value, false);
        }
    }
    public string SpeedLabel => $"Скорость   {AutoScrollSpeed:0} пикс./с";
    public double Brightness
    {
        get => Settings.Brightness;
        set => SetSnapped(value, 20, 100, 1, (s, n) => s.Brightness = n, Brightness, false);
    }
    public double AutoScrollSpeed
    {
        get => Settings.AutoScrollSpeed;
        set => SetSnapped(value, 5, 120, 1, (s, n) => s.AutoScrollSpeed = n, AutoScrollSpeed, false);
    }
    public bool AllowSpread
    {
        get => Settings.AllowSpread;
        set { if (value != AllowSpread) MutateReader(s => s.AllowSpread = value, true); }
    }

    public ReaderPanel Panel
    {
        get => _panel;
        set
        {
            if (_panel == value)
                return;
            _search?.Cancel();
            this.RaiseAndSetIfChanged(ref _panel, value);
            this.RaisePropertyChanged(nameof(HasPanel));
            this.RaisePropertyChanged(nameof(IsSettingsOpen));
            this.RaisePropertyChanged(nameof(IsSearch));
            this.RaisePropertyChanged(nameof(IsNavigation));
            this.RaisePropertyChanged(nameof(CanExportNotes));
            this.RaisePropertyChanged(nameof(IsEditor));
            this.RaisePropertyChanged(nameof(IsAutoPanel));
            this.RaisePropertyChanged(nameof(IsSpeechPanel));
            this.RaisePropertyChanged(nameof(PanelTitle));
            if (HasPanel)
            {
                BarsVisible = true;
                Footnote = null;
                if (IsSearch)
                    _ = SearchAsync();
                else if (IsNavigation)
                    RefreshLinks();
            }
        }
    }

    public bool HasPanel => Panel != ReaderPanel.None;
    public bool IsSearch => Panel == ReaderPanel.Search;
    public bool IsNavigation => Panel is ReaderPanel.Contents or ReaderPanel.Bookmarks or ReaderPanel.Notes or ReaderPanel.Search;
    public bool CanExportNotes => Panel == ReaderPanel.Notes && Links.Count > 0;
    public void SetNotesHint(string message) { if (Panel == ReaderPanel.Notes) Hint = message; }
    public bool IsEditor => Panel == ReaderPanel.Editor;
    public bool IsAutoPanel => Panel == ReaderPanel.AutoScroll;
    public string PanelTitle => Panel switch
    {
        ReaderPanel.Contents => "Оглавление",
        ReaderPanel.Bookmarks => "Закладки",
        ReaderPanel.Notes => "Заметки и выделения",
        ReaderPanel.Search => "Поиск в книге",
        ReaderPanel.Appearance => "Оформление",
        ReaderPanel.Editor => "Выделение и заметка",
        ReaderPanel.AutoScroll => "Автопрокрутка",
        ReaderPanel.Speech => "Чтение вслух",
        _ => ""
    };

    public IReadOnlyList<ReaderLink> Links
    {
        get => _links;
        private set
        {
            this.RaiseAndSetIfChanged(ref _links, value);
            this.RaisePropertyChanged(nameof(CanExportNotes));
        }
    }

    public string Hint
    {
        get => _hint;
        private set => this.RaiseAndSetIfChanged(ref _hint, value);
    }

    public string Query
    {
        get => _query;
        set
        {
            if (_query == value)
                return;
            this.RaiseAndSetIfChanged(ref _query, value);
            if (IsSearch)
                _ = SearchAsync();
        }
    }

    public IReadOnlyList<TextMark> Marks
    {
        get => _marks;
        private set => this.RaiseAndSetIfChanged(ref _marks, value);
    }

    public string Quote
    {
        get => _quote;
        private set => this.RaiseAndSetIfChanged(ref _quote, value);
    }

    public string NoteText
    {
        get => _noteText;
        set => this.RaiseAndSetIfChanged(ref _noteText, value);
    }

    public HighlightColor Color
    {
        get => _color;
        set
        {
            this.RaiseAndSetIfChanged(ref _color, value);
            this.RaisePropertyChanged(nameof(Gold));
            this.RaisePropertyChanged(nameof(Mint));
            this.RaisePropertyChanged(nameof(Rose));
        }
    }

    public bool Gold { get => Color == HighlightColor.Gold; set { if (value) Color = HighlightColor.Gold; } }
    public bool Mint { get => Color == HighlightColor.Mint; set { if (value) Color = HighlightColor.Mint; } }
    public bool Rose { get => Color == HighlightColor.Rose; set { if (value) Color = HighlightColor.Rose; } }

    public bool AutoScrolling
    {
        get => _autoScrolling;
        private set
        {
            this.RaiseAndSetIfChanged(ref _autoScrolling, value);
            this.RaisePropertyChanged(nameof(AutoAction));
        }
    }

    public void ToggleNight() => Theme = IsNight ? Settings.DayTheme : Settings.NightTheme;

    public bool ReverseTapZones
    {
        get => Settings.ReverseTapZones;
        set { if (value != ReverseTapZones) MutateReader(s => s.ReverseTapZones = value, false); }
    }

    public void StartAutoScroll()
    {
        StopSpeech();
        if (!AutoScrolling)
            _returnToPages = !ScrollMode;
        Panel = ReaderPanel.None;
        ScrollMode = true;
        AutoScrolling = true;
        BarsVisible = false;
    }

    public void StopAutoScroll()
    {
        if (!AutoScrolling)
            return;
        AutoScrolling = false;
        if (_returnToPages)
            ScrollMode = false;
    }

    public void SetScrollPosition(int offset)
    {
        if (!ScrollMode || _chapter is null)
            return;
        CharOffset = Math.Clamp(offset, 0, _chapter.PlainTextLength);
        _pageIndex = PageLayoutEngine.PageIndexFor(_pages, CharOffset);
        UpdateProgress();
    }

    public void ChangeChapter(int delta, bool atEnd = false)
    {
        if (delta > 0 ? !CanGoForward : !CanGoBack)
            return;
        _match = null;
        SelectToc(new TocEntry("", ChapterIndex + delta, atEnd ? int.MaxValue : 0));
    }

    public void Navigate(ReaderLink link)
    {
        _match = link.Length > 0 ? link : null;
        Panel = ReaderPanel.None;
        SelectToc(new TocEntry(link.Title, link.Position.ChapterIndex, link.Position.CharOffset));
    }

    private string ChapterName(int index) =>
        _session is not null && (uint)index < (uint)_session.Chapters.Count ? _session.Chapters[index].Title : $"Глава {index + 1}";

    private void RefreshLinks()
    {
        if (_session is null)
            return;
        Hint = "";
        switch (Panel)
        {
            case ReaderPanel.Contents:
                var toc = Toc.ToLookup(entry => entry.ChapterIndex);
                Links = _session.Chapters.Select(c =>
                {
                    var entry = toc[c.Index].FirstOrDefault();
                    return new ReaderLink($"Глава {c.Index + 1}", entry?.Title ?? c.Title,
                        new BookPosition(c.Index, entry?.CharOffset ?? 0), IsCurrent: c.Index == ChapterIndex);
                }).ToList();
                break;
            case ReaderPanel.Bookmarks:
                Links = _settings.Current.Bookmarks.Where(b => b.BookId == _bookId)
                    .OrderBy(b => b.ChapterIndex).ThenBy(b => b.CharOffset)
                    .Select(b => new ReaderLink(ChapterName(b.ChapterIndex),
                        string.IsNullOrEmpty(b.Preview) ? $"Смещение {b.CharOffset}" : b.Preview,
                        new BookPosition(b.ChapterIndex, b.CharOffset), Bookmark: b)).ToList();
                if (Links.Count == 0)
                    Hint = "Нажмите значок закладки вверху страницы или Ctrl+D.";
                break;
            case ReaderPanel.Notes:
                Links = _settings.Current.Notes.Where(n => n.BookId == _bookId)
                    .OrderBy(n => n.ChapterIndex).ThenBy(n => n.CharOffset)
                    .Select(n => new ReaderLink(ChapterName(n.ChapterIndex),
                        string.IsNullOrEmpty(n.Text) ? n.Quote : n.Text + " · " + n.Quote,
                        new BookPosition(n.ChapterIndex, n.CharOffset), Note: n)).ToList();
                if (Links.Count == 0)
                    Hint = "Выделите фразу на странице, чтобы сохранить её или добавить заметку.";
                break;
        }
    }

    private async Task SearchAsync()
    {
        _search?.Cancel();
        var session = _session;
        if (session is null)
            return;
        using var search = new CancellationTokenSource();
        _search = search;
        try
        {
            var query = Query.Trim();
            Links = [];
            Hint = "Введите слово или фразу";
            if (query.Length == 0)
                return;
            Hint = "Ищем по главам…";
            await Task.Delay(250, search.Token);
            var results = await Task.Run(() => ReaderTools.SearchAsync(session, query, search.Token), search.Token);
            if (search.IsCancellationRequested)
                return;
            Links = results;
            Hint = results.Count switch
            {
                0 => "Совпадений нет",
                ReaderTools.ResultLimit => $"Первые {ReaderTools.ResultLimit} совпадений",
                _ => $"Найдено совпадений — {results.Count}"
            };
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) when (search.IsCancellationRequested) { }
        catch (Exception ex) { if (!search.IsCancellationRequested) Hint = ex.Message; }
        finally
        {
            if (_search == search)
                _search = null;
        }
    }

    public void EditNote(int start, int length, LocalNote? existing = null)
    {
        var text = _chapter?.PlainText ?? "";
        if (existing is null && (length <= 0 || start < 0 || start > text.Length - length))
            return;
        _editing = existing;
        _quoteOffset = existing?.CharOffset ?? start;
        Quote = existing?.Quote ?? text.Substring(start, length);
        NoteText = existing?.Text ?? "";
        Color = existing?.Color ?? HighlightColor.Gold;
        Panel = ReaderPanel.Editor;
    }

    public async Task SaveNoteAsync()
    {
        if (string.IsNullOrWhiteSpace(Quote))
            return;
        var previous = _editing;
        var note = new LocalNote
        {
            BookId = _bookId, ChapterIndex = previous?.ChapterIndex ?? ChapterIndex, CharOffset = _quoteOffset,
            Quote = Quote, Color = Color, Text = NoteText.Trim()
        };
        await _settings.UpdateAsync(s =>
        {
            if (previous is not null)
                s.Notes.Remove(previous);
            s.Notes.Add(note);
        });
        _match = null;
        RefreshMarks();
        Panel = previous is null ? ReaderPanel.None : ReaderPanel.Notes;
    }

    public async Task RemoveLinkAsync(ReaderLink link)
    {
        await _settings.UpdateAsync(s =>
        {
            if (link.Note is not null) s.Notes.Remove(link.Note);
            if (link.Bookmark is not null) s.Bookmarks.Remove(link.Bookmark);
        });
        RefreshBookmark();
        RefreshLinks();
        RefreshMarks();
    }

    private void RefreshMarks()
    {
        var marks = ReaderTools.MarksFor(_chapter?.PlainText ?? "", _settings.Current.Notes, _bookId, ChapterIndex);
        Marks = _match is { } hit && hit.Position.ChapterIndex == ChapterIndex
            ? [.. marks, new TextMark(hit.Position.CharOffset, hit.Length, HighlightColor.Gold)]
            : marks;
    }
}

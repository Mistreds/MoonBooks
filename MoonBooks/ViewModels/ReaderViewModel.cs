using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Threading;
using MoonBooks.Core.Content;
using MoonBooks.Core.Parsing;
using MoonBooks.Core.Reading;
using MoonBooks.Reading;
using MoonBooks.Services;
using ReactiveUI;

namespace MoonBooks.ViewModels;

public sealed partial class ReaderViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly ILibraryService _library;
    private readonly ISettingsService _settings;
    private readonly IEnumerable<IBookParser> _parsers;
    private readonly string _cacheDirectory;
    private readonly string _appDataDirectory;
    private readonly PageLayoutEngine _layout = new();
    private readonly BookPaginator _paginator = new();
    private IBookSession? _session;
    private ChapterContent? _chapter;
    private string _fileHash = string.Empty;
    private string? _profile;
    private long _bookId;
    private int _totalChars;
    private int _layoutVersion;
    private IReadOnlyList<PageSlice> _pages = [];
    private int _pageIndex;
    private bool _restoring;
    private double _viewportWidth = 900;
    private double _viewportHeight = 700;
    private string _title = string.Empty;
    private string _chapterTitle = string.Empty;
    private string _currentChapterText = string.Empty;
    private string _pageStatusText = "Стр. 1 / 1 · Книга: …";
    private double _percent;
    private bool _animate = true;
    private bool _scrollMode;
    private string? _footnote;
    private bool _barsVisible = true;
    private readonly IDisposable _progressSubscription;
    private bool _pendingSettings;
    private bool _disposed;
    private BookPosition _savedPosition = BookPosition.Start;
    private readonly SemaphoreSlim _saving = new(1, 1);
    private int _imageVersion;
    private int _commitVersion;
    private bool _commitRelayout;
    private PageSlice? _leftPage;
    private PageSlice? _rightPage;
    private bool _spread;
    private IReadOnlyDictionary<string, byte[]>? _pageImages;
    private bool _isBookmarked;

    public ReaderViewModel(ILibraryService library, ISettingsService settings, IEnumerable<IBookParser> parsers, AppPaths paths)
    {
        _library = library;
        _settings = settings;
        _parsers = parsers;
        _cacheDirectory = paths.CacheDir;
        _appDataDirectory = paths.AppDataDir;
        var reader = settings.Current.Reader;
        _animate = reader.PageAnimation;
        _scrollMode = reader.ScrollMode;
        _paginator.Updated += OnPaginationUpdated;
        BackCommand = ReactiveCommand.Create(() => { });
        SelectTocCommand = ReactiveCommand.Create<TocEntry>(SelectToc);
        NextPageCommand = ReactiveCommand.Create(NextPage);
        PreviousPageCommand = ReactiveCommand.Create(PreviousPage);
        ToggleBookmarkCommand = ReactiveCommand.CreateFromTask(ToggleBookmarkAsync);
        CloseFootnoteCommand = ReactiveCommand.Create(() => { Footnote = null; });
        IncreaseFontCommand = ReactiveCommand.Create(() => { FontSize += 1; });
        DecreaseFontCommand = ReactiveCommand.Create(() => { FontSize -= 1; });
        SetThemeCommand = ReactiveCommand.Create<ReaderThemeKind>(theme => { Theme = theme; });
        SetAlignmentCommand = ReactiveCommand.Create<ReaderAlignment>(alignment => { Alignment = alignment; });
        ToggleSettingsCommand = ReactiveCommand.Create(() => { IsSettingsOpen = !IsSettingsOpen; });
        CloseSettingsCommand = ReactiveCommand.Create(() => { IsSettingsOpen = false; });
        ToggleScrollCommand = ReactiveCommand.Create(() => { ScrollMode = !ScrollMode; });
        ToggleHyphenationCommand = ReactiveCommand.Create(() => { Hyphenation = !Hyphenation; });
        ToggleBionicCommand = ReactiveCommand.Create(() => { Bionic = !Bionic; });
        ToggleAnimationCommand = ReactiveCommand.Create(() => { Animate = !Animate; });
        CycleSpacingCommand = ReactiveCommand.Create(CycleSpacing);
        CycleAlignmentCommand = ReactiveCommand.Create(() =>
        {
            Alignment = Alignment == ReaderAlignment.Justify ? ReaderAlignment.Left : ReaderAlignment.Justify;
        });

        _progressSubscription = this.WhenAnyValue(view => view.Percent)
            .Skip(1)
            .Throttle(TimeSpan.FromSeconds(2))
            .ObserveOn(RxSchedulers.MainThreadScheduler)
            .Subscribe(async _ => await FlushAsync());
    }

    public Narration.NarrationProject? CreateNarrationProject() =>
        _session is { Chapters.Count: > 0 }
            ? new(_session, ChapterIndex, _appDataDirectory, _fileHash)
            : null;

    public string Title
    {
        get => _title;
        private set => this.RaiseAndSetIfChanged(ref _title, value);
    }

    public string ChapterTitle
    {
        get => _chapterTitle;
        private set => this.RaiseAndSetIfChanged(ref _chapterTitle, value);
    }

    public string CurrentChapterText
    {
        get => _currentChapterText;
        private set => this.RaiseAndSetIfChanged(ref _currentChapterText, value);
    }

    public string PageStatusText
    {
        get => _pageStatusText;
        private set => this.RaiseAndSetIfChanged(ref _pageStatusText, value);
    }

    public double Percent
    {
        get => _percent;
        set
        {
            if (Math.Abs(_percent - value) < 0.01)
                return;
            this.RaiseAndSetIfChanged(ref _percent, value);
            if (!_restoring)
                SeekPercent(value);
        }
    }

    public bool Animate
    {
        get => _animate;
        set
        {
            if (value == _animate && value == Settings.PageAnimation)
                return;
            _animate = value;
            MutateReader(settings => settings.PageAnimation = value, relayout: false);
        }
    }

    public bool ScrollMode
    {
        get => _scrollMode;
        set
        {
            if (value == _scrollMode)
                return;
            this.RaiseAndSetIfChanged(ref _scrollMode, value);
            MutateReader(settings => settings.ScrollMode = value, relayout: true);
        }
    }

    public bool IsSettingsOpen
    {
        get => Panel == ReaderPanel.Appearance;
        set => Panel = value ? ReaderPanel.Appearance : ReaderPanel.None;
    }

    public string? Footnote
    {
        get => _footnote;
        private set
        {
            this.RaiseAndSetIfChanged(ref _footnote, value);
            this.RaisePropertyChanged(nameof(HasFootnote));
        }
    }

    public bool HasFootnote => !string.IsNullOrWhiteSpace(Footnote);

    public bool BarsVisible
    {
        get => _barsVisible;
        set => this.RaiseAndSetIfChanged(ref _barsVisible, value);
    }

    public PageSlice? LeftPage
    {
        get => _leftPage;
        private set => this.RaiseAndSetIfChanged(ref _leftPage, value);
    }

    public PageSlice? RightPage
    {
        get => _rightPage;
        private set => this.RaiseAndSetIfChanged(ref _rightPage, value);
    }

    public bool Spread
    {
        get => _spread;
        private set => this.RaiseAndSetIfChanged(ref _spread, value);
    }

    public IReadOnlyDictionary<string, byte[]>? PageImages
    {
        get => _pageImages;
        private set => this.RaiseAndSetIfChanged(ref _pageImages, value);
    }

    public ReaderSettings Settings => _settings.Current.Reader;
    public IReadOnlyList<TocEntry> Toc => _session?.Toc ?? [];
    public int ChapterIndex { get; private set; }
    public int CharOffset { get; private set; }
    public string FontLabel => Settings.FontFamily;
    public IReadOnlyList<string> FontChoices { get; } = ["PT Serif", "Times New Roman", "Arial", "Verdana"];
    public Thickness PageMargin => new(Settings.HorizontalMargin, 72, Settings.HorizontalMargin, 108);
    public double SpreadGap => Spread ? Settings.PageGap : 0;
    public double TapZonePixels => Math.Max(0, _viewportWidth * Settings.TapZoneWidthPercent / 100d);
    public string FontSizeLabel => $"Размер {Settings.FontSize:0}";
    public string LineSpacingLabel => $"Межстрочный интервал {Settings.LineSpacingFactor:0.00}×";
    public string ParagraphSpacingLabel => $"Интервал между абзацами {Settings.ParagraphSpacingFactor:0.00}×";
    public string PageGapLabel => $"Между страницами {Settings.PageGap:0} px";
    public string HorizontalMarginLabel => $"Поля {Settings.HorizontalMargin:0} px";
    public string TapZoneLabel => $"Зона перелистывания {Settings.TapZoneWidthPercent:0}%";

    public double FontSize
    {
        get => Settings.FontSize;
        set => SetSnapped(value, 12, 32, 1, (settings, snapped) => settings.FontSize = snapped, Settings.FontSize, relayout: true);
    }

    public string FontFamily
    {
        get => Settings.FontFamily;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || value == Settings.FontFamily)
                return;
            MutateReader(settings => settings.FontFamily = value, relayout: true);
        }
    }

    public double LineSpacingFactor
    {
        get => Settings.LineSpacingFactor;
        set => SetSnapped(value, 1, 2.4, 0.05, (settings, snapped) => settings.LineSpacingFactor = snapped, Settings.LineSpacingFactor, relayout: true);
    }

    public double ParagraphSpacingFactor
    {
        get => Settings.ParagraphSpacingFactor;
        set => SetSnapped(value, 0, 1.5, 0.05, (settings, snapped) => settings.ParagraphSpacingFactor = snapped, Settings.ParagraphSpacingFactor, relayout: true);
    }

    public double PageGap
    {
        get => Settings.PageGap;
        set => SetSnapped(value, 16, 120, 4, (settings, snapped) => settings.PageGap = snapped, Settings.PageGap, relayout: true);
    }

    public double HorizontalMargin
    {
        get => Settings.HorizontalMargin;
        set => SetSnapped(value, 16, 96, 4, (settings, snapped) => settings.HorizontalMargin = snapped, Settings.HorizontalMargin, relayout: true);
    }

    public double TapZoneWidthPercent
    {
        get => Settings.TapZoneWidthPercent;
        set => SetSnapped(value, 5, 35, 1, (settings, snapped) => settings.TapZoneWidthPercent = snapped, Settings.TapZoneWidthPercent, relayout: false);
    }

    public ReaderThemeKind Theme
    {
        get => Settings.Theme;
        set
        {
            if (value == Settings.Theme)
                return;
            MutateReader(settings => settings.Theme = value, relayout: false);
        }
    }

    public ReaderAlignment Alignment
    {
        get => Settings.Alignment;
        set
        {
            if (value == Settings.Alignment)
                return;
            MutateReader(settings => settings.Alignment = value, relayout: true);
        }
    }

    public bool Hyphenation
    {
        get => Settings.Hyphenation;
        set
        {
            if (value == Settings.Hyphenation)
                return;
            MutateReader(settings => settings.Hyphenation = value, relayout: true);
        }
    }

    public bool Bionic
    {
        get => Settings.Bionic;
        set
        {
            if (value == Settings.Bionic)
                return;
            MutateReader(settings => settings.Bionic = value, relayout: true);
        }
    }

    public bool IsWhiteTheme
    {
        get => Settings.Theme == ReaderThemeKind.White;
        set { if (value) Theme = ReaderThemeKind.White; }
    }

    public bool IsSepiaTheme
    {
        get => Settings.Theme == ReaderThemeKind.Sepia;
        set { if (value) Theme = ReaderThemeKind.Sepia; }
    }

    public bool IsGrayTheme
    {
        get => Settings.Theme == ReaderThemeKind.Gray;
        set { if (value) Theme = ReaderThemeKind.Gray; }
    }

    public bool IsBlackTheme
    {
        get => Settings.Theme == ReaderThemeKind.Black;
        set { if (value) Theme = ReaderThemeKind.Black; }
    }

    public bool IsLeftAligned => Alignment == ReaderAlignment.Left;
    public bool IsJustifyAligned => Alignment == ReaderAlignment.Justify;

    public bool IsBookmarked
    {
        get => _isBookmarked;
        private set => this.RaiseAndSetIfChanged(ref _isBookmarked, value);
    }

    public ReactiveCommand<TocEntry, Unit> SelectTocCommand { get; }
    public ReactiveCommand<Unit, Unit> BackCommand { get; }
    public ReactiveCommand<Unit, Unit> NextPageCommand { get; }
    public ReactiveCommand<Unit, Unit> PreviousPageCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleBookmarkCommand { get; }
    public ReactiveCommand<Unit, Unit> CloseFootnoteCommand { get; }
    public ReactiveCommand<Unit, Unit> IncreaseFontCommand { get; }
    public ReactiveCommand<Unit, Unit> DecreaseFontCommand { get; }
    public ReactiveCommand<ReaderThemeKind, Unit> SetThemeCommand { get; }
    public ReactiveCommand<ReaderAlignment, Unit> SetAlignmentCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleSettingsCommand { get; }
    public ReactiveCommand<Unit, Unit> CloseSettingsCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleScrollCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleHyphenationCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleBionicCommand { get; }
    public ReactiveCommand<Unit, Unit> ToggleAnimationCommand { get; }
    public ReactiveCommand<Unit, Unit> CycleSpacingCommand { get; }
    public ReactiveCommand<Unit, Unit> CycleAlignmentCommand { get; }

    public async Task<bool> LoadAsync(long bookId)
    {
        var book = await _library.GetBookAsync(bookId, CancellationToken.None);
        if (book is null || book.IsMissing)
            return false;
        var path = Path.Combine(_settings.Current.LibraryPath, book.FileName);
        if (!File.Exists(path))
            return false;
        var parser = _parsers.FirstOrDefault(item => item.CanParse(path));
        if (parser is null)
            return false;
        if (_session is not null)
        {
            await _session.DisposeAsync();
            _session = null;
        }

        _session = new MeasuredBookSession(await parser.OpenSessionAsync(path, CancellationToken.None));
        _bookId = bookId;
        _fileHash = book.FileHash;
        _profile = null;
        _totalChars = Math.Max(1, _session.TotalChars);
        Title = book.Title;
        var position = book.ReadingState is null
            ? BookPosition.Start
            : new BookPosition(book.ReadingState.ChapterIndex, book.ReadingState.CharOffset);
        ChapterIndex = Math.Clamp(position.ChapterIndex, 0, Math.Max(0, _session.Chapters.Count - 1));
        CharOffset = position.CharOffset;
        _savedPosition = position;
        if (book.TotalChars <= 0 && _session.TotalChars > 0)
            await _library.UpdateContentStatsAsync(bookId, _session.Chapters.Count, _session.TotalChars, CancellationToken.None);
        await LayoutAsync(Interlocked.Increment(ref _layoutVersion), keepPosition: true);
        return true;
    }

    public void SetViewport(double width, double height)
    {
        if (Math.Abs(width - _viewportWidth) < 4 && Math.Abs(height - _viewportHeight) < 4)
            return;
        _viewportWidth = width;
        _viewportHeight = height;
        this.RaisePropertyChanged(nameof(TapZonePixels));
        RequestLayout(keepPosition: true);
    }

    public bool CanTurnImmediately(int direction)
    {
        if (ScrollMode || _pages.Count == 0)
            return false;
        var step = Spread ? 2 : 1;
        return direction > 0
            ? _pageIndex + step < _pages.Count
            : _pageIndex - step >= 0;
    }

    public void Turn(int direction)
    {
        StopSpeech();
        _match = null;
        if (direction > 0)
            NextPage();
        else
            PreviousPage();
    }

    public void ShowFootnote(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || _session is null || !_session.Footnotes.TryGet(id, out var note))
        {
            Footnote = null;
            return;
        }

        Footnote = string.IsNullOrWhiteSpace(note.Title)
            ? PlainText.FromBlocks(note.Blocks)
            : note.Title + "\n" + PlainText.FromBlocks(note.Blocks);
    }

    public void SelectToc(TocEntry entry)
    {
        StopSpeech();
        ChapterIndex = entry.ChapterIndex;
        CharOffset = entry.CharOffset;
        RequestLayout(keepPosition: true);
    }

    public async Task FlushAsync()
    {
        if (_bookId == 0 || _disposed)
            return;
        await _saving.WaitAsync();
        try
        {
            var position = new BookPosition(ChapterIndex, CharOffset);
            if (_disposed || CharOffset == int.MaxValue || _savedPosition == position)
                return;
            await _library.SavePositionAsync(_bookId, ChapterIndex, CharOffset, Percent, CancellationToken.None);
            _savedPosition = position;
        }
        finally
        {
            _saving.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        _progressSubscription.Dispose();
        _search?.Cancel();
        StopSpeech();
        if (OperatingSystem.IsWindows())
            _speech?.Dispose();
        StopAutoScroll();
        _commitVersion++;
        _layoutVersion++;
        _imageVersion++;
        if (_pendingSettings)
        {
            await _settings.UpdateAsync(_ => { });
            _pendingSettings = false;
        }
        _paginator.Updated -= OnPaginationUpdated;
        _paginator.Dispose();
        if (_session is not null)
            await _session.DisposeAsync();
        _session = null;
    }

    private void NextPage()
    {
        var step = Spread ? 2 : 1;
        if (_pageIndex + step < _pages.Count)
        {
            _pageIndex += step;
            ApplyPage();
            return;
        }

        if (_session is null)
            return;
        if (ChapterIndex >= _session.Chapters.Count - 1)
        {
            CharOffset = _chapter?.PlainTextLength ?? 0;
            UpdateProgress();
            BarsVisible = true;
            return;
        }
        ChapterIndex++;
        CharOffset = 0;
        RequestLayout(keepPosition: true);
    }

    private void PreviousPage()
    {
        var step = Spread ? 2 : 1;
        if (_pageIndex - step >= 0)
        {
            _pageIndex -= step;
            ApplyPage();
            return;
        }

        if (ChapterIndex <= 0)
            return;
        ChapterIndex--;
        CharOffset = int.MaxValue;
        RequestLayout(keepPosition: true);
    }

    private void SeekPercent(double percent)
    {
        StopSpeech();
        if (_session is null || _session.Chapters.Count == 0)
            return;
        var target = (int)Math.Round(Math.Clamp(percent, 0, 100) / 100d * _session.TotalChars);
        var cursor = 0;
        for (var i = 0; i < _session.Chapters.Count; i++)
        {
            var length = _session.Chapters[i].PlainTextLength;
            if (cursor + length >= target || i == _session.Chapters.Count - 1)
            {
                ChapterIndex = i;
                CharOffset = Math.Clamp(target - cursor, 0, length);
                RequestLayout(keepPosition: true);
                return;
            }

            cursor += length;
        }
    }

    private void RequestLayout(bool keepPosition)
    {
        var version = Interlocked.Increment(ref _layoutVersion);
        _ = LayoutAsync(version, keepPosition);
    }

    private async Task LayoutAsync(int version, bool keepPosition)
    {
        var session = _session;
        if (session is null || session.Chapters.Count == 0)
            return;
        ChapterIndex = Math.Clamp(ChapterIndex, 0, session.Chapters.Count - 1);
        ChapterContent chapter;
        try
        {
            chapter = await session.GetChapterAsync(ChapterIndex, CancellationToken.None);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        if (version != Volatile.Read(ref _layoutVersion) || _session is null)
            return;
        try
        {
            await WarmImagesAsync(chapter);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        if (version != Volatile.Read(ref _layoutVersion))
            return;

        void Apply()
        {
            if (version != Volatile.Read(ref _layoutVersion) || _session is null)
                return;
            _chapter = chapter;
            Spread = Settings.AllowSpread && _viewportWidth > 1100 && !ScrollMode;
            var reader = Snapshot(Settings);
            var horizontalPadding = reader.HorizontalMargin * 2;
            var gap = Spread ? reader.PageGap : 0;
            var columnWidth = Spread
                ? Math.Max(240, (_viewportWidth - horizontalPadding - gap) / 2)
                : Math.Max(280, Math.Min(760, _viewportWidth - horizontalPadding));
            var pageHeight = Math.Max(240, _viewportHeight - PageMargin.Top - PageMargin.Bottom);
            var request = new PageLayoutRequest
            {
                Settings = reader,
                ColumnWidth = columnWidth,
                PageHeight = pageHeight,
                ImageSize = _session.TryGetCachedImageSize,
            };
            _pages = _layout.LayoutChapter(ChapterIndex, chapter, request);
            if (CharOffset == int.MaxValue)
                _pageIndex = Math.Max(0, _pages.Count - 1);
            else if (keepPosition)
                _pageIndex = PageLayoutEngine.PageIndexFor(_pages, CharOffset);
            if (Spread && _pageIndex % 2 == 1)
                _pageIndex--;
            _pageIndex = Math.Clamp(_pageIndex, 0, Math.Max(0, _pages.Count - 1));
            ApplyPage(keepAnchor: CharOffset != int.MaxValue || ScrollMode);
            this.RaisePropertyChanged(nameof(SpreadGap));
            this.RaisePropertyChanged(nameof(PageMargin));
            this.RaisePropertyChanged(nameof(TapZonePixels));
            ChapterTitle = chapter.Title;
            CurrentChapterText = chapter.PlainText;
            RefreshMarks();
            this.RaisePropertyChanged(nameof(ChapterLabel));
            this.RaisePropertyChanged(nameof(CanGoBack));
            this.RaisePropertyChanged(nameof(CanGoForward));

            this.RaisePropertyChanged(nameof(Toc));
            this.RaisePropertyChanged(nameof(Settings));
            this.RaisePropertyChanged(nameof(FontSize));
            this.RaisePropertyChanged(nameof(FontLabel));
            var profile = BookPaginator.LayoutProfileKey(_fileHash, request, Spread);
            if (_profile != profile)
            {
                _profile = profile;
                _paginator.Restart(_session, _fileHash, request, Spread, _cacheDirectory);
            }

        }

        if (Dispatcher.UIThread.CheckAccess())
            Apply();
        else
            await Dispatcher.UIThread.InvokeAsync(Apply);
    }

    private void ApplyPage(bool keepAnchor = false)
    {
        LeftPage = _pages.Count == 0 ? null : _pages[Math.Clamp(_pageIndex, 0, _pages.Count - 1)];
        RightPage = Spread && _pageIndex + 1 < _pages.Count ? _pages[_pageIndex + 1] : null;
        if (LeftPage is not null)
        {
            ChapterIndex = LeftPage.ChapterIndex;
            CharOffset = keepAnchor ? Math.Clamp(CharOffset, 0, _chapter?.PlainTextLength ?? 0) : LeftPage.StartCharOffset;
        }

        _ = LoadPageImagesAsync(++_imageVersion);
        UpdateProgress();
    }

    private void UpdateProgress()
    {
        var before = 0;
        if (_session is not null)
        {
            for (var i = 0; i < ChapterIndex && i < _session.Chapters.Count; i++)
                before += _session.Chapters[i].PlainTextLength;
        }

        _restoring = true;
        Percent = Math.Clamp((before + CharOffset) * 100d / _totalChars, 0, 100);
        _restoring = false;
        this.RaisePropertyChanged(nameof(Percentage));
        UpdatePageStatus();
    }

    private void UpdatePageStatus()
    {
        var chapterPages = Math.Max(1, _pages.Count);
        var chapterPage = _pages.Count == 0 ? 1 : _pageIndex + 1;
        var chapterPart = Spread && _pageIndex + 1 < _pages.Count
            ? $"Стр. {chapterPage}–{chapterPage + 1} / {chapterPages}"
            : $"Стр. {chapterPage} / {chapterPages}";
        var bookPart = "Книга: …";
        if (_paginator is not null && _session is not null)
        {
            var knownBefore = _paginator.KnownPagesBefore(ChapterIndex);
            var estimate = Math.Max(1, _paginator.EstimateTotal(_session.TotalChars, _session.Chapters));
            if (_paginator.IsComplete && _paginator.TotalPages is int total && knownBefore >= 0)
                bookPart = $"Книга: {knownBefore + chapterPage} / {Math.Max(total, knownBefore + chapterPage)}";
            else if (knownBefore >= 0)
                bookPart = $"Книга: ~{knownBefore + chapterPage} / {estimate}…";
            else
            {
                var approx = (int)Math.Round(Math.Clamp(Percent, 0, 100) / 100d * estimate);
                bookPart = $"Книга: ~{Math.Max(chapterPage, approx)} / {estimate}…";
            }
        }

        PageStatusText = $"{chapterPart} · {bookPart}";
        RefreshBookmark();
    }

    private void RefreshBookmark()
    {
        IsBookmarked = _settings.Current.Bookmarks.Any(mark =>
            mark.BookId == _bookId &&
            mark.ChapterIndex == ChapterIndex &&
            Math.Abs(mark.CharOffset - CharOffset) < 40);
    }

    private void OnPaginationUpdated()
    {
        if (Dispatcher.UIThread.CheckAccess())
            UpdatePageStatus();
        else
            Dispatcher.UIThread.Post(UpdatePageStatus);
    }

    private async Task WarmImagesAsync(ChapterContent chapter)
    {
        if (_session is null)
            return;
        foreach (var block in chapter.Blocks)
        {
            if (block is not ImageBlock image || string.IsNullOrWhiteSpace(image.ResourceId))
                continue;
            if (_session.TryGetCachedImageSize(image.ResourceId) is not null)
                continue;
            await _session.GetImageSizeAsync(image.ResourceId, CancellationToken.None);
        }
    }

    private async Task LoadPageImagesAsync(int version)
    {
        var session = _session;
        if (session is null || ScrollMode)
            return;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Collect(LeftPage, ids);
        Collect(RightPage, ids);
        var images = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            byte[]? bytes;
            try { bytes = await session.GetResourceBytesAsync(id, CancellationToken.None); }
            catch (ObjectDisposedException) { return; }
            if (bytes is { Length: > 0 })
                images[id] = bytes;
        }

        if (version != Volatile.Read(ref _imageVersion))
            return;
        void Publish()
        {
            if (version != Volatile.Read(ref _imageVersion))
                return;
            PageImages = images;
        }

        if (Dispatcher.UIThread.CheckAccess())
            Publish();
        else
            Dispatcher.UIThread.Post(Publish);
    }

    private static void Collect(PageSlice? slice, HashSet<string> ids)
    {
        if (slice is null)
            return;
        foreach (var fragment in slice.Fragments)
        {
            if (fragment.Source is ImageBlock image && !string.IsNullOrWhiteSpace(image.ResourceId))
                ids.Add(image.ResourceId);
        }
    }

    private static ReaderSettings Snapshot(ReaderSettings settings) => new()
    {
        FontSize = settings.FontSize,
        LineSpacing = settings.LineSpacing,
        LineSpacingFactor = settings.LineSpacingFactor,
        ParagraphSpacingFactor = settings.ParagraphSpacingFactor,
        PageGap = settings.PageGap,
        HorizontalMargin = settings.HorizontalMargin,
        TapZoneWidthPercent = settings.TapZoneWidthPercent,
        Theme = settings.Theme,
        Alignment = settings.Alignment,
        Hyphenation = settings.Hyphenation,
        PageAnimation = settings.PageAnimation,
        ScrollMode = settings.ScrollMode,
        FontFamily = settings.FontFamily,
        Bionic = settings.Bionic,
    };

    private void CycleSpacing()
    {
        var next = Settings.LineSpacingFactor + 0.15;
        LineSpacingFactor = next > 2.4 ? 1 : next;
    }

    private void SetSnapped(double value, double min, double max, double step, Action<ReaderSettings, double> apply, double current, bool relayout)
    {
        var snapped = ReaderSettings.Snap(value, min, max, step);
        if (Math.Abs(current - snapped) < 0.0001)
            return;
        MutateReader(settings => apply(settings, snapped), relayout);
    }

    private void MutateReader(Action<ReaderSettings> mutate, bool relayout)
    {
        mutate(Settings);
        _settings.Current.ReaderUpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _pendingSettings = true;
        Settings.ApplyDefaultsAndClamp(lineSpacingFactorPresent: true);
        if (relayout)
            _commitRelayout = true;
        RaiseReaderChrome();
        var version = ++_commitVersion;
        _ = CommitReaderAsync(version);
    }

    private async Task CommitReaderAsync(int version)
    {
        try
        {
            await Task.Delay(120);
        }
        catch (Exception)
        {
            return;
        }

        if (version != _commitVersion)
            return;
        var relayout = _commitRelayout;
        await _settings.UpdateAsync(_ => { });
        if (version != _commitVersion)
            return;
        _commitRelayout = false;
        _pendingSettings = false;
        if (relayout)
            RequestLayout(keepPosition: true);
    }

    private void RaiseReaderChrome()
    {
        this.RaisePropertyChanged(nameof(Settings));
        this.RaisePropertyChanged(nameof(FontSize));
        this.RaisePropertyChanged(nameof(FontFamily));
        this.RaisePropertyChanged(nameof(FontLabel));
        this.RaisePropertyChanged(nameof(FontSizeLabel));
        this.RaisePropertyChanged(nameof(LineSpacingFactor));
        this.RaisePropertyChanged(nameof(LineSpacingLabel));
        this.RaisePropertyChanged(nameof(ParagraphSpacingFactor));
        this.RaisePropertyChanged(nameof(ParagraphSpacingLabel));
        this.RaisePropertyChanged(nameof(PageGap));
        this.RaisePropertyChanged(nameof(PageGapLabel));
        this.RaisePropertyChanged(nameof(HorizontalMargin));
        this.RaisePropertyChanged(nameof(HorizontalMarginLabel));
        this.RaisePropertyChanged(nameof(TapZoneWidthPercent));
        this.RaisePropertyChanged(nameof(TapZoneLabel));
        this.RaisePropertyChanged(nameof(TapZonePixels));
        this.RaisePropertyChanged(nameof(PageMargin));
        this.RaisePropertyChanged(nameof(SpreadGap));
        this.RaisePropertyChanged(nameof(Theme));
        this.RaisePropertyChanged(nameof(Alignment));
        this.RaisePropertyChanged(nameof(Hyphenation));
        this.RaisePropertyChanged(nameof(Bionic));
        this.RaisePropertyChanged(nameof(Animate));
        this.RaisePropertyChanged(nameof(ScrollMode));
        this.RaisePropertyChanged(nameof(IsWhiteTheme));
        this.RaisePropertyChanged(nameof(IsSepiaTheme));
        this.RaisePropertyChanged(nameof(IsGrayTheme));
        this.RaisePropertyChanged(nameof(IsBlackTheme));
        this.RaisePropertyChanged(nameof(IsSageTheme));
        this.RaisePropertyChanged(nameof(IsInkTheme));
        this.RaisePropertyChanged(nameof(IsNight));
        this.RaisePropertyChanged(nameof(ThemeAction));
        this.RaisePropertyChanged(nameof(ViewAction));
        this.RaisePropertyChanged(nameof(AllowSpread));
        this.RaisePropertyChanged(nameof(ReverseTapZones));
        this.RaisePropertyChanged(nameof(Brightness));
        this.RaisePropertyChanged(nameof(DimOpacity));
        this.RaisePropertyChanged(nameof(BrightnessLabel));
        this.RaisePropertyChanged(nameof(Warmth));
        this.RaisePropertyChanged(nameof(WarmthLabel));
        this.RaisePropertyChanged(nameof(WarmthOpacity));
        this.RaisePropertyChanged(nameof(ShowRuler));
        this.RaisePropertyChanged(nameof(RulerIndex));
        this.RaisePropertyChanged(nameof(AutoModeIndex));
        this.RaisePropertyChanged(nameof(AutoScrollSpeed));
        this.RaisePropertyChanged(nameof(SpeedLabel));
        this.RaisePropertyChanged(nameof(IsLeftAligned));
        this.RaisePropertyChanged(nameof(IsJustifyAligned));
    }

    private async Task ToggleBookmarkAsync()
    {
        await _settings.UpdateAsync(settings =>
        {
            var existing = settings.Bookmarks.FirstOrDefault(mark => mark.BookId == _bookId && mark.ChapterIndex == ChapterIndex && Math.Abs(mark.CharOffset - CharOffset) < 40);
            if (existing is not null)
                settings.Bookmarks.Remove(existing);
            else
            {
                settings.Bookmarks.Add(new LocalBookmark
                {
                    BookId = _bookId,
                    ChapterIndex = ChapterIndex,
                    CharOffset = CharOffset,
                    CreatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Preview = ReaderTools.Excerpt(_chapter?.PlainText ?? "", CharOffset),
                });
            }
        });
        RefreshBookmark();
        if (Panel == ReaderPanel.Bookmarks)
            RefreshLinks();
    }
}

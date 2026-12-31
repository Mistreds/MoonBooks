using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive;
using System.Threading.Tasks;
using MoonBooks.Services;
using ReactiveUI;

namespace MoonBooks.ViewModels;

public sealed partial class SettingsViewModel : ViewModelBase
{
    private readonly ISettingsService _settings;
    private readonly ILibraryFolderService _libraryFolder;
    private string _libraryPath = string.Empty;
    private bool _moveBooks = true;
    private LibraryViewMode _viewMode;
    private double _fontSize = 18;
    private double _lineSpacingFactor = 1.5;
    private double _paragraphSpacingFactor = 0.55;
    private double _pageGap = 48;
    private double _horizontalMargin = 32;
    private double _tapZoneWidthPercent = 12;
    private ReaderThemeKind _theme;
    private ReaderAlignment _alignment;
    private bool _hyphenation;
    private bool _pageAnimation = true;
    private bool _scrollMode;
    private string _fontFamily = "PT Serif";
    private bool _bionic;
    private bool _watchLibrary = true;
    private string _status = string.Empty;

    public SettingsViewModel(ISettingsService settings, ILibraryFolderService libraryFolder)
    {
        _settings = settings;
        _libraryFolder = libraryFolder;
        Read(settings.Current);

        SaveReaderCommand = ReactiveCommand.CreateFromTask(SaveReaderAsync);
        ChangeLibraryCommand = ReactiveCommand.CreateFromTask(ChangeLibraryAsync);
        SetViewModeCommand = ReactiveCommand.CreateFromTask<LibraryViewMode>(SetViewModeAsync);
    }

    public IReadOnlyList<string> FontChoices { get; } =
        ["PT Serif", "Times New Roman", "Arial", "Verdana"];

    public IReadOnlyList<LabeledOption<ReaderThemeKind>> ThemeOptions { get; } =
    [
        new("Белая", ReaderThemeKind.White),
        new("Сепия", ReaderThemeKind.Sepia),
        new("Серая", ReaderThemeKind.Gray),
        new("Ночь", ReaderThemeKind.Black),
        new("Шалфей", ReaderThemeKind.Sage),
        new("Чернила", ReaderThemeKind.Ink),
    ];

    public IReadOnlyList<LabeledOption<ReaderAlignment>> AlignmentOptions { get; } =
    [
        new("По левому краю", ReaderAlignment.Left),
        new("По ширине", ReaderAlignment.Justify),
    ];

    public ReactiveCommand<Unit, Unit> SaveReaderCommand { get; }
    public ReactiveCommand<Unit, Unit> ChangeLibraryCommand { get; }
    public ReactiveCommand<LibraryViewMode, Unit> SetViewModeCommand { get; }

    public string LibraryPath
    {
        get => _libraryPath;
        set => this.RaiseAndSetIfChanged(ref _libraryPath, value);
    }

    public bool MoveBooks
    {
        get => _moveBooks;
        set => this.RaiseAndSetIfChanged(ref _moveBooks, value);
    }

    public LibraryViewMode ViewMode
    {
        get => _viewMode;
        private set
        {
            this.RaiseAndSetIfChanged(ref _viewMode, value);
            this.RaisePropertyChanged(nameof(IsShelvesMode));
            this.RaisePropertyChanged(nameof(IsGridMode));
            this.RaisePropertyChanged(nameof(IsListMode));
            this.RaisePropertyChanged(nameof(ViewModeLabel));
        }
    }

    public bool IsShelvesMode => ViewMode == LibraryViewMode.Shelves;
    public bool IsGridMode => ViewMode == LibraryViewMode.Grid;
    public bool IsListMode => ViewMode == LibraryViewMode.List;
    public string ViewModeLabel => ViewMode switch
    {
        LibraryViewMode.Shelves => "Сейчас: полки",
        LibraryViewMode.List => "Сейчас: список",
        _ => "Сейчас: сетка",
    };

    public double FontSize
    {
        get => _fontSize;
        set => this.RaiseAndSetIfChanged(ref _fontSize, value);
    }

    public double LineSpacingFactor
    {
        get => _lineSpacingFactor;
        set => this.RaiseAndSetIfChanged(ref _lineSpacingFactor, value);
    }

    public double ParagraphSpacingFactor
    {
        get => _paragraphSpacingFactor;
        set => this.RaiseAndSetIfChanged(ref _paragraphSpacingFactor, value);
    }

    public double PageGap
    {
        get => _pageGap;
        set => this.RaiseAndSetIfChanged(ref _pageGap, value);
    }

    public double HorizontalMargin
    {
        get => _horizontalMargin;
        set => this.RaiseAndSetIfChanged(ref _horizontalMargin, value);
    }

    public double TapZoneWidthPercent
    {
        get => _tapZoneWidthPercent;
        set => this.RaiseAndSetIfChanged(ref _tapZoneWidthPercent, value);
    }

    public ReaderThemeKind Theme
    {
        get => _theme;
        set
        {
            this.RaiseAndSetIfChanged(ref _theme, value);
            this.RaisePropertyChanged(nameof(SelectedTheme));
        }
    }

    public LabeledOption<ReaderThemeKind> SelectedTheme
    {
        get => ThemeOptions.First(option => option.Value == Theme);
        set
        {
            if (value is null || value.Value == Theme)
                return;
            Theme = value.Value;
        }
    }

    public ReaderAlignment Alignment
    {
        get => _alignment;
        set
        {
            this.RaiseAndSetIfChanged(ref _alignment, value);
            this.RaisePropertyChanged(nameof(SelectedAlignment));
        }
    }

    public LabeledOption<ReaderAlignment> SelectedAlignment
    {
        get => AlignmentOptions.First(option => option.Value == Alignment);
        set
        {
            if (value is null || value.Value == Alignment)
                return;
            Alignment = value.Value;
        }
    }

    public bool Hyphenation
    {
        get => _hyphenation;
        set => this.RaiseAndSetIfChanged(ref _hyphenation, value);
    }

    public bool PageAnimation
    {
        get => _pageAnimation;
        set => this.RaiseAndSetIfChanged(ref _pageAnimation, value);
    }

    public bool ScrollMode
    {
        get => _scrollMode;
        set => this.RaiseAndSetIfChanged(ref _scrollMode, value);
    }

    public string FontFamily
    {
        get => _fontFamily;
        set => this.RaiseAndSetIfChanged(ref _fontFamily, value);
    }

    public bool Bionic
    {
        get => _bionic;
        set => this.RaiseAndSetIfChanged(ref _bionic, value);
    }

    public bool WatchLibrary
    {
        get => _watchLibrary;
        set => this.RaiseAndSetIfChanged(ref _watchLibrary, value);
    }

    public string Status
    {
        get => _status;
        private set => this.RaiseAndSetIfChanged(ref _status, value);
    }

    public async Task ChangeLibraryAsync()
    {
        var result = await _libraryFolder.ChangeFolderAsync(LibraryPath, MoveBooks, default);
        if (result.Success && WatchLibrary != _settings.Current.WatchLibrary)
            await _settings.UpdateAsync(settings => settings.WatchLibrary = WatchLibrary);
        Status = result.Success
            ? result.Moved > 0 ? $"Папка изменена, перенесено книг: {result.Moved}." : "Папка библиотеки сохранена."
            : result.Error ?? "Не удалось сменить папку.";
        LibraryPath = _settings.Current.LibraryPath;
    }

    private async Task SetViewModeAsync(LibraryViewMode mode)
    {
        ViewMode = mode;
        await _settings.UpdateAsync(settings => settings.ViewMode = mode);
    }

    private async Task SaveReaderAsync()
    {
        FontSize = ReaderSettings.Snap(FontSize, 12, 32, 1);
        LineSpacingFactor = ReaderSettings.Snap(LineSpacingFactor, 1, 2.4, 0.05);
        ParagraphSpacingFactor = ReaderSettings.Snap(ParagraphSpacingFactor, 0, 1.5, 0.05);
        PageGap = ReaderSettings.Snap(PageGap, 16, 120, 4);
        HorizontalMargin = ReaderSettings.Snap(HorizontalMargin, 16, 96, 4);
        TapZoneWidthPercent = ReaderSettings.Snap(TapZoneWidthPercent, 5, 35, 1);
        await _settings.UpdateAsync(settings =>
        {
            settings.ReaderUpdatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            settings.Reader.FontSize = FontSize;
            settings.Reader.LineSpacingFactor = LineSpacingFactor;
            settings.Reader.ParagraphSpacingFactor = ParagraphSpacingFactor;
            settings.Reader.PageGap = PageGap;
            settings.Reader.HorizontalMargin = HorizontalMargin;
            settings.Reader.TapZoneWidthPercent = TapZoneWidthPercent;
            settings.Reader.Theme = Theme;
            settings.Reader.Alignment = Alignment;
            settings.Reader.Hyphenation = Hyphenation;
            settings.Reader.PageAnimation = PageAnimation;
            settings.Reader.ScrollMode = ScrollMode;
            settings.Reader.FontFamily = FontFamily;
            settings.Reader.Bionic = Bionic;
            settings.WatchLibrary = WatchLibrary;
            settings.ViewMode = ViewMode;
        });
        Status = "Настройки чтения сохранены.";
    }

    public void Refresh() => Read(_settings.Current);

    private void Read(AppSettings settings)
    {
        _libraryPath = settings.LibraryPath;
        _viewMode = settings.ViewMode;
        _fontSize = settings.Reader.FontSize;
        _lineSpacingFactor = settings.Reader.LineSpacingFactor;
        _paragraphSpacingFactor = settings.Reader.ParagraphSpacingFactor;
        _pageGap = settings.Reader.PageGap;
        _horizontalMargin = settings.Reader.HorizontalMargin;
        _tapZoneWidthPercent = settings.Reader.TapZoneWidthPercent;
        _theme = settings.Reader.Theme;
        _alignment = settings.Reader.Alignment;
        _hyphenation = settings.Reader.Hyphenation;
        _pageAnimation = settings.Reader.PageAnimation;
        _scrollMode = settings.Reader.ScrollMode;
        _fontFamily = settings.Reader.FontFamily;
        _bionic = settings.Reader.Bionic;
        _watchLibrary = settings.WatchLibrary;
    }
}

public sealed class LabeledOption<T>
    where T : struct
{
    public LabeledOption(string label, T value)
    {
        Label = label;
        Value = value;
    }

    public string Label { get; }
    public T Value { get; }

    public override string ToString() => Label;
}

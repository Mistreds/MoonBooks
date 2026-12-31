using System;
using System.ComponentModel;
using System.Reactive.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Styling;
using MoonBooks.Reading;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MoonBooks.Services;
using MoonBooks.ViewModels;

namespace MoonBooks.Views;

public partial class ReaderView : UserControl
{
    private readonly DispatcherTimer _hideTimer;
    private readonly TranslateTransform _hostShift = new();
    private readonly TranslateTransform _ghostShift = new();
    private ReaderViewModel? _subscribed;
    private ResourceDictionary? _theme;
    private ReaderThemeKind? _themeKind;
    private RenderTargetBitmap? _ghostBitmap;
    private int _slideVersion;
    private double? _rulerY;

    private void PlaceRuler(double? y = null)
    {
        if (_subscribed is not { ShowRuler: true } vm || Bounds.Height <= 0) return;
        var style = vm.Settings.Ruler;
        var line = vm.FontSize * vm.LineSpacingFactor;
        var height = style switch
        {
            ReadingRuler.Underline => 2,
            ReadingRuler.TwoLines => 2 * line,
            ReadingRuler.ThreeLines or ReadingRuler.Focus => 3 * line,
            ReadingRuler.FiveLines => 5 * line,
            _ => line
        };
        var center = Math.Clamp(y ?? _rulerY ?? Bounds.Height / 2, 0, Bounds.Height);
        _rulerY = center;
        var top = Math.Clamp(center - height / 2 + (style == ReadingRuler.Underline ? line / 2 : 0),
            0, Math.Max(0, Bounds.Height - height));
        RulerBand.Height = height;
        RulerBand.Margin = new Thickness(0, top, 0, 0);
        RulerBand.Opacity = style == ReadingRuler.Focus ? 0 : 1;
        RulerBand.Background = style == ReadingRuler.Underline
            ? new SolidColorBrush(Color.Parse("#CB429B88")) : new SolidColorBrush(Color.Parse("#3881BEAB"));
        RulerTop.IsVisible = RulerBottom.IsVisible = style == ReadingRuler.Focus;
        RulerTop.Height = top;
        RulerBottom.Height = Math.Max(0, Bounds.Height - top - height);
    }

    public ReaderView()
    {
        InitializeComponent();
        ReadingSurface.AddHandler(PointerPressedEvent, Reading_OnPointerPressed, RoutingStrategies.Tunnel, true);
        ReadingSurface.AddHandler(PointerReleasedEvent, Reading_OnPointerReleased, RoutingStrategies.Bubble, true);
        ReadingSurface.AddHandler(PointerWheelChangedEvent, Surface_OnWheel, RoutingStrategies.Tunnel);
        AttachedToVisualTree += (_, _) =>
        {
            _clock.Start();
            ClockLabel.Text = DateTime.Now.ToString("HH:mm");
            Dispatcher.UIThread.Post(() => Focus());
        };
        _clock.Tick += (_, _) => ClockLabel.Text = DateTime.Now.ToString("HH:mm");
        _autoTimer.Tick += Auto_OnTick;
        PageHost.RenderTransform = _hostShift;
        SlideGhost.RenderTransform = _ghostShift;
        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            if (DataContext is ReaderViewModel viewModel && !viewModel.HasPanel && !SelectionBar.IsVisible)
            {
                if (TopBar.IsPointerOver || BottomBar.IsPointerOver)
                    _hideTimer.Start();
                else
                    viewModel.BarsVisible = false;
            }
        };
        DataContextChanged += (_, _) =>
        {
            Unsubscribe();
            _subscribed = DataContext as ReaderViewModel;
            if (_subscribed is null)
                return;
            _subscribed.PropertyChanged += OnViewModelPropertyChanged;
            if (_subscribed.ScrollMode)
                RestoreScroll(_subscribed.CharOffset);
            ApplyTheme(_subscribed);
            PlaceRuler();
            ApplySpread(_subscribed);
            ShowBars();
            Focus();
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ReaderViewModel viewModel)
            return;
        if (e.PropertyName == nameof(ReaderViewModel.Theme) && _themeKind != viewModel.Theme)
            ApplyTheme(viewModel);
        if (e.PropertyName is nameof(ReaderViewModel.Spread) or nameof(ReaderViewModel.Settings))
            ApplySpread(viewModel);
        if (e.PropertyName is nameof(ReaderViewModel.ShowRuler) or nameof(ReaderViewModel.RulerIndex))
            PlaceRuler();
        if (e.PropertyName == nameof(ReaderViewModel.Panel))
        {
            ShowBars();
            if (viewModel.HasPanel)
                SelectionBar.IsVisible = false;
            if (viewModel.IsSearch)
                Dispatcher.UIThread.Post(() => { FindBox.Focus(); FindBox.SelectAll(); });
            else if (!viewModel.HasPanel)
                Focus();
            if (viewModel.IsSettingsOpen)
                OptionsScroll.ScrollToHome();
        }
        if (e.PropertyName == nameof(ReaderViewModel.Marks) && viewModel.ScrollMode)
            RestoreScroll(viewModel.CharOffset);
        if (e.PropertyName == nameof(ReaderViewModel.LeftPage))
            ClearSelection();
        if (e.PropertyName == nameof(ReaderViewModel.AutoScrolling))
        {
            if (viewModel.AutoScrolling)
            {
                _distance = 0;
                _waitingForChapter = false;
                RestoreScroll(viewModel.CharOffset);
                _lastTick = Environment.TickCount64;
                _autoTimer.Start();
            }
            else
                _autoTimer.Stop();
        }
    }

    private void ShowBars()
    {
        if (DataContext is ReaderViewModel viewModel)
            viewModel.BarsVisible = true;
        _hideTimer.Stop();
        _hideTimer.Start();
    }

    private void ApplyTheme(ReaderViewModel viewModel)
    {
        ThemeScope.RequestedThemeVariant = viewModel.IsNight ? ThemeVariant.Dark : ThemeVariant.Light;
        _themeKind = viewModel.Theme;
        var key = "ReaderTheme" + viewModel.Theme;
        if (Application.Current?.Resources.TryGetResource(key, null, out var value) != true || value is not ResourceDictionary source)
            return;

        // The application dictionary can have only one owner. Reusing it here detaches it from
        // the app when the reader closes and takes the rest of the window's resources with it.
        var copy = new ResourceDictionary();
        foreach (var resourceKey in source.Keys)
            copy[resourceKey] = source[resourceKey];
        if (_theme is not null)
            Resources.MergedDictionaries.Remove(_theme);
        _theme = copy;
        Resources.MergedDictionaries.Add(copy);
    }

    private void ApplySpread(ReaderViewModel viewModel)
    {
        LeftPage.SetValue(Grid.ColumnSpanProperty, viewModel.Spread ? 1 : 2);
        LeftPage.HorizontalAlignment = viewModel.Spread ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        LeftPage.MaxWidth = viewModel.Spread ? double.PositiveInfinity : 760;
    }

    private void Host_OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        PlaceRuler();
        if (DataContext is ReaderViewModel viewModel)
            viewModel.SetViewport(e.NewSize.Width, e.NewSize.Height);
    }

    private void Step_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag } || DataContext is not ReaderViewModel viewModel)
            return;
        switch (tag)
        {
            case "line+":
                viewModel.LineSpacingFactor += 0.05;
                break;
            case "line-":
                viewModel.LineSpacingFactor -= 0.05;
                break;
            case "para+":
                viewModel.ParagraphSpacingFactor += 0.05;
                break;
            case "para-":
                viewModel.ParagraphSpacingFactor -= 0.05;
                break;
            case "gap+":
                viewModel.PageGap += 4;
                break;
            case "gap-":
                viewModel.PageGap -= 4;
                break;
            case "margin+":
                viewModel.HorizontalMargin += 4;
                break;
            case "margin-":
                viewModel.HorizontalMargin -= 4;
                break;
            case "zone+":
                viewModel.TapZoneWidthPercent += 1;
                break;
            case "zone-":
                viewModel.TapZoneWidthPercent -= 1;
                break;
        }
    }

    private void RequestTurn(int direction)
    {
        if (DataContext is not ReaderViewModel viewModel || viewModel.ScrollMode)
            return;
        if (SlideGhost.IsVisible)
        {
            CancelSlide();
            viewModel.Turn(direction);
            return;
        }

        if (!viewModel.Animate || !viewModel.CanTurnImmediately(direction))
        {
            CancelSlide();
            viewModel.Turn(direction);
            return;
        }

        CancelSlide();
        RenderTargetBitmap? bitmap;
        try
        {
            bitmap = CapturePage();
        }
        catch (Exception)
        {
            bitmap = null;
        }

        if (bitmap is null)
        {
            viewModel.Turn(direction);
            return;
        }

        var version = ++_slideVersion;
        var width = Math.Max(PageHost.Bounds.Width, 1);
        SlideGhost.IsVisible = false;
        SlideGhost.Source = null;
        _ghostBitmap?.Dispose();
        _ghostBitmap = bitmap;
        SlideGhost.Source = bitmap;
        SlideGhost.IsVisible = true;
        _ghostShift.Transitions = null;
        _hostShift.Transitions = null;
        _ghostShift.X = 0;
        _hostShift.X = direction * width;
        viewModel.Turn(direction);
        _ = RunSlideAsync(version, direction, width);
    }

    private async Task RunSlideAsync(int version, int direction, double width)
    {
        await PostAsync(DispatcherPriority.Background);
        if (version != _slideVersion)
            return;
        var duration = TimeSpan.FromMilliseconds(220);
        _ghostShift.Transitions = ShiftTransition(duration);
        _hostShift.Transitions = ShiftTransition(duration);
        _ghostShift.X = -direction * width;
        _hostShift.X = 0;
        await Task.Delay(duration + TimeSpan.FromMilliseconds(40));
        if (version != _slideVersion)
            return;
        _hostShift.Transitions = null;
        _ghostShift.Transitions = null;
        _hostShift.X = 0;
        _ghostShift.X = 0;
        ClearGhost();
    }

    private static Transitions ShiftTransition(TimeSpan duration) => new()
    {
        new DoubleTransition
        {
            Property = TranslateTransform.XProperty,
            Duration = duration,
            Easing = new CubicEaseOut(),
        },
    };

    private RenderTargetBitmap? CapturePage()
    {
        var size = PageHost.Bounds.Size;
        if (size.Width < 2 || size.Height < 2)
            return null;
        var scaling = Math.Max(1, TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
        var pixelSize = new PixelSize(
            Math.Max(1, (int)Math.Round(size.Width * scaling)),
            Math.Max(1, (int)Math.Round(size.Height * scaling)));
        var bitmap = new RenderTargetBitmap(pixelSize, new Vector(96 * scaling, 96 * scaling));
        bitmap.Render(PageHost);
        return bitmap;
    }

    private void CancelSlide()
    {
        _slideVersion++;
        _hostShift.Transitions = null;
        _ghostShift.Transitions = null;
        _hostShift.X = 0;
        _ghostShift.X = 0;
        ClearGhost();
    }

    private void ClearGhost()
    {
        SlideGhost.IsVisible = false;
        SlideGhost.Source = null;
        var bitmap = _ghostBitmap;
        _ghostBitmap = null;
        if (bitmap is not null)
            Dispatcher.UIThread.Post(bitmap.Dispose, DispatcherPriority.Background);
    }

    private static Task PostAsync(DispatcherPriority priority)
    {
        var source = new TaskCompletionSource();
        Dispatcher.UIThread.Post(() => source.TrySetResult(), priority);
        return source.Task;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _hideTimer.Stop();
        _autoTimer.Stop();
        _clock.Stop();
        Unsubscribe();
        CancelSlide();
        if (_theme is not null)
        {
            Resources.MergedDictionaries.Remove(_theme);
            _theme = null;
            _themeKind = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    private async void Back_OnClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window { DataContext: ShellViewModel shell } window)
        {
            if (window.WindowState == WindowState.FullScreen)
                ToggleFullscreen();
            await shell.ShowLibraryAsync();
        }
    }

    private void Page_OnFootnote(object? sender, string id)
    {
        if (DataContext is ReaderViewModel viewModel)
            viewModel.ShowFootnote(id);
    }
}

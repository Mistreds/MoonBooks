using System;
using System.Reactive;
using System.Reactive.Linq;
using System.Threading.Tasks;
using Avalonia.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MoonBooks.Core.Domain;
using MoonBooks.Data;
using MoonBooks.Services;
using ReactiveUI;

namespace MoonBooks.ViewModels;

public sealed class ShellViewModel : ViewModelBase
{
    private readonly IServiceProvider _services;
    private readonly IDbContextFactory<BookDbContext> _dbFactory;
    private readonly ISettingsService _settings;
    private readonly ICategoryService _categories;
    private readonly LibraryWatcher _watcher;
    private readonly SyncScheduler _scheduler;
    private readonly ISyncService _sync;
    private ViewModelBase? _currentPage;
    private string _syncMessage = "Синхронизация выключена";
    private SyncState _syncState = SyncState.Disabled;
    private ReaderViewModel? _reader;

    public ShellViewModel(
        IServiceProvider services,
        IDbContextFactory<BookDbContext> dbFactory,
        ISettingsService settings,
        ICategoryService categories,
        LibraryViewModel library,
        SettingsViewModel settingsViewModel,
        LibraryWatcher watcher,
        SyncScheduler scheduler,
        ISyncService sync)
    {
        _services = services;
        _dbFactory = dbFactory;
        _settings = settings;
        _categories = categories;
        Library = library;
        Settings = settingsViewModel;
        _watcher = watcher;
        _scheduler = scheduler;
        _sync = sync;
        library.Attach(id =>
        {
            var done = new TaskCompletionSource<bool>();
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    await OpenBookAsync(id);
                    done.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    done.TrySetException(ex);
                }
            }, DispatcherPriority.Background);
            return done.Task;
        });
        ShowLibraryCommand = ReactiveCommand.CreateFromTask(ShowLibraryAsync);
        ShowSettingsCommand = ReactiveCommand.CreateFromTask(ShowSettingsAsync);
        SyncCommand = ReactiveCommand.CreateFromTask(() => sync.SyncNowAsync());
        sync.Status.ObserveOn(ReactiveUI.RxSchedulers.MainThreadScheduler).Subscribe(status =>
        {
            SyncState = status.State;
            SyncMessage = status.LastSyncedAt is null
                ? status.Message
                : $"{status.Message} · {status.LastSyncedAt:HH:mm}";
        });
    }

    public LibraryViewModel Library { get; }
    public SettingsViewModel Settings { get; }
    public ReactiveCommand<Unit, Unit> ShowLibraryCommand { get; }
    public ReactiveCommand<Unit, Unit> ShowSettingsCommand { get; }
    public ReactiveCommand<Unit, Unit> SyncCommand { get; }

    public ViewModelBase? CurrentPage
    {
        get => _currentPage;
        private set
        {
            this.RaiseAndSetIfChanged(ref _currentPage, value);
            this.RaisePropertyChanged(nameof(ShowSidebar));
            this.RaisePropertyChanged(nameof(IsLibraryPage));
            this.RaisePropertyChanged(nameof(IsSettingsPage));
        }
    }

    public bool CanSync => _settings.Current.SyncProvider != SyncProviderKind.None;
    public bool ShowSidebar => CurrentPage is not ReaderViewModel;
    public bool IsLibraryPage => CurrentPage is LibraryViewModel;
    public bool IsSettingsPage => CurrentPage is SettingsViewModel;

    public string SyncMessage
    {
        get => _syncMessage;
        private set => this.RaiseAndSetIfChanged(ref _syncMessage, value);
    }

    public SyncState SyncState
    {
        get => _syncState;
        private set => this.RaiseAndSetIfChanged(ref _syncState, value);
    }

    public async Task InitializeAsync()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        await db.Database.MigrateAsync();
        System.IO.Directory.CreateDirectory(_settings.Current.LibraryPath);
        await _categories.EnsureFavoritesAsync(default);
        _watcher.Start();
        var libraryPath = _settings.Current.LibraryPath;
        var watching = _settings.Current.WatchLibrary;
        _settings.Changes.ObserveOn(RxSchedulers.MainThreadScheduler).Subscribe(settings =>
        {
            this.RaisePropertyChanged(nameof(CanSync));
            if (!CanSync)
                SyncMessage = "Синхронизация выключена";
            else if (SyncState is SyncState.Disabled)
                SyncMessage = "Готово к синхронизации";
            if (libraryPath == settings.LibraryPath && watching == settings.WatchLibrary)
                return;
            libraryPath = settings.LibraryPath;
            watching = settings.WatchLibrary;
            _watcher.Start();
        });
        CurrentPage = Library;
        await Library.LoadAsync();
        _scheduler.Start();
    }

    public async Task ShowLibraryAsync()
    {
        var reader = _reader;
        _reader = null;
        if (reader is not null)
        {
            await reader.FlushAsync();
            await reader.DisposeAsync();
        }

        CurrentPage = Library;
        await Library.LoadAsync();
        if (reader is not null)
            await _scheduler.OnBookOpenCloseAsync();
    }

    public Task ShowSettingsAsync()
    {
        Settings.Refresh();
        CurrentPage = Settings;
        return Task.CompletedTask;
    }

    public async Task OpenBookAsync(long bookId)
    {
        if (_reader is not null)
        {
            await _reader.FlushAsync();
            await _reader.DisposeAsync();
            _reader = null;
        }

        await _scheduler.OnBookOpenCloseAsync();
        // The shell owns the reading session. The root container must not keep
        // every previously opened book and dispose its reader again on exit.
        var reader = ActivatorUtilities.CreateInstance<ReaderViewModel>(_services);
        var opened = await reader.LoadAsync(bookId);
        if (!opened)
        {
            await reader.DisposeAsync();
            return;
        }

        _reader = reader;
        CurrentPage = reader;
    }

    public async Task ShutdownAsync()
    {
        if (_reader is not null)
        {
            await _reader.FlushAsync();
            await _reader.DisposeAsync();
            _reader = null;
        }
        _watcher.Dispose();
        _scheduler.Dispose();
    }
}

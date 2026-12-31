using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MoonBooks.Core.Parsing;
using MoonBooks.Core.Sync;
using MoonBooks.Data;
using MoonBooks.EpubParser;
using MoonBooks.Fb2Parser;
using MoonBooks.Services;
using MoonBooks.ViewModels;
using MoonBooks.Views;

namespace MoonBooks;

public partial class App : Application
{
    private IHost? _host;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public static IHost CreateHost(AppPaths paths)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(paths);
        builder.Services.AddSingleton<ISettingsService>(new SettingsService(paths));
        if (OperatingSystem.IsWindows())
            builder.Services.AddSingleton<ISecretStore, DpapiSecretStore>();
        else
            builder.Services.AddSingleton<ISecretStore, FileSecretStore>();

        builder.Services.AddDbContextFactory<BookDbContext>(options =>
            options.UseSqlite($"Data Source={paths.DatabasePath}", sqlite => sqlite.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)));
        builder.Services.AddSingleton<IBookParser, Fb2BookParser>();
        builder.Services.AddSingleton<IBookParser, EpubBookParser>();
        builder.Services.AddSingleton<IBookParser, TextBookParser>();
        builder.Services.AddSingleton<ICoverCache, CoverCache>();
        builder.Services.AddSingleton<ICategoryService, CategoryService>();
        builder.Services.AddSingleton<ILibraryFolderService, LibraryFolderService>();
        builder.Services.AddSingleton<IBookImportService, BookImportService>();
        builder.Services.AddSingleton<ILibraryService, LibraryService>();
        builder.Services.AddSingleton<LibraryWatcher>();
        builder.Services.AddSingleton<IMoonPlusPositionMapper, MoonPlusPositionMapper>();
        builder.Services.AddSingleton<ISyncProviderFactory, SyncProviderFactory>();
        builder.Services.AddSingleton<SyncEngine>();
        builder.Services.AddSingleton<IDialogService, DialogService>();
        builder.Services.AddSingleton<ISyncService, SyncService>();
        builder.Services.AddSingleton<SyncScheduler>();
        builder.Services.AddSingleton<LibraryViewModel>();
        builder.Services.AddSingleton<SettingsViewModel>();
        builder.Services.AddSingleton<ShellViewModel>();

        var host = builder.Build();
        var settingsView = host.Services.GetRequiredService<SettingsViewModel>();
        settingsView.AttachSync(host.Services.GetRequiredService<ISecretStore>(), host.Services.GetRequiredService<ISyncProviderFactory>());
        return host;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            _host = CreateHost(new AppPaths());
            var shell = _host.Services.GetRequiredService<ShellViewModel>();
            desktop.MainWindow = new MainWindow { DataContext = shell };
            var closing = false;
            var readyToExit = false;
            desktop.MainWindow.Closing += async (_, args) =>
            {
                if (readyToExit)
                    return;
                args.Cancel = true;
                if (closing)
                    return;
                closing = true;
                try
                {
                    await shell.ShutdownAsync();
                    readyToExit = true;
                    Dispatcher.UIThread.Post(desktop.MainWindow.Close);
                }
                catch (Exception ex)
                {
                    closing = false;
                    await _host.Services.GetRequiredService<IDialogService>()
                        .ShowMessageAsync("Не удалось сохранить данные", ex.Message);
                }
            };
            desktop.Exit += (_, _) => _host.Dispose();
            Dispatcher.UIThread.Post(async () => await shell.InitializeAsync());
        }

        base.OnFrameworkInitializationCompleted();
    }
}

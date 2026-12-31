using Microsoft.EntityFrameworkCore;
using MoonBooks.Core.Domain;
using MoonBooks.Data;
using MoonBooks.Services;

namespace MoonBooks.Tests;

public class SettingsAndFolderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "moonbooks-settings-" + Guid.NewGuid().ToString("N"));

    public SettingsAndFolderTests() => Directory.CreateDirectory(_root);

    [Fact]
    public async Task Move_cannot_replace_existing_book_or_delete_unrelated_partial_files()
    {
        var source = Directory.CreateDirectory(Path.Combine(_root, "source")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        await File.WriteAllTextAsync(Path.Combine(source, "Kept.fb2"), "source");
        await File.WriteAllTextAsync(Path.Combine(target, "Kept.fb2"), "other");
        await File.WriteAllTextAsync(Path.Combine(target, "unrelated.partial"), "untouched");
        var (settings, folder) = await CreateFolderServiceAsync(source);
        var result = await folder.ChangeFolderAsync(target, true, default);
        Assert.False(result.Success);
        Assert.Equal(source, settings.Current.LibraryPath);
        Assert.Equal("source", await File.ReadAllTextAsync(Path.Combine(source, "Kept.fb2")));
        Assert.Equal("other", await File.ReadAllTextAsync(Path.Combine(target, "Kept.fb2")));
        Assert.Equal("untouched", await File.ReadAllTextAsync(Path.Combine(target, "unrelated.partial")));
    }

    [Fact]
    public async Task Parallel_edits_preserve_notes_and_clamp_reader_controls()
    {
        var path = Path.Combine(_root, "settings.json");
        var library = Path.Combine(_root, "books");
        var service = new SettingsService(path, library);
        await Task.WhenAll(Enumerable.Range(0, 15).Select(i => service.UpdateAsync(s =>
        {
            s.Notes.Add(new LocalNote { BookId = i, Quote = "цитата", Color = HighlightColor.Mint });
            s.Reader.Brightness = -1;
            s.Reader.AutoScrollSpeed = 999;
            s.Reader.Theme = ReaderThemeKind.Ink;
            s.Reader.AllowSpread = false;
        })));
        var saved = new SettingsService(path, library).Current;
        Assert.Equal(Enumerable.Range(0, 15).Select(i => (long)i), saved.Notes.Select(n => n.BookId).Order());
        Assert.All(saved.Notes, n => Assert.Equal(HighlightColor.Mint, n.Color));
        Assert.Equal(20, saved.Reader.Brightness);
        Assert.Equal(120, saved.Reader.AutoScrollSpeed);
        Assert.Equal(ReaderThemeKind.Ink, saved.Reader.Theme);
        Assert.False(saved.Reader.AllowSpread);
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public async Task Settings_roundtrip_preserves_reader_view_mode_and_device()
    {
        var path = Path.Combine(_root, "settings.json");
        var library = Path.Combine(_root, "library");
        var service = new SettingsService(path, library);
        var device = service.Current.DeviceId;

        await service.UpdateAsync(settings =>
        {
            settings.ViewMode = LibraryViewMode.List;
            settings.Reader.FontSize = 22;
            settings.Reader.Theme = ReaderThemeKind.Black;
            settings.Reader.Bionic = true;
            settings.Reader.LineSpacingFactor = 1.8;
            settings.Reader.ParagraphSpacingFactor = 0.8;
            settings.Reader.PageGap = 72;
            settings.Reader.HorizontalMargin = 40;
            settings.Reader.TapZoneWidthPercent = 18;
            settings.SyncProvider = SyncProviderKind.WebDav;
            settings.WatchLibrary = false;
        });

        var reloaded = new SettingsService(path, library);
        Assert.Equal(device, reloaded.Current.DeviceId);
        Assert.Equal(LibraryViewMode.List, reloaded.Current.ViewMode);
        Assert.Equal(22, reloaded.Current.Reader.FontSize);
        Assert.Equal(ReaderThemeKind.Black, reloaded.Current.Reader.Theme);
        Assert.True(reloaded.Current.Reader.Bionic);
        Assert.False(reloaded.Current.WatchLibrary);
        Assert.Equal(library, reloaded.Current.LibraryPath);
        Assert.Equal(72, reloaded.Current.Reader.PageGap);
        Assert.Equal(1.8, reloaded.Current.Reader.LineSpacingFactor);
        Assert.Equal(0.8, reloaded.Current.Reader.ParagraphSpacingFactor);
        Assert.Equal(40, reloaded.Current.Reader.HorizontalMargin);
        Assert.Equal(18, reloaded.Current.Reader.TapZoneWidthPercent);
    }

    [Fact]
    public void Legacy_line_spacing_preset_becomes_factor()
    {
        var path = Path.Combine(_root, "legacy.json");
        File.WriteAllText(path, """{"reader":{"lineSpacing":"relaxed","fontSize":19}}""");
        var service = new SettingsService(path, Path.Combine(_root, "legacy-lib"));
        Assert.Equal(1.8, service.Current.Reader.LineSpacingFactor);
        Assert.Equal(0.55, service.Current.Reader.ParagraphSpacingFactor);
        Assert.Equal(48, service.Current.Reader.PageGap);
        Assert.Equal(32, service.Current.Reader.HorizontalMargin);
        Assert.Equal(12, service.Current.Reader.TapZoneWidthPercent);
        Assert.Equal(19, service.Current.Reader.FontSize);
    }

    [Fact]
    public async Task Settings_changes_are_observable()
    {
        var service = new SettingsService(Path.Combine(_root, "s2.json"), Path.Combine(_root, "lib2"));
        LibraryViewMode? seen = null;
        using var sub = service.Changes.Subscribe(settings => seen = settings.ViewMode);
        await service.UpdateAsync(settings => settings.ViewMode = LibraryViewMode.Shelves);
        Assert.Equal(LibraryViewMode.Shelves, seen);
    }

    [Fact]
    public async Task File_secret_store_roundtrip_is_owner_only()
    {
        var store = new FileSecretStore(Path.Combine(_root, "secrets"));
        await store.SetAsync(SecretKeys.WebDavPassword, "p@ss", default);
        Assert.Equal("p@ss", await store.GetAsync(SecretKeys.WebDavPassword, default));

        var file = Path.Combine(_root, "secrets", SecretKeys.WebDavPassword);
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(file);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
            Assert.False(mode.HasFlag(UnixFileMode.GroupRead));
            Assert.False(mode.HasFlag(UnixFileMode.OtherRead));
        }

        await store.RemoveAsync(SecretKeys.WebDavPassword, default);
        Assert.Null(await store.GetAsync(SecretKeys.WebDavPassword, default));
    }

    [Fact]
    public async Task Dpapi_store_refuses_linux()
    {
        if (OperatingSystem.IsWindows())
            return;

#pragma warning disable CA1416
        var store = new DpapiSecretStore(Path.Combine(_root, "dpapi"));
        await Assert.ThrowsAsync<PlatformNotSupportedException>(() => store.SetAsync("k", "v", default));
#pragma warning restore CA1416
    }

    [Fact]
    public async Task Move_folder_copies_verifies_and_deletes_source()
    {
        var oldPath = Path.Combine(_root, "old");
        var newPath = Path.Combine(_root, "new");
        Directory.CreateDirectory(oldPath);
        var bookPath = Path.Combine(oldPath, "Kept.fb2");
        await File.WriteAllTextAsync(bookPath, "<FictionBook>tale</FictionBook>");

        var (settings, folder) = await CreateFolderServiceAsync(oldPath);
        var result = await folder.ChangeFolderAsync(newPath, moveBooks: true, default);

        Assert.True(result.Success);
        Assert.Equal(1, result.Moved);
        Assert.False(File.Exists(bookPath));
        Assert.Equal("<FictionBook>tale</FictionBook>", await File.ReadAllTextAsync(Path.Combine(newPath, "Kept.fb2")));
        Assert.Equal(Path.GetFullPath(newPath), settings.Current.LibraryPath);
    }

    [Fact]
    public async Task Move_folder_rolls_back_when_a_file_is_missing()
    {
        var oldPath = Path.Combine(_root, "old2");
        var newPath = Path.Combine(_root, "new2");
        Directory.CreateDirectory(oldPath);
        var kept = Path.Combine(oldPath, "Kept.fb2");
        await File.WriteAllTextAsync(kept, "kept");

        var (settings, folder) = await CreateFolderServiceAsync(oldPath, extraMissing: "Gone.fb2");
        var result = await folder.ChangeFolderAsync(newPath, moveBooks: true, default);

        Assert.False(result.Success);
        Assert.True(File.Exists(kept));
        Assert.False(File.Exists(Path.Combine(newPath, "Kept.fb2")));
        Assert.Equal(Path.GetFullPath(oldPath), settings.Current.LibraryPath);
    }

    private async Task<(SettingsService Settings, LibraryFolderService Folder)> CreateFolderServiceAsync(string library, string? extraMissing = null)
    {
        var dbPath = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".db");
        var options = new DbContextOptionsBuilder<BookDbContext>().UseSqlite($"Data Source={dbPath}").Options;
        await using (var db = new BookDbContext(options))
        {
            await db.Database.MigrateAsync();
            db.Books.Add(new Book
            {
                Title = "Kept",
                SortTitle = "kept",
                Format = BookFormat.Fb2,
                FileName = "Kept.fb2",
                FileHash = new string('a', 64),
                AddedAtUtc = DateTime.UtcNow,
            });
            if (extraMissing is not null)
            {
                db.Books.Add(new Book
                {
                    Title = "Gone",
                    SortTitle = "gone",
                    Format = BookFormat.Fb2,
                    FileName = extraMissing,
                    FileHash = new string('b', 64),
                    AddedAtUtc = DateTime.UtcNow,
                });
            }

            await db.SaveChangesAsync();
        }

        var settings = new SettingsService(Path.Combine(_root, Guid.NewGuid().ToString("N") + ".json"), library);
        return (settings, new LibraryFolderService(settings, new TestDbFactory(options)));
    }

    private sealed class TestDbFactory(DbContextOptions<BookDbContext> options) : IDbContextFactory<BookDbContext>
    {
        public BookDbContext CreateDbContext() => new(options);
        public Task<BookDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateDbContext());
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

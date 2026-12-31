using System.Reactive.Linq;
using Microsoft.EntityFrameworkCore;
using MoonBooks.Core.Domain;
using MoonBooks.Data;
using MoonBooks.Fb2Parser;
using MoonBooks.Services;
using MoonBooks.ViewModels;
using ReactiveUI;
using ReactiveUI.Builder;

namespace MoonBooks.Tests;

internal sealed class TestDialogs : IDialogService
{
    public bool Confirm { get; set; }
    public ConflictResolution? ConflictChoice { get; set; }
    public int Conflicts { get; private set; }
    public Task<ConflictResolution?> ShowConflictAsync(string fileName)
    {
        Conflicts++;
        return Task.FromResult(ConflictChoice);
    }
    public Task<bool> ConfirmAsync(string title, string message) => Task.FromResult(Confirm);
    public Task<IReadOnlyList<string>> PickBooksAsync() => throw new NotSupportedException();
    public Task<string?> PickFolderAsync() => throw new NotSupportedException();
    public Task ShowCategoriesAsync(long bookId) => throw new NotSupportedException();
    public Task<bool> ShowRemoteProgressAsync(string message) => throw new NotSupportedException();
    public Task ShowMessageAsync(string title, string message) => throw new NotSupportedException();
}

public class LibrarySafetyTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("moonbooks-safety-");
    private readonly SettingsService _settings;
    private readonly TestFactory _factory;
    private readonly CoverCache _covers;
    private readonly CategoryService _categories;
    private readonly LibraryService _library;
    private readonly BookImportService _import;
    private readonly string _file;
    private readonly string _text = ParserAndImportTests.SampleFb2("utf-8");

    static LibrarySafetyTests() => RxAppBuilder.CreateReactiveUIBuilder().WithCoreServices().BuildApp();

    public LibrarySafetyTests()
    {
        var paths = new AppPaths(_root.FullName, Path.Combine(_root.FullName, "library"));
        _settings = new SettingsService(paths);
        _factory = new TestFactory(new DbContextOptionsBuilder<BookDbContext>()
            .UseSqlite($"Data Source={paths.DatabasePath};Pooling=False").Options);
        using var db = _factory.CreateDbContext();
        db.Database.Migrate();
        _covers = new CoverCache(paths);
        _library = new LibraryService(_factory, _settings);
        _categories = new CategoryService(_factory);
        _import = new BookImportService([new Fb2BookParser()], _settings, _factory, _covers, _categories, _library);
        _file = Path.Combine(paths.DefaultLibraryPath, "Test.fb2");
    }

    [Fact]
    public async Task Connection_check_does_not_run_a_sync_or_upload_data()
    {
        await ImportAsync();
        var provider = new SyncEngineTests.MemoryProvider();
        var vm = new SettingsViewModel(_settings, new LibraryFolderService(_settings, _factory));
        vm.AttachSync(new FileSecretStore(Path.Combine(_root.FullName, "secrets")), new SyncEngineTests.FixedFactory(provider));
        vm.SyncProvider = SyncProviderKind.WebDav;
        await vm.TestSyncCommand.Execute().FirstAsync().Timeout(TimeSpan.FromSeconds(5));
        Assert.Equal(1, provider.Connections);
        Assert.Empty(provider.Files);
        Assert.Equal("Соединение установлено.", vm.Status);
    }

    [Fact]
    public async Task Replacement_rolls_back_the_original_file_when_sqlite_rejects_the_catalog_update()
    {
        var id = await ImportAsync();
        var incoming = Path.Combine(_root.FullName, "Test.fb2");
        await File.WriteAllTextAsync(incoming, _text.Replace("Тестовая книга", "Другое издание"));
        var result = Assert.Single((await _import.ImportAsync([incoming], null, default)).Items);
        Assert.NotNull(result.Conflict);
        await using var db = _factory.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_update BEFORE UPDATE ON Books
            BEGIN SELECT RAISE(ABORT, 'forced failure'); END;
            """);
        var replacement = await _import.ResolveConflictAsync(result.Conflict!, ConflictResolution.Replace, default);
        Assert.Equal(ImportItemStatus.Failed, replacement.Status);
        Assert.Equal(_text, await File.ReadAllTextAsync(_file));
        Assert.Single(Directory.GetFiles(_settings.Current.LibraryPath));
        var book = await _library.GetBookAsync(id, default);
        Assert.Equal("Тестовая книга", book!.Title);
        AssertProgressAndShelf(book);
    }

    private async Task<long> ImportAsync()
    {
        await File.WriteAllTextAsync(_file, _text);
        var item = (await _import.ImportAsync([_file], null, default)).Items.Single();
        var id = item.BookId!.Value;
        await _library.SavePositionAsync(id, 0, 4, 25, default);
        var shelf = await _categories.CreateAsync("Полка", CategoryKind.Collection, default);
        await _categories.AssignAsync(id, shelf.Id, default);
        return id;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Removing_a_card_requires_explicit_confirmation(bool confirm, bool deleteFile)
    {
        var id = await ImportAsync();
        await _settings.UpdateAsync(s =>
        {
            s.Notes.Add(new LocalNote { BookId = id, Quote = "память" });
            s.Bookmarks.Add(new LocalBookmark { BookId = id });
        });
        using var vm = new LibraryViewModel(_library, _import, new TestDialogs { Confirm = confirm }, _categories, _covers, _settings);
        await vm.LoadAsync();
        var card = Assert.Single(vm.Books);
        await (deleteFile ? card.DeleteCommand : card.RemoveCommand).Execute().FirstAsync().Timeout(TimeSpan.FromSeconds(5));
        Assert.Equal(!confirm || !deleteFile, File.Exists(_file));
        Assert.Equal(confirm ? 0 : 1, _settings.Current.Notes.Count);
        Assert.Equal(confirm ? 0 : 1, _settings.Current.Bookmarks.Count);
        var book = await _library.GetBookAsync(id, default);
        if (confirm)
            Assert.Null(book);
        else
            AssertProgressAndShelf(book!);
    }

    [Fact]
    public async Task Restoring_original_file_refreshes_card_without_losing_id_progress_or_categories()
    {
        var id = await ImportAsync();
        using var watcher = new LibraryWatcher(_settings, _import, _factory, _library);
        File.Delete(_file);
        await watcher.HandleDeletedAsync(_file, default);
        Assert.True((await _library.GetBookAsync(id, default))!.IsMissing);
        var other = Path.Combine(_root.FullName, "Other.fb2");
        await File.WriteAllTextAsync(other, _text);
        Assert.Equal(ImportItemStatus.SkippedDuplicate, (await _import.ImportAsync([other], null, default)).Items.Single().Status);
        Assert.True((await _library.GetBookAsync(id, default))!.IsMissing);
        var changed = new List<LibraryChanged>();
        using var subscription = _library.Changes.Subscribe(changed.Add);
        await File.WriteAllTextAsync(_file, _text);
        var result = (await _import.ImportAsync([_file], null, default)).Items.Single();
        Assert.Equal(ImportItemStatus.Imported, result.Status);
        Assert.Equal(id, result.BookId);
        Assert.Equal(new LibraryChanged(LibraryChangeKind.Upsert, id), Assert.Single(changed));
        AssertProgressAndShelf((await _library.GetBookAsync(id, default))!);
    }

    private static void AssertProgressAndShelf(Book book)
    {
        Assert.False(book.IsMissing);
        Assert.Equal(25, book.ReadingState!.Percent);
        Assert.Contains(book.Categories, link => link.Category.Name == "Полка");
    }

    private sealed class TestFactory(DbContextOptions<BookDbContext> options) : IDbContextFactory<BookDbContext>
    {
        public BookDbContext CreateDbContext() => new(options);
    }

    public void Dispose() => _root.Delete(recursive: true);
}

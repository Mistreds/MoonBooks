using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using MoonBooks.Core.Domain;
using MoonBooks.Core.IO;
using MoonBooks.Core.Parsing;
using MoonBooks.Core.Sync;
using MoonBooks.Data;

namespace MoonBooks.Services;

public interface ISyncProviderFactory
{
    ISyncProvider Create(AppSettings settings);
}

public sealed class SyncEngine
{
    private readonly ISettingsService _settings;
    private readonly IDbContextFactory<BookDbContext> _dbFactory;
    private readonly ISyncProviderFactory _providers;
    private readonly IMoonPlusPositionMapper _mapper;
    private readonly IEnumerable<IBookParser> _parsers;
    private readonly IBookImportService _import;
    private readonly IDialogService? _dialogs;

    public SyncEngine(
        ISettingsService settings,
        IDbContextFactory<BookDbContext> dbFactory,
        ISyncProviderFactory providers,
        IMoonPlusPositionMapper mapper,
        IEnumerable<IBookParser> parsers,
        IBookImportService import,
        IDialogService? dialogs = null)
    {
        _settings = settings;
        _dbFactory = dbFactory;
        _providers = providers;
        _mapper = mapper;
        _parsers = parsers;
        _import = import;
        _dialogs = dialogs;
    }

    public async Task<SyncRunResult> RunAsync(CancellationToken ct)
    {
        var settings = _settings.Current;
        if (settings.SyncProvider == SyncProviderKind.None)
            return new SyncRunResult { Disabled = true };

        var provider = _providers.Create(settings);
        try
        {
            await provider.TestConnectionAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await EnqueueDirtyPositionsAsync(ct, ex.Message);
            return new SyncRunResult { Offline = true, Error = ex.Message };
        }

        var conflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (settings.SyncMode == SyncMode.StatusAndBooks)
            await SyncBooksAsync(provider, settings, conflicts, ct);
        var prompts = await SyncPositionsAsync(provider, settings, conflicts, ct);
        await SyncLibraryMetaAsync(provider, settings, conflicts, ct);
        return new SyncRunResult { Prompts = prompts };
    }

    public async Task ApplyRemoteAsync(PositionPrompt prompt, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var book = await db.Books.Include(item => item.ReadingState).SingleAsync(item => item.Id == prompt.BookId, ct);
        if (book.ReadingState?.UpdatedAtUtc >= prompt.Remote.TimestampUnixMs)
            return;
        var content = await TryReadContentAsync(book, ct);
        var position = _mapper.ToBookPosition(prompt.Remote, book, content);
        Apply(book, position, prompt.Remote.Percent, prompt.Remote.TimestampUnixMs, synced: true);
        await db.SaveChangesAsync(ct);
    }

    private async Task<IReadOnlyList<PositionPrompt>> SyncPositionsAsync(ISyncProvider provider, AppSettings settings,
        HashSet<string> conflicts, CancellationToken ct)
    {
        var folder = CacheFolder(settings);
        await provider.EnsureFolderAsync(folder, ct);
        var entries = (await provider.ListAsync(folder, ct))
            .Where(item => item.Path.EndsWith(".po", StringComparison.OrdinalIgnoreCase))
            .ToLookup(item => Path.GetFileName(item.Path)[..^3], StringComparer.OrdinalIgnoreCase);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var books = await db.Books.Include(book => book.ReadingState).ToListAsync(ct);
        var queue = await db.SyncQueue.Where(item => item.Kind == SyncQueueKind.UploadPosition).ToListAsync(ct);
        var pending = queue.ToLookup(item => item.BookId);
        var ids = books.Select(b => b.Id).ToHashSet();
        db.SyncQueue.RemoveRange(queue.Where(item => !item.BookId.HasValue || !ids.Contains(item.BookId.Value)));
        var prompts = new List<PositionPrompt>();

        // A queue item is a request to reconcile, never permission to overwrite the server.
        foreach (var book in books)
        {
            if (conflicts.Contains(book.FileName))
                continue;
            var retries = pending[book.Id];
            var state = book.ReadingState;
            var stamp = state?.UpdatedAtUtc ?? 0;
            var entry = entries[book.FileName].FirstOrDefault();
            if (entry is null && retries.Any())
                entry = await provider.GetAsync(folder + "/" + book.FileName + ".po", ct);
            if (entry is not null)
            {
                using var buffer = new MemoryStream();
                await provider.DownloadAsync(entry.Path, buffer, ct);
                MoonPlusPosition remote;
                try
                {
                    remote = MoonPlusPositionCodec.Parse(Encoding.UTF8.GetString(buffer.ToArray()));
                }
                catch (Exception ex) when (ex is FormatException or OverflowException)
                {
                    continue;
                }

                if (remote.TimestampUnixMs >= stamp)
                {
                    db.SyncQueue.RemoveRange(retries);
                    if (remote.TimestampUnixMs == stamp)
                    {
                        if (state is not null)
                            state.SyncedAtUtc = stamp;
                        continue;
                    }
                    var localPercent = state?.Percent ?? 0;
                    if (!settings.AutoAcceptRemotePosition && Math.Abs(remote.Percent - localPercent) > 5)
                        prompts.Add(new PositionPrompt(book.Id, book.Title, remote.Percent, localPercent, remote));
                    else
                    {
                        var content = await TryReadContentAsync(book, ct);
                        var position = _mapper.ToBookPosition(remote, book, content);
                        Apply(book, position, remote.Percent, remote.TimestampUnixMs, synced: true);
                    }
                    continue;
                }
            }

            if (state is null || stamp <= (state.SyncedAtUtc ?? 0))
            {
                db.SyncQueue.RemoveRange(retries);
                continue;
            }
            var retry = retries.FirstOrDefault();
            if (retry?.NextAttemptUtc > DateTime.UtcNow)
                continue;
            try
            {
                await UploadPositionAsync(provider, settings, book, ct);
                db.SyncQueue.RemoveRange(retries);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (retry is null)
                {
                    retry = new SyncQueueItem { Kind = SyncQueueKind.UploadPosition, BookId = book.Id, Payload = book.Id.ToString() };
                    db.SyncQueue.Add(retry);
                }
                retry.Attempts++;
                retry.LastError = ex.Message;
                retry.NextAttemptUtc = DateTime.UtcNow.AddSeconds(Math.Pow(2, Math.Min(retry.Attempts, 10)));
                await db.SaveChangesAsync(ct);
                throw;
            }
        }

        await db.SaveChangesAsync(ct);
        return prompts;
    }

    private async Task SyncBooksAsync(ISyncProvider provider, AppSettings settings, HashSet<string> conflicts, CancellationToken ct)
    {
        var folder = settings.MoonPlusBooksFolder.Trim('/');
        await provider.EnsureFolderAsync(folder, ct);
        var remote = await provider.ListAsync(folder, ct);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var local = await db.Books.AsNoTracking().ToListAsync(ct);
        var account = settings.SyncProvider == SyncProviderKind.WebDav
            ? settings.WebDavUrl + "\n" + settings.WebDavUser
            : settings.GoogleDriveFolderId;
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account)));
        var localByName = local.ToDictionary(book => book.FileName, StringComparer.OrdinalIgnoreCase);
        var known = await db.RemoteFileStates.ToDictionaryAsync(file => file.Path, ct);

        foreach (var entry in remote)
        {
            var name = Path.GetFileName(entry.Path);
            if (!_parsers.Any(parser => parser.CanParse(name)))
                continue;
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new IOException("Недопустимое имя файла на сервере.");

            localByName.TryGetValue(name, out var existing);
            var path = Path.Combine(settings.LibraryPath, existing?.FileName ?? name);
            var key = $"{settings.SyncProvider}/{scope}/{folder}/{name}";
            known.TryGetValue(key, out var previous);
            if (existing is { IsMissing: false } && File.Exists(path) && existing.FileSize == entry.Size
                && !string.IsNullOrEmpty(entry.ETag) && !entry.ETag.StartsWith("W/", StringComparison.OrdinalIgnoreCase)
                && previous?.ETag == entry.ETag
                && previous.LocalHash == existing.FileHash && await FileHashing.Sha256FileAsync(path, ct) == existing.FileHash)
                continue;

            // Download outside the watched directory, preserving the original extension for the parser.
            var temp = Directory.CreateTempSubdirectory("moonbooks-sync-");
            var staged = Path.Combine(temp.FullName, name);
            try
            {
                await using (var file = File.Open(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await provider.DownloadAsync(entry.Path, file, ct);
                if (entry.Size > 0 && new FileInfo(staged).Length != entry.Size)
                    throw new IOException($"Не удалось полностью скачать «{name}».");
                var hash = await FileHashing.Sha256FileAsync(staged, ct);
                if (existing is not null && File.Exists(path) && await FileHashing.Sha256FileAsync(path, ct) != existing.FileHash)
                    throw new IOException($"Файл «{name}» изменён на диске. Проверьте его перед синхронизацией.");

                if (existing is null || existing.IsMissing || existing.FileHash != hash || !File.Exists(path))
                {
                    var item = (await _import.ImportAsync([staged], null, ct)).Items.Single();
                    if (item.Conflict is { } conflict && _dialogs is not null)
                    {
                        var choice = await _dialogs.ShowConflictAsync(name);
                        if (choice is ConflictResolution.Replace or ConflictResolution.KeepBoth)
                            item = await _import.ResolveConflictAsync(conflict, choice.Value, ct);
                        if (choice != ConflictResolution.Replace)
                            conflicts.Add(name);
                    }
                    if (item.Status == ImportItemStatus.Failed)
                        throw new IOException(item.Message ?? $"Не удалось импортировать «{name}».");
                    if (item.Status != ImportItemStatus.Imported)
                        conflicts.Add(name);
                }
                if (!conflicts.Contains(name) && !string.IsNullOrEmpty(entry.ETag))
                {
                    if (previous is null)
                    {
                        previous = new RemoteFileState { Path = key };
                        db.RemoteFileStates.Add(previous);
                        known[key] = previous;
                    }
                    previous.ETag = entry.ETag;
                    previous.ModifiedUtc = entry.ModifiedUtc;
                    previous.LocalHash = hash;
                    previous.SyncedAtUtc = DateTime.UtcNow;
                }
            }
            finally
            {
                File.Delete(staged);
                temp.Delete();
            }
        }
        await db.SaveChangesAsync(ct);

        var remoteNames = new HashSet<string>(remote.Select(entry => Path.GetFileName(entry.Path)), StringComparer.OrdinalIgnoreCase);
        foreach (var book in local.Where(book => !book.IsMissing))
        {
            if (remoteNames.Contains(book.FileName))
                continue;
            var path = Path.Combine(settings.LibraryPath, book.FileName);
            if (!File.Exists(path))
                continue;
            await using var source = File.OpenRead(path);
            await provider.UploadAsync(folder + "/" + book.FileName, source, ct);
        }
    }

    private async Task SyncLibraryMetaAsync(ISyncProvider provider, AppSettings settings, HashSet<string> conflicts, CancellationToken ct)
    {
        var folder = settings.MoonPlusBooksFolder.Trim('/') + "/.MoonBooks";
        await provider.EnsureFolderAsync(folder, ct);
        var path = folder + "/moonbooks.json";
        MoonBooksSyncDocument? remote = null;
        var existing = await provider.GetAsync(path, ct);
        if (existing is not null)
        {
            using var buffer = new MemoryStream();
            await provider.DownloadAsync(path, buffer, ct);
            try
            {
                remote = JsonSerializer.Deserialize<MoonBooksSyncDocument>(buffer.ToArray(), SettingsService.JsonOptions);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException("Не удалось прочитать moonbooks.json. Серверный файл сохранён.", ex);
            }
        }

        if (remote is not null)
            await MergeMetaAsync(remote, conflicts, ct);

        var local = await BuildMetaAsync(ct);
        // Keep remote category assignments for unresolved same-name books.
        local.Assignments.RemoveAll(a => conflicts.Contains(a.FileName));
        if (remote is not null)
            local.Assignments.AddRange(remote.Assignments.Where(a => conflicts.Contains(a.FileName)));
        var payload = JsonSerializer.SerializeToUtf8Bytes(local, SettingsService.JsonOptions);
        await using var upload = new MemoryStream(payload);
        await provider.UploadAsync(path, upload, ct);
    }

    private async Task MergeMetaAsync(MoonBooksSyncDocument remote, HashSet<string> conflicts, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        foreach (var item in remote.Categories.Where(category => !category.IsSystem))
        {
            if (!Enum.TryParse<CategoryKind>(item.Kind, out var kind))
                continue;
            var category = await db.Categories.FirstOrDefaultAsync(existing => existing.Kind == kind && existing.Name == item.Name, ct);
            if (category is null)
            {
                db.Categories.Add(new Category
                {
                    Name = item.Name,
                    Kind = kind,
                    SourceCode = item.SourceCode,
                });
            }
        }

        await db.SaveChangesAsync(ct);
        foreach (var assignment in remote.Assignments.Where(a => !conflicts.Contains(a.FileName)))
        {
            var book = await db.Books.FirstOrDefaultAsync(item => item.FileName == assignment.FileName, ct);
            var category = await db.Categories.FirstOrDefaultAsync(item => item.Name == assignment.CategoryName, ct);
            if (book is null || category is null)
                continue;
            var linked = await db.BookCategories.AnyAsync(link => link.BookId == book.Id && link.CategoryId == category.Id, ct);
            if (!linked)
            {
                db.BookCategories.Add(new BookCategory
                {
                    BookId = book.Id,
                    CategoryId = category.Id,
                    Source = Enum.TryParse<CategorySource>(assignment.Source, out var source) ? source : CategorySource.Manual,
                });
            }
        }

        if (remote.Reader is not null && remote.ReaderUpdatedAtUtc > _settings.Current.ReaderUpdatedAtUtc)
        {
            await _settings.UpdateAsync(settings =>
            {
                if (remote.ReaderUpdatedAtUtc <= settings.ReaderUpdatedAtUtc)
                    return;
                settings.Reader = remote.Reader;
                settings.ReaderUpdatedAtUtc = remote.ReaderUpdatedAtUtc;
            }, ct);
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task<MoonBooksSyncDocument> BuildMetaAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var categories = await db.Categories.AsNoTracking().ToListAsync(ct);
        var links = await db.BookCategories.AsNoTracking().Include(link => link.Book).Include(link => link.Category).ToListAsync(ct);
        return new MoonBooksSyncDocument
        {
            SchemaVersion = 1,
            UpdatedAtUtc = now,
            Reader = _settings.Current.Reader,
            ReaderUpdatedAtUtc = _settings.Current.ReaderUpdatedAtUtc,
            Categories = categories.Select(category => new SyncCategoryItem
            {
                Name = category.Name,
                Kind = category.Kind.ToString(),
                SourceCode = category.SourceCode,
                IsSystem = category.IsSystem,
                UpdatedAtUtc = now,
            }).ToList(),
            Assignments = links.Select(link => new SyncAssignmentItem
            {
                FileName = link.Book.FileName,
                CategoryName = link.Category.Name,
                Source = link.Source.ToString(),
                UpdatedAtUtc = now,
            }).ToList(),
        };
    }

    private async Task UploadPositionAsync(ISyncProvider provider, AppSettings settings, Book book, CancellationToken ct)
    {
        var state = book.ReadingState;
        if (state is null)
            return;
        var content = await TryReadContentAsync(book, ct);
        var position = _mapper.ToMoonPlus(new Core.Reading.BookPosition(state.ChapterIndex, state.CharOffset), book, content, state.UpdatedAtUtc);
        var body = MoonPlusPositionCodec.Format(position);
        var bytes = Encoding.UTF8.GetBytes(body);
        await using var stream = new MemoryStream(bytes);
        await provider.UploadAsync(CacheFolder(settings) + "/" + book.FileName + ".po", stream, ct);
        state.SyncedAtUtc = state.UpdatedAtUtc;
    }

    private async Task EnqueueDirtyPositionsAsync(CancellationToken ct, string error)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var dirty = await db.ReadingStates
            .Where(state => state.SyncedAtUtc == null || state.UpdatedAtUtc > state.SyncedAtUtc)
            .ToListAsync(ct);
        var queued = await db.SyncQueue.Where(item => item.Kind == SyncQueueKind.UploadPosition).Select(item => item.BookId).ToListAsync(ct);
        foreach (var state in dirty)
        {
            if (queued.Contains(state.BookId))
                continue;
            db.SyncQueue.Add(new SyncQueueItem
            {
                Kind = SyncQueueKind.UploadPosition,
                BookId = state.BookId,
                Payload = state.BookId.ToString(),
                Attempts = 0,
                NextAttemptUtc = DateTime.UtcNow,
                LastError = error,
            });
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task<Core.Content.BookContent?> TryReadContentAsync(Book book, CancellationToken ct)
    {
        var path = Path.Combine(_settings.Current.LibraryPath, book.FileName);
        var parser = _parsers.FirstOrDefault(item => item.CanParse(path));
        if (parser is null || !File.Exists(path))
            return null;
        await using var session = await parser.OpenSessionAsync(path, ct);
        return Core.Content.BookContent.FromLengths(session.Chapters, session.Toc, session.Footnotes);
    }

    private static void Apply(Book book, Core.Reading.BookPosition position, double percent, long stamp, bool synced)
    {
        book.ReadingState ??= new ReadingState { BookId = book.Id };
        book.ReadingState.ChapterIndex = position.ChapterIndex;
        book.ReadingState.CharOffset = position.CharOffset;
        book.ReadingState.Percent = percent;
        book.ReadingState.Status = percent >= 99 ? BookStatus.Finished : BookStatus.Reading;
        book.ReadingState.UpdatedAtUtc = stamp;
        if (synced)
            book.ReadingState.SyncedAtUtc = stamp;
    }

    public static string CacheFolder(AppSettings settings) =>
        settings.MoonPlusBooksFolder.Trim('/') + "/.Moon+/Cache";
}

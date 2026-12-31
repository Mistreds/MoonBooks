using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using MoonBooks.Core.Domain;
using MoonBooks.Core.IO;
using MoonBooks.Core.Parsing;
using MoonBooks.Data;

namespace MoonBooks.Services;

public sealed class BookImportService : IBookImportService
{
    public const string RenamedCopyWarning =
        "Копия с другим именем не будет синхронизироваться с Moon+, пока имена файлов не совпадут.";

    private readonly IReadOnlyList<IBookParser> _parsers;
    private readonly ISettingsService _settings;
    private readonly IDbContextFactory<BookDbContext> _dbFactory;
    private readonly ICoverCache _covers;
    private readonly ICategoryService _categories;
    private readonly ILibraryService? _library;
    private readonly SemaphoreSlim _persist = new(1, 1);

    public BookImportService(
        IEnumerable<IBookParser> parsers,
        ISettingsService settings,
        IDbContextFactory<BookDbContext> dbFactory,
        ICoverCache covers,
        ICategoryService categories,
        ILibraryService? library = null)
    {
        _parsers = parsers.ToList();
        _settings = settings;
        _dbFactory = dbFactory;
        _covers = covers;
        _categories = categories;
        _library = library;
    }

    public Task<ImportBatchResult> ImportFolderAsync(string folder, IProgress<ImportProgress>? progress, CancellationToken ct)
    {
        if (!Directory.Exists(folder))
            return Task.FromResult(new ImportBatchResult([]));
        var paths = Directory.EnumerateFiles(folder)
            .Where(path => _parsers.Any(parser => parser.CanParse(path)))
            .ToList();
        return ImportAsync(paths, progress, ct);
    }

    public async Task<ImportBatchResult> ImportAsync(IReadOnlyList<string> paths, IProgress<ImportProgress>? progress, CancellationToken ct)
    {
        var results = new ImportItemResult[paths.Count];
        var completed = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, paths.Count), new ParallelOptions
        {
            MaxDegreeOfParallelism = 2,
            CancellationToken = ct,
        }, async (index, token) =>
        {
            var path = paths[index];
            results[index] = await ImportCoreAsync(path, forcedFileName: null, replaceBookId: null, token);
            var done = Interlocked.Increment(ref completed);
            progress?.Report(new ImportProgress(done, paths.Count, Path.GetFileName(path)));
        });
        return new ImportBatchResult(results);
    }

    public async Task<ImportItemResult> ResolveConflictAsync(ImportConflict conflict, ConflictResolution resolution, CancellationToken ct)
    {
        switch (resolution)
        {
            case ConflictResolution.Skip:
                return new ImportItemResult(conflict.SourcePath, ImportItemStatus.Skipped, null, "Файл пропущен.", null);
            case ConflictResolution.Replace:
                return await ImportCoreAsync(conflict.SourcePath, forcedFileName: conflict.FileName, replaceBookId: conflict.ExistingBookId, ct);
            case ConflictResolution.KeepBoth:
                var name = await NextCopyNameAsync(conflict.FileName, ct);
                var result = await ImportCoreAsync(conflict.SourcePath, forcedFileName: name, replaceBookId: null, ct);
                var message = result.Status == ImportItemStatus.Imported
                    ? RenamedCopyWarning
                    : result.Message;
                return result with { Message = message };
            default:
                return new ImportItemResult(conflict.SourcePath, ImportItemStatus.Failed, null, "Неизвестное решение.", conflict);
        }
    }

    private async Task<ImportItemResult> ImportCoreAsync(string path, string? forcedFileName, long? replaceBookId, CancellationToken ct)
    {
        try
        {
            if (!File.Exists(path))
                return new ImportItemResult(path, ImportItemStatus.Failed, null, "Файл не найден.", null);

            var parser = _parsers.FirstOrDefault(item => item.CanParse(path));
            if (parser is null)
                return new ImportItemResult(path, ImportItemStatus.Skipped, null, "Формат не поддерживается.", null);

            string hash;
            await using (var hashStream = File.OpenRead(path))
                hash = await FileHashing.Sha256Async(hashStream, ct);

            BookMetadata metadata;
            int chapterCount;
            int totalChars;
            await using (var session = await parser.OpenSessionAsync(path, ct))
            {
                metadata = session.Metadata;
                chapterCount = session.Chapters.Count;
                totalChars = session.TotalChars;
            }

            var fileSize = new FileInfo(path).Length;

            var library = _settings.Current.LibraryPath;
            Directory.CreateDirectory(library);
            var fileName = forcedFileName ?? Path.GetFileName(path);

            await _persist.WaitAsync(ct);
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(ct);
                var sameHash = await db.Books.FirstOrDefaultAsync(book => book.FileHash == hash, ct);
                if (sameHash is not null && replaceBookId is null)
                {
                    var original = Path.Combine(library, sameHash.FileName);
                    if (string.Equals(fileName, sameHash.FileName, StringComparison.OrdinalIgnoreCase)
                        && (sameHash.IsMissing || !File.Exists(original)))
                    {
                        sameHash.IsMissing = false;
                        sameHash.FileSize = fileSize;
                        await PersistAsync(db, path, original, hash, replace: false, ct);
                        _library?.Notify(new LibraryChanged(LibraryChangeKind.Upsert, sameHash.Id));
                        return new ImportItemResult(path, ImportItemStatus.Imported, sameHash.Id, "Файл книги восстановлен.", null);
                    }
                    return new ImportItemResult(path, ImportItemStatus.SkippedDuplicate, sameHash.Id, "Такая книга уже есть.", null);
                }

                var sameName = await db.Books.FirstOrDefaultAsync(book => book.FileName == fileName, ct);
                if (sameName is not null && sameName.Id != replaceBookId && !string.Equals(sameName.FileHash, hash, StringComparison.OrdinalIgnoreCase))
                {
                    return new ImportItemResult(
                        path,
                        ImportItemStatus.Conflict,
                        sameName.Id,
                        "Файл с таким именем уже есть, но это другая книга.",
                        new ImportConflict(path, fileName, sameName.Id));
                }

                var destination = Path.Combine(library, fileName);
                var coverKey = await _covers.SaveAsync(hash, metadata.CoverBytes, ct);
                Book book;
                if (replaceBookId is not null)
                {
                    book = await db.Books
                        .Include(item => item.Authors)
                        .Include(item => item.Categories)
                        .SingleAsync(item => item.Id == replaceBookId.Value, ct);
                    db.BookAuthors.RemoveRange(book.Authors);
                    db.BookCategories.RemoveRange(book.Categories.Where(link => link.Source == CategorySource.Auto));
                    book.Authors.Clear();
                    book.Categories.RemoveAll(link => link.Source == CategorySource.Auto);
                }
                else if (sameName is not null)
                {
                    book = sameName;
                }
                else
                {
                    book = new Book { AddedAtUtc = DateTime.UtcNow };
                    db.Books.Add(book);
                }

                book.Title = string.IsNullOrWhiteSpace(metadata.Title) ? Path.GetFileNameWithoutExtension(fileName) : metadata.Title.Trim();
                book.SortTitle = Book.BuildSortTitle(book.Title);
                book.Annotation = metadata.Annotation;
                book.Language = metadata.Language;
                book.SeriesName = metadata.Series;
                book.SeriesIndex = metadata.SeriesIndex;
                book.Format = metadata.Format;
                book.FileName = fileName;
                book.FileSize = fileSize;
                book.FileHash = hash;
                book.CoverCacheKey = coverKey;
                book.ChapterCount = chapterCount;
                book.TotalChars = totalChars;
                book.IsMissing = false;
                if (book.AddedAtUtc == default)
                    book.AddedAtUtc = DateTime.UtcNow;

                for (var i = 0; i < metadata.Authors.Count; i++)
                {
                    var name = metadata.Authors[i].Trim();
                    if (name.Length == 0)
                        continue;
                    var author = await db.Authors.FirstOrDefaultAsync(item => item.Name == name, ct);
                    if (author is null)
                    {
                        author = new Author { Name = name };
                        db.Authors.Add(author);
                    }

                    book.Authors.Add(new BookAuthor { Author = author, Order = i });
                }

                await _categories.EnsureAutoGenresAsync(db, book, metadata, ct);
                await PersistAsync(db, path, destination, hash, replaceBookId.HasValue, ct);
                _library?.Notify(new LibraryChanged(LibraryChangeKind.Upsert, book.Id));
                return new ImportItemResult(path, ImportItemStatus.Imported, book.Id, null, null);
            }
            finally
            {
                _persist.Release();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ImportItemResult(path, ImportItemStatus.Failed, null, ex.Message, null);
        }
    }

    private static async Task PersistAsync(BookDbContext db, string source, string destination,
        string hash, bool replace, CancellationToken ct)
    {
        var exists = File.Exists(destination);
        if (exists && (!replace || Path.GetFullPath(source) == Path.GetFullPath(destination)))
        {
            if (await FileHashing.Sha256FileAsync(destination, ct) != hash)
                throw new IOException($"Файл «{Path.GetFileName(destination)}» изменился. Повторите импорт.");
            await db.SaveChangesAsync(ct);
            return;
        }

        // Keep the original until the catalog update succeeds. Only explicit Replace
        // may displace a file. A concurrent arrival must fail the move, never overwrite.
        var staging = Path.Combine(Path.GetDirectoryName(destination)!, $".{Guid.NewGuid():N}.partial");
        var backup = staging + ".bak";
        try
        {
            await using (var input = File.OpenRead(source))
            await using (var output = File.Open(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await input.CopyToAsync(output, ct);
            if (await FileHashing.Sha256FileAsync(staging, ct) != hash)
                throw new IOException("Содержимое файла изменилось при копировании.");
            if (exists)
                File.Replace(staging, destination, backup);
            else
                File.Move(staging, destination);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch
            {
                if (exists)
                    File.Move(backup, destination, overwrite: true);
                else
                    File.Delete(destination);
                throw;
            }
            if (exists)
                File.Delete(backup);
        }
        finally
        {
            File.Delete(staging);
        }
    }

    private async Task<string> NextCopyNameAsync(string fileName, CancellationToken ct)
    {
        var ext = fileName.EndsWith(".fb2.zip", StringComparison.OrdinalIgnoreCase)
            ? fileName[^8..] : Path.GetExtension(fileName);
        var stem = fileName[..^ext.Length];
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var names = await db.Books.Select(book => book.FileName).ToListAsync(ct);
        var taken = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        for (var i = 2; i < 1000; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (!taken.Contains(candidate) && !File.Exists(Path.Combine(_settings.Current.LibraryPath, candidate)))
                return candidate;
        }

        return $"{stem} ({Guid.NewGuid():N}){ext}";
    }
}

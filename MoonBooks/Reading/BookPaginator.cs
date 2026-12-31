using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MoonBooks.Core.Content;
using MoonBooks.Core.Parsing;
using MoonBooks.Services;

namespace MoonBooks.Reading;

public sealed class BookPaginator : IDisposable
{
    private readonly PageLayoutEngine _engine = new();
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private int _generation;
    private int[] _counts = [];
    private bool _disposed;

    public bool IsComplete { get; private set; }
    public int? TotalPages { get; private set; }
    public event Action? Updated;

    public static string LayoutProfileKey(string fileHash, PageLayoutRequest request, bool spread)
    {
        var settings = request.Settings;
        var raw = string.Join('|',
            "pages-v2",
            fileHash,
            Math.Round(request.ColumnWidth),
            Math.Round(request.PageHeight),
            settings.FontFamily,
            settings.FontSize.ToString(System.Globalization.CultureInfo.InvariantCulture),
            settings.LineHeightFactor.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            settings.ParagraphSpacingFactor.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture),
            settings.Alignment,
            settings.Hyphenation,
            spread);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }

    public void Restart(IBookSession session, string fileHash, PageLayoutRequest request, bool spread, string cacheDirectory)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var generation = Interlocked.Increment(ref _generation);
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var cachePath = CachePath(cacheDirectory, fileHash, LayoutProfileKey(fileHash, request, spread));
        if (TryLoad(cachePath, session.Chapters.Count, out var cached))
        {
            lock (_gate)
            {
                _counts = cached;
                IsComplete = true;
                TotalPages = cached.Sum();
            }

            Updated?.Invoke();
            return;
        }

        lock (_gate)
        {
            _counts = new int[session.Chapters.Count];
            Array.Fill(_counts, -1);
            IsComplete = false;
            TotalPages = null;
        }

        Updated?.Invoke();
        _ = Task.Run(() => RunAsync(session, request, cachePath, generation, token), token);
    }

    public int ChapterPageCount(int chapterIndex)
    {
        lock (_gate)
        {
            if ((uint)chapterIndex >= (uint)_counts.Length || _counts[chapterIndex] < 0)
                return 0;
            return _counts[chapterIndex];
        }
    }

    public int KnownPagesBefore(int chapterIndex)
    {
        lock (_gate)
        {
            if (chapterIndex < 0)
                return -1;
            var sum = 0;
            var last = Math.Min(chapterIndex, _counts.Length);
            for (var i = 0; i < last; i++)
            {
                if (_counts[i] < 0)
                    return -1;
                sum += _counts[i];
            }

            return sum;
        }
    }

    public int EstimateTotal(int totalChars, IReadOnlyList<ChapterMeta> chapters)
    {
        lock (_gate)
        {
            var knownPages = 0;
            var knownChars = 0;
            for (var i = 0; i < _counts.Length && i < chapters.Count; i++)
            {
                if (_counts[i] < 0)
                    continue;
                knownPages += _counts[i];
                knownChars += Math.Max(0, chapters[i].PlainTextLength);
            }

            if (knownPages <= 0)
                return Math.Max(1, chapters.Count);
            if (knownChars <= 0 || totalChars <= knownChars)
                return Math.Max(knownPages, chapters.Count);
            return Math.Max(knownPages, (int)Math.Round(knownPages * (totalChars / (double)knownChars)));
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    private async Task RunAsync(IBookSession session, PageLayoutRequest request, string cachePath, int generation, CancellationToken ct)
    {
        try
        {
            for (var i = 0; i < session.Chapters.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                if (generation != Volatile.Read(ref _generation))
                    return;
                var chapter = await session.GetChapterAsync(i, ct);
                await WarmImagesAsync(session, chapter, ct);
                var count = _engine.CountChapterPages(i, chapter, request);
                if (generation != Volatile.Read(ref _generation))
                    return;
                int[] snapshot;
                var complete = false;
                lock (_gate)
                {
                    if ((uint)i >= (uint)_counts.Length)
                        return;
                    _counts[i] = Math.Max(1, count);
                    complete = _counts.All(value => value >= 0);
                    if (complete)
                    {
                        IsComplete = true;
                        TotalPages = _counts.Sum();
                    }

                    snapshot = (int[])_counts.Clone();
                }

                Updated?.Invoke();
                if (complete)
                    TrySave(cachePath, snapshot);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
    }

    private static async Task WarmImagesAsync(IBookSession session, ChapterContent chapter, CancellationToken ct)
    {
        foreach (var block in chapter.Blocks)
        {
            if (block is not ImageBlock image || string.IsNullOrWhiteSpace(image.ResourceId))
                continue;
            if (session.TryGetCachedImageSize(image.ResourceId) is not null)
                continue;
            await session.GetImageSizeAsync(image.ResourceId, ct);
        }
    }

    private static string CachePath(string cacheDirectory, string fileHash, string profile)
    {
        var safeHash = string.IsNullOrWhiteSpace(fileHash) ? "none" : fileHash;
        return Path.Combine(cacheDirectory, "pagination", safeHash + "-" + profile + ".json");
    }

    private static bool TryLoad(string path, int chapterCount, out int[] counts)
    {
        counts = [];
        try
        {
            if (!File.Exists(path))
                return false;
            var cached = JsonSerializer.Deserialize<int[]>(File.ReadAllText(path));
            if (cached is null || cached.Length != chapterCount || cached.Any(value => value <= 0))
                return false;
            counts = cached;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void TrySave(string path, int[] counts)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(counts));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception)
        {
        }
    }
}

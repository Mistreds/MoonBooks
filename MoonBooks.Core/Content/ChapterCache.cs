namespace MoonBooks.Core.Content;

/// <summary>
/// Keeps at most three parsed chapters. Older chapters are dropped so a long book is not held in memory.
/// </summary>
public sealed class ChapterCache
{
    private const int Capacity = 3;
    private readonly LinkedList<(int Index, ChapterContent Chapter)> _order = new();
    private readonly Dictionary<int, LinkedListNode<(int Index, ChapterContent Chapter)>> _nodes = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async ValueTask<ChapterContent> GetAsync(
        int index,
        Func<int, CancellationToken, Task<ChapterContent>> load,
        CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_nodes.TryGetValue(index, out var existing))
            {
                _order.Remove(existing);
                _order.AddFirst(existing);
                return existing.Value.Chapter;
            }

            var chapter = await load(index, ct);
            var node = _order.AddFirst((index, chapter));
            _nodes[index] = node;
            while (_nodes.Count > Capacity)
            {
                var last = _order.Last!;
                _nodes.Remove(last.Value.Index);
                _order.RemoveLast();
            }

            return chapter;
        }
        finally
        {
            _gate.Release();
        }
    }
}

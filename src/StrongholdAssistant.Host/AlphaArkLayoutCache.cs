using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using ASPAssistant.Core.Placement;

namespace StrongholdAssistant.Host;

internal sealed class BoundedLruCache<TValue>
{
    private readonly int _maxEntries;
    private readonly object _lock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, TValue Value)>> _entries;
    private readonly LinkedList<(string Key, TValue Value)> _order = new();

    public BoundedLruCache(int maxEntries, StringComparer? comparer = null)
    {
        if (maxEntries <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxEntries), maxEntries, "Cache capacity must be positive.");
        _maxEntries = maxEntries;
        _entries = new(comparer ?? StringComparer.Ordinal);
    }

    public bool TryGet(string key, [MaybeNullWhen(false)] out TValue value)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var node))
            {
                if (node != _order.First)
                {
                    _order.Remove(node);
                    _order.AddFirst(node);
                }
                value = node.Value.Value;
                return true;
            }
            value = default;
            return false;
        }
    }

    public void Set(string key, TValue value)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                existing.Value = (key, value);
                if (existing != _order.First)
                {
                    _order.Remove(existing);
                    _order.AddFirst(existing);
                }
                return;
            }

            while (_entries.Count >= _maxEntries && _order.Last is { } oldest)
            {
                _entries.Remove(oldest.Value.Key);
                _order.RemoveLast();
            }

            var node = _order.AddFirst((key, value));
            _entries[key] = node;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
            _order.Clear();
        }
    }
}

internal sealed record FoldedPlacementResult(
    string? Label,
    PlacementMove[]? Moves,
    int FoldedSteps,
    string? StopKind);

internal sealed record CachedTargetSlot(
    string Name,
    bool? Elite,
    string ItemsKey,
    int Col,
    int Row,
    string Dir)
{
    public string Key => AlphaArkLayoutCache.BuildUnitKey(Name, Elite, ItemsKey);
}

internal sealed class AlphaArkLayoutCache
{
    private const int MaxEntries = 64;
    private readonly object _lock = new();
    private readonly BoundedLruCache<CachedTargetSlot[]> _entries = new(MaxEntries, StringComparer.Ordinal);
    private int? _round;

    public static string BuildItemsKey(JsonNode? itemsNode)
    {
        if (itemsNode is not JsonArray arr || arr.Count == 0) return "";
        return string.Join(",", arr.Select(it =>
        {
            string name = it?["name"]?.GetValue<string>() ?? "";
            string elite = it?["elite"] is JsonValue ev && ev.TryGetValue<bool>(out bool eb)
                ? (eb ? "1" : "0")
                : "?";
            return $"{name}:{elite}";
        }).Order(StringComparer.Ordinal));
    }

    public static string BuildUnitKey(string name, bool? elite, string itemsKey) =>
        $"{name}|{(elite is bool eb ? (eb ? "1" : "0") : "?")}|{itemsKey}";

    public bool TryGet(string key, int round, out CachedTargetSlot[] slots)
    {
        lock (_lock)
        {
            if (_round == round && _entries.TryGet(key, out var found))
            {
                slots = found;
                return true;
            }
            slots = [];
            return false;
        }
    }

    public void Set(string key, int round, CachedTargetSlot[] slots)
    {
        lock (_lock)
        {
            if (_round != round)
            {
                _entries.Clear();
                _round = round;
            }
            _entries.Set(key, slots);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
            _round = null;
        }
    }
}

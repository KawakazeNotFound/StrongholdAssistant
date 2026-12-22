using ASPAssistant.Core.Models;

namespace StrongholdAssistant.Host;

internal sealed record AlphaArkUnitMoveRecord(string Name, bool? Elite, FieldCell? LastCell);

/// <summary>
/// Tracks per-round bench↔board transitions so real AlphaArk requests preserve the same
/// fielded/benched action masks used in training (econ/cands.rs:338,349), preventing
/// same-round field↔bench oscillation without distorting the policy distribution.
/// </summary>
internal sealed class AlphaArkRoundMemory
{
    private readonly object _lock = new();
    private int? _round;
    private string? _mapId;
    private FieldUnit[]? _prevUnits;
    private readonly HashSet<string> _seenEvents = new(StringComparer.Ordinal);
    private readonly List<AlphaArkUnitMoveRecord> _fielded = [];
    private readonly List<AlphaArkUnitMoveRecord> _benched = [];

    public (AlphaArkUnitMoveRecord[] Fielded, AlphaArkUnitMoveRecord[] Benched) Snapshot(int? round)
    {
        lock (_lock)
        {
            if (round is null || _round != round)
                return ([], []);
            return (_fielded.ToArray(), _benched.ToArray());
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _round = null;
            _mapId = null;
            _prevUnits = null;
            _seenEvents.Clear();
            _fielded.Clear();
            _benched.Clear();
        }
    }

    public void Observe(FieldState? field, bool suppressMaskRecording = false)
    {
        if (field?.Round is not int round)
            return;

        lock (_lock)
        {
            bool currUnknownBoard = HasUnknownUnitInZone(field.Units, "board");
            bool currUnknownBench = HasUnknownUnitInZone(field.Units, "bench");
            bool currIncomplete = currUnknownBoard || currUnknownBench;
            bool mapChanged = !string.IsNullOrEmpty(field.MapId)
                && !string.IsNullOrEmpty(_mapId)
                && !string.Equals(_mapId, field.MapId, StringComparison.Ordinal);

            if (_round != round || mapChanged)
            {
                _round = round;
                _mapId = string.IsNullOrEmpty(field.MapId) ? null : field.MapId;
                _fielded.Clear();
                _benched.Clear();
                _seenEvents.Clear();
                foreach (var ev in field.Log)
                {
                    if (BuildEventKey(ev) is { } key)
                        _seenEvents.Add(key);
                }
                _prevUnits = currIncomplete ? null : field.Units;
                return;
            }

            if (string.IsNullOrEmpty(_mapId) && !string.IsNullOrEmpty(field.MapId))
                _mapId = field.MapId;

            if (suppressMaskRecording)
            {
                // Advance dedupe cursor and snapshot baseline without polluting fielded/benched masks during final rearrangement.
                for (int i = field.Log.Length - 1; i >= 0; i--)
                {
                    if (BuildEventKey(field.Log[i]) is { } eventKey)
                        _seenEvents.Add(eventKey);
                }
                if (!currIncomplete)
                    _prevUnits = field.Units;
                return;
            }

            var loggedFielded = new Dictionary<string, int>(StringComparer.Ordinal);
            var loggedBenched = new Dictionary<string, int>(StringComparer.Ordinal);
            var sellOrGainOps = new HashSet<string>(StringComparer.Ordinal);

            // Process log entries chronologically (FieldTracker stores Log newest-first).
            for (int i = field.Log.Length - 1; i >= 0; i--)
            {
                var ev = field.Log[i];
                if (BuildEventKey(ev) is not { } eventKey || !_seenEvents.Add(eventKey))
                    continue;
                if (ev.Kind is "sell" or "gain")
                {
                    if (ev.Operator is string op)
                        sellOrGainOps.Add(op);
                    else if (ev.Kind == "gain" && ev.To is { } gainTo
                        && FindRecognizedOperatorAt(field.Units, gainTo) is string gainedOp)
                        sellOrGainOps.Add(gainedOp);
                    else if (ev.Kind == "sell" && ev.From is { } sellFrom
                        && FindRecognizedOperatorAt(_prevUnits, sellFrom) is string soldOp)
                        sellOrGainOps.Add(soldOp);
                    continue;
                }
                if (ev.Operator is not string opName || ev.From is not { } from || ev.To is not { } to)
                    continue;

                bool? elite = FindUnitAt(field.Units, to, opName)?.Elite
                    ?? FindUnitAt(_prevUnits, from, opName)?.Elite;

                if (from.Zone == "bench" && to.Zone == "board")
                {
                    RemoveMatching(_benched, opName, elite, from);
                    _fielded.Add(new(opName, elite, to));
                    IncrementCount(loggedFielded, IdentityKey(opName, elite));
                }
                else if (from.Zone == "board" && to.Zone == "bench")
                {
                    RemoveMatching(_fielded, opName, elite, from);
                    _benched.Add(new(opName, elite, to));
                    IncrementCount(loggedBenched, IdentityKey(opName, elite));
                }
                else if (from.Zone == "board" && to.Zone == "board")
                {
                    RelocateCell(_fielded, opName, from, to);
                }
                else if (from.Zone == "bench" && to.Zone == "bench")
                {
                    RelocateCell(_benched, opName, from, to);
                }
            }

            // Snapshot diff fallback only when both baseline and current board/bench are complete.
            bool prevIncomplete = _prevUnits is { } prev
                && (HasUnknownUnitInZone(prev, "board") || HasUnknownUnitInZone(prev, "bench"));
            if (!currIncomplete && _prevUnits is { } prevUnits && !prevIncomplete)
            {
                ApplySnapshotDiffLocked(prevUnits, field.Units, loggedFielded, loggedBenched, sellOrGainOps);
            }

            // Never prune a zone's mask while that zone still has unrecognized units.
            if (!currUnknownBoard)
                PruneListToZone(_fielded, field.Units, "board");
            if (!currUnknownBench)
                PruneListToZone(_benched, field.Units, "bench");

            if (!currIncomplete)
                _prevUnits = field.Units;
        }
    }

    private void ApplySnapshotDiffLocked(
        FieldUnit[] prevUnits,
        FieldUnit[] currUnits,
        Dictionary<string, int> loggedFielded,
        Dictionary<string, int> loggedBenched,
        HashSet<string> sellOrGainOps)
    {
        var prevBoard = CountByIdentity(prevUnits, "board");
        var currBoard = CountByIdentity(currUnits, "board");
        var prevBench = CountByIdentity(prevUnits, "bench");
        var currBench = CountByIdentity(currUnits, "bench");

        var prevNormalByName = CountNormalByName(prevUnits);
        var currNormalByName = CountNormalByName(currUnits);
        var prevBoardNormalByName = CountNormalByName(prevUnits, "board");

        var allKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var k in prevBoard.Keys) allKeys.Add(k);
        foreach (var k in currBoard.Keys) allKeys.Add(k);
        foreach (var k in prevBench.Keys) allKeys.Add(k);
        foreach (var k in currBench.Keys) allKeys.Add(k);

        foreach (var key in allKeys)
        {
            int boardDelta = currBoard.GetValueOrDefault(key) - prevBoard.GetValueOrDefault(key);
            int benchDelta = currBench.GetValueOrDefault(key) - prevBench.GetValueOrDefault(key);
            var (name, elite) = ParseIdentityKey(key);

            if (boardDelta > 0)
            {
                int remaining = boardDelta - loggedFielded.GetValueOrDefault(key);
                // Do not treat an in-place 3-to-1 merge on an existing board copy as a bench->board field.
                if (remaining > 0 && elite == true
                    && prevBoardNormalByName.GetValueOrDefault(name) > 0
                    && prevNormalByName.GetValueOrDefault(name) - currNormalByName.GetValueOrDefault(name) >= 2)
                {
                    remaining--;
                }
                if (remaining > 0 && benchDelta < 0)
                {
                    var newCells = FindNewlyOccupiedCells(prevUnits, currUnits, "board", name, elite);
                    int manualAdded = 0;
                    var autoCells = new List<FieldCell>(newCells.Count);
                    foreach (var cell in newCells)
                    {
                        // Skip board additions coming from manual SetOperator corrections so users are never locked out.
                        if (IsManualUnitAt(currUnits, cell, name, elite))
                            manualAdded++;
                        else
                            autoCells.Add(cell);
                    }
                    int movedToBoard = Math.Min(remaining - manualAdded, -benchDelta);
                    for (int i = 0; i < movedToBoard; i++)
                    {
                        FieldCell? cell = i < autoCells.Count ? autoCells[i] : null;
                        RemoveMatching(_benched, name, elite, preferredCell: null);
                        _fielded.Add(new(name, elite, cell));
                    }
                }
            }

            if (benchDelta > 0 && boardDelta < 0 && !sellOrGainOps.Contains(name))
            {
                int movedToBench = Math.Min(benchDelta, -boardDelta) - loggedBenched.GetValueOrDefault(key);
                if (movedToBench > 0)
                {
                    var newCells = FindNewlyOccupiedCells(prevUnits, currUnits, "bench", name, elite);
                    for (int i = 0; i < movedToBench; i++)
                    {
                        FieldCell? cell = i < newCells.Count ? newCells[i] : null;
                        RemoveMatching(_fielded, name, elite, preferredCell: null);
                        _benched.Add(new(name, elite, cell));
                    }
                }
            }
        }
    }

    private static void PruneListToZone(List<AlphaArkUnitMoveRecord> list, FieldUnit[] currUnits, string zone)
    {
        if (list.Count == 0) return;
        var zoneUnits = currUnits
            .Where(u => u.Zone == zone && IsRecognized(u))
            .ToList();
        var availableByExact = new Dictionary<string, int>(StringComparer.Ordinal);
        var availableByName = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var u in zoneUnits)
        {
            IncrementCount(availableByExact, IdentityKey(u.Operator!, u.Elite));
            IncrementCount(availableByName, u.Operator!);
        }

        // Keep newest records first when clamping to remaining live copies in that zone.
        var kept = new List<AlphaArkUnitMoveRecord>(list.Count);
        for (int i = list.Count - 1; i >= 0; i--)
        {
            var rec = list[i];
            string exact = IdentityKey(rec.Name, rec.Elite);
            if (availableByExact.GetValueOrDefault(exact) > 0)
            {
                availableByExact[exact]--;
                availableByName[rec.Name]--;
                kept.Add(rec);
            }
            else if (rec.Elite is null && availableByName.GetValueOrDefault(rec.Name) > 0)
            {
                availableByName[rec.Name]--;
                kept.Add(rec);
            }
        }
        kept.Reverse();
        list.Clear();
        list.AddRange(kept);
    }

    private static bool IsRecognized(FieldUnit u) =>
        u.Operator is not null && u.Status is "sure" or "auto";

    private static bool HasUnknownUnitInZone(FieldUnit[] units, string zone) =>
        units.Any(u => u.Zone == zone && !IsRecognized(u));

    private static string? BuildEventKey(FieldEvent ev) => ev.Kind switch
    {
        "move" when ev.Operator is not null && ev.From is { } f && ev.To is { } t =>
            $"{ev.At}|{ev.Operator}|{f.Zone}:{f.Col}:{f.Row}->{t.Zone}:{t.Col}:{t.Row}",
        "sell" when ev.Operator is not null || ev.From is not null =>
            $"{ev.At}|sell|{ev.Operator}|{ev.From?.Zone}:{ev.From?.Col}:{ev.From?.Row}",
        "gain" when ev.Operator is not null || ev.To is not null =>
            $"{ev.At}|gain|{ev.Operator}|{ev.To?.Zone}:{ev.To?.Col}:{ev.To?.Row}",
        _ => null
    };

    private static FieldUnit? FindUnitAt(FieldUnit[]? units, FieldCell cell, string opName) =>
        units?.FirstOrDefault(u => u.Cell == cell && string.Equals(u.Operator, opName, StringComparison.Ordinal));

    private static string? FindRecognizedOperatorAt(FieldUnit[]? units, FieldCell cell) =>
        units?.FirstOrDefault(u => u.Cell == cell && IsRecognized(u))?.Operator;

    private static bool IsManualUnitAt(FieldUnit[] units, FieldCell cell, string name, bool? elite) =>
        units.Any(u => u.Cell == cell && u.Source == "manual" && string.Equals(u.Operator, name, StringComparison.Ordinal) && u.Elite == elite);

    private static string IdentityKey(string name, bool? elite) =>
        $"{name}|{(elite is bool b ? (b ? "1" : "0") : "?")}";

    private static (string Name, bool? Elite) ParseIdentityKey(string key)
    {
        int sep = key.LastIndexOf('|');
        string name = sep >= 0 ? key[..sep] : key;
        bool? elite = sep >= 0 ? key[(sep + 1)..] switch { "1" => true, "0" => false, _ => null } : null;
        return (name, elite);
    }

    private static Dictionary<string, int> CountByIdentity(FieldUnit[] units, string zone)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var u in units)
        {
            if (u.Zone == zone && IsRecognized(u))
                IncrementCount(counts, IdentityKey(u.Operator!, u.Elite));
        }
        return counts;
    }

    private static Dictionary<string, int> CountNormalByName(FieldUnit[] units, string? zone = null)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var u in units)
        {
            if ((zone is null || u.Zone == zone) && IsRecognized(u) && u.Elite != true)
                IncrementCount(counts, u.Operator!);
        }
        return counts;
    }

    private static List<FieldCell> FindNewlyOccupiedCells(
        FieldUnit[] prevUnits,
        FieldUnit[] currUnits,
        string zone,
        string name,
        bool? elite)
    {
        var prevCells = prevUnits
            .Where(u => u.Zone == zone && IsRecognized(u) && string.Equals(u.Operator, name, StringComparison.Ordinal) && u.Elite == elite)
            .Select(u => u.Cell)
            .ToHashSet();
        return currUnits
            .Where(u => u.Zone == zone && IsRecognized(u) && string.Equals(u.Operator, name, StringComparison.Ordinal) && u.Elite == elite && !prevCells.Contains(u.Cell))
            .Select(u => u.Cell)
            .ToList();
    }

    private static void RemoveMatching(List<AlphaArkUnitMoveRecord> list, string name, bool? elite, FieldCell? preferredCell)
    {
        if (preferredCell is not null)
        {
            int byCell = list.FindIndex(r => r.LastCell == preferredCell && string.Equals(r.Name, name, StringComparison.Ordinal));
            if (byCell >= 0) { list.RemoveAt(byCell); return; }
        }
        int byExact = list.FindIndex(r => string.Equals(r.Name, name, StringComparison.Ordinal) && r.Elite == elite);
        if (byExact >= 0) { list.RemoveAt(byExact); return; }
        int byCompatible = elite.HasValue
            ? list.FindIndex(r => string.Equals(r.Name, name, StringComparison.Ordinal) && r.Elite is null)
            : list.FindIndex(r => string.Equals(r.Name, name, StringComparison.Ordinal));
        if (byCompatible >= 0) list.RemoveAt(byCompatible);
    }

    private static void RelocateCell(List<AlphaArkUnitMoveRecord> list, string name, FieldCell from, FieldCell to)
    {
        int idx = list.FindIndex(r => r.LastCell == from && string.Equals(r.Name, name, StringComparison.Ordinal));
        if (idx >= 0)
            list[idx] = list[idx] with { LastCell = to };
    }

    private static void IncrementCount(Dictionary<string, int> dict, string key) =>
        dict[key] = dict.GetValueOrDefault(key) + 1;
}

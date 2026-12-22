using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ASPAssistant.Core;
using ASPAssistant.Core.Models;
using ASPAssistant.Core.Placement;

namespace StrongholdAssistant.Host;

internal sealed partial class AlphaArkShopPolicy
{
    internal sealed record TargetUnitInfo(int Uid, string Name, bool? Elite, string ItemsKey, FieldCell OrigFromCell, JsonObject Json)
    {
        public string Key => AlphaArkLayoutCache.BuildUnitKey(Name, Elite, ItemsKey);
    }

    private static JsonObject? FindAndRemoveByUid(JsonArray array, int uid)
    {
        for (int i = 0; i < array.Count; i++)
        {
            if (array[i] is JsonObject obj
                && obj["uid"] is JsonValue uv
                && uv.TryGetValue<int>(out int curUid)
                && curUid == uid)
            {
                array.RemoveAt(i);
                return obj;
            }
        }
        return null;
    }

    private static void IncrementSteps(JsonObject simReq)
    {
        int steps = simReq["steps"] is JsonValue sv && sv.TryGetValue<int>(out int cur) ? cur : 0;
        simReq["steps"] = steps + 1;
    }

    private static HashSet<int> ReadIntSet(JsonNode? node)
    {
        var set = new HashSet<int>();
        if (node is JsonArray arr)
        {
            foreach (var n in arr)
            {
                if (n is JsonValue nv && nv.TryGetValue<int>(out int val))
                    set.Add(val);
            }
        }
        return set;
    }

    private static HashSet<(int Col, int Row)> CollectOccupiedBoardCells(JsonArray board)
    {
        var occupied = new HashSet<(int Col, int Row)>();
        foreach (var b in board)
        {
            if (b?["cell"] is JsonArray cellArr && cellArr.Count == 2
                && cellArr[0] is JsonValue cx && cx.TryGetValue<int>(out int bc)
                && cellArr[1] is JsonValue cy && cy.TryGetValue<int>(out int br))
                occupied.Add((bc, br));
        }
        return occupied;
    }

    // Match Act::Field(u) scan order in engine/src/econ/cands.rs:421 (r in 9..=12, c in 2..=10)
    // mapped through alphaark_cpu.rs:39-45: row = MaxBoardRow..0, col = 0..MaxBoardCol.
    private static (int Col, int Row)? FindFirstFreeBoardCell(HashSet<(int Col, int Row)> occupied)
    {
        for (int r = MaxBoardRow; r >= 0; r--)
        {
            for (int c = 0; c <= MaxBoardCol; c++)
            {
                if (!occupied.Contains((c, r)))
                    return (c, r);
            }
        }
        return null;
    }

    private static int FindFirstFreeSlot(JsonArray array, int slotCount, HashSet<int> unknownSlots)
    {
        var usedSlots = new HashSet<int>(unknownSlots);
        foreach (var item in array)
        {
            if (item?["slot"] is JsonValue sv && sv.TryGetValue<int>(out int s))
                usedSlots.Add(s);
        }
        for (int s = 0; s < slotCount; s++)
        {
            if (!usedSlots.Contains(s))
                return s;
        }
        return -1;
    }

    private static bool TryApplyFieldStep(
        JsonObject simReq,
        JsonArray simBoard,
        JsonArray simBench,
        JsonArray simFielded,
        HashSet<int> fieldedSet,
        int? deployCap,
        int uid)
    {
        if (fieldedSet.Contains(uid)) return false;
        if (deployCap.HasValue && simBoard.Count >= deployCap.Value) return false;
        var piece = FindAndRemoveByUid(simBench, uid);
        if (piece is null) return false;

        var freeCell = FindFirstFreeBoardCell(CollectOccupiedBoardCells(simBoard));
        if (freeCell is not { } fc)
        {
            simBench.Add(piece);
            return false;
        }

        piece.Remove("slot");
        piece["cell"] = new JsonArray(fc.Col, fc.Row);
        piece["dir"] = "right";
        simBoard.Add(piece);
        simFielded.Add(uid);
        fieldedSet.Add(uid);
        IncrementSteps(simReq);
        return true;
    }

    private static bool TryApplyBenchStep(
        JsonObject simReq,
        JsonArray simBoard,
        JsonArray simBench,
        JsonArray simBenched,
        HashSet<int> benchedSet,
        HashSet<int> unknownBenchSet,
        int uid)
    {
        if (benchedSet.Contains(uid)) return false;
        int freeSlot = FindFirstFreeSlot(simBench, BenchSlots, unknownBenchSet);
        if (freeSlot < 0) return false;

        var piece = FindAndRemoveByUid(simBoard, uid);
        if (piece is null) return false;

        piece.Remove("cell");
        piece.Remove("dir");
        piece["slot"] = freeSlot;
        simBench.Add(piece);
        simBenched.Add(uid);
        benchedSet.Add(uid);
        IncrementSteps(simReq);
        return true;
    }

    private static void AddBenchMoves(JsonArray simBench, AlphaArkRankBuildResult built, List<PlacementMove> moves)
    {
        foreach (var entry in simBench)
        {
            if (entry is not JsonObject obj
                || obj["uid"] is not JsonValue uv || !uv.TryGetValue<int>(out int bUid)
                || obj["slot"] is not JsonValue sv || !sv.TryGetValue<int>(out int bSlot))
                continue;
            if (built.UidToCell.TryGetValue(bUid, out var origCell) && origCell.Zone == "board"
                && built.UidToOperatorName.TryGetValue(bUid, out var opName))
            {
                moves.Add(new PlacementMove(opName, origCell, new("bench", bSlot + 1, 0), null));
            }
        }
    }

    internal static FoldedPlacementResult FoldPlacementPlan(
        JsonElement initialTop,
        AlphaArkRankBuildResult built,
        Func<JsonObject, JsonElement> callEngine,
        int maxSteps = DefaultMaxFoldedSteps,
        AlphaArkLayoutCache? layoutCache = null,
        string variant = "",
        Func<bool>? isStale = null) =>
        FoldPlacementPlanWithStop(initialTop, built, callEngine, maxSteps, layoutCache, variant, isStale).Result;

    internal static (FoldedPlacementResult Result, JsonElement? StopAction) FoldPlacementPlanWithStop(
        JsonElement initialTop,
        AlphaArkRankBuildResult built,
        Func<JsonObject, JsonElement> callEngine,
        int maxSteps = DefaultMaxFoldedSteps,
        AlphaArkLayoutCache? layoutCache = null,
        string variant = "",
        Func<bool>? isStale = null) =>
        FoldPlacementPlanWithStop(initialTop, built, callEngine, maxSteps, layoutCache, variant, isStale,
            budget: null, out _);

    internal static (FoldedPlacementResult Result, JsonElement? StopAction) FoldPlacementPlanWithStop(
        JsonElement initialTop,
        AlphaArkRankBuildResult built,
        Func<JsonObject, JsonElement> callEngine,
        int maxSteps,
        AlphaArkLayoutCache? layoutCache,
        string variant,
        Func<bool>? isStale,
        Stopwatch? budget,
        out bool engineFaulted)
    {
        engineFaulted = false;
        int initialUid = GetActionUid(initialTop);
        string currentKind = GetActionKind(initialTop);
        if (currentKind is not ("field" or "bench") || built.Request is null)
            return (new(null, null, 0, null), null);

        var simReq = built.Request.DeepClone().AsObject();
        var simBoard = simReq["board"]?.AsArray() ?? [];
        var simBench = simReq["bench"]?.AsArray() ?? [];
        var simFielded = simReq["fielded"]?.AsArray() ?? new JsonArray();
        var simBenched = simReq["benched"]?.AsArray() ?? new JsonArray();
        simReq["fielded"] = simFielded;
        simReq["benched"] = simBenched;

        var unknownBenchSet = ReadIntSet(simReq["unknown_bench"]);
        int? deployCap = simReq["cap"] is JsonValue capVal && capVal.TryGetValue<int>(out int parsedCap)
            ? parsedCap
            : null;

        var fieldedSet = ReadIntSet(simFielded);
        var benchedSet = ReadIntSet(simBenched);

        var fieldedNames = new List<string>();
        var fieldedOrder = new List<int>();
        var benchedNames = new List<string>();
        var currentTop = initialTop;
        string? stopKind = null;
        JsonElement? stopAction = null;

        for (int step = 0; step < maxSteps; step++)
        {
            if (isStale?.Invoke() == true)
                return (new(null, null, 0, "stale"), null);
            string kind = GetActionKind(currentTop);
            int uid = GetActionUid(currentTop);
            if (uid < 0) break;

            if (kind == "field")
            {
                if (!TryApplyFieldStep(simReq, simBoard, simBench, simFielded, fieldedSet, deployCap, uid))
                    break;
                fieldedOrder.Add(uid);
                fieldedNames.Add(built.UidToOperatorName.GetValueOrDefault(uid) ?? "干员");
            }
            else if (kind == "bench")
            {
                if (!TryApplyBenchStep(simReq, simBoard, simBench, simBenched, benchedSet, unknownBenchSet, uid))
                    break;
                benchedNames.Add(built.UidToOperatorName.GetValueOrDefault(uid) ?? "干员");
            }
            else
            {
                break;
            }

            if (isStale?.Invoke() == true)
                return (new(null, null, 0, "stale"), null);
            if (engineFaulted || IsBudgetExceeded(budget))
                break;
            JsonElement nextRank;
            try { nextRank = callEngine(simReq); }
            catch (Exception ex) when (ex is IOException or TimeoutException)
            {
                engineFaulted = true;
                AppLogger.Error("AlphaArk", $"Rollout rank failed at step {step + 1}: {ex.Message}");
                break;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                AppLogger.Error("AlphaArk", $"Rollout rank failed at step {step + 1}: {ex.Message}");
                break;
            }

            var nextRanked = SortRanked(nextRank);
            if (nextRanked.Length == 0) break;
            currentTop = nextRanked[0];
            stopKind = GetActionKind(currentTop);
            if (stopKind is not ("field" or "bench"))
            {
                stopAction = currentTop;
                break;
            }
        }

        int totalSteps = fieldedNames.Count + benchedNames.Count;
        if (totalSteps == 0)
            return (new(null, null, 0, stopKind), stopAction);

        var moves = new List<PlacementMove>();
        if (isStale?.Invoke() == true)
            return (new(null, null, 0, "stale"), null);

        if (stopKind == "end")
        {
            if (built.Map.Length > 0 && simBoard.Count > 0 && !engineFaulted && !IsBudgetExceeded(budget))
            {
                if (ResolveLayoutMoves(simReq, built, callEngine, variant, fieldUid: null, layoutCache,
                        isStale, budget, out bool layoutFaulted) is { Length: > 0 } boardMoves)
                    moves.AddRange(boardMoves);
                engineFaulted |= layoutFaulted;
            }
            AddBenchMoves(simBench, built, moves);
        }
        else if (totalSteps == 1 && fieldedNames.Count == 1)
        {
            // Mid-shop single field: use alphaark_cpu field_uid mode so staying board units are not reshuffled.
            if (built.Map.Length > 0 && initialUid >= 0 && !engineFaulted && !IsBudgetExceeded(budget))
            {
                if (ResolveLayoutMoves(built.Request!, built, callEngine, variant, fieldUid: initialUid, layoutCache,
                        isStale, budget, out bool layoutFaulted) is { Length: > 0 } fieldMoves)
                {
                    if (built.UidToCell.TryGetValue(initialUid, out var initCell)
                        && fieldMoves.FirstOrDefault(m => m.From == initCell) is { } singleMove)
                        moves.Add(singleMove);
                    else
                        moves.Add(fieldMoves[0]);
                }
                engineFaulted |= layoutFaulted;
            }
        }
        else if (totalSteps == 1 && benchedNames.Count == 1)
        {
            AddBenchMoves(simBench, built, moves);
        }
        else
        {
            // Mid-shop multi-step: emit ONLY delta moves (board->bench and bench->free board cell);
            // never move staying board units.
            AddBenchMoves(simBench, built, moves);

            var preFieldReq = built.Request!.DeepClone().AsObject();
            var preFieldBoard = new JsonArray();
            var preFieldBench = preFieldReq["bench"]?.AsArray() ?? new JsonArray();
            preFieldReq["board"] = preFieldBoard;
            preFieldReq["bench"] = preFieldBench;

            var newlyBenchedOrigUids = new HashSet<int>();
            foreach (var entry in simBench)
            {
                if (entry is JsonObject obj && obj["uid"] is JsonValue uv && uv.TryGetValue<int>(out int bUid)
                    && built.UidToCell.TryGetValue(bUid, out var oc) && oc.Zone == "board")
                    newlyBenchedOrigUids.Add(bUid);
            }

            if (built.Request["board"] is JsonArray origBoard)
            {
                foreach (var node in origBoard)
                {
                    if (node is JsonObject obj && obj["uid"] is JsonValue uv && uv.TryGetValue<int>(out int bUid)
                        && !newlyBenchedOrigUids.Contains(bUid))
                        preFieldBoard.Add(obj.DeepClone());
                }
            }

            var occupied = CollectOccupiedBoardCells(preFieldBoard);
            int midshopLayoutCalls = 0;
            foreach (int fUid in fieldedOrder)
            {
                if (isStale?.Invoke() == true)
                    return (new(null, null, 0, "stale"), null);
                if (engineFaulted || IsBudgetExceeded(budget))
                    break;
                if (!built.UidToCell.TryGetValue(fUid, out var origCell) || origCell.Zone != "bench")
                    continue;
                if (!built.UidToOperatorName.TryGetValue(fUid, out var opName))
                    continue;

                PlacementMove? chosenMove = null;
                if (built.Map.Length > 0 && midshopLayoutCalls < MaxMidshopFieldLayouts)
                {
                    midshopLayoutCalls++;
                    if (ResolveLayoutMoves(preFieldReq, built, callEngine, variant, fieldUid: fUid, layoutCache,
                            isStale, budget, out bool layoutFaulted) is { Length: > 0 } singleMoves)
                    {
                        var candidate = singleMoves.FirstOrDefault(m => m.From == origCell);
                        if (candidate is not null && candidate.To.Zone == "board"
                            && !occupied.Contains((candidate.To.Col, candidate.To.Row)))
                        {
                            chosenMove = candidate;
                        }
                    }
                    if (layoutFaulted)
                    {
                        engineFaulted = true;
                        break;
                    }
                    if (isStale?.Invoke() == true)
                        return (new(null, null, 0, "stale"), null);
                    if (IsBudgetExceeded(budget))
                        break;
                }

                if (chosenMove is null && FindFirstFreeBoardCell(occupied) is { } fc)
                    chosenMove = new PlacementMove(opName, origCell, new("board", fc.Col, fc.Row), "right");

                if (chosenMove is not null)
                {
                    moves.Add(chosenMove);
                    occupied.Add((chosenMove.To.Col, chosenMove.To.Row));
                    var piece = FindAndRemoveByUid(preFieldBench, fUid);
                    if (piece is not null)
                    {
                        piece.Remove("slot");
                        piece["cell"] = new JsonArray(chosenMove.To.Col, chosenMove.To.Row);
                        piece["dir"] = chosenMove.Facing ?? "right";
                        preFieldBoard.Add(piece);
                    }
                }
            }
        }

        PlacementMove[]? orderedMoves = null;
        if (moves.Count > 0)
        {
            var first = built.UidToCell.TryGetValue(initialUid, out var initFrom)
                ? moves.FirstOrDefault(m => m.From == initFrom)
                : null;
            orderedMoves = first is not null
                ? [first, .. moves.Where(m => m != first)]
                : moves.ToArray();
        }

        string label;
        if (totalSteps == 1)
        {
            if (fieldedNames.Count == 1)
            {
                label = $"上场 {fieldedNames[0]}";
                if (orderedMoves is { Length: > 0 })
                {
                    var target = built.UidToCell.TryGetValue(initialUid, out var fc)
                        ? orderedMoves.FirstOrDefault(m => m.From == fc) ?? orderedMoves[0]
                        : orderedMoves[0];
                    if (target.To.Zone == "board")
                        label = FormatFieldLabel(label, target);
                }
            }
            else
            {
                label = $"下场 {benchedNames[0]}";
            }
        }
        else
        {
            string prefix = stopKind == "end" ? "最终布阵：" : "中途布阵：";
            var parts = new List<string>(2);
            if (benchedNames.Count > 0)
                parts.Add($"下场 {string.Join("、", benchedNames)}");
            if (fieldedNames.Count > 0)
                parts.Add($"上场 {string.Join("、", fieldedNames)}");
            label = prefix + string.Join(" · ", parts);
        }

        return (new(label, orderedMoves, totalSteps, stopKind), stopAction);
    }

    internal static PlacementMove[]? ParseLayoutPlan(JsonElement layoutResult, AlphaArkRankBuildResult built)
    {
        if (!layoutResult.TryGetProperty("plan", out var planEl) || planEl.ValueKind != JsonValueKind.Array)
            return null;

        var moves = new List<PlacementMove>();
        foreach (var entry in planEl.EnumerateArray())
        {
            if (!entry.TryGetProperty("uid", out var uEl) || uEl.ValueKind != JsonValueKind.Number)
                continue;
            int uid = uEl.GetInt32();
            if (!built.UidToOperatorName.TryGetValue(uid, out var opName)
                || !built.UidToCell.TryGetValue(uid, out var fromCell))
                continue;
            if (!entry.TryGetProperty("cell", out var cellEl) || cellEl.ValueKind != JsonValueKind.Array || cellEl.GetArrayLength() != 2)
                continue;
            int col = cellEl[0].GetInt32();
            int row = cellEl[1].GetInt32();
            if (col is < 0 or > MaxBoardCol || row is < 0 or > MaxBoardRow)
                continue;
            string dir = NormalizeDirection(entry.TryGetProperty("dir", out var dEl) && dEl.ValueKind == JsonValueKind.String
                ? dEl.GetString()
                : null);
            moves.Add(new PlacementMove(opName, fromCell, new("board", col, row), dir));
        }
        return moves.Count > 0 ? moves.ToArray() : null;
    }

    internal static PlacementMove[]? MatchUnitsToCachedLayout(
        IReadOnlyList<TargetUnitInfo> units,
        IReadOnlyList<CachedTargetSlot> slots)
    {
        if (units.Count == 0 || slots.Count == 0) return null;
        var moves = new List<PlacementMove>(units.Count);
        var slotsByKey = slots.GroupBy(s => s.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var unitsByKey = units.GroupBy(u => u.Key, StringComparer.Ordinal);

        foreach (var group in unitsByKey)
        {
            if (!slotsByKey.TryGetValue(group.Key, out var remainingSlots))
                continue;
            var remainingUnits = new List<TargetUnitInfo>();
            // Pass 1: pin units already standing on one of their group's target cells (From == To, 0 moves).
            foreach (var u in group)
            {
                if (u.OrigFromCell.Zone == "board")
                {
                    int pinnedIdx = remainingSlots.FindIndex(s => s.Col == u.OrigFromCell.Col && s.Row == u.OrigFromCell.Row);
                    if (pinnedIdx >= 0)
                    {
                        var s = remainingSlots[pinnedIdx];
                        remainingSlots.RemoveAt(pinnedIdx);
                        moves.Add(new PlacementMove(u.Name, u.OrigFromCell, new("board", s.Col, s.Row), s.Dir));
                        continue;
                    }
                }
                remainingUnits.Add(u);
            }

            // Pass 2: match remaining board units by min Manhattan distance, then bench units deterministically.
            var orderedUnits = remainingUnits
                .OrderBy(u => u.OrigFromCell.Zone == "board" ? 0 : 1)
                .ThenBy(u => u.OrigFromCell.Row)
                .ThenBy(u => u.OrigFromCell.Col);
            var orderedSlots = remainingSlots
                .OrderBy(s => s.Row)
                .ThenBy(s => s.Col)
                .ToList();

            foreach (var u in orderedUnits)
            {
                if (orderedSlots.Count == 0) break;
                int bestIdx = 0;
                if (u.OrigFromCell.Zone == "board")
                {
                    int bestDist = int.MaxValue;
                    for (int i = 0; i < orderedSlots.Count; i++)
                    {
                        int dist = Math.Abs(u.OrigFromCell.Col - orderedSlots[i].Col)
                            + Math.Abs(u.OrigFromCell.Row - orderedSlots[i].Row);
                        if (dist < bestDist)
                        {
                            bestDist = dist;
                            bestIdx = i;
                        }
                    }
                }
                var chosen = orderedSlots[bestIdx];
                orderedSlots.RemoveAt(bestIdx);
                moves.Add(new PlacementMove(u.Name, u.OrigFromCell, new("board", chosen.Col, chosen.Row), chosen.Dir));
            }
        }
        return moves.Count > 0 ? moves.ToArray() : null;
    }

    internal static PlacementMove[]? ResolveLayoutMoves(
        JsonObject sourceRequest,
        AlphaArkRankBuildResult built,
        Func<JsonObject, JsonElement> callEngine,
        string variant,
        int? fieldUid,
        AlphaArkLayoutCache? layoutCache) =>
        ResolveLayoutMoves(sourceRequest, built, callEngine, variant, fieldUid, layoutCache,
            isStale: null, budget: null, out _);

    internal static PlacementMove[]? ResolveLayoutMoves(
        JsonObject sourceRequest,
        AlphaArkRankBuildResult built,
        Func<JsonObject, JsonElement> callEngine,
        string variant,
        int? fieldUid,
        AlphaArkLayoutCache? layoutCache,
        Func<bool>? isStale,
        Stopwatch? budget,
        out bool engineFaulted)
    {
        engineFaulted = false;
        if (isStale?.Invoke() == true || IsBudgetExceeded(budget))
            return null;

        try
        {
            int round = sourceRequest["round"] is JsonValue rv && rv.TryGetValue<int>(out int r) ? r : 0;
            string map = sourceRequest["map"]?.GetValue<string>() ?? "";
            string boss = sourceRequest["boss"]?.GetValue<string>() ?? "";
            string band = sourceRequest["band"]?.GetValue<string>() ?? "";

            var targetUnits = new List<TargetUnitInfo>();
            void AppendTargetUnits(JsonArray? array, int? onlyUid)
            {
                if (array is null) return;
                foreach (var node in array)
                {
                    if (node is not JsonObject obj
                        || obj["uid"] is not JsonValue uv || !uv.TryGetValue<int>(out int uid)
                        || (onlyUid.HasValue && uid != onlyUid.Value)
                        || !built.UidToOperatorName.TryGetValue(uid, out var name)
                        || !built.UidToCell.TryGetValue(uid, out var origFrom))
                        continue;
                    bool? elite = obj["elite"] is JsonValue ev && ev.TryGetValue<bool>(out bool eb) ? eb : null;
                    string itemsKey = AlphaArkLayoutCache.BuildItemsKey(obj["items"]);
                    targetUnits.Add(new(uid, name, elite, itemsKey, origFrom, obj));
                }
            }

            AppendTargetUnits(sourceRequest["board"] as JsonArray, onlyUid: null);
            if (fieldUid is int fUid)
                AppendTargetUnits(sourceRequest["bench"] as JsonArray, onlyUid: fUid);

            string layersKey = "";
            if (sourceRequest["layers"] is JsonObject layersObj)
            {
                layersKey = string.Join(",", layersObj
                    .OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => $"{p.Key}={p.Value?.GetValue<int>() ?? 0}"));
            }
            string bansKey = "";
            if (sourceRequest["bans"] is JsonArray bansArr)
            {
                bansKey = string.Join(",", bansArr
                    .Select(n => n?.GetValue<string>() ?? "")
                    .Where(s => s.Length > 0)
                    .Order(StringComparer.Ordinal));
            }
            string teamKey = string.Join(";", targetUnits.Select(u => u.Key).Order(StringComparer.Ordinal));
            string cacheKey = $"{variant}|{round}|{map}|{boss}|{band}|{teamKey}|{layersKey}|{bansKey}";

            if (layoutCache is not null && !fieldUid.HasValue && layoutCache.TryGet(cacheKey, round, out var cachedSlots))
            {
                var matched = MatchUnitsToCachedLayout(targetUnits, cachedSlots);
                if (matched is { Length: > 0 })
                    return matched;
            }

            if (isStale?.Invoke() == true || IsBudgetExceeded(budget))
                return null;

            var layoutReq = BuildLayoutRequest(sourceRequest, round, fieldUid, targetUnits);
            var layoutResult = callEngine(layoutReq);
            if (!layoutResult.TryGetProperty("plan", out var planEl) || planEl.ValueKind != JsonValueKind.Array)
                return null;

            var byUid = targetUnits.ToDictionary(u => u.Uid);
            var computedSlots = new List<CachedTargetSlot>();
            foreach (var entry in planEl.EnumerateArray())
            {
                if (!entry.TryGetProperty("uid", out var uEl) || uEl.ValueKind != JsonValueKind.Number) continue;
                int uid = uEl.GetInt32();
                if (!byUid.TryGetValue(uid, out var info)) continue;
                if (!entry.TryGetProperty("cell", out var cellEl) || cellEl.ValueKind != JsonValueKind.Array || cellEl.GetArrayLength() != 2) continue;
                int col = cellEl[0].GetInt32();
                int row = cellEl[1].GetInt32();
                if (col is < 0 or > MaxBoardCol || row is < 0 or > MaxBoardRow) continue;
                string dir = NormalizeDirection(entry.TryGetProperty("dir", out var dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString() : null);
                computedSlots.Add(new(info.Name, info.Elite, info.ItemsKey, col, row, dir));
            }

            if (layoutCache is not null && !fieldUid.HasValue && computedSlots.Count == targetUnits.Count && targetUnits.Count > 0)
                layoutCache.Set(cacheKey, round, computedSlots.ToArray());

            return MatchUnitsToCachedLayout(targetUnits, computedSlots) ?? ParseLayoutPlan(layoutResult, built);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException)
        {
            engineFaulted = true;
            AppLogger.Error("AlphaArk", $"Layout enrichment failed: {ex.Message}");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            AppLogger.Error("AlphaArk", $"Layout enrichment failed: {ex.Message}");
        }
        return null;
    }
}

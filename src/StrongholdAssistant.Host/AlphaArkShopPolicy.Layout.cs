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

    internal static FoldedPlacementResult FoldPlacementPlan(
        JsonElement initialTop,
        AlphaArkRankBuildResult built,
        Func<JsonObject, JsonElement> callEngine,
        int maxSteps = DefaultMaxFoldedSteps,
        AlphaArkLayoutCache? layoutCache = null,
        string variant = "",
        Func<bool>? isStale = null)
    {
        int initialUid = GetActionUid(initialTop);
        string currentKind = GetActionKind(initialTop);
        if (currentKind is not ("field" or "bench") || built.Request is null)
            return new(null, null, 0, null);

        var simReq = built.Request.DeepClone().AsObject();
        var simBoard = simReq["board"]?.AsArray() ?? [];
        var simBench = simReq["bench"]?.AsArray() ?? [];
        var simFielded = simReq["fielded"]?.AsArray() ?? new JsonArray();
        var simBenched = simReq["benched"]?.AsArray() ?? new JsonArray();
        simReq["fielded"] = simFielded;
        simReq["benched"] = simBenched;

        var unknownBenchSet = new HashSet<int>();
        if (simReq["unknown_bench"] is JsonArray ubArr)
        {
            foreach (var n in ubArr)
            {
                if (n is JsonValue nv && nv.TryGetValue<int>(out int slot))
                    unknownBenchSet.Add(slot);
            }
        }

        int? deployCap = simReq["cap"] is JsonValue capVal && capVal.TryGetValue<int>(out int parsedCap)
            ? parsedCap
            : null;

        var fieldedSet = new HashSet<int>();
        foreach (var n in simFielded)
            if (n is JsonValue nv && nv.TryGetValue<int>(out int u)) fieldedSet.Add(u);
        var benchedSet = new HashSet<int>();
        foreach (var n in simBenched)
            if (n is JsonValue nv && nv.TryGetValue<int>(out int u)) benchedSet.Add(u);

        var fieldedNames = new List<string>();
        var benchedNames = new List<string>();
        var currentTop = initialTop;
        string? stopKind = null;

        for (int step = 0; step < maxSteps; step++)
        {
            if (isStale?.Invoke() == true)
                return new(null, null, 0, "stale");
            string kind = GetActionKind(currentTop);
            int uid = GetActionUid(currentTop);
            if (uid < 0) break;

            if (kind == "field")
            {
                if (fieldedSet.Contains(uid)) break;
                if (deployCap.HasValue && simBoard.Count >= deployCap.Value) break;
                var piece = FindAndRemoveByUid(simBench, uid);
                if (piece is null) break;

                var occupied = new HashSet<(int Col, int Row)>();
                foreach (var b in simBoard)
                {
                    if (b?["cell"] is JsonArray cellArr && cellArr.Count == 2
                        && cellArr[0] is JsonValue cx && cx.TryGetValue<int>(out int bc)
                        && cellArr[1] is JsonValue cy && cy.TryGetValue<int>(out int br))
                        occupied.Add((bc, br));
                }

                // Match Act::Field(u) scan order in engine/src/econ/cands.rs:421 (r in 9..=12, c in 2..=10)
                // mapped through alphaark_cpu.rs:39-45: row = MaxBoardRow..0, col = 0..MaxBoardCol.
                (int Col, int Row)? freeCell = null;
                for (int r = MaxBoardRow; r >= 0 && freeCell is null; r--)
                {
                    for (int c = 0; c <= MaxBoardCol; c++)
                    {
                        if (!occupied.Contains((c, r)))
                        {
                            freeCell = (c, r);
                            break;
                        }
                    }
                }
                if (freeCell is not { } fc)
                {
                    simBench.Add(piece);
                    break;
                }

                piece.Remove("slot");
                piece["cell"] = new JsonArray(fc.Col, fc.Row);
                piece["dir"] = "right";
                simBoard.Add(piece);
                simFielded.Add(uid);
                fieldedSet.Add(uid);
                IncrementSteps(simReq);
                fieldedNames.Add(built.UidToOperatorName.GetValueOrDefault(uid) ?? "干员");
            }
            else if (kind == "bench")
            {
                if (benchedSet.Contains(uid)) break;
                var usedSlots = new HashSet<int>(unknownBenchSet);
                foreach (var b in simBench)
                {
                    if (b?["slot"] is JsonValue sv && sv.TryGetValue<int>(out int s))
                        usedSlots.Add(s);
                }
                int freeSlot = -1;
                for (int s = 0; s < BenchSlots; s++)
                {
                    if (!usedSlots.Contains(s))
                    {
                        freeSlot = s;
                        break;
                    }
                }
                if (freeSlot < 0) break;

                var piece = FindAndRemoveByUid(simBoard, uid);
                if (piece is null) break;

                piece.Remove("cell");
                piece.Remove("dir");
                piece["slot"] = freeSlot;
                simBench.Add(piece);
                simBenched.Add(uid);
                benchedSet.Add(uid);
                IncrementSteps(simReq);
                benchedNames.Add(built.UidToOperatorName.GetValueOrDefault(uid) ?? "干员");
            }
            else
            {
                break;
            }

            if (isStale?.Invoke() == true)
                return new(null, null, 0, "stale");
            JsonElement nextRank;
            try { nextRank = callEngine(simReq); }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or TimeoutException)
            {
                AppLogger.Error("AlphaArk", $"Rollout rank failed at step {step + 1}: {ex.Message}");
                break;
            }

            var nextRanked = SortRanked(nextRank);
            if (nextRanked.Length == 0) break;
            currentTop = nextRanked[0];
            stopKind = GetActionKind(currentTop);
            if (stopKind is not ("field" or "bench"))
                break;
        }

        int totalSteps = fieldedNames.Count + benchedNames.Count;
        if (totalSteps == 0)
            return new(null, null, 0, stopKind);

        var moves = new List<PlacementMove>();
        if (isStale?.Invoke() == true)
            return new(null, null, 0, "stale");
        if (built.Map.Length > 0 && simBoard.Count > 0)
        {
            if (ResolveLayoutMoves(simReq, built, callEngine, variant, fieldUid: null, layoutCache) is { Length: > 0 } boardMoves)
                moves.AddRange(boardMoves);
        }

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
            string prefix = stopKind == "end" ? "最终布阵：" : "连续布阵：";
            var parts = new List<string>(2);
            if (benchedNames.Count > 0)
                parts.Add($"下场 {string.Join("、", benchedNames)}");
            if (fieldedNames.Count > 0)
                parts.Add($"上场 {string.Join("、", fieldedNames)}");
            label = prefix + string.Join(" · ", parts);
        }

        return new(label, orderedMoves, totalSteps, stopKind);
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
        AlphaArkLayoutCache? layoutCache)
    {
        try
        {
            int round = sourceRequest["round"] is JsonValue rv && rv.TryGetValue<int>(out int r) ? r : 0;
            string map = sourceRequest["map"]?.GetValue<string>() ?? "";
            string boss = sourceRequest["boss"]?.GetValue<string>() ?? "";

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
            string cacheKey = $"{variant}|{round}|{map}|{boss}|{teamKey}|{layersKey}|{bansKey}";

            if (layoutCache is not null && !fieldUid.HasValue && layoutCache.TryGet(cacheKey, round, out var cachedSlots))
            {
                var matched = MatchUnitsToCachedLayout(targetUnits, cachedSlots);
                if (matched is { Length: > 0 })
                    return matched;
            }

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
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or TimeoutException)
        {
            AppLogger.Error("AlphaArk", $"Layout enrichment failed: {ex.Message}");
        }
        return null;
    }
}

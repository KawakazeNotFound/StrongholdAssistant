using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ASPAssistant.Core.Models;
using ASPAssistant.Core.Placement;

namespace StrongholdAssistant.Host;

internal sealed partial class AlphaArkShopPolicy
{
    private static readonly Dictionary<string, string> DirectionLabels = new(StringComparer.Ordinal)
    {
        ["up"] = "上",
        ["down"] = "下",
        ["left"] = "左",
        ["right"] = "右"
    };

    private static string NormalizeDirection(string? dir) => dir?.ToLowerInvariant() switch
    {
        "left" => "left",
        "right" => "right",
        "up" => "up",
        "down" => "down",
        _ => "right"
    };

    private static string FormatFieldLabel(string baseLabel, PlacementMove target)
    {
        string dirLabel = target.Facing is { } f ? DirectionLabels.GetValueOrDefault(f, f) : "右";
        return $"{baseLabel}（朝{dirLabel} · {target.To.Col + 1}列{target.To.Row + 1}行）";
    }

    private static JsonElement[] SortRanked(JsonElement rankResult)
    {
        if (!rankResult.TryGetProperty("ranked", out var rankedEl) || rankedEl.ValueKind != JsonValueKind.Array)
            return [];
        return rankedEl.EnumerateArray()
            .Select(el => el.Clone())
            .Where(el => el.TryGetProperty("logit", out var l) && l.ValueKind == JsonValueKind.Number && double.IsFinite(l.GetDouble()))
            .OrderByDescending(el => el.GetProperty("logit").GetDouble())
            .ToArray();
    }

    private static string GetActionKind(JsonElement item) =>
        item.TryGetProperty("kind", out var kEl) && kEl.ValueKind == JsonValueKind.String
            ? kEl.GetString() ?? "end"
            : "end";

    private static int GetActionUid(JsonElement item) =>
        item.TryGetProperty("uid", out var uEl) && uEl.ValueKind == JsonValueKind.Number
            ? uEl.GetInt32()
            : -1;

    private static int GetActionIdx(JsonElement item) =>
        item.TryGetProperty("idx", out var iEl) && iEl.ValueKind == JsonValueKind.Number
            ? iEl.GetInt32()
            : -1;

    private static (int ItemUid, int TargetUid) GetActionEquipUids(JsonElement item) =>
        (item.TryGetProperty("item", out var iEl) && iEl.ValueKind == JsonValueKind.Number ? iEl.GetInt32() : -1,
         item.TryGetProperty("target", out var tEl) && tEl.ValueKind == JsonValueKind.Number ? tEl.GetInt32() : -1);

    private static (int SourceUid, int TargetUid) GetActionLinkUids(JsonElement item) =>
        (item.TryGetProperty("source", out var sEl) && sEl.ValueKind == JsonValueKind.Number ? sEl.GetInt32() : -1,
         item.TryGetProperty("target", out var tEl) && tEl.ValueKind == JsonValueKind.Number ? tEl.GetInt32() : -1);

    private static string FormatOperatorRef(
        int uid,
        string opName,
        IReadOnlyDictionary<int, string> uidToOperatorName,
        IReadOnlyDictionary<int, FieldCell>? uidToCell,
        JsonObject? request)
    {
        int duplicateCount = 0;
        foreach (string name in uidToOperatorName.Values)
        {
            if (string.Equals(name, opName, StringComparison.Ordinal))
            {
                duplicateCount++;
                if (duplicateCount > 1)
                    break;
            }
        }
        if (duplicateCount <= 1)
            return opName;

        string? location = null;
        if (uidToCell is not null && uidToCell.TryGetValue(uid, out var cell))
        {
            location = cell.Zone switch
            {
                "board" => $"{cell.Col + 1}列{cell.Row + 1}行",
                "bench" => $"整备第{cell.Col}格",
                _ => null
            };
        }

        string? elitePrefix = null;
        if (request is not null)
        {
            bool hasElite = false;
            bool hasNormal = false;
            bool? targetElite = null;
            void ScanZone(JsonNode? zoneNode)
            {
                if (zoneNode is not JsonArray arr)
                    return;
                foreach (var node in arr)
                {
                    if (node is not JsonObject obj)
                        continue;
                    if (obj["name"] is not JsonValue nv || !nv.TryGetValue<string>(out string? name)
                        || !string.Equals(name, opName, StringComparison.Ordinal))
                        continue;
                    if (obj["elite"] is not JsonValue ev || !ev.TryGetValue<bool>(out bool isElite))
                        continue;
                    if (isElite) hasElite = true;
                    else hasNormal = true;
                    if (obj["uid"] is JsonValue uv && uv.TryGetValue<int>(out int curUid) && curUid == uid)
                        targetElite = isElite;
                }
            }
            ScanZone(request["board"]);
            ScanZone(request["bench"]);
            if (hasElite && hasNormal && targetElite is bool te)
                elitePrefix = te ? "精锐·" : "普通·";
        }

        string? qualifier = (elitePrefix, location) switch
        {
            (not null, not null) => $"{elitePrefix}{location}",
            (not null, null) => elitePrefix.TrimEnd('·'),
            (null, not null) => location,
            _ => null
        };
        return qualifier is not null ? $"{opName}（{qualifier}）" : opName;
    }

    internal static (string Kind, int? PhysicalSlot, string? TargetName, string Label) DescribeAction(
        JsonElement item,
        IReadOnlyDictionary<int, int> alphaIdxToPhysicalSlot,
        IReadOnlyDictionary<int, string> shopIdxToCardName,
        IReadOnlyDictionary<int, string> uidToOperatorName,
        IReadOnlyDictionary<int, string> uidToBagName,
        IReadOnlyDictionary<int, FieldCell>? uidToCell = null,
        JsonObject? request = null)
    {
        string rawKind = GetActionKind(item);
        switch (rawKind)
        {
            case "buy":
            {
                int alphaIdx = GetActionIdx(item);
                int? physicalSlot = alphaIdxToPhysicalSlot.TryGetValue(alphaIdx, out int ps) ? ps : null;
                string? cardName = shopIdxToCardName.GetValueOrDefault(alphaIdx);
                string label = physicalSlot.HasValue
                    ? $"买第 {physicalSlot.Value + 1} 格{(cardName is not null ? " " + cardName : "")}"
                    : $"买{(cardName is not null ? " " + cardName : "商店卡")}";
                return ("buy", physicalSlot, cardName, label);
            }
            case "refresh":
                return ("refresh", null, null, "刷新商店");
            case "level":
                return ("upgrade", null, null, "升级调度中心");
            case "freeze":
                return ("freeze", null, null, "冻结商店");
            case "sell":
            {
                int uid = GetActionUid(item);
                string? opName = uidToOperatorName.GetValueOrDefault(uid);
                string? opRef = opName is not null ? FormatOperatorRef(uid, opName, uidToOperatorName, uidToCell, request) : null;
                return ("sell", null, opName, opRef is not null ? $"卖出 {opRef}" : "卖出干员");
            }
            case "field":
            {
                int uid = GetActionUid(item);
                string? opName = uidToOperatorName.GetValueOrDefault(uid);
                string? opRef = opName is not null ? FormatOperatorRef(uid, opName, uidToOperatorName, uidToCell, request) : null;
                return ("field", null, opName, opRef is not null ? $"上场 {opRef}" : "上场干员");
            }
            case "bench":
            {
                int uid = GetActionUid(item);
                string? opName = uidToOperatorName.GetValueOrDefault(uid);
                string? opRef = opName is not null ? FormatOperatorRef(uid, opName, uidToOperatorName, uidToCell, request) : null;
                return ("bench", null, opName, opRef is not null ? $"下场 {opRef}" : "下场干员");
            }
            case "end":
                return ("end", null, null, "结束回合");
            case "equip":
            {
                var (itemUid, targetUid) = GetActionEquipUids(item);
                string? itemName = uidToBagName.GetValueOrDefault(itemUid);
                string? opName = uidToOperatorName.GetValueOrDefault(targetUid);
                string? opRef = opName is not null ? FormatOperatorRef(targetUid, opName, uidToOperatorName, uidToCell, request) : null;
                string label = (itemName, opRef) switch
                {
                    (not null, not null) => $"装备 {itemName} → {opRef}",
                    (not null, null) => $"装备 {itemName}",
                    (null, not null) => $"给 {opRef} 装备道具",
                    _ => "装备道具"
                };
                return ("equip", null, opName, label);
            }
            case "link":
            {
                var (sourceUid, targetUid) = GetActionLinkUids(item);
                string? srcName = uidToOperatorName.GetValueOrDefault(sourceUid);
                string? dstName = uidToOperatorName.GetValueOrDefault(targetUid);
                string? srcRef = srcName is not null ? FormatOperatorRef(sourceUid, srcName, uidToOperatorName, uidToCell, request) : null;
                string? dstRef = dstName is not null ? FormatOperatorRef(targetUid, dstName, uidToOperatorName, uidToCell, request) : null;
                string label = (srcRef, dstRef) switch
                {
                    (not null, not null) => $"摆位关联 {srcRef} → {dstRef}",
                    (not null, null) => $"摆位关联 {srcRef}",
                    _ => "摆位关联"
                };
                return ("link", null, dstName ?? srcName, label);
            }
            case "offer":
            {
                int alphaIdx = GetActionIdx(item);
                int? physicalSlot = alphaIdxToPhysicalSlot.TryGetValue(alphaIdx, out int ps) ? ps : null;
                string? cardName = shopIdxToCardName.GetValueOrDefault(alphaIdx);
                string label = physicalSlot.HasValue
                    ? $"免费选第 {physicalSlot.Value + 1} 格{(cardName is not null ? " " + cardName : "")}"
                    : $"免费选择{(cardName is not null ? " " + cardName : "奖励")}";
                return ("offer", physicalSlot, cardName, label);
            }
            default:
                return (rawKind, null, null, rawKind);
        }
    }

    internal static (ShopAction Action, PlacementMove[]? Moves) MapAction(
        JsonElement item,
        AlphaArkRankBuildResult built,
        IReadOnlyDictionary<string, string>? operatorNameToCharId,
        AlphaArkProcess process,
        bool enrichLayout,
        AlphaArkLayoutCache? layoutCache = null,
        string variant = "") =>
        MapAction(item, built, operatorNameToCharId, process, enrichLayout, layoutCache, variant,
            isStale: null, budget: null, out _, out _);

    internal static (ShopAction Action, PlacementMove[]? Moves) MapAction(
        JsonElement item,
        AlphaArkRankBuildResult built,
        IReadOnlyDictionary<string, string>? operatorNameToCharId,
        AlphaArkProcess process,
        bool enrichLayout,
        AlphaArkLayoutCache? layoutCache,
        string variant,
        Func<bool>? isStale,
        Stopwatch? budget,
        out bool engineFaulted,
        out bool fullLayoutAttempted)
    {
        engineFaulted = false;
        fullLayoutAttempted = false;
        var (kind, physicalSlot, targetName, label) = DescribeAction(
            item,
            built.AlphaIdxToPhysicalSlot,
            built.ShopIdxToCardName,
            built.UidToOperatorName,
            built.UidToBagName,
            built.UidToCell,
            built.Request);

        switch (kind)
        {
            case "buy":
            case "offer":
            {
                string? targetId = targetName is not null && operatorNameToCharId is not null && operatorNameToCharId.TryGetValue(targetName, out var charId)
                    ? charId
                    : targetName;
                return (new(kind, physicalSlot, targetId, label), null);
            }
            case "field":
            {
                int uid = GetActionUid(item);
                FieldCell? targetCell = built.UidToCell.TryGetValue(uid, out var fc) ? fc : null;
                PlacementMove[]? moves = null;
                if (enrichLayout && built.Map.Length > 0 && uid >= 0)
                {
                    var layoutMoves = ResolveLayoutMoves(built.Request!, built, req => process.Call(req), variant, uid, layoutCache,
                        isStale, budget, out engineFaulted);
                    if (layoutMoves is { Length: > 0 })
                    {
                        var target = layoutMoves.FirstOrDefault(m => targetCell is not null && m.From == targetCell) ?? layoutMoves[0];
                        label = FormatFieldLabel(label, target);
                        moves = [target, .. layoutMoves.Where(m => m != target)];
                    }
                }
                return (new("field", null, targetName, label, TargetCell: targetCell), moves);
            }
            case "bench":
            {
                int uid = GetActionUid(item);
                FieldCell? targetCell = built.UidToCell.TryGetValue(uid, out var fromCell) ? fromCell : null;
                PlacementMove[]? moves = null;
                if (enrichLayout && targetName is not null && targetCell is not null)
                {
                    int freeCol = Enumerable.Range(1, BenchSlots).FirstOrDefault(c => !built.OccupiedBenchCols.Contains(c));
                    if (freeCol > 0)
                        moves = [new PlacementMove(targetName, targetCell, new("bench", freeCol, 0), null)];
                }
                return (new("bench", null, targetName, label, TargetCell: targetCell), moves);
            }
            case "sell":
            {
                int uid = GetActionUid(item);
                FieldCell? targetCell = built.UidToCell.TryGetValue(uid, out var fc) ? fc : null;
                return (new("sell", null, targetName, label, TargetCell: targetCell), null);
            }
            case "equip":
            {
                var (itemUid, targetUid) = GetActionEquipUids(item);
                int? bagSlot = itemUid >= BagUidBase && itemUid < BagUidBase + BagSlots ? itemUid - BagUidBase : null;
                string? itemName = built.UidToBagName.GetValueOrDefault(itemUid);
                FieldCell? targetCell = built.UidToCell.TryGetValue(targetUid, out var fc) ? fc : null;
                return (new("equip", null, targetName, label, TargetCell: targetCell, BagSlot: bagSlot, ItemName: itemName), null);
            }
            case "end":
            {
                PlacementMove[]? moves = null;
                if (enrichLayout && built.Map.Length > 0 && built.BoardCount > 0)
                {
                    fullLayoutAttempted = true;
                    var layoutMoves = ResolveLayoutMoves(built.Request!, built, req => process.Call(req), variant,
                        fieldUid: null, layoutCache, isStale, budget, out engineFaulted);
                    if (layoutMoves is { Length: > 0 })
                        moves = layoutMoves;
                }
                return (new("end", null, null, label), moves);
            }
            default:
                return (new(kind, physicalSlot, targetName, label), null);
        }
    }
}

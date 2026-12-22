using System.Diagnostics;
using System.Text.Json;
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
        return $"{baseLabel}（朝{dirLabel} · {(char)('A' + target.To.Row)}{target.To.Col + DisplayColOffset}）";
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

    internal static (string Kind, int? PhysicalSlot, string? TargetName, string Label) DescribeAction(
        JsonElement item,
        IReadOnlyDictionary<int, int> alphaIdxToPhysicalSlot,
        IReadOnlyDictionary<int, string> shopIdxToCardName,
        IReadOnlyDictionary<int, string> uidToOperatorName,
        IReadOnlyDictionary<int, string> uidToBagName)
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
                return ("sell", null, opName, opName is not null ? $"卖出 {opName}" : "卖出干员");
            }
            case "field":
            {
                int uid = GetActionUid(item);
                string? opName = uidToOperatorName.GetValueOrDefault(uid);
                return ("field", null, opName, opName is not null ? $"上场 {opName}" : "上场干员");
            }
            case "bench":
            {
                int uid = GetActionUid(item);
                string? opName = uidToOperatorName.GetValueOrDefault(uid);
                return ("bench", null, opName, opName is not null ? $"下场 {opName}" : "下场干员");
            }
            case "end":
                return ("end", null, null, "结束回合");
            case "equip":
            {
                var (itemUid, targetUid) = GetActionEquipUids(item);
                string? itemName = uidToBagName.GetValueOrDefault(itemUid);
                string? opName = uidToOperatorName.GetValueOrDefault(targetUid);
                string label = (itemName, opName) switch
                {
                    (not null, not null) => $"装备 {itemName} → {opName}",
                    (not null, null) => $"装备 {itemName}",
                    (null, not null) => $"给 {opName} 装备道具",
                    _ => "装备道具"
                };
                return ("equip", null, opName, label);
            }
            case "link":
                return ("link", null, null, "建立连携");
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
            built.UidToBagName);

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
                PlacementMove[]? moves = null;
                if (enrichLayout && built.Map.Length > 0 && uid >= 0)
                {
                    var layoutMoves = ResolveLayoutMoves(built.Request!, built, req => process.Call(req), variant, uid, layoutCache,
                        isStale, budget, out engineFaulted);
                    if (layoutMoves is { Length: > 0 })
                    {
                        var target = layoutMoves.FirstOrDefault(m => built.UidToCell.TryGetValue(uid, out var fc) && m.From == fc) ?? layoutMoves[0];
                        label = FormatFieldLabel(label, target);
                        moves = [target, .. layoutMoves.Where(m => m != target)];
                    }
                }
                return (new("field", null, targetName, label), moves);
            }
            case "bench":
            {
                int uid = GetActionUid(item);
                PlacementMove[]? moves = null;
                if (enrichLayout && targetName is not null && built.UidToCell.TryGetValue(uid, out var fromCell))
                {
                    int freeCol = Enumerable.Range(1, BenchSlots).FirstOrDefault(c => !built.OccupiedBenchCols.Contains(c));
                    if (freeCol > 0)
                        moves = [new PlacementMove(targetName, fromCell, new("bench", freeCol, 0), null)];
                }
                return (new("bench", null, targetName, label), moves);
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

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

    internal static (ShopAction Action, PlacementMove[]? Moves) MapAction(
        JsonElement item,
        AlphaArkRankBuildResult built,
        IReadOnlyDictionary<string, string>? operatorNameToCharId,
        AlphaArkProcess process,
        bool enrichLayout,
        AlphaArkLayoutCache? layoutCache = null,
        string variant = "")
    {
        string rawKind = GetActionKind(item);
        switch (rawKind)
        {
            case "buy":
            {
                int alphaIdx = GetActionIdx(item);
                int? physicalSlot = built.AlphaIdxToPhysicalSlot.TryGetValue(alphaIdx, out int ps) ? ps : null;
                string? cardName = built.ShopIdxToCardName.GetValueOrDefault(alphaIdx);
                string? targetId = cardName is not null && operatorNameToCharId is not null && operatorNameToCharId.TryGetValue(cardName, out var charId)
                    ? charId
                    : cardName;
                string label = physicalSlot.HasValue
                    ? $"买第 {physicalSlot.Value + 1} 格{(cardName is not null ? " " + cardName : "")}"
                    : $"买{(cardName is not null ? " " + cardName : "商店卡")}";
                return (new("buy", physicalSlot, targetId, label), null);
            }
            case "refresh":
                return (new("refresh", null, null, "刷新商店"), null);
            case "level":
                return (new("upgrade", null, null, "升级调度中心"), null);
            case "freeze":
                return (new("freeze", null, null, "冻结商店"), null);
            case "sell":
            {
                int uid = GetActionUid(item);
                string? opName = built.UidToOperatorName.GetValueOrDefault(uid);
                return (new("sell", null, opName, opName is not null ? $"卖出 {opName}" : "卖出干员"), null);
            }
            case "field":
            {
                int uid = GetActionUid(item);
                string? opName = built.UidToOperatorName.GetValueOrDefault(uid);
                string label = opName is not null ? $"上场 {opName}" : "上场干员";
                PlacementMove[]? moves = null;
                if (enrichLayout && built.Map.Length > 0 && uid >= 0)
                {
                    var layoutMoves = ResolveLayoutMoves(built.Request!, built, req => process.Call(req), variant, uid, layoutCache);
                    if (layoutMoves is { Length: > 0 })
                    {
                        var target = layoutMoves.FirstOrDefault(m => built.UidToCell.TryGetValue(uid, out var fc) && m.From == fc) ?? layoutMoves[0];
                        label = FormatFieldLabel(label, target);
                        moves = [target, .. layoutMoves.Where(m => m != target)];
                    }
                }
                return (new("field", null, opName, label), moves);
            }
            case "bench":
            {
                int uid = GetActionUid(item);
                string? opName = built.UidToOperatorName.GetValueOrDefault(uid);
                PlacementMove[]? moves = null;
                if (enrichLayout && opName is not null && built.UidToCell.TryGetValue(uid, out var fromCell))
                {
                    int freeCol = Enumerable.Range(1, BenchSlots).FirstOrDefault(c => !built.OccupiedBenchCols.Contains(c));
                    if (freeCol > 0)
                        moves = [new PlacementMove(opName, fromCell, new("bench", freeCol, 0), null)];
                }
                return (new("bench", null, opName, opName is not null ? $"下场 {opName}" : "下场干员"), moves);
            }
            case "end":
            {
                PlacementMove[]? moves = null;
                if (enrichLayout && built.Map.Length > 0 && built.BoardCount > 0)
                {
                    var layoutMoves = ResolveLayoutMoves(built.Request!, built, req => process.Call(req), variant, fieldUid: null, layoutCache);
                    if (layoutMoves is { Length: > 0 })
                        moves = layoutMoves;
                }
                return (new("end", null, null, "结束回合"), moves);
            }
            case "equip":
            {
                int itemUid = item.TryGetProperty("item", out var iEl) && iEl.ValueKind == JsonValueKind.Number ? iEl.GetInt32() : -1;
                int targetUid = item.TryGetProperty("target", out var tEl) && tEl.ValueKind == JsonValueKind.Number ? tEl.GetInt32() : -1;
                string? itemName = built.UidToBagName.GetValueOrDefault(itemUid);
                string? opName = built.UidToOperatorName.GetValueOrDefault(targetUid);
                string label = (itemName, opName) switch
                {
                    (not null, not null) => $"装备 {itemName} → {opName}",
                    (not null, null) => $"装备 {itemName}",
                    (null, not null) => $"给 {opName} 装备道具",
                    _ => "装备道具"
                };
                return (new("equip", null, opName, label), null);
            }
            case "link":
                return (new("link", null, null, "建立连携"), null);
            case "offer":
            {
                int alphaIdx = GetActionIdx(item);
                int? physicalSlot = built.AlphaIdxToPhysicalSlot.TryGetValue(alphaIdx, out int ps) ? ps : null;
                string? cardName = built.ShopIdxToCardName.GetValueOrDefault(alphaIdx);
                string? targetId = cardName is not null && operatorNameToCharId is not null && operatorNameToCharId.TryGetValue(cardName, out var charId)
                    ? charId
                    : cardName;
                string label = physicalSlot.HasValue
                    ? $"免费选第 {physicalSlot.Value + 1} 格{(cardName is not null ? " " + cardName : "")}"
                    : $"免费选择{(cardName is not null ? " " + cardName : "奖励")}";
                return (new("offer", physicalSlot, targetId, label), null);
            }
            default:
                return (new(rawKind, null, null, rawKind), null);
        }
    }
}

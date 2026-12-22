using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ASPAssistant.Core;

namespace StrongholdAssistant.Host;

internal sealed partial class AlphaArkShopPolicy
{
    private const int MaxBuyLookaheadSteps = 3;
    private const int MaxOperatorEquipSlots = 2;
    private const int SimBoughtOperatorUidBase = 400;
    private const int SimBoughtBagUidBase = 450;

    internal static ShopAdviceStep[]? BuildStopPlanSteps(
        JsonElement? stopAction,
        string? stopKind,
        AlphaArkRankBuildResult built)
    {
        if (stopKind is null or "stale")
            return null;

        if (stopAction is { } el)
        {
            if (GetActionKind(el) is "buy" or "offer" && ResolveAuthoritativeCardPrice(el, built) is null)
                return null;
            var (mappedKind, _, _, mappedLabel) = DescribeAction(
                el,
                built.AlphaIdxToPhysicalSlot,
                built.ShopIdxToCardName,
                built.UidToOperatorName,
                built.UidToBagName,
                built.UidToCell,
                built.Request);
            return [new ShopAdviceStep(mappedKind, mappedLabel)];
        }

        return stopKind switch
        {
            "end" => [new ShopAdviceStep("end", "结束回合")],
            "refresh" => [new ShopAdviceStep("refresh", "刷新商店")],
            "level" => [new ShopAdviceStep("upgrade", "升级调度中心")],
            "freeze" => [new ShopAdviceStep("freeze", "冻结商店")],
            "link" => [new ShopAdviceStep("link", "建立连携")],
            "sell" => [new ShopAdviceStep("sell", "卖出干员")],
            "equip" => [new ShopAdviceStep("equip", "装备道具")],
            _ => null
        };
    }

    private sealed class LookaheadState(
        JsonObject simReq, JsonArray simBoard, JsonArray simBench, JsonArray simBag, JsonArray simShop,
        JsonArray simFielded, JsonArray simBenched, HashSet<int> unknownBenchSet, HashSet<int> unknownBagSet,
        HashSet<int> fieldedSet, HashSet<int> benchedSet, int? deployCap,
        Dictionary<int, string> uidToName, Dictionary<int, string> bagUidToName,
        Dictionary<int, string> shopIdxToName, Dictionary<int, string> shopIdxToKind)
    {
        public readonly JsonObject SimReq = simReq;
        public readonly JsonArray SimBoard = simBoard, SimBench = simBench, SimBag = simBag, SimShop = simShop;
        public readonly JsonArray SimFielded = simFielded, SimBenched = simBenched;
        public readonly HashSet<int> UnknownBenchSet = unknownBenchSet, UnknownBagSet = unknownBagSet;
        public readonly HashSet<int> FieldedSet = fieldedSet, BenchedSet = benchedSet;
        public readonly int? DeployCap = deployCap;
        public readonly Dictionary<int, string> UidToName = uidToName, BagUidToName = bagUidToName;
        public readonly Dictionary<int, string> ShopIdxToName = shopIdxToName, ShopIdxToKind = shopIdxToKind;
        public int NextOpUid = SimBoughtOperatorUidBase, NextBagUid = SimBoughtBagUidBase;

        public static LookaheadState Create(AlphaArkRankBuildResult built)
        {
            var req = built.Request!.DeepClone().AsObject();
            JsonArray EnsureArray(string key)
            {
                if (req[key] is JsonArray existing) return existing;
                var created = new JsonArray();
                req[key] = created;
                return created;
            }
            var board = EnsureArray("board");
            var bench = EnsureArray("bench");
            var bag = EnsureArray("bag");
            var shop = EnsureArray("shop");
            var fielded = EnsureArray("fielded");
            var benched = EnsureArray("benched");

            var shopKinds = new Dictionary<int, string>();
            foreach (var node in shop)
            {
                if (node is JsonObject obj
                    && obj["idx"] is JsonValue iv && iv.TryGetValue<int>(out int idx)
                    && obj["kind"]?.GetValue<string>() is string k)
                    shopKinds[idx] = k;
            }

            int? cap = req["cap"] is JsonValue capVal && capVal.TryGetValue<int>(out int c) ? c : null;
            return new(req, board, bench, bag, shop, fielded, benched,
                ReadIntSet(req["unknown_bench"]), ReadIntSet(req["unknown_bag"]),
                ReadIntSet(fielded), ReadIntSet(benched), cap,
                new(built.UidToOperatorName), new(built.UidToBagName),
                new(built.ShopIdxToCardName), shopKinds);
        }
    }

    private sealed class BuyLookaheadTracker(
        string cardKind, string cardName, int normalCountBeforeBuy,
        bool merged, int trackedUid, string? trackedZone, int trackedBagUid)
    {
        public readonly string CardKind = cardKind, CardName = cardName;
        public readonly int NormalCountBeforeBuy = normalCountBeforeBuy, TrackedBagUid = trackedBagUid;
        public bool Merged = merged, Fielded, Sold;
        public int TrackedUid = trackedUid;
        public string? TrackedZone = trackedZone, LastBenchedName, ReplacedName, EquippedTargetName;
    }

    private static (List<ShopAdviceStep>? Steps, bool EngineFaulted) RunLookaheadLoop(
        LookaheadState ctx,
        AlphaArkRankBuildResult built,
        Func<JsonObject, JsonElement> callEngine,
        Func<bool>? isStale,
        Stopwatch? budget,
        int maxLookaheadSteps,
        string logPrefix,
        BuyLookaheadTracker? tracker)
    {
        bool engineFaulted = false;
        var planSteps = new List<ShopAdviceStep>(maxLookaheadSteps);

        for (int step = 0; step < maxLookaheadSteps; step++)
        {
            if (isStale?.Invoke() == true)
                return (null, engineFaulted);
            if (IsBudgetExceeded(budget))
                break;

            JsonElement nextRank;
            try { nextRank = callEngine(ctx.SimReq); }
            catch (Exception ex) when (ex is IOException or TimeoutException)
            {
                engineFaulted = true;
                AppLogger.Error("AlphaArk", $"{logPrefix} rank failed at step {step + 1}: {ex.Message}");
                break;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                AppLogger.Error("AlphaArk", $"{logPrefix} rank failed at step {step + 1}: {ex.Message}");
                break;
            }

            var nextRanked = SortRanked(nextRank);
            if (nextRanked.Length == 0)
                break;

            var nextTop = nextRanked[0];
            string nextRawKind = GetActionKind(nextTop);
            var (stepKind, _, _, stepLabel) = DescribeAction(
                nextTop,
                built.AlphaIdxToPhysicalSlot,
                ctx.ShopIdxToName,
                ctx.UidToName,
                ctx.BagUidToName);

            if (nextRawKind == "field")
            {
                int uid = GetActionUid(nextTop);
                if (!TryApplyFieldStep(ctx.SimReq, ctx.SimBoard, ctx.SimBench, ctx.SimFielded, ctx.FieldedSet, ctx.DeployCap, uid))
                    break;
                if (tracker is not null && uid == tracker.TrackedUid)
                {
                    tracker.Fielded = true;
                    if (tracker.LastBenchedName is not null)
                        tracker.ReplacedName = tracker.LastBenchedName;
                }
                planSteps.Add(new ShopAdviceStep(stepKind, stepLabel));
            }
            else if (nextRawKind == "bench")
            {
                int uid = GetActionUid(nextTop);
                string? benchedName = ctx.UidToName.GetValueOrDefault(uid);
                if (!TryApplyBenchStep(ctx.SimReq, ctx.SimBoard, ctx.SimBench, ctx.SimBenched, ctx.BenchedSet, ctx.UnknownBenchSet, uid))
                    break;
                if (tracker is not null)
                    tracker.LastBenchedName = benchedName;
                planSteps.Add(new ShopAdviceStep(stepKind, stepLabel));
            }
            else if (nextRawKind == "equip")
            {
                var (itemUid, targetUid) = GetActionEquipUids(nextTop);
                var equipResult = TryApplyEquipStep(ctx.SimReq, ctx.SimBag, ctx.SimBoard, ctx.SimBench, itemUid, targetUid);
                if (equipResult == EquipStepResult.SlotsFull)
                    return (null, engineFaulted);
                if (equipResult != EquipStepResult.Applied)
                    break;
                if (tracker is not null && itemUid == tracker.TrackedBagUid)
                    tracker.EquippedTargetName = ctx.UidToName.GetValueOrDefault(targetUid);
                planSteps.Add(new ShopAdviceStep(stepKind, stepLabel));
            }
            else if (nextRawKind == "buy")
            {
                int nextIdx = GetActionIdx(nextTop);
                if (nextIdx < 0
                    || !ctx.ShopIdxToKind.TryGetValue(nextIdx, out string? nextCardKind)
                    || !ctx.ShopIdxToName.TryGetValue(nextIdx, out string? nextCardName))
                    break;
                int? nextPrice = ResolveAuthoritativeCardPrice(nextTop, built);
                if (nextPrice is not int resolvedNextPrice)
                    break;
                if (!TryApplyBuyEconomyAndShop(ctx, "buy", nextIdx, resolvedNextPrice))
                    break;

                var nextAcq = TryApplyCardAcquisition(ctx, nextCardKind, nextCardName);
                if (nextAcq.DriftAborted)
                    return (null, engineFaulted);
                if (!nextAcq.Succeeded)
                    break;
                if (tracker is not null
                    && tracker.CardKind == "operator" && nextCardKind == "operator"
                    && nextAcq.Merged && string.Equals(nextCardName, tracker.CardName, StringComparison.Ordinal))
                {
                    tracker.Merged = true;
                    tracker.TrackedUid = nextAcq.TrackedUid;
                    tracker.TrackedZone = nextAcq.TrackedZone;
                }
                planSteps.Add(new ShopAdviceStep(stepKind, stepLabel));
            }
            else if (nextRawKind == "sell")
            {
                planSteps.Add(new ShopAdviceStep(stepKind, stepLabel));
                if (tracker is not null && GetActionUid(nextTop) == tracker.TrackedUid)
                    tracker.Sold = true;
                break;
            }
            else
            {
                planSteps.Add(new ShopAdviceStep(stepKind, stepLabel));
                break;
            }
        }

        return (planSteps, engineFaulted);
    }

    internal static (string? Intent, string? IntentDetail, ShopAdviceStep[]? PlanSteps) EnrichBuyIntentAndPlan(
        JsonElement topItem,
        string topKind,
        AlphaArkRankBuildResult built,
        Func<JsonObject, JsonElement> callEngine,
        Func<bool>? isStale = null,
        int maxLookaheadSteps = MaxBuyLookaheadSteps) =>
        EnrichBuyIntentAndPlan(topItem, topKind, built, callEngine, isStale, maxLookaheadSteps,
            budget: null, out _);

    internal static (string? Intent, string? IntentDetail, ShopAdviceStep[]? PlanSteps) EnrichBuyIntentAndPlan(
        JsonElement topItem,
        string topKind,
        AlphaArkRankBuildResult built,
        Func<JsonObject, JsonElement> callEngine,
        Func<bool>? isStale,
        int maxLookaheadSteps,
        Stopwatch? budget,
        out bool engineFaulted)
    {
        engineFaulted = false;
        if (topKind is not ("buy" or "offer") || built.Request is null)
            return (null, null, null);
        if (isStale?.Invoke() == true || IsBudgetExceeded(budget))
            return (null, null, null);

        int alphaIdx = GetActionIdx(topItem);
        if (alphaIdx < 0)
            return (null, null, null);

        var sourceShop = built.Request["shop"] as JsonArray;
        var sourceCard = FindShopCardByIdx(sourceShop, alphaIdx);
        string? cardKind = sourceCard?["kind"]?.GetValue<string>();
        string? cardName = sourceCard?["name"]?.GetValue<string>() ?? built.ShopIdxToCardName.GetValueOrDefault(alphaIdx);
        if (cardKind is not ("operator" or "equipment") || string.IsNullOrEmpty(cardName))
            return (null, null, null);

        if (ResolveAuthoritativeCardPrice(topItem, built) is not int resolvedPrice)
            return (null, null, null);

        var ctx = LookaheadState.Create(built);
        if (!TryApplyBuyEconomyAndShop(ctx, topKind, alphaIdx, resolvedPrice))
            return (null, null, null);

        var acquired = TryApplyCardAcquisition(ctx, cardKind, cardName);
        if (!acquired.Succeeded)
            return (null, null, null);

        var tracker = new BuyLookaheadTracker(
            cardKind, cardName, acquired.NormalCountBeforeBuy,
            acquired.Merged, acquired.TrackedUid, acquired.TrackedZone, acquired.TrackedBagUid);

        var (planSteps, faulted) = RunLookaheadLoop(
            ctx, built, callEngine, isStale, budget, maxLookaheadSteps, "Lookahead", tracker);
        engineFaulted = faulted;
        if (planSteps is null)
            return (null, null, null);

        string intent;
        string intentDetail;
        if (cardKind == "operator")
        {
            if (tracker.Merged && tracker.Fielded)
            {
                intent = "mergeField";
                intentDetail = tracker.ReplacedName is not null ? $"合精锐并上场 · 换下 {tracker.ReplacedName}" : "合精锐并上场";
            }
            else if (tracker.Merged)
            {
                intent = "merge";
                intentDetail = tracker.TrackedZone == "board" ? "场上合精锐" : "合精锐";
            }
            else if (tracker.Fielded)
            {
                intent = "field";
                intentDetail = tracker.ReplacedName is not null ? $"买后上场 · 换下 {tracker.ReplacedName}" : "买后上场";
            }
            else if (tracker.Sold)
            {
                intent = "sell";
                intentDetail = "买后卖出";
            }
            else
            {
                intent = "hold";
                intentDetail = tracker.NormalCountBeforeBuy == 1 ? "存备战区 · 凑对子" : "存备战区";
            }
        }
        else if (tracker.EquippedTargetName is not null)
        {
            intent = "equip";
            intentDetail = $"买后装给 {tracker.EquippedTargetName}";
        }
        else
        {
            intent = "hold";
            intentDetail = "存装备栏";
        }

        return (intent, intentDetail, planSteps.Count > 0 ? planSteps.ToArray() : null);
    }

    internal static ShopAdviceStep[]? EnrichSellPlan(
        JsonElement topItem,
        AlphaArkRankBuildResult built,
        AlphaArkModelMetadata metadata,
        Func<JsonObject, JsonElement> callEngine,
        Func<bool>? isStale = null,
        int maxLookaheadSteps = MaxBuyLookaheadSteps) =>
        EnrichSellPlan(topItem, built, metadata, callEngine, isStale, maxLookaheadSteps,
            budget: null, out _);

    internal static ShopAdviceStep[]? EnrichSellPlan(
        JsonElement topItem,
        AlphaArkRankBuildResult built,
        AlphaArkModelMetadata metadata,
        Func<JsonObject, JsonElement> callEngine,
        Func<bool>? isStale,
        int maxLookaheadSteps,
        Stopwatch? budget,
        out bool engineFaulted)
    {
        engineFaulted = false;
        if (GetActionKind(topItem) != "sell" || built.Request is null)
            return null;
        if (isStale?.Invoke() == true || IsBudgetExceeded(budget))
            return null;

        int sellUid = GetActionUid(topItem);
        if (sellUid < 0 || !built.UidToOperatorName.TryGetValue(sellUid, out string? opName))
            return null;

        var ctx = LookaheadState.Create(built);
        var soldPiece = FindAndRemoveByUid(ctx.SimBoard, sellUid) ?? FindAndRemoveByUid(ctx.SimBench, sellUid);
        if (soldPiece is null || HasItems(soldPiece))
            return null;

        bool? soldElite = soldPiece["elite"] is JsonValue ev && ev.TryGetValue<bool>(out bool eb) ? eb : null;
        if (metadata.ResolveSellPrice(opName, soldElite) is not int sellPrice)
            return null;

        if (ctx.SimReq["money"] is JsonValue mv && mv.TryGetValue<int>(out int curMoney))
            ctx.SimReq["money"] = curMoney + sellPrice;
        int sells = ctx.SimReq["sells"] is JsonValue sv && sv.TryGetValue<int>(out int curSells) ? curSells : 0;
        ctx.SimReq["sells"] = sells + 1;
        IncrementSteps(ctx.SimReq);

        RemoveUidFromArray(ctx.SimFielded, ctx.FieldedSet, sellUid);
        RemoveUidFromArray(ctx.SimBenched, ctx.BenchedSet, sellUid);
        ctx.UidToName.Remove(sellUid);

        var (planSteps, faulted) = RunLookaheadLoop(
            ctx, built, callEngine, isStale, budget, maxLookaheadSteps, "Sell lookahead", tracker: null);
        engineFaulted = faulted;
        return planSteps is { Count: > 0 } ? planSteps.ToArray() : null;
    }

    private enum EquipStepResult
    {
        Applied,
        Failed,
        SlotsFull
    }

    private readonly record struct CardAcquisitionResult(
        bool Succeeded,
        bool DriftAborted,
        int NormalCountBeforeBuy,
        bool Merged,
        int TrackedUid,
        string? TrackedZone,
        int TrackedBagUid);

    private static bool HasItems(JsonObject unit) =>
        unit["items"] is JsonArray items && items.Count > 0;

    private static JsonObject? FindShopCardByIdx(JsonArray? shop, int idx)
    {
        if (shop is null) return null;
        foreach (var node in shop)
        {
            if (node is JsonObject obj && obj["idx"] is JsonValue iv && iv.TryGetValue<int>(out int cur) && cur == idx)
                return obj;
        }
        return null;
    }

    internal static int? ResolveAuthoritativeCardPrice(JsonElement action, AlphaArkRankBuildResult built)
    {
        if (!action.TryGetProperty("idx", out var index) || index.ValueKind != JsonValueKind.Number
            || !index.TryGetInt32(out int slot) || !built.ShopIdxToCardName.ContainsKey(slot)
            || !built.AlphaIdxToPhysicalSlot.ContainsKey(slot))
            return null;

        string kind = GetActionKind(action);
        if (built.Request?["promo"]?.GetValue<bool>() == true)
            return kind == "offer" ? 0 : null;
        if (kind != "buy" || !action.TryGetProperty("price", out var price) || price.ValueKind != JsonValueKind.Number
            || !price.TryGetInt32(out int modelPrice) || modelPrice < 0)
            return null;
        if (built.ObservedPrices.TryGetValue(slot, out int observed) && observed != modelPrice)
            return null;
        return modelPrice;
    }

    private static bool TryApplyBuyEconomyAndShop(
        LookaheadState ctx, string actionKind, int alphaIdx, int price)
    {
        if (ctx.SimReq["money"] is JsonValue mv && mv.TryGetValue<int>(out int money))
        {
            if (money < price)
                return false;
            ctx.SimReq["money"] = money - price;
        }

        IncrementSteps(ctx.SimReq);
        if (actionKind == "buy")
        {
            int buys = ctx.SimReq["buys"] is JsonValue bv && bv.TryGetValue<int>(out int curBuys) ? curBuys : 0;
            ctx.SimReq["buys"] = buys + 1;
            for (int i = ctx.SimShop.Count - 1; i >= 0; i--)
            {
                if (ctx.SimShop[i] is JsonObject obj && obj["idx"] is JsonValue iv && iv.TryGetValue<int>(out int curIdx) && curIdx == alphaIdx)
                {
                    ctx.SimShop.RemoveAt(i);
                    break;
                }
            }
            ctx.ShopIdxToName.Remove(alphaIdx);
            ctx.ShopIdxToKind.Remove(alphaIdx);
        }
        else
        {
            ctx.SimReq["promo"] = false;
            ctx.SimShop.Clear();
            ctx.SimReq.Remove("width");
            ctx.ShopIdxToName.Clear();
            ctx.ShopIdxToKind.Clear();
        }
        return true;
    }

    private static CardAcquisitionResult TryApplyCardAcquisition(
        LookaheadState ctx,
        string cardKind,
        string cardName)
    {
        if (cardKind == "operator")
        {
            var boardNormals = FindNormalCopies(ctx.SimBoard, cardName);
            var benchNormals = FindNormalCopies(ctx.SimBench, cardName);
            int normalCount = boardNormals.Count + benchNormals.Count;

            if (normalCount >= 2)
            {
                // Prefer upgrading a board copy (preserving cell & items) and removing a bench copy.
                JsonObject upgradeTarget;
                string trackedZone;
                JsonObject consumeTarget;
                bool consumeFromBench;

                if (boardNormals.Count > 0)
                {
                    upgradeTarget = boardNormals[0];
                    trackedZone = "board";
                    if (benchNormals.Count > 0)
                    {
                        consumeTarget = benchNormals[0];
                        consumeFromBench = true;
                    }
                    else
                    {
                        consumeTarget = boardNormals[1];
                        consumeFromBench = false;
                    }
                }
                else
                {
                    upgradeTarget = benchNormals[0];
                    trackedZone = "bench";
                    consumeTarget = benchNormals[1];
                    consumeFromBench = true;
                }

                // Abort rather than silently dropping equipment carried by the consumed copy.
                if (HasItems(consumeTarget))
                    return new(false, true, normalCount, false, -1, null, -1);

                upgradeTarget["elite"] = true;
                int trackedUid = upgradeTarget["uid"] is JsonValue tuv && tuv.TryGetValue<int>(out int tUid) ? tUid : -1;
                int consumedUid = consumeTarget["uid"] is JsonValue cuv && cuv.TryGetValue<int>(out int cUid) ? cUid : -1;
                if (consumeFromBench)
                    ctx.SimBench.Remove(consumeTarget);
                else
                    ctx.SimBoard.Remove(consumeTarget);

                if (consumedUid >= 0)
                {
                    RemoveUidFromArray(ctx.SimFielded, ctx.FieldedSet, consumedUid);
                    RemoveUidFromArray(ctx.SimBenched, ctx.BenchedSet, consumedUid);
                }

                return new(true, false, normalCount, true, trackedUid, trackedZone, -1);
            }

            int freeSlot = FindFirstFreeSlot(ctx.SimBench, BenchSlots, ctx.UnknownBenchSet);
            if (freeSlot < 0)
                return new(false, false, normalCount, false, -1, null, -1);

            int newUid = ctx.NextOpUid++;
            ctx.SimBench.Add(new JsonObject
            {
                ["name"] = cardName,
                ["uid"] = newUid,
                ["items"] = new JsonArray(),
                ["slot"] = freeSlot,
                ["elite"] = false
            });
            ctx.UidToName[newUid] = cardName;
            return new(true, false, normalCount, false, newUid, "bench", -1);
        }

        int freeBagSlot = FindFirstFreeSlot(ctx.SimBag, BagSlots, ctx.UnknownBagSet);
        if (freeBagSlot < 0)
            return new(false, false, 0, false, -1, null, -1);

        int newBagUid = ctx.NextBagUid++;
        ctx.SimBag.Add(new JsonObject
        {
            ["uid"] = newBagUid,
            ["name"] = cardName,
            ["slot"] = freeBagSlot
        });
        ctx.BagUidToName[newBagUid] = cardName;
        return new(true, false, 0, false, -1, null, newBagUid);
    }

    private static List<JsonObject> FindNormalCopies(JsonArray zone, string cardName)
    {
        var copies = new List<JsonObject>();
        foreach (var node in zone)
        {
            if (node is not JsonObject obj)
                continue;
            if (!string.Equals(obj["name"]?.GetValue<string>(), cardName, StringComparison.Ordinal))
                continue;
            bool isElite = obj["elite"] is JsonValue ev && ev.TryGetValue<bool>(out bool eb) && eb;
            if (!isElite)
                copies.Add(obj);
        }
        return copies;
    }

    private static void RemoveUidFromArray(JsonArray arr, HashSet<int> set, int uid)
    {
        set.Remove(uid);
        for (int i = arr.Count - 1; i >= 0; i--)
        {
            if (arr[i] is JsonValue v && v.TryGetValue<int>(out int cur) && cur == uid)
                arr.RemoveAt(i);
        }
    }

    private static EquipStepResult TryApplyEquipStep(
        JsonObject simReq, JsonArray simBag, JsonArray simBoard, JsonArray simBench, int itemUid, int targetUid)
    {
        if (itemUid < 0 || targetUid < 0)
            return EquipStepResult.Failed;

        var target = FindByUid(simBoard, targetUid) ?? FindByUid(simBench, targetUid);
        if (target is null)
            return EquipStepResult.Failed;

        var items = target["items"] as JsonArray ?? new JsonArray();
        if (items.Count >= MaxOperatorEquipSlots)
            return EquipStepResult.SlotsFull;

        var bagItem = FindAndRemoveByUid(simBag, itemUid);
        if (bagItem is null || bagItem["name"]?.GetValue<string>() is not string itemName)
            return EquipStepResult.Failed;

        target["items"] = items;
        var equipped = new JsonObject { ["name"] = itemName };
        if (bagItem["elite"] is JsonValue ev && ev.TryGetValue<bool>(out bool isElite))
            equipped["elite"] = isElite;
        items.Add(equipped);
        IncrementSteps(simReq);
        return EquipStepResult.Applied;
    }

    private static JsonObject? FindByUid(JsonArray array, int uid)
    {
        foreach (var node in array)
        {
            if (node is JsonObject obj && obj["uid"] is JsonValue uv && uv.TryGetValue<int>(out int cur) && cur == uid)
                return obj;
        }
        return null;
    }
}

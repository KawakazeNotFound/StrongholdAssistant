using System.Text.Json;
using System.Text.Json.Nodes;
using ASPAssistant.Core;

namespace StrongholdAssistant.Host;

internal sealed partial class AlphaArkShopPolicy
{
    private const int BagSlots = 5;
    private const int MaxBuyLookaheadSteps = 3;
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
            var (mappedKind, _, _, mappedLabel) = DescribeAction(
                el,
                built.AlphaIdxToPhysicalSlot,
                built.ShopIdxToCardName,
                built.UidToOperatorName,
                built.UidToBagName);
            return [new ShopAdviceStep(mappedKind, mappedLabel)];
        }

        return stopKind switch
        {
            "end" => [new ShopAdviceStep("end", "结束回合")],
            "refresh" => [new ShopAdviceStep("refresh", "刷新商店")],
            "level" => [new ShopAdviceStep("upgrade", "升级调度中心")],
            "freeze" => [new ShopAdviceStep("freeze", "冻结商店")],
            "link" => [new ShopAdviceStep("link", "建立连携")],
            "buy" => [new ShopAdviceStep("buy", "购买商店卡")],
            "offer" => [new ShopAdviceStep("offer", "免费选择")],
            "sell" => [new ShopAdviceStep("sell", "卖出干员")],
            "equip" => [new ShopAdviceStep("equip", "装备道具")],
            _ => null
        };
    }

    internal static (string? Intent, string? IntentDetail, ShopAdviceStep[]? PlanSteps) EnrichBuyIntentAndPlan(
        JsonElement topItem,
        string topKind,
        AlphaArkRankBuildResult built,
        Func<JsonObject, JsonElement> callEngine,
        Func<bool>? isStale = null,
        int maxLookaheadSteps = MaxBuyLookaheadSteps)
    {
        if (topKind is not ("buy" or "offer") || built.Request is null)
            return (null, null, null);
        if (isStale?.Invoke() == true)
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

        int? price = ResolveAuthoritativeCardPrice(topKind, topItem, sourceCard);
        if (price is not int resolvedPrice)
            return (null, null, null);

        var simReq = built.Request.DeepClone().AsObject();
        var simBoard = simReq["board"]?.AsArray() ?? new JsonArray();
        var simBench = simReq["bench"]?.AsArray() ?? new JsonArray();
        var simBag = simReq["bag"]?.AsArray() ?? new JsonArray();
        var simShop = simReq["shop"]?.AsArray() ?? new JsonArray();
        var simFielded = simReq["fielded"]?.AsArray() ?? new JsonArray();
        var simBenched = simReq["benched"]?.AsArray() ?? new JsonArray();
        simReq["board"] = simBoard;
        simReq["bench"] = simBench;
        simReq["bag"] = simBag;
        simReq["shop"] = simShop;
        simReq["fielded"] = simFielded;
        simReq["benched"] = simBenched;

        var unknownBenchSet = ReadIntSet(simReq["unknown_bench"]);
        var unknownBagSet = ReadIntSet(simReq["unknown_bag"]);
        var fieldedSet = ReadIntSet(simFielded);
        var benchedSet = ReadIntSet(simBenched);
        int? deployCap = simReq["cap"] is JsonValue capVal && capVal.TryGetValue<int>(out int parsedCap)
            ? parsedCap
            : null;

        var simUidToName = new Dictionary<int, string>(built.UidToOperatorName);
        var simBagUidToName = new Dictionary<int, string>(built.UidToBagName);
        var simShopIdxToName = new Dictionary<int, string>(built.ShopIdxToCardName);
        var simShopIdxToKind = new Dictionary<int, string>();
        var simShopIdxToPrice = new Dictionary<int, int>();
        foreach (var node in simShop)
        {
            if (node is not JsonObject obj
                || obj["idx"] is not JsonValue iv || !iv.TryGetValue<int>(out int idx))
                continue;
            if (obj["kind"]?.GetValue<string>() is string k)
                simShopIdxToKind[idx] = k;
            if (obj["price"] is JsonValue pv && pv.TryGetValue<int>(out int p) && p >= 0)
                simShopIdxToPrice[idx] = p;
        }

        ApplyBuyEconomyAndShop(
            simReq, simShop, simShopIdxToName, simShopIdxToKind, simShopIdxToPrice,
            topKind, alphaIdx, resolvedPrice);

        int nextOpUid = SimBoughtOperatorUidBase;
        int nextBagUid = SimBoughtBagUidBase;

        var acquired = TryApplyCardAcquisition(
            cardKind, cardName,
            simBoard, simBench, simBag,
            simFielded, simBenched, fieldedSet, benchedSet,
            unknownBenchSet, unknownBagSet,
            simUidToName, simBagUidToName,
            ref nextOpUid, ref nextBagUid);
        if (!acquired.Succeeded)
            return (null, null, null);

        int normalCountBeforeBuy = acquired.NormalCountBeforeBuy;
        bool merged = acquired.Merged;
        int trackedUid = acquired.TrackedUid;
        string? trackedZone = acquired.TrackedZone;
        int trackedBagUid = acquired.TrackedBagUid;

        bool fielded = false;
        bool sold = false;
        string? lastBenchedName = null;
        string? replacedName = null;
        string? equippedTargetName = null;
        var planSteps = new List<ShopAdviceStep>(maxLookaheadSteps);

        for (int step = 0; step < maxLookaheadSteps; step++)
        {
            if (isStale?.Invoke() == true)
                return (null, null, null);

            JsonElement nextRank;
            try { nextRank = callEngine(simReq); }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or TimeoutException)
            {
                AppLogger.Error("AlphaArk", $"Lookahead rank failed at step {step + 1}: {ex.Message}");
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
                simShopIdxToName,
                simUidToName,
                simBagUidToName);
            planSteps.Add(new ShopAdviceStep(stepKind, stepLabel));

            if (nextRawKind == "field")
            {
                int uid = GetActionUid(nextTop);
                if (uid == trackedUid)
                {
                    fielded = true;
                    if (lastBenchedName is not null)
                        replacedName = lastBenchedName;
                }
                if (!TryApplyFieldStep(simReq, simBoard, simBench, simFielded, fieldedSet, deployCap, uid))
                    break;
            }
            else if (nextRawKind == "bench")
            {
                int uid = GetActionUid(nextTop);
                lastBenchedName = simUidToName.GetValueOrDefault(uid);
                if (!TryApplyBenchStep(simReq, simBoard, simBench, simBenched, benchedSet, unknownBenchSet, uid))
                    break;
            }
            else if (nextRawKind == "equip")
            {
                int itemUid = nextTop.TryGetProperty("item", out var iEl) && iEl.ValueKind == JsonValueKind.Number ? iEl.GetInt32() : -1;
                int targetUid = nextTop.TryGetProperty("target", out var tEl) && tEl.ValueKind == JsonValueKind.Number ? tEl.GetInt32() : -1;
                if (itemUid == trackedBagUid)
                    equippedTargetName = simUidToName.GetValueOrDefault(targetUid);
                if (!TryApplyEquipStep(simReq, simBag, simBoard, simBench, itemUid, targetUid))
                    break;
            }
            else if (nextRawKind == "buy")
            {
                int nextIdx = GetActionIdx(nextTop);
                if (nextIdx < 0
                    || !simShopIdxToKind.TryGetValue(nextIdx, out string? nextCardKind)
                    || !simShopIdxToName.TryGetValue(nextIdx, out string? nextCardName))
                    break;
                var nextCardObj = FindShopCardByIdx(simShop, nextIdx);
                int? nextPrice = ResolveAuthoritativeCardPrice("buy", nextTop, nextCardObj);
                if (nextPrice is not int resolvedNextPrice)
                    break;

                ApplyBuyEconomyAndShop(
                    simReq, simShop, simShopIdxToName, simShopIdxToKind, simShopIdxToPrice,
                    "buy", nextIdx, resolvedNextPrice);

                var nextAcq = TryApplyCardAcquisition(
                    nextCardKind, nextCardName,
                    simBoard, simBench, simBag,
                    simFielded, simBenched, fieldedSet, benchedSet,
                    unknownBenchSet, unknownBagSet,
                    simUidToName, simBagUidToName,
                    ref nextOpUid, ref nextBagUid);
                if (!nextAcq.Succeeded)
                    break;
                if (cardKind == "operator" && nextCardKind == "operator"
                    && nextAcq.Merged && string.Equals(nextCardName, cardName, StringComparison.Ordinal))
                {
                    merged = true;
                    trackedUid = nextAcq.TrackedUid;
                    trackedZone = nextAcq.TrackedZone;
                }
            }
            else if (nextRawKind == "sell")
            {
                if (GetActionUid(nextTop) == trackedUid)
                    sold = true;
                break;
            }
            else
            {
                break;
            }
        }

        string intent;
        string intentDetail;
        if (cardKind == "operator")
        {
            if (merged && fielded)
            {
                intent = "mergeField";
                intentDetail = replacedName is not null ? $"合精锐并上场 · 换下 {replacedName}" : "合精锐并上场";
            }
            else if (merged)
            {
                intent = "merge";
                intentDetail = trackedZone == "board" ? "场上合精锐" : "合精锐";
            }
            else if (fielded)
            {
                intent = "field";
                intentDetail = replacedName is not null ? $"买后上场 · 换下 {replacedName}" : "买后上场";
            }
            else if (sold)
            {
                intent = "sell";
                intentDetail = "买后卖出";
            }
            else
            {
                intent = "hold";
                intentDetail = normalCountBeforeBuy == 1 ? "存备战区 · 凑对子" : "存备战区";
            }
        }
        else
        {
            if (equippedTargetName is not null)
            {
                intent = "equip";
                intentDetail = $"买后装给 {equippedTargetName}";
            }
            else
            {
                intent = "hold";
                intentDetail = "存装备栏";
            }
        }

        return (intent, intentDetail, planSteps.Count > 0 ? planSteps.ToArray() : null);
    }

    internal static ShopAdviceStep[]? EnrichSellPlan(
        JsonElement topItem,
        AlphaArkRankBuildResult built,
        AlphaArkModelMetadata metadata,
        Func<JsonObject, JsonElement> callEngine,
        Func<bool>? isStale = null,
        int maxLookaheadSteps = MaxBuyLookaheadSteps)
    {
        if (GetActionKind(topItem) != "sell" || built.Request is null)
            return null;
        if (isStale?.Invoke() == true)
            return null;

        int sellUid = GetActionUid(topItem);
        if (sellUid < 0 || !built.UidToOperatorName.TryGetValue(sellUid, out string? opName))
            return null;

        var simReq = built.Request.DeepClone().AsObject();
        var simBoard = simReq["board"]?.AsArray() ?? new JsonArray();
        var simBench = simReq["bench"]?.AsArray() ?? new JsonArray();
        var simBag = simReq["bag"]?.AsArray() ?? new JsonArray();
        var simShop = simReq["shop"]?.AsArray() ?? new JsonArray();
        var simFielded = simReq["fielded"]?.AsArray() ?? new JsonArray();
        var simBenched = simReq["benched"]?.AsArray() ?? new JsonArray();
        simReq["board"] = simBoard;
        simReq["bench"] = simBench;
        simReq["bag"] = simBag;
        simReq["shop"] = simShop;
        simReq["fielded"] = simFielded;
        simReq["benched"] = simBenched;

        var soldPiece = FindAndRemoveByUid(simBoard, sellUid) ?? FindAndRemoveByUid(simBench, sellUid);
        if (soldPiece is null)
            return null;

        bool? soldElite = soldPiece["elite"] is JsonValue ev && ev.TryGetValue<bool>(out bool eb) ? eb : null;
        if (metadata.ResolveSellPrice(opName, soldElite) is not int sellPrice)
            return null;

        if (simReq["money"] is JsonValue mv && mv.TryGetValue<int>(out int curMoney))
            simReq["money"] = curMoney + sellPrice;
        int sells = simReq["sells"] is JsonValue sv && sv.TryGetValue<int>(out int curSells) ? curSells : 0;
        simReq["sells"] = sells + 1;
        IncrementSteps(simReq);

        var unknownBenchSet = ReadIntSet(simReq["unknown_bench"]);
        var unknownBagSet = ReadIntSet(simReq["unknown_bag"]);
        var fieldedSet = ReadIntSet(simFielded);
        var benchedSet = ReadIntSet(simBenched);
        RemoveUidFromArray(simFielded, fieldedSet, sellUid);
        RemoveUidFromArray(simBenched, benchedSet, sellUid);

        int? deployCap = simReq["cap"] is JsonValue capVal && capVal.TryGetValue<int>(out int parsedCap)
            ? parsedCap
            : null;

        var simUidToName = new Dictionary<int, string>(built.UidToOperatorName);
        simUidToName.Remove(sellUid);
        var simBagUidToName = new Dictionary<int, string>(built.UidToBagName);
        var simShopIdxToName = new Dictionary<int, string>(built.ShopIdxToCardName);
        var simShopIdxToKind = new Dictionary<int, string>();
        var simShopIdxToPrice = new Dictionary<int, int>();
        foreach (var node in simShop)
        {
            if (node is not JsonObject obj
                || obj["idx"] is not JsonValue iv || !iv.TryGetValue<int>(out int idx))
                continue;
            if (obj["kind"]?.GetValue<string>() is string k)
                simShopIdxToKind[idx] = k;
            if (obj["price"] is JsonValue pv && pv.TryGetValue<int>(out int p) && p >= 0)
                simShopIdxToPrice[idx] = p;
        }

        int nextOpUid = SimBoughtOperatorUidBase;
        int nextBagUid = SimBoughtBagUidBase;
        var planSteps = new List<ShopAdviceStep>(maxLookaheadSteps);

        for (int step = 0; step < maxLookaheadSteps; step++)
        {
            if (isStale?.Invoke() == true)
                return null;

            JsonElement nextRank;
            try { nextRank = callEngine(simReq); }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or TimeoutException)
            {
                AppLogger.Error("AlphaArk", $"Sell lookahead rank failed at step {step + 1}: {ex.Message}");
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
                simShopIdxToName,
                simUidToName,
                simBagUidToName);
            planSteps.Add(new ShopAdviceStep(stepKind, stepLabel));

            if (nextRawKind == "field")
            {
                int uid = GetActionUid(nextTop);
                if (!TryApplyFieldStep(simReq, simBoard, simBench, simFielded, fieldedSet, deployCap, uid))
                    break;
            }
            else if (nextRawKind == "bench")
            {
                int uid = GetActionUid(nextTop);
                if (!TryApplyBenchStep(simReq, simBoard, simBench, simBenched, benchedSet, unknownBenchSet, uid))
                    break;
            }
            else if (nextRawKind == "equip")
            {
                int itemUid = nextTop.TryGetProperty("item", out var iEl) && iEl.ValueKind == JsonValueKind.Number ? iEl.GetInt32() : -1;
                int targetUid = nextTop.TryGetProperty("target", out var tEl) && tEl.ValueKind == JsonValueKind.Number ? tEl.GetInt32() : -1;
                if (!TryApplyEquipStep(simReq, simBag, simBoard, simBench, itemUid, targetUid))
                    break;
            }
            else if (nextRawKind == "buy")
            {
                int nextIdx = GetActionIdx(nextTop);
                if (nextIdx < 0
                    || !simShopIdxToKind.TryGetValue(nextIdx, out string? nextCardKind)
                    || !simShopIdxToName.TryGetValue(nextIdx, out string? nextCardName))
                    break;
                var nextCardObj = FindShopCardByIdx(simShop, nextIdx);
                int? nextPrice = ResolveAuthoritativeCardPrice("buy", nextTop, nextCardObj);
                if (nextPrice is not int resolvedNextPrice)
                    break;

                ApplyBuyEconomyAndShop(
                    simReq, simShop, simShopIdxToName, simShopIdxToKind, simShopIdxToPrice,
                    "buy", nextIdx, resolvedNextPrice);

                var nextAcq = TryApplyCardAcquisition(
                    nextCardKind, nextCardName,
                    simBoard, simBench, simBag,
                    simFielded, simBenched, fieldedSet, benchedSet,
                    unknownBenchSet, unknownBagSet,
                    simUidToName, simBagUidToName,
                    ref nextOpUid, ref nextBagUid);
                if (!nextAcq.Succeeded)
                    break;
            }
            else
            {
                break;
            }
        }

        return planSteps.Count > 0 ? planSteps.ToArray() : null;
    }

    private readonly record struct CardAcquisitionResult(
        bool Succeeded,
        int NormalCountBeforeBuy,
        bool Merged,
        int TrackedUid,
        string? TrackedZone,
        int TrackedBagUid);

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

    private static int? ResolveAuthoritativeCardPrice(string actionKind, JsonElement actionItem, JsonObject? shopCard)
    {
        if (actionKind == "offer")
            return 0;
        if (actionItem.TryGetProperty("price", out var pEl) && pEl.ValueKind == JsonValueKind.Number
            && pEl.TryGetInt32(out int actionPrice) && actionPrice >= 0)
            return actionPrice;
        if (shopCard?["price"] is JsonValue pv && pv.TryGetValue<int>(out int cardPrice) && cardPrice >= 0)
            return cardPrice;
        return null;
    }

    private static void ApplyBuyEconomyAndShop(
        JsonObject simReq,
        JsonArray simShop,
        Dictionary<int, string> simShopIdxToName,
        Dictionary<int, string> simShopIdxToKind,
        Dictionary<int, int> simShopIdxToPrice,
        string actionKind,
        int alphaIdx,
        int price)
    {
        if (simReq["money"] is JsonValue mv && mv.TryGetValue<int>(out int money))
            simReq["money"] = Math.Max(0, money - price);

        IncrementSteps(simReq);
        if (actionKind == "buy")
        {
            int buys = simReq["buys"] is JsonValue bv && bv.TryGetValue<int>(out int curBuys) ? curBuys : 0;
            simReq["buys"] = buys + 1;
            for (int i = simShop.Count - 1; i >= 0; i--)
            {
                if (simShop[i] is JsonObject obj && obj["idx"] is JsonValue iv && iv.TryGetValue<int>(out int curIdx) && curIdx == alphaIdx)
                {
                    simShop.RemoveAt(i);
                    break;
                }
            }
            simShopIdxToName.Remove(alphaIdx);
            simShopIdxToKind.Remove(alphaIdx);
            simShopIdxToPrice.Remove(alphaIdx);
        }
        else
        {
            simReq["promo"] = false;
            simShop.Clear();
            simReq.Remove("width");
            simShopIdxToName.Clear();
            simShopIdxToKind.Clear();
            simShopIdxToPrice.Clear();
        }
    }

    private static CardAcquisitionResult TryApplyCardAcquisition(
        string cardKind,
        string cardName,
        JsonArray simBoard,
        JsonArray simBench,
        JsonArray simBag,
        JsonArray simFielded,
        JsonArray simBenched,
        HashSet<int> fieldedSet,
        HashSet<int> benchedSet,
        HashSet<int> unknownBenchSet,
        HashSet<int> unknownBagSet,
        Dictionary<int, string> simUidToName,
        Dictionary<int, string> simBagUidToName,
        ref int nextOpUid,
        ref int nextBagUid)
    {
        if (cardKind == "operator")
        {
            var boardNormals = FindNormalCopies(simBoard, cardName);
            var benchNormals = FindNormalCopies(simBench, cardName);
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

                upgradeTarget["elite"] = true;
                int trackedUid = upgradeTarget["uid"] is JsonValue tuv && tuv.TryGetValue<int>(out int tUid) ? tUid : -1;
                int consumedUid = consumeTarget["uid"] is JsonValue cuv && cuv.TryGetValue<int>(out int cUid) ? cUid : -1;
                if (consumeFromBench)
                    simBench.Remove(consumeTarget);
                else
                    simBoard.Remove(consumeTarget);

                if (consumedUid >= 0)
                {
                    RemoveUidFromArray(simFielded, fieldedSet, consumedUid);
                    RemoveUidFromArray(simBenched, benchedSet, consumedUid);
                }

                return new(true, normalCount, true, trackedUid, trackedZone, -1);
            }

            int freeSlot = FindFirstFreeSlot(simBench, BenchSlots, unknownBenchSet);
            if (freeSlot < 0)
                return new(false, normalCount, false, -1, null, -1);

            int newUid = nextOpUid++;
            simBench.Add(new JsonObject
            {
                ["name"] = cardName,
                ["uid"] = newUid,
                ["items"] = new JsonArray(),
                ["slot"] = freeSlot,
                ["elite"] = false
            });
            simUidToName[newUid] = cardName;
            return new(true, normalCount, false, newUid, "bench", -1);
        }

        int freeBagSlot = FindFirstFreeSlot(simBag, BagSlots, unknownBagSet);
        if (freeBagSlot < 0)
            return new(false, 0, false, -1, null, -1);

        int newBagUid = nextBagUid++;
        simBag.Add(new JsonObject
        {
            ["uid"] = newBagUid,
            ["name"] = cardName,
            ["slot"] = freeBagSlot
        });
        simBagUidToName[newBagUid] = cardName;
        return new(true, 0, false, -1, null, newBagUid);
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

    private static bool TryApplyEquipStep(
        JsonObject simReq,
        JsonArray simBag,
        JsonArray simBoard,
        JsonArray simBench,
        int itemUid,
        int targetUid)
    {
        if (itemUid < 0 || targetUid < 0)
            return false;

        var target = FindByUid(simBoard, targetUid) ?? FindByUid(simBench, targetUid);
        if (target is null)
            return false;

        var bagItem = FindAndRemoveByUid(simBag, itemUid);
        if (bagItem is null || bagItem["name"]?.GetValue<string>() is not string itemName)
            return false;

        var items = target["items"] as JsonArray ?? new JsonArray();
        target["items"] = items;
        var equipped = new JsonObject { ["name"] = itemName };
        if (bagItem["elite"] is JsonValue ev && ev.TryGetValue<bool>(out bool isElite))
            equipped["elite"] = isElite;
        items.Add(equipped);
        IncrementSteps(simReq);
        return true;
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

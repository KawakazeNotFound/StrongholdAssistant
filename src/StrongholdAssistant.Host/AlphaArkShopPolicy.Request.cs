using System.Text.Json.Nodes;
using ASPAssistant.Core.Models;
using ASPAssistant.Core.Placement;
using ASPAssistant.Core.Services;

namespace StrongholdAssistant.Host;

internal sealed record AlphaArkRankBuildResult(
    JsonObject? Request,
    Dictionary<int, int> AlphaIdxToPhysicalSlot,
    Dictionary<int, string> UidToOperatorName,
    Dictionary<int, FieldCell> UidToCell,
    Dictionary<int, string> UidToBagName,
    Dictionary<int, string> ShopIdxToCardName,
    HashSet<int> OccupiedBenchCols,
    int BoardCount,
    string Map,
    List<string> MissingInputs,
    string? FatalReason)
{
    public Dictionary<int, int> ObservedPrices { get; init; } = [];
}

internal sealed partial class AlphaArkShopPolicy
{
    private static readonly string[] FallbackShopWidthModes = ["mode_single_20", "mode_multi_normal"];

    // Single source of truth for free refreshes:
    // 1. Explicit OCR-derived context.FreeRefreshCount (clamped >= 0).
    // 2. Otherwise infer from RefreshCost (0 => 1 free refresh, >0 => 0 free refreshes).
    // 3. Unknown when neither is available (caller records missingInput "refreshCost").
    private static int? ResolveFreeRefreshCount(ShopContext context, MatchState state) =>
        context.FreeRefreshCount is int freeCount
            ? Math.Max(0, freeCount)
            : state.RefreshCost.Value == 0
                ? 1
                : state.RefreshCost.Value is > 0
                    ? 0
                    : null;

    // Single source of truth for shop width is metadata loaded from data/config.json.
    // When modeId is unknown or absent from config.json, consult canonical fallback modes before
    // clamping physical shop length. Non-promo requests still omit "width" so alphaark_cpu derives
    // the authoritative width from its own data/config.json.
    private static int ResolveShopWidth(AlphaArkModelMetadata metadata, string? modeId, int level, int physicalSlotCount)
    {
        if (metadata.ResolveShopWidth(modeId, level) is int modeWidth)
            return modeWidth;
        foreach (string fallbackMode in FallbackShopWidthModes)
        {
            if (metadata.ResolveShopWidth(fallbackMode, level) is int fallbackWidth)
                return fallbackWidth;
        }
        return Math.Clamp(physicalSlotCount, 1, ShopSlots);
    }

    private readonly record struct BuiltZoneUnit(int Uid, string Name, bool? Elite, FieldCell Cell);

    private static JsonArray MatchMoveRecordsToUids(
        IReadOnlyList<AlphaArkUnitMoveRecord>? records,
        List<BuiltZoneUnit> zoneUnits)
    {
        var result = new JsonArray();
        if (records is null || records.Count == 0 || zoneUnits.Count == 0)
            return result;

        var recordMatched = new bool[records.Count];
        var matchedUids = new HashSet<int>();

        // Pass 1: exact LastCell + Name so moved copies never steal a stationary unit's mask.
        for (int i = 0; i < records.Count; i++)
        {
            if (records[i].LastCell is not { } cell)
                continue;
            string name = records[i].Name;
            foreach (var unit in zoneUnits)
            {
                if (!matchedUids.Contains(unit.Uid)
                    && unit.Cell == cell
                    && string.Equals(unit.Name, name, StringComparison.Ordinal))
                {
                    matchedUids.Add(unit.Uid);
                    recordMatched[i] = true;
                    result.Add(unit.Uid);
                    break;
                }
            }
        }

        // Pass 2: exact (Name, Elite).
        for (int i = 0; i < records.Count; i++)
        {
            if (recordMatched[i])
                continue;
            string name = records[i].Name;
            bool? elite = records[i].Elite;
            foreach (var unit in zoneUnits)
            {
                if (!matchedUids.Contains(unit.Uid)
                    && string.Equals(unit.Name, name, StringComparison.Ordinal)
                    && unit.Elite == elite)
                {
                    matchedUids.Add(unit.Uid);
                    recordMatched[i] = true;
                    result.Add(unit.Uid);
                    break;
                }
            }
        }

        // Pass 3: Name when the recorded transition's Elite was unknown.
        for (int i = 0; i < records.Count; i++)
        {
            if (recordMatched[i] || records[i].Elite is not null)
                continue;
            string name = records[i].Name;
            foreach (var unit in zoneUnits)
            {
                if (!matchedUids.Contains(unit.Uid)
                    && string.Equals(unit.Name, name, StringComparison.Ordinal))
                {
                    matchedUids.Add(unit.Uid);
                    recordMatched[i] = true;
                    result.Add(unit.Uid);
                    break;
                }
            }
        }

        return result;
    }

    private static bool IsEmptyOrBoughtCard(MatchCard card) =>
        card.Bought.Value == true
        || (card.Bought.Value is null && card.Card.Value is null && card.Kind.Value is null);

    private static bool IsSupportedShopCard(string? kind, string? cardName, AlphaArkCatalog catalog) =>
        cardName is not null && (
            (kind == "operator" && catalog.Operators.Contains(cardName))
            || (kind == "equipment" && catalog.Items.Contains(cardName)));

    private static AlphaArkRankBuildResult BuildSeatRequest(
        string op,
        int? explicitRound,
        bool requireEconomy,
        bool includeShop,
        MatchState state,
        ShopContext context,
        AlphaArkCatalog catalog,
        AlphaArkModelMetadata metadata,
        IReadOnlyDictionary<string, string> covenantIdToName,
        string? variant = null)
    {
        var missing = new List<string>();
        void NoteMissing(string key)
        {
            if (!missing.Contains(key, StringComparer.Ordinal)) missing.Add(key);
        }

        AlphaArkRankBuildResult Fail(string reason)
        {
            missing.Remove(reason);
            missing.Insert(0, reason);
            return new(null, [], [], [], [], [], [], 0, "", missing, reason);
        }

        if (state.ModeId.Value is null)
            NoteMissing("mode");

        int? resolvedRound = explicitRound ?? state.Round.Value;
        if (resolvedRound is not int round || round is < MinRound or > MaxRound)
            return Fail("economy");
        if (state.Level.Value is not int level || level is < MinLevel or > MaxLevel)
            return Fail("economy");
        int? moneyVal = state.Money.Value is int mv && mv >= 0 ? mv : null;
        if (requireEconomy && moneyVal is null)
            return Fail("economy");

        string rawMap = state.MapId.Value ?? "";
        string map = metadata.ValidMaps.Contains(rawMap) ? rawMap : "";
        if (map.Length == 0)
            NoteMissing("map");

        string? bossId = metadata.ResolveBossId(state.BossId.Value, round);
        if (bossId is null)
            NoteMissing("boss");

        string? rawBand = state.StrategyId.Value;
        string? band = !string.IsNullOrEmpty(rawBand) && rawBand.StartsWith("band_", StringComparison.Ordinal)
            ? rawBand
            : null;
        if (band is null)
            NoteMissing("strategy");

        int? hp = state.Hp.Value;
        if (hp is null)
            NoteMissing("hp");

        int? upgrade = level >= MaxLevel ? null : state.UpgradeCost.Value;
        if (level < MaxLevel && upgrade is null)
            NoteMissing("upgradeCost");

        int? free = ResolveFreeRefreshCount(context, state);
        if (free is null)
            NoteMissing("refreshCost");

        bool? frozen = state.Frozen.Value;
        if (frozen is null)
            NoteMissing("frozen");

        var bans = new JsonArray();
        var banSeen = new HashSet<string>(StringComparer.Ordinal);
        var layers = new JsonObject();
        if (state.Covenants.Value is null)
        {
            NoteMissing("bans");
        }
        else
        {
            foreach (var cov in state.Covenants.Value)
            {
                if (cov.Id.Value is not string cid || !covenantIdToName.TryGetValue(cid, out string? chineseName))
                    continue;
                if (cov.Incomplete.Value == true && banSeen.Add(chineseName))
                    bans.Add(chineseName);
                if (cov.Layers.Value is int layerCount and > 0)
                    layers[chineseName] = layerCount;
            }
        }

        if (state.Units.Value is null)
            return Fail("units");

        var board = new JsonArray();
        var bench = new JsonArray();
        var unknownBench = new JsonArray();
        var unknownBenchSeen = new HashSet<int>();
        var uidToName = new Dictionary<int, string>();
        var uidToCell = new Dictionary<int, FieldCell>();
        var boardUnits = new List<BuiltZoneUnit>();
        var benchUnits = new List<BuiltZoneUnit>();
        var occupiedBenchCols = new HashSet<int>();
        int boardCount = 0;
        int unknownBoardCount = 0;

        foreach (var unit in state.Units.Value)
        {
            string? zone = unit.Zone.Value;
            if (zone == "board")
            {
                if (unit.Col.Value is not int col || col is < 0 or > MaxBoardCol
                    || unit.Row.Value is not int row || row is < 0 or > MaxBoardRow
                    || unit.Operator.Value?.Name.Value is not string opName)
                {
                    unknownBoardCount++;
                    NoteMissing("unitIdentity");
                    continue;
                }
                if (!catalog.Operators.Contains(opName))
                {
                    unknownBoardCount++;
                    NoteMissing("unsupportedOperator");
                    continue;
                }

                int uid = BoardUidBase + row * BoardCols + col;
                var obj = new JsonObject
                {
                    ["name"] = opName,
                    ["uid"] = uid,
                    ["items"] = BuildItems(unit.Equipment.Value, catalog.Items),
                    ["cell"] = new JsonArray(col, row)
                };
                if (unit.Elite.Value is bool isElite)
                    obj["elite"] = isElite;
                else
                    NoteMissing("unitElite");

                if (!string.IsNullOrWhiteSpace(unit.Dir.Value))
                    obj["dir"] = NormalizeDirection(unit.Dir.Value);
                else
                    NoteMissing("unitDir");

                var cell = new FieldCell("board", col, row);
                board.Add(obj);
                uidToName[uid] = opName;
                uidToCell[uid] = cell;
                boardUnits.Add(new(uid, opName, unit.Elite.Value, cell));
                boardCount++;
            }
            else if (zone == "bench")
            {
                if (unit.Col.Value is not int col || col is < 1 or > BenchSlots)
                {
                    NoteMissing("unitIdentity");
                    continue;
                }

                occupiedBenchCols.Add(col);
                int slot = col - 1;
                if (unit.Operator.Value?.Name.Value is not string opName)
                {
                    NoteMissing("unitIdentity");
                    if (unknownBenchSeen.Add(slot))
                        unknownBench.Add(slot);
                    continue;
                }
                if (!catalog.Operators.Contains(opName))
                {
                    NoteMissing("unsupportedOperator");
                    if (unknownBenchSeen.Add(slot))
                        unknownBench.Add(slot);
                    continue;
                }

                int uid = BenchUidBase + slot;
                var obj = new JsonObject
                {
                    ["name"] = opName,
                    ["uid"] = uid,
                    ["items"] = BuildItems(unit.Equipment.Value, catalog.Items),
                    ["slot"] = slot
                };
                if (unit.Elite.Value is bool isElite)
                    obj["elite"] = isElite;
                else
                    NoteMissing("unitElite");

                var cell = new FieldCell("bench", col, 0);
                bench.Add(obj);
                uidToName[uid] = opName;
                uidToCell[uid] = cell;
                benchUnits.Add(new(uid, opName, unit.Elite.Value, cell));
            }
        }

        // Upstream alphaark_cpu.rs has no unknown_board channel; skipping an unidentified board unit
        // fabricates an empty deploy slot and corrupts deploy_count/bonds/score_lineup.
        if (unknownBoardCount > 0)
            return Fail("unitIdentity");

        int? cap = context.DeployCap is int realCap
            ? Math.Clamp(Math.Max(board.Count, realCap), 1, MaxDeployCap)
            : null;
        if (cap is null)
            NoteMissing("deployCap");

        var alphaIdxToPhysicalSlot = new Dictionary<int, int>();
        var shopIdxToCardName = new Dictionary<int, string>();
        var shop = new JsonArray();
        int? promoWidth = null;
        var observedPrices = new Dictionary<int, int>();

        void AddShopCard(int index, MatchCard card, string kind, string name)
        {
            shopIdxToCardName[index] = name;
            var row = new JsonObject { ["idx"] = index, ["kind"] = kind, ["name"] = name };
            if (card.Price.Value is int price and >= 0)
            {
                observedPrices[index] = price;
                // alphaark_policy.py:588–595: only this variant/band accepts an operator price override.
                if (variant == "alphaark_bloodwolf" && band == "band_kjerag" && kind == "operator")
                    row["price"] = price;
            }
            shop.Add(row);
        }

        if (includeShop && context.IsPromoOffer)
        {
            int nonBoughtCount = 0;
            int promoIdx = 0;
            for (int physicalSlot = 0; physicalSlot < state.Shop.Length; physicalSlot++)
            {
                var card = state.Shop[physicalSlot];
                if (IsEmptyOrBoughtCard(card))
                    continue;

                nonBoughtCount++;
                string? kind = card.Kind.Value;
                string? cardName = card.Card.Value?.Name.Value;
                if (!IsSupportedShopCard(kind, cardName, catalog))
                {
                    NoteMissing("shopCard");
                    continue;
                }

                alphaIdxToPhysicalSlot[promoIdx] = physicalSlot;
                AddShopCard(promoIdx, card, kind!, cardName!);
                promoIdx++;
            }

            if (nonBoughtCount > 0 && promoIdx == 0)
                return Fail("shopCard");
            if (promoIdx > 0)
                promoWidth = promoIdx;
        }
        else if (includeShop)
        {
            int width = ResolveShopWidth(metadata, state.ModeId.Value, level, state.Shop.Length);
            int firstActive = Math.Max(0, ShopSlots - width);
            var activeCols = Enumerable.Range(firstActive, width).ToArray();

            int itemCol = activeCols.FirstOrDefault(c => c < state.Shop.Length && state.Shop[c].Kind.Value == "equipment", -1);
            if (itemCol < 0 && context.EquipmentSlot is int ctxEquip && ctxEquip >= firstActive && ctxEquip <= ShopSlots - 1)
                itemCol = ctxEquip;
            if (itemCol < 0)
                itemCol = firstActive;

            var orderedCols = activeCols.Where(c => c != itemCol).Append(itemCol).ToArray();
            int nonBoughtActiveCount = 0;
            int readableShopCount = 0;

            for (int alphaIdx = 0; alphaIdx < orderedCols.Length; alphaIdx++)
            {
                int physicalSlot = orderedCols[alphaIdx];
                alphaIdxToPhysicalSlot[alphaIdx] = physicalSlot;
                if (physicalSlot >= state.Shop.Length)
                    continue;

                var card = state.Shop[physicalSlot];
                if (IsEmptyOrBoughtCard(card))
                    continue;

                nonBoughtActiveCount++;
                string? kind = card.Kind.Value;
                string? cardName = card.Card.Value?.Name.Value;
                if (!IsSupportedShopCard(kind, cardName, catalog))
                {
                    NoteMissing("shopCard");
                    continue;
                }

                bool expectedEquipSlot = alphaIdx == orderedCols.Length - 1;
                if ((kind == "equipment") != expectedEquipSlot)
                {
                    NoteMissing("shopLayout");
                    continue;
                }

                readableShopCount++;
                AddShopCard(alphaIdx, card, kind!, cardName!);
            }

            if (nonBoughtActiveCount > 0 && readableShopCount == 0)
                return Fail(missing.Contains("shopLayout") && !missing.Contains("shopCard") ? "shopLayout" : "shopCard");
        }

        var bag = new JsonArray();
        var unknownBag = new JsonArray();
        var unknownBagSeen = new HashSet<int>();
        var uidToBagName = new Dictionary<int, string>();
        if (state.Bag.Value is { Length: > 0 } bagSlots)
        {
            foreach (var b in bagSlots)
            {
                if (b.Slot.Value is not int slot || slot is < 0 or >= BagSlots)
                    continue;
                string? itemName = b.Item.Value?.Name.Value;
                if (b.Occluded.Value == true || string.IsNullOrEmpty(itemName) || !catalog.Items.Contains(itemName))
                {
                    if (unknownBagSeen.Add(slot))
                        unknownBag.Add(slot);
                    continue;
                }
                int bagUid = BagUidBase + slot;
                var bagObj = new JsonObject
                {
                    ["uid"] = bagUid,
                    ["name"] = itemName,
                    ["slot"] = slot
                };
                if (b.Elite.Value is bool isElite)
                    bagObj["elite"] = isElite;
                bag.Add(bagObj);
                uidToBagName[bagUid] = itemName;
            }
        }

        var request = new JsonObject
        {
            ["api"] = AlphaArkRuntime.ExpectedApiVersion,
            ["op"] = op,
            ["round"] = round,
            ["level"] = level,
            ["map"] = map,
            ["bans"] = bans,
            ["layers"] = layers,
            ["board"] = board,
            ["bench"] = bench,
            ["unknown_bench"] = unknownBench,
            ["bag"] = bag,
            ["unknown_bag"] = unknownBag,
            ["shop"] = shop,
            ["steps"] = context.Actions,
            ["buys"] = context.Buys,
            ["sells"] = context.Sells,
            ["refreshes"] = context.Refreshes,
            ["fielded"] = MatchMoveRecordsToUids(context.RoundFielded, boardUnits),
            ["benched"] = MatchMoveRecordsToUids(context.RoundBenched, benchUnits),
            ["links"] = new JsonArray(),
            ["promo"] = promoWidth.HasValue,
            ["seed"] = RoundSeedMultiplier * round + context.Actions
        };
        if (promoWidth is int pw)
            request["width"] = pw;
        if (moneyVal is int m)
            request["money"] = m;
        if (bossId is not null)
            request["boss"] = bossId;
        if (band is not null)
            request["band"] = band;
        if (hp is int hpVal)
            request["hp"] = hpVal;
        if (upgrade is int upVal)
            request["upgrade"] = upVal;
        if (free is int freeVal)
            request["free"] = freeVal;
        if (frozen is bool frozenVal)
        {
            request["frozen"] = frozenVal;
            request["froze"] = frozenVal;
        }
        if (cap is int capVal)
            request["cap"] = capVal;
        if (context.DeployableTiles is { Count: > 0 } deployableTiles)
        {
            var tilesArr = new JsonArray();
            foreach (var (col, row, isHigh) in deployableTiles)
                tilesArr.Add(new JsonArray(col, row, isHigh));
            request["tiles"] = tilesArr;
        }

        return new(request, alphaIdxToPhysicalSlot, uidToName, uidToCell, uidToBagName, shopIdxToCardName, occupiedBenchCols, boardCount, map, missing, null)
        {
            ObservedPrices = observedPrices
        };
    }

    internal static AlphaArkRankBuildResult BuildRankRequest(
        MatchState state,
        ShopContext context,
        AlphaArkCatalog catalog,
        IReadOnlyDictionary<string, string> covenantIdToName,
        AlphaArkModelMetadata metadata,
        string? variant = null) =>
        BuildSeatRequest("rank", explicitRound: null, requireEconomy: true, includeShop: true,
            state, context, catalog, metadata, covenantIdToName, variant);

    private static JsonObject BuildLayoutRequest(
        JsonObject sourceRequest,
        int round,
        int? fieldUid,
        IReadOnlyList<TargetUnitInfo> targetUnits)
    {
        var layoutReq = sourceRequest.DeepClone().AsObject();
        layoutReq["op"] = "layout";
        if (fieldUid.HasValue)
            layoutReq["field_uid"] = fieldUid.Value;
        else
            layoutReq.Remove("field_uid");

        // Stabilize seed per round and canonicalize board order so initial unit coordinates don't shift RNG sampling.
        layoutReq["seed"] = RoundSeedMultiplier * round;
        if (layoutReq["board"] is JsonArray rawBoard && rawBoard.Count > 1)
        {
            var boardByUid = targetUnits
                .Where(u => u.OrigFromCell.Zone == "board" || !fieldUid.HasValue || u.Uid != fieldUid.Value)
                .ToDictionary(u => u.Uid);
            var sorted = rawBoard.OfType<JsonObject>()
                .OrderBy(o => o["uid"] is JsonValue uv && uv.TryGetValue<int>(out int id) && boardByUid.TryGetValue(id, out var tu) ? tu.Key : "", StringComparer.Ordinal)
                .ThenBy(o => o["uid"] is JsonValue uv && uv.TryGetValue<int>(out int id) && boardByUid.TryGetValue(id, out var tu) ? tu.OrigFromCell.Row : 0)
                .ThenBy(o => o["uid"] is JsonValue uv && uv.TryGetValue<int>(out int id) && boardByUid.TryGetValue(id, out var tu) ? tu.OrigFromCell.Col : 0)
                .Select(o => o.DeepClone())
                .ToArray();
            layoutReq["board"] = new JsonArray(sorted);
        }

        return layoutReq;
    }

    internal static (JsonObject? Request, int[] Slots, List<string> MissingInputs, string? FatalReason) BuildCardRequest(
        MatchState state, AdaptReading page, AlphaArkModelMetadata metadata, AlphaArkRankBuildResult? previous = null)
    {
        List<string> missing = previous is null ? [] : [.. previous.MissingInputs];
        if (page.Cards.Length > MaxCardChoices || page.IsCoop && page.Availability is null
            || page.Availability is { } flags && flags.Length != page.Cards.Length)
            return (null, [], missing, "availability");
        var cardsArr = new JsonArray();
        var slots = new List<int>();
        for (int i = 0; i < page.Cards.Length; i++)
        {
            if (page.Availability is { } availability)
            {
                if (availability[i] is null)
                    return (null, [], missing, "availability");
                if (availability[i] == false)
                    continue;
            }
            var card = page.Cards[i];
            if (card is null || string.IsNullOrEmpty(card.Id))
                return (null, [], missing, "noReadableCards");

            if (page.Family == "bounty" && metadata.BountiesById.TryGetValue(card.Id, out var bm))
            {
                var obj = new JsonObject
                {
                    ["kind"] = "bounty",
                    ["id"] = bm.Id,
                    ["tier"] = bm.Tier,
                    ["coin"] = bm.Coin,
                    ["payout"] = bm.Payout
                };
                if (!string.IsNullOrEmpty(bm.EnemyKey))
                    obj["enemyKey"] = bm.EnemyKey;
                cardsArr.Add(obj);
                slots.Add(i);
            }
            else if (page.Family == "tactic" && metadata.TacticsById.TryGetValue(card.Id, out var tm))
            {
                var obj = new JsonObject
                {
                    ["kind"] = "tactic",
                    ["id"] = tm.Id,
                    ["tacticKind"] = tm.TacticKind
                };
                if (tm.Tier is int tacticTier)
                    obj["tier"] = tacticTier;
                cardsArr.Add(obj);
                slots.Add(i);
            }
            else if (page.Family is "supply" or "shop" && metadata.ItemsById.TryGetValue(card.Id, out int itemTier))
            {
                cardsArr.Add(new JsonObject
                {
                    ["kind"] = "item",
                    ["id"] = card.Id,
                    ["tier"] = itemTier
                });
                slots.Add(i);
            }
            else
            {
                return (null, [], missing, "noReadableCards");
            }
        }

        if (slots.Count < (page.IsCoop ? 1 : 2))
            return (null, [], missing, "noReadableCards");

        JsonObject request;
        if (previous?.Request is { } observed)
            request = observed.DeepClone().AsObject();
        else
        {
            if (state.Round.Value is not int round || round is < MinRound or > MaxRound
                || state.Level.Value is not int level || level is < MinLevel or > MaxLevel
                || state.Money.Value is not int money || money < 0 || state.Hp.Value is not int hp)
                return (null, [], missing, "economy");
            request = new JsonObject
            {
                ["api"] = AlphaArkRuntime.ExpectedApiVersion,
                ["round"] = round,
                ["level"] = level,
                ["money"] = money,
                ["hp"] = hp
            };
        }
        request["op"] = "card";
        request["cards"] = cardsArr;
        request["shop"] = new JsonArray();
        request["promo"] = false;
        return (request, slots.ToArray(), missing, null);
    }

    private static JsonArray BuildItems(MatchEquipment[]? equipment, HashSet<string> catalogItems)
    {
        var items = new JsonArray();
        if (equipment is null) return items;
        foreach (var item in equipment)
        {
            if (item.Name.Value is not string itemName || !catalogItems.Contains(itemName))
                continue;
            var obj = new JsonObject { ["name"] = itemName };
            if (item.Elite.Value is bool isElite)
                obj["elite"] = isElite;
            items.Add(obj);
        }
        return items;
    }
}

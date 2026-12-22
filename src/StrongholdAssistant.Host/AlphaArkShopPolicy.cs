using System.Text.Json;
using System.Text.Json.Nodes;
using ASPAssistant.Core;
using ASPAssistant.Core.Models;
using ASPAssistant.Core.Placement;
using ASPAssistant.Core.Services;

namespace StrongholdAssistant.Host;

internal sealed record AlphaArkRankBuildResult(
    JsonObject? Request,
    Dictionary<int, int> AlphaIdxToPhysicalSlot,
    Dictionary<int, string> UidToOperatorName,
    Dictionary<int, FieldCell> UidToCell,
    Dictionary<int, string> ShopIdxToCardName,
    HashSet<int> OccupiedBenchCols,
    int BoardCount,
    string Map,
    List<string> MissingInputs,
    string? FatalReason);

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
    private readonly Dictionary<string, CachedTargetSlot[]> _entries = new(StringComparer.Ordinal);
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
            if (_round == round && _entries.TryGetValue(key, out var found))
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
            else if (_entries.Count >= MaxEntries)
            {
                _entries.Clear();
            }
            _entries[key] = slots;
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

internal sealed class AlphaArkShopPolicy : IDisposable
{
    private static readonly Dictionary<string, string> DirectionLabels = new(StringComparer.Ordinal)
    {
        ["up"] = "上",
        ["down"] = "下",
        ["left"] = "左",
        ["right"] = "右"
    };

    private readonly object _gate = new();
    private readonly AlphaArkLayoutCache _layoutCache = new();
    private AlphaArkProcess? _activeProcess;
    private string? _activeKey;
    private bool _disposed;

    internal void ClearLayoutCache() => _layoutCache.Clear();

    private static AlphaArkRankBuildResult BuildSeatRequest(
        string op,
        int? explicitRound,
        bool requireEconomy,
        bool includeShop,
        MatchState state,
        ShopContext context,
        AlphaArkCatalog catalog,
        AlphaArkModelMetadata metadata,
        IReadOnlyDictionary<string, string> covenantIdToName)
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
            return new(null, [], [], [], [], [], 0, "", missing, reason);
        }

        if (state.ModeId.Value is null)
            NoteMissing("mode");

        int? resolvedRound = explicitRound ?? state.Round.Value;
        if (resolvedRound is not int round || round is < 1 or > 15)
            return Fail("economy");
        if (state.Level.Value is not int level || level is < 1 or > 6)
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

        int? upgrade = level >= 6 ? null : state.UpgradeCost.Value;
        if (level < 6 && upgrade is null)
            NoteMissing("upgradeCost");

        int? free = context.FreeRefreshCount is int freeCount
            ? Math.Max(0, freeCount)
            : state.RefreshCost.Value == 0
                ? 1
                : state.RefreshCost.Value is > 0
                    ? 0
                    : null;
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
        var occupiedBenchCols = new HashSet<int>();
        int boardCount = 0;

        foreach (var unit in state.Units.Value)
        {
            string? zone = unit.Zone.Value;
            if (zone == "board")
            {
                if (unit.Col.Value is not int col || col is < 0 or > 6
                    || unit.Row.Value is not int row || row is < 0 or > 3
                    || unit.Operator.Value?.Name.Value is not string opName)
                {
                    NoteMissing("unitIdentity");
                    continue;
                }
                if (!catalog.Operators.Contains(opName))
                {
                    NoteMissing("unsupportedOperator");
                    continue;
                }

                int uid = 200 + row * 7 + col;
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

                board.Add(obj);
                uidToName[uid] = opName;
                uidToCell[uid] = new("board", col, row);
                boardCount++;
            }
            else if (zone == "bench")
            {
                if (unit.Col.Value is not int col || col is < 1 or > 10)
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

                int uid = 100 + slot;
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

                bench.Add(obj);
                uidToName[uid] = opName;
                uidToCell[uid] = new("bench", col, 0);
            }
        }

        int? cap = context.DeployCap is int realCap
            ? Math.Clamp(Math.Max(board.Count, realCap), 1, 12)
            : null;
        if (cap is null)
            NoteMissing("deployCap");

        var alphaIdxToPhysicalSlot = new Dictionary<int, int>();
        var shopIdxToCardName = new Dictionary<int, string>();
        var shop = new JsonArray();
        int? promoWidth = null;

        if (includeShop && context.IsPromoOffer)
        {
            int nonBoughtCount = 0;
            int promoIdx = 0;
            for (int physicalSlot = 0; physicalSlot < state.Shop.Length; physicalSlot++)
            {
                var card = state.Shop[physicalSlot];
                if (card.Bought.Value == true
                    || (card.Bought.Value is null && card.Card.Value is null && card.Kind.Value is null))
                    continue;

                nonBoughtCount++;
                string? kind = card.Kind.Value;
                string? cardName = card.Card.Value?.Name.Value;
                bool valid = (kind == "operator" && cardName is not null && catalog.Operators.Contains(cardName))
                    || (kind == "equipment" && cardName is not null && catalog.Items.Contains(cardName));
                if (!valid)
                {
                    NoteMissing("shopCard");
                    continue;
                }

                alphaIdxToPhysicalSlot[promoIdx] = physicalSlot;
                shopIdxToCardName[promoIdx] = cardName!;
                shop.Add(new JsonObject
                {
                    ["idx"] = promoIdx,
                    ["kind"] = kind!,
                    ["name"] = cardName!
                });
                promoIdx++;
            }

            if (nonBoughtCount > 0 && promoIdx == 0)
                return Fail("shopCard");
            if (promoIdx > 0)
                promoWidth = promoIdx;
        }
        else if (includeShop)
        {
            int width = metadata.ResolveShopWidth(state.ModeId.Value, level)
                ?? metadata.ResolveShopWidth("mode_single_20", level)
                ?? metadata.ResolveShopWidth("mode_multi_normal", level)
                ?? Math.Clamp(state.Shop.Length, 1, 6);
            int firstActive = Math.Max(0, 6 - width);
            var activeCols = Enumerable.Range(firstActive, width).ToArray();

            int itemCol = activeCols.FirstOrDefault(c => c < state.Shop.Length && state.Shop[c].Kind.Value == "equipment", -1);
            if (itemCol < 0 && context.EquipmentSlot is int ctxEquip && ctxEquip >= firstActive && ctxEquip <= 5)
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
                if (card.Bought.Value == true
                    || (card.Bought.Value is null && card.Card.Value is null && card.Kind.Value is null))
                    continue;

                nonBoughtActiveCount++;
                string? kind = card.Kind.Value;
                string? cardName = card.Card.Value?.Name.Value;

                bool valid = (kind == "operator" && cardName is not null && catalog.Operators.Contains(cardName))
                    || (kind == "equipment" && cardName is not null && catalog.Items.Contains(cardName));

                if (!valid)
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
                var cardObj = new JsonObject
                {
                    ["idx"] = alphaIdx,
                    ["kind"] = kind!,
                    ["name"] = cardName!
                };
                if (card.Price.Value is int price and >= 0)
                    cardObj["price"] = price;
                shop.Add(cardObj);
                shopIdxToCardName[alphaIdx] = cardName!;
            }

            if (nonBoughtActiveCount > 0 && readableShopCount == 0)
                return Fail(missing.Contains("shopLayout") && !missing.Contains("shopCard") ? "shopLayout" : "shopCard");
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
            ["bag"] = new JsonArray(),
            ["unknown_bag"] = new JsonArray(),
            ["shop"] = shop,
            ["steps"] = context.Actions,
            ["buys"] = context.Buys,
            ["sells"] = context.Sells,
            ["refreshes"] = context.Refreshes,
            ["fielded"] = new JsonArray(),
            ["benched"] = new JsonArray(),
            ["linked"] = new JsonArray(),
            ["links"] = new JsonArray(),
            ["promo"] = promoWidth.HasValue,
            ["seed"] = 1009 * round + context.Actions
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

        return new(request, alphaIdxToPhysicalSlot, uidToName, uidToCell, shopIdxToCardName, occupiedBenchCols, boardCount, map, missing, null);
    }

    internal static AlphaArkRankBuildResult BuildRankRequest(
        MatchState state,
        ShopContext context,
        AlphaArkCatalog catalog,
        IReadOnlyDictionary<string, string> covenantIdToName,
        AlphaArkModelMetadata metadata) =>
        BuildSeatRequest("rank", explicitRound: null, requireEconomy: true, includeShop: true,
            state, context, catalog, metadata, covenantIdToName);

    internal static (JsonObject? Request, int ReadableCardCount, List<string> MissingInputs, string? FatalReason) BuildCardRequest(
        MatchState state,
        ShopContext context,
        AdaptReading page,
        int round,
        AlphaArkCatalog catalog,
        IReadOnlyDictionary<string, string> covenantIdToName,
        AlphaArkModelMetadata metadata)
    {
        var seat = BuildSeatRequest("card", explicitRound: round, requireEconomy: false, includeShop: false,
            state, context, catalog, metadata, covenantIdToName);
        if (seat.Request is null)
            return (null, 0, seat.MissingInputs, seat.FatalReason);

        var cardsArr = new JsonArray();
        int readable = 0;
        for (int i = 0; i < page.Cards.Length && i < 6; i++)
        {
            var card = page.Cards[i];
            if (card is null || string.IsNullOrEmpty(card.Id))
            {
                cardsArr.Add(null);
                continue;
            }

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
                readable++;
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
                readable++;
            }
            else if (page.Family is "supply" or "shop" && metadata.ItemsById.TryGetValue(card.Id, out int itemTier))
            {
                cardsArr.Add(new JsonObject
                {
                    ["kind"] = "item",
                    ["id"] = card.Id,
                    ["tier"] = itemTier
                });
                readable++;
            }
            else
            {
                cardsArr.Add(null);
            }
        }

        if (readable == 0)
            return (null, 0, seat.MissingInputs, "noReadableCards");

        seat.Request["cards"] = cardsArr;
        return (seat.Request, readable, seat.MissingInputs, null);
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

    private static string NormalizeDirection(string? dir) => dir?.ToLowerInvariant() switch
    {
        "left" => "left",
        "right" => "right",
        "up" => "up",
        "down" => "down",
        _ => "right"
    };

    private AlphaArkProcess? GetOrStartProcess(string variant, string variantDir)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            string key = $"{variant}|{variantDir}";
            if (_activeProcess is null || !string.Equals(_activeKey, key, StringComparison.OrdinalIgnoreCase))
            {
                _activeProcess?.Dispose();
                var descriptor = AlphaArkRuntime.GetDescriptor(variant)!;
                _activeProcess = new AlphaArkProcess(descriptor, variantDir);
                _activeKey = key;
            }
            return _activeProcess;
        }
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
        int maxSteps = 12,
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
                // mapped through alphaark_cpu.rs:39-45: row = 3..0, col = 0..6.
                (int Col, int Row)? freeCell = null;
                for (int r = 3; r >= 0 && freeCell is null; r--)
                {
                    for (int c = 0; c <= 6; c++)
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
                for (int s = 0; s < 10; s++)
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
                    {
                        string dirLabel = target.Facing is { } f ? DirectionLabels.GetValueOrDefault(f, f) : "右";
                        label = $"{label}（朝{dirLabel} · {(char)('A' + target.To.Row)}{target.To.Col + 3}）";
                    }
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

    public ShopAdvice Predict(
        long revision,
        string variant,
        string? configuredDir,
        MatchState state,
        ShopContext context,
        IReadOnlyDictionary<string, string> covenantIdToName,
        IReadOnlyDictionary<string, string>? operatorNameToCharId = null,
        Func<bool>? isStale = null)
    {
        var status = AlphaArkRuntime.CheckStatus(variant, configuredDir);
        if (!status.Available || status.Directory is null)
            return new(revision, variant, "unavailable", ["alphaArkUnavailable"], null, null);

        var process = GetOrStartProcess(variant, status.Directory);
        if (process is null)
            return new(revision, variant, "unavailable", ["alphaArkUnavailable"], null, null);

        AlphaArkCatalog catalog;
        try { catalog = process.EnsureCatalog(); }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or TimeoutException)
        {
            AppLogger.Error("AlphaArk", $"Catalog failed for {variant}: {ex.Message}");
            return new(revision, variant, "unavailable", ["alphaArkError"], null, null);
        }

        var metadata = AlphaArkModelMetadata.Load(status.Directory);
        var built = BuildRankRequest(state, context, catalog, covenantIdToName, metadata);
        if (built.Request is null)
            return new(revision, variant, "unavailable", built.MissingInputs.ToArray(), null, null);

        return EvaluateRankAdvice(revision, variant, process, built, operatorNameToCharId, endLayoutLabel: null, _layoutCache, isStale);
    }

    public ShopAdvice PredictCollapsedPlacement(
        long revision,
        string variant,
        string? configuredDir,
        MatchState state,
        ShopContext context,
        IReadOnlyDictionary<string, string> covenantIdToName,
        IReadOnlyDictionary<string, string>? operatorNameToCharId = null,
        Func<bool>? isStale = null)
    {
        var status = AlphaArkRuntime.CheckStatus(variant, configuredDir);
        if (!status.Available || status.Directory is null)
            return new(revision, variant, "unavailable", ["alphaArkUnavailable"], null, null);

        var process = GetOrStartProcess(variant, status.Directory);
        if (process is null)
            return new(revision, variant, "unavailable", ["alphaArkUnavailable"], null, null);

        AlphaArkCatalog catalog;
        try { catalog = process.EnsureCatalog(); }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or TimeoutException)
        {
            AppLogger.Error("AlphaArk", $"Catalog failed for collapsed {variant}: {ex.Message}");
            return new(revision, variant, "unavailable", ["alphaArkError"], null, null);
        }

        var metadata = AlphaArkModelMetadata.Load(status.Directory);
        bool finishedSpending = state.Money.Value == 0 && (context.FreeRefreshCount ?? 0) == 0;
        if (finishedSpending)
        {
            var built = BuildSeatRequest("rank", explicitRound: null, requireEconomy: true, includeShop: false,
                state, context, catalog, metadata, covenantIdToName);
            if (built.Request is null)
                return new(revision, variant, "unavailable", built.MissingInputs.Append("shopClosed").Distinct(StringComparer.Ordinal).ToArray(), null, null);

            return EvaluateRankAdvice(revision, variant, process, built, operatorNameToCharId, endLayoutLabel: "结束回合（已标出最终站位）", _layoutCache, isStale);
        }

        if (isStale?.Invoke() == true)
            return new(revision, variant, "unavailable", ["stale"], null, null);

        // Player still has gold/free refresh (or money unknown): never fabricate an empty shop for op:"rank".
        // Compute op:"layout" only so existing board units keep their recommended positions on the mini-board.
        PlacementMove[]? layoutMoves = null;
        if (state.Units.Value?.Any(u => u.Zone.Value == "board") == true && !string.IsNullOrEmpty(state.MapId.Value))
        {
            var layoutBuilt = BuildSeatRequest("layout", explicitRound: null, requireEconomy: false, includeShop: false,
                state, context, catalog, metadata, covenantIdToName);
            if (layoutBuilt.Request is not null && layoutBuilt.Map.Length > 0 && layoutBuilt.BoardCount > 0)
                layoutMoves = ResolveLayoutMoves(layoutBuilt.Request, layoutBuilt, req => process.Call(req), variant, fieldUid: null, _layoutCache);
        }

        return new(revision, variant, "unavailable", ["shopClosed"], null, null, Moves: layoutMoves);
    }

    private static ShopAdvice EvaluateRankAdvice(
        long revision,
        string variant,
        AlphaArkProcess process,
        AlphaArkRankBuildResult built,
        IReadOnlyDictionary<string, string>? operatorNameToCharId,
        string? endLayoutLabel,
        AlphaArkLayoutCache layoutCache,
        Func<bool>? isStale = null)
    {
        JsonElement rankResult;
        try { rankResult = process.Call(built.Request!); }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or TimeoutException)
        {
            AppLogger.Error("AlphaArk", $"Rank failed for {variant}: {ex.Message}");
            return new(revision, variant, "unavailable", ["alphaArkError"], null, null);
        }

        var ranked = SortRanked(rankResult);
        if (ranked.Length == 0)
            return new(revision, variant, "unavailable", [.. built.MissingInputs, "onlyEndRound"], null, null);

        double maxLogit = ranked[0].GetProperty("logit").GetDouble();
        double sumExp = ranked.Sum(el => Math.Exp(el.GetProperty("logit").GetDouble() - maxLogit));
        double Share(JsonElement el) => Math.Exp(el.GetProperty("logit").GetDouble() - maxLogit) / sumExp;

        double? logitGap = ranked.Length >= 2
            ? maxLogit - ranked[1].GetProperty("logit").GetDouble()
            : null;
        double? value = rankResult.TryGetProperty("value", out var valueEl) && valueEl.ValueKind == JsonValueKind.Number && double.IsFinite(valueEl.GetDouble())
            ? valueEl.GetDouble()
            : null;

        string topKind = GetActionKind(ranked[0]);
        ShopAction topAction;
        PlacementMove[]? topMoves = null;
        if (topKind is "field" or "bench")
        {
            var folded = FoldPlacementPlan(ranked[0], built, req => process.Call(req), layoutCache: layoutCache, variant: variant, isStale: isStale);
            if (folded.StopKind == "stale")
                return new(revision, variant, "unavailable", ["stale"], null, null);
            if (folded.FoldedSteps >= 1 && folded.Label is not null)
            {
                var (baseAction, _) = MapAction(ranked[0], built, operatorNameToCharId, process, enrichLayout: false, layoutCache: layoutCache, variant: variant);
                topAction = baseAction with { Label = folded.Label };
                topMoves = folded.Moves;
            }
            else
            {
                (topAction, topMoves) = MapAction(ranked[0], built, operatorNameToCharId, process, enrichLayout: true, layoutCache: layoutCache, variant: variant);
            }
        }
        else
        {
            (topAction, topMoves) = MapAction(ranked[0], built, operatorNameToCharId, process, enrichLayout: true, layoutCache: layoutCache, variant: variant);
            if (topKind == "end" && endLayoutLabel is not null && topMoves is { Length: > 0 })
                topAction = topAction with { Label = endLayoutLabel };
        }

        if (isStale?.Invoke() == true)
            return new(revision, variant, "unavailable", ["stale"], null, null);

        // Always compute AlphaArk's board layout when at least one unit is on board so placement hints never vanish while buying/refreshing.
        if (topMoves is null && built.Map.Length > 0 && built.BoardCount > 0)
            topMoves = ResolveLayoutMoves(built.Request!, built, req => process.Call(req), variant, fieldUid: null, layoutCache);
        var candidates = ranked.Take(3)
            .Select(el =>
            {
                var (mapped, _) = MapAction(el, built, operatorNameToCharId, process, enrichLayout: false, layoutCache: layoutCache, variant: variant);
                return new ShopAdviceCandidate(mapped.Kind, mapped.Label ?? mapped.Kind, Share(el));
            })
            .ToArray();

        return new(
            revision,
            variant,
            "ready",
            built.MissingInputs.ToArray(),
            topAction,
            new(Share(ranked[0]), logitGap, ranked.Length),
            value,
            candidates,
            topMoves);
    }

    public AdaptAdvice PredictCards(
        string variant,
        string? configuredDir,
        MatchState state,
        ShopContext context,
        AdaptReading page,
        int round,
        IReadOnlyDictionary<string, string> covenantIdToName)
    {
        string engineLabel = AlphaArkRuntime.GetDescriptor(variant)?.Label ?? variant;
        var baseCards = page.Cards.Select((c, i) => new AdaptCard(i, c?.Id, c?.Name, c?.Desc, null, null, null)).ToArray();
        var assumptions = new List<string>
        {
            "推荐度为 AlphaArk 模型对当前选项的 softmax 占比，仅供参考，不代表预计通关率。"
        };

        AdaptAdvice Unavailable(string reason, IEnumerable<string>? missingInputs = null)
        {
            var notes = missingInputs?.ToArray() ?? [];
            var allNotes = notes.Length > 0
                ? assumptions.Concat([$"缺失输入：{string.Join("、", notes)}"]).ToArray()
                : assumptions.ToArray();
            return new("unavailable", reason, round, page.Family, engineLabel, baseCards, allNotes, Engine: variant);
        }

        if (round is < 1 or > 15)
            return Unavailable("当前回合未识别，无法推荐");
        if (state.Level.Value is not int level || level is < 1 or > 6)
            return Unavailable("尚未读到商店等级，进一次休整画面后即可推荐");

        var status = AlphaArkRuntime.CheckStatus(variant, configuredDir);
        if (!status.Available || status.Directory is null)
            return Unavailable(status.Reason ?? "AlphaArk 引擎不可用");

        var process = GetOrStartProcess(variant, status.Directory);
        if (process is null)
            return Unavailable("AlphaArk 引擎已关闭");

        AlphaArkCatalog catalog;
        try { catalog = process.EnsureCatalog(); }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or TimeoutException)
        {
            AppLogger.Error("AlphaArk", $"Catalog failed for card op ({variant}): {ex.Message}");
            return Unavailable("AlphaArk 初始化失败");
        }

        var metadata = AlphaArkModelMetadata.Load(status.Directory);
        var (cardReq, _, missing, fatal) = BuildCardRequest(state, context, page, round, catalog, covenantIdToName, metadata);
        if (cardReq is null)
        {
            string reason = fatal switch
            {
                "units" => "场上或备战区尚未识别，先识别场上后再查看推荐",
                "noReadableCards" => "当前选项未能识别或不在模型目录中",
                "economy" => "尚未读到当前回合或商店等级",
                _ => "当前状态不足以进行选项推荐"
            };
            return Unavailable(reason, missing);
        }

        JsonElement result;
        try { result = process.Call(cardReq); }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or TimeoutException)
        {
            AppLogger.Error("AlphaArk", $"Card rank failed for {variant}: {ex.Message}");
            return Unavailable("AlphaArk 选项推理失败", missing);
        }

        if (!result.TryGetProperty("ranked", out var rankedEl) || rankedEl.ValueKind != JsonValueKind.Array)
            return Unavailable("AlphaArk 返回结果格式异常", missing);

        var ranked = rankedEl.EnumerateArray()
            .Select(el => el.Clone())
            .Where(el => el.TryGetProperty("idx", out var iEl) && iEl.ValueKind == JsonValueKind.Number
                && el.TryGetProperty("logit", out var lEl) && lEl.ValueKind == JsonValueKind.Number && double.IsFinite(lEl.GetDouble()))
            .OrderByDescending(el => el.GetProperty("logit").GetDouble())
            .ToArray();

        if (ranked.Length == 0)
            return Unavailable("没有可用的推荐结果", missing);

        double maxLogit = ranked[0].GetProperty("logit").GetDouble();
        double sumExp = ranked.Sum(el => Math.Exp(el.GetProperty("logit").GetDouble() - maxLogit));
        int rank = 0;
        foreach (var el in ranked)
        {
            int idx = el.GetProperty("idx").GetInt32();
            if (idx < 0 || idx >= baseCards.Length) continue;
            double logit = el.GetProperty("logit").GetDouble();
            double share = Math.Exp(logit - maxLogit) / sumExp;
            baseCards[idx] = baseCards[idx] with { ClearRate = null, ReachedRound = null, Rank = ++rank, Logit = logit, Share = share };
        }

        if (missing.Count > 0)
            assumptions.Add($"缺失输入（由引擎内部处理或留空）：{string.Join("、", missing)}");
        return new("ok", null, round, page.Family, engineLabel, baseCards, assumptions.ToArray(), Engine: variant);
    }

    private static (ShopAction Action, PlacementMove[]? Moves) MapAction(
        JsonElement item,
        AlphaArkRankBuildResult built,
        IReadOnlyDictionary<string, string>? operatorNameToCharId,
        AlphaArkProcess process,
        bool enrichLayout,
        AlphaArkLayoutCache? layoutCache = null,
        string variant = "")
    {
        string rawKind = item.TryGetProperty("kind", out var kEl) && kEl.ValueKind == JsonValueKind.String
            ? kEl.GetString() ?? "end"
            : "end";

        switch (rawKind)
        {
            case "buy":
            {
                int alphaIdx = item.TryGetProperty("idx", out var iEl) && iEl.ValueKind == JsonValueKind.Number ? iEl.GetInt32() : -1;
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
                int uid = item.TryGetProperty("uid", out var uEl) && uEl.ValueKind == JsonValueKind.Number ? uEl.GetInt32() : -1;
                string? opName = built.UidToOperatorName.GetValueOrDefault(uid);
                return (new("sell", null, opName, opName is not null ? $"卖出 {opName}" : "卖出干员"), null);
            }
            case "field":
            {
                int uid = item.TryGetProperty("uid", out var uEl) && uEl.ValueKind == JsonValueKind.Number ? uEl.GetInt32() : -1;
                string? opName = built.UidToOperatorName.GetValueOrDefault(uid);
                string label = opName is not null ? $"上场 {opName}" : "上场干员";
                PlacementMove[]? moves = null;
                if (enrichLayout && built.Map.Length > 0 && uid >= 0)
                {
                    var layoutMoves = ResolveLayoutMoves(built.Request!, built, req => process.Call(req), variant, uid, layoutCache);
                    if (layoutMoves is { Length: > 0 })
                    {
                        var target = layoutMoves.FirstOrDefault(m => built.UidToCell.TryGetValue(uid, out var fc) && m.From == fc) ?? layoutMoves[0];
                        string dirLabel = target.Facing is { } f ? DirectionLabels.GetValueOrDefault(f, f) : "右";
                        label = $"{label}（朝{dirLabel} · {(char)('A' + target.To.Row)}{target.To.Col + 3}）";
                        moves = [target, .. layoutMoves.Where(m => m != target)];
                    }
                }
                return (new("field", null, opName, label), moves);
            }
            case "bench":
            {
                int uid = item.TryGetProperty("uid", out var uEl) && uEl.ValueKind == JsonValueKind.Number ? uEl.GetInt32() : -1;
                string? opName = built.UidToOperatorName.GetValueOrDefault(uid);
                PlacementMove[]? moves = null;
                if (enrichLayout && opName is not null && built.UidToCell.TryGetValue(uid, out var fromCell))
                {
                    int freeCol = Enumerable.Range(1, 10).FirstOrDefault(c => !built.OccupiedBenchCols.Contains(c));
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
                return (new("equip", null, null, "装备道具"), null);
            case "link":
                return (new("link", null, null, "建立连携"), null);
            case "offer":
            {
                int alphaIdx = item.TryGetProperty("idx", out var iEl) && iEl.ValueKind == JsonValueKind.Number ? iEl.GetInt32() : -1;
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
            if (col is < 0 or > 6 || row is < 0 or > 3)
                continue;
            string dir = NormalizeDirection(entry.TryGetProperty("dir", out var dEl) && dEl.ValueKind == JsonValueKind.String
                ? dEl.GetString()
                : null);
            moves.Add(new PlacementMove(opName, fromCell, new("board", col, row), dir));
        }
        return moves.Count > 0 ? moves.ToArray() : null;
    }

    internal sealed record TargetUnitInfo(int Uid, string Name, bool? Elite, string ItemsKey, FieldCell OrigFromCell, JsonObject Json)
    {
        public string Key => AlphaArkLayoutCache.BuildUnitKey(Name, Elite, ItemsKey);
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
            var layoutReq = sourceRequest.DeepClone().AsObject();
            layoutReq["op"] = "layout";
            if (fieldUid.HasValue)
                layoutReq["field_uid"] = fieldUid.Value;
            else
                layoutReq.Remove("field_uid");

            int round = layoutReq["round"] is JsonValue rv && rv.TryGetValue<int>(out int r) ? r : 0;
            string map = layoutReq["map"]?.GetValue<string>() ?? "";
            string boss = layoutReq["boss"]?.GetValue<string>() ?? "";

            var targetUnits = new List<TargetUnitInfo>();
            if (layoutReq["board"] is JsonArray boardArr)
            {
                foreach (var node in boardArr)
                {
                    if (node is not JsonObject obj
                        || obj["uid"] is not JsonValue uv || !uv.TryGetValue<int>(out int uid)
                        || !built.UidToOperatorName.TryGetValue(uid, out var name)
                        || !built.UidToCell.TryGetValue(uid, out var origFrom))
                        continue;
                    bool? elite = obj["elite"] is JsonValue ev && ev.TryGetValue<bool>(out bool eb) ? eb : null;
                    string itemsKey = AlphaArkLayoutCache.BuildItemsKey(obj["items"]);
                    targetUnits.Add(new(uid, name, elite, itemsKey, origFrom, obj));
                }
            }
            if (fieldUid is int fUid && layoutReq["bench"] is JsonArray benchArr)
            {
                foreach (var node in benchArr)
                {
                    if (node is not JsonObject obj
                        || obj["uid"] is not JsonValue uv || !uv.TryGetValue<int>(out int uid) || uid != fUid
                        || !built.UidToOperatorName.TryGetValue(uid, out var name)
                        || !built.UidToCell.TryGetValue(uid, out var origFrom))
                        continue;
                    bool? elite = obj["elite"] is JsonValue ev && ev.TryGetValue<bool>(out bool eb) ? eb : null;
                    string itemsKey = AlphaArkLayoutCache.BuildItemsKey(obj["items"]);
                    targetUnits.Add(new(uid, name, elite, itemsKey, origFrom, obj));
                }
            }

            string layersKey = "";
            if (layoutReq["layers"] is JsonObject layersObj)
            {
                layersKey = string.Join(",", layersObj
                    .OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => $"{p.Key}={p.Value?.GetValue<int>() ?? 0}"));
            }
            string bansKey = "";
            if (layoutReq["bans"] is JsonArray bansArr)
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

            // Stabilize seed per round and canonicalize board order so initial unit coordinates don't shift RNG sampling.
            layoutReq["seed"] = 1009 * round;
            if (layoutReq["board"] is JsonArray rawBoard && rawBoard.Count > 1)
            {
                var boardByUid = targetUnits.Where(u => u.OrigFromCell.Zone == "board" || !fieldUid.HasValue || u.Uid != fieldUid.Value)
                    .ToDictionary(u => u.Uid);
                var sorted = rawBoard.OfType<JsonObject>()
                    .OrderBy(o => o["uid"] is JsonValue uv && uv.TryGetValue<int>(out int id) && boardByUid.TryGetValue(id, out var tu) ? tu.Key : "", StringComparer.Ordinal)
                    .ThenBy(o => o["uid"] is JsonValue uv && uv.TryGetValue<int>(out int id) && boardByUid.TryGetValue(id, out var tu) ? tu.OrigFromCell.Row : 0)
                    .ThenBy(o => o["uid"] is JsonValue uv && uv.TryGetValue<int>(out int id) && boardByUid.TryGetValue(id, out var tu) ? tu.OrigFromCell.Col : 0)
                    .Select(o => o.DeepClone())
                    .ToArray();
                layoutReq["board"] = new JsonArray(sorted);
            }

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
                if (col is < 0 or > 6 || row is < 0 or > 3) continue;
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

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _layoutCache.Clear();
            _activeProcess?.Dispose();
            _activeProcess = null;
            _activeKey = null;
        }
    }
}

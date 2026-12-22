using System.Diagnostics;
using System.Text.Json;
using ASPAssistant.Core;
using ASPAssistant.Core.Models;
using ASPAssistant.Core.Placement;
using ASPAssistant.Core.Services;

namespace StrongholdAssistant.Host;

internal sealed partial class AlphaArkShopPolicy : IDisposable
{
    private const int BoardCols = 7;
    private const int BoardRows = 4;
    private const int MaxBoardCol = BoardCols - 1;
    private const int MaxBoardRow = BoardRows - 1;
    private const int BenchSlots = 10;
    private const int BagSlots = 5;
    private const int ShopSlots = 6;
    private const int MinRound = 1;
    private const int MaxRound = 15;
    private const int MinLevel = 1;
    private const int MaxLevel = 6;
    private const int MaxDeployCap = 12;
    private const int MaxCardChoices = 6;
    private const int BoardUidBase = 200;
    private const int BenchUidBase = 100;
    private const int BagUidBase = 300;
    private const int DefaultMaxFoldedSteps = 12;
    private const int MaxFoldedLinkSteps = 8;
    private const int MaxPredictBudgetMs = 2500;
    private const int MaxMidshopFieldLayouts = 2;
    private const int RoundSeedMultiplier = 1009;

    private static bool IsBudgetExceeded(Stopwatch? budget) =>
        budget is not null && budget.ElapsedMilliseconds >= MaxPredictBudgetMs;

    private readonly object _gate = new();
    private readonly AlphaArkLayoutCache _layoutCache = new();
    private AlphaArkProcess? _activeProcess;
    private string? _activeKey;
    private bool _disposed;

    private int _matchGeneration;
    private AlphaArkRankBuildResult? _lastSeat;

    internal void ResetMatch()
    {
        lock (_gate)
        {
            _matchGeneration++;
            _lastSeat = null;
        }
        _layoutCache.Clear();
    }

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
                _lastSeat = null;
                _activeProcess = new AlphaArkProcess(descriptor, variantDir);
                _activeKey = key;
            }
            return _activeProcess;
        }
    }

    private (AlphaArkProcess? Process, AlphaArkCatalog? Catalog, AlphaArkModelMetadata? Metadata, string? ErrorReason)
        TryAcquireEngineContext(string variant, string? configuredDir, string logPrefix)
    {
        var status = AlphaArkRuntime.CheckStatus(variant, configuredDir);
        if (!status.Available || status.Directory is null)
            return (null, null, null, "alphaArkUnavailable");

        var process = GetOrStartProcess(variant, status.Directory);
        if (process is null)
            return (null, null, null, "alphaArkUnavailable");

        try
        {
            var catalog = process.EnsureCatalog();
            var metadata = AlphaArkModelMetadata.Load(status.Directory);
            return (process, catalog, metadata, null);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or TimeoutException)
        {
            AppLogger.Error("AlphaArk", $"{logPrefix} {variant}: {ex.Message}");
            return (null, null, null, "alphaArkError");
        }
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
        int generation;
        lock (_gate) generation = _matchGeneration;
        var (process, catalog, metadata, errorReason) = TryAcquireEngineContext(variant, configuredDir, "Catalog failed for");
        if (process is null || catalog is null || metadata is null)
            return new(revision, variant, "unavailable", [errorReason!], null, null);

        var built = BuildRankRequest(state, context, catalog, covenantIdToName, metadata, variant);
        if (built.Request is null)
            return new(revision, variant, "unavailable", built.MissingInputs.ToArray(), null, null);

        if (isStale?.Invoke() == true)
            return new(revision, variant, "unavailable", ["stale"], null, null);
        lock (_gate)
        {
            if (_disposed || generation != _matchGeneration || process != _activeProcess)
                return new(revision, variant, "unavailable", ["stale"], null, null);
            // Only an observed seat belongs here, never a speculative link, placement or buy step.
            _lastSeat = built;
        }
        return EvaluateRankAdvice(revision, variant, process, metadata, built, operatorNameToCharId, endLayoutLabel: null, _layoutCache, isStale);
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
        var (process, catalog, metadata, errorReason) = TryAcquireEngineContext(variant, configuredDir, "Catalog failed for collapsed");
        if (process is null || catalog is null || metadata is null)
            return new(revision, variant, "unavailable", [errorReason!], null, null);

        bool freeRefreshKnownZero = context.FreeRefreshCount == 0
            || (context.FreeRefreshCount is null && state.RefreshCost.Value is > 0);
        bool finishedSpending = state.Money.Value == 0 && freeRefreshKnownZero;
        if (finishedSpending)
        {
            var built = BuildSeatRequest("rank", explicitRound: null, requireEconomy: true, includeShop: false,
                state, context, catalog, metadata, covenantIdToName);
            if (built.Request is null)
            {
                // Only report shopClosed when shop level itself is unreadable; a 0-gold sold-out shop
                // missing units/economy should report its real missing inputs without fabricating shopClosed.
                string[] missing = state.Level.Value is null
                    ? built.MissingInputs.Append("shopClosed").Distinct(StringComparer.Ordinal).ToArray()
                    : built.MissingInputs.ToArray();
                return new(revision, variant, "unavailable", missing, null, null);
            }

            return EvaluateRankAdvice(revision, variant, process, metadata, built, operatorNameToCharId, endLayoutLabel: "结束回合（已标出最终站位）", _layoutCache, isStale);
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
            {
                var budget = Stopwatch.StartNew();
                layoutMoves = ResolveLayoutMoves(layoutBuilt.Request, layoutBuilt, req => process.Call(req), variant,
                    fieldUid: null, _layoutCache, isStale, budget, out _);
            }
        }

        return new(revision, variant, "unavailable", ["shopClosed"], null, null, Moves: layoutMoves);
    }

    private static ShopAdvice EvaluateRankAdvice(
        long revision,
        string variant,
        AlphaArkProcess process,
        AlphaArkModelMetadata metadata,
        AlphaArkRankBuildResult built,
        IReadOnlyDictionary<string, string>? operatorNameToCharId,
        string? endLayoutLabel,
        AlphaArkLayoutCache layoutCache,
        Func<bool>? isStale = null)
    {
        var budget = Stopwatch.StartNew();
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

        // AlphaArk 的 Act::Link(source, target) 是引擎内部纯内存摆位关联记录（游戏里没有“建立连携”按钮，
        // 上游 alphaark_live.py 也是直接写入 links 后继续推理）；自动折算掉虚拟 link 步并把 links 传给后续 rank/layout。
        (built, rankResult, ranked) = FoldInternalLinkSteps(built, rankResult, ranked, req => process.Call(req), isStale, budget);
        if (isStale?.Invoke() == true)
            return new(revision, variant, "unavailable", ["stale"], null, null);
        if (ranked.Length == 0)
            return new(revision, variant, "unavailable", [.. built.MissingInputs, "onlyEndRound"], null, null);

        bool IsVerifiedPurchase(JsonElement row) => GetActionKind(row) is not ("buy" or "offer")
            || (ResolveAuthoritativeCardPrice(row, built) is int price
                && built.Request!["money"]?.GetValue<int>() is int money && price <= money);
        if (!IsVerifiedPurchase(ranked[0]))
            return new(revision, variant, "unavailable", [.. built.MissingInputs, "shopPrice"], null, null);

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
        ShopAdviceStep[]? planSteps = null;
        string? placementPhase = null;
        bool engineFaulted = false;
        bool fullLayoutAttempted = false;
        if (topKind is "field" or "bench")
        {
            var (folded, stopAction) = FoldPlacementPlanWithStop(ranked[0], built, req => process.Call(req),
                DefaultMaxFoldedSteps, layoutCache, variant, isStale, budget, out engineFaulted);
            if (folded.StopKind == "stale")
                return new(revision, variant, "unavailable", ["stale"], null, null);
            placementPhase = folded.StopKind == "end" ? "final" : "midshop";
            if (folded.FoldedSteps >= 1 && folded.Label is not null)
            {
                var (baseAction, _) = MapAction(ranked[0], built, operatorNameToCharId, process, enrichLayout: false, layoutCache: layoutCache, variant: variant);
                topAction = baseAction with { Label = folded.Label };
                topMoves = folded.Moves;
            }
            else
            {
                (topAction, topMoves) = MapAction(ranked[0], built, operatorNameToCharId, process, enrichLayout: true,
                    layoutCache, variant, isStale, budget, out bool mapFaulted, out fullLayoutAttempted);
                engineFaulted |= mapFaulted;
            }
            planSteps = BuildStopPlanSteps(stopAction, folded.StopKind, built);
        }
        else
        {
            (topAction, topMoves) = MapAction(ranked[0], built, operatorNameToCharId, process, enrichLayout: true,
                layoutCache, variant, isStale, budget, out engineFaulted, out fullLayoutAttempted);
            if (topKind == "end")
            {
                placementPhase = "final";
                if (endLayoutLabel is not null && topMoves is { Length: > 0 })
                    topAction = topAction with { Label = endLayoutLabel };
            }
            else if (topKind is "buy" or "offer")
            {
                var (intent, intentDetail, buyPlanSteps) = EnrichBuyIntentAndPlan(
                    ranked[0], topKind, built, req => process.Call(req), isStale, MaxBuyLookaheadSteps, budget, out bool buyFaulted);
                engineFaulted |= buyFaulted;
                if (intent is not null || intentDetail is not null)
                    topAction = topAction with { Intent = intent, IntentDetail = intentDetail };
                planSteps = buyPlanSteps;
            }
            else if (topKind == "sell")
            {
                planSteps = EnrichSellPlan(ranked[0], built, metadata, req => process.Call(req), isStale, MaxBuyLookaheadSteps, budget, out bool sellFaulted);
                engineFaulted |= sellFaulted;
            }
        }

        if (isStale?.Invoke() == true)
            return new(revision, variant, "unavailable", ["stale"], null, null);

        // Always compute AlphaArk's board layout when at least one unit is on board so placement hints never vanish while buying/refreshing.
        if (topMoves is null && !fullLayoutAttempted && !engineFaulted && !IsBudgetExceeded(budget)
            && built.Map.Length > 0 && built.BoardCount > 0)
        {
            topMoves = ResolveLayoutMoves(built.Request!, built, req => process.Call(req), variant,
                fieldUid: null, layoutCache, isStale, budget, out _);
        }
        var candidates = ranked.Where(IsVerifiedPurchase).Take(3)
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
            topMoves,
            planSteps,
            placementPhase);
    }

    internal static (AlphaArkRankBuildResult Built, JsonElement RankResult, JsonElement[] Ranked) FoldInternalLinkSteps(
        AlphaArkRankBuildResult built,
        JsonElement initialRankResult,
        JsonElement[] initialRanked,
        Func<System.Text.Json.Nodes.JsonObject, JsonElement> callEngine,
        Func<bool>? isStale = null,
        Stopwatch? budget = null)
    {
        var curBuilt = built;
        var curResult = initialRankResult;
        var curRanked = initialRanked;
        if (curBuilt.Request is null || curRanked.Length == 0 || GetActionKind(curRanked[0]) != "link")
            return (curBuilt, curResult, curRanked);

        System.Text.Json.Nodes.JsonObject? simReq = null;
        var seenSources = new HashSet<int>();
        for (int step = 0; step < MaxFoldedLinkSteps; step++)
        {
            if (curRanked.Length == 0 || GetActionKind(curRanked[0]) != "link")
                break;
            if (isStale?.Invoke() == true || IsBudgetExceeded(budget))
                break;
            var (sourceUid, targetUid) = GetActionLinkUids(curRanked[0]);
            if (sourceUid < 0 || targetUid < 0 || !seenSources.Add(sourceUid))
                break;

            simReq ??= curBuilt.Request.DeepClone().AsObject();
            var links = simReq["links"] as System.Text.Json.Nodes.JsonArray ?? new System.Text.Json.Nodes.JsonArray();
            simReq["links"] = links;
            bool replaced = false;
            for (int i = 0; i < links.Count; i++)
            {
                if (links[i] is System.Text.Json.Nodes.JsonArray pair && pair.Count >= 2
                    && pair[0] is System.Text.Json.Nodes.JsonValue sv && sv.TryGetValue<int>(out int existingSrc)
                    && existingSrc == sourceUid)
                {
                    links[i] = new System.Text.Json.Nodes.JsonArray(sourceUid, targetUid);
                    replaced = true;
                    break;
                }
            }
            if (!replaced)
                links.Add(new System.Text.Json.Nodes.JsonArray(sourceUid, targetUid));
            // 同步写入 alphaark_cpu.rs:420 要求的 linked 掩码，防止同一源干员在后续 rank 中反复切换目标死循环。
            var linked = simReq["linked"] as System.Text.Json.Nodes.JsonArray ?? new System.Text.Json.Nodes.JsonArray();
            simReq["linked"] = linked;
            if (!ReadIntSet(linked).Contains(sourceUid))
                linked.Add(sourceUid);
            IncrementSteps(simReq);

            JsonElement nextResult;
            try { nextResult = callEngine(simReq); }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or TimeoutException)
            {
                AppLogger.Warn("AlphaArk", $"Fold link step {step + 1} failed: {ex.Message}");
                break;
            }
            var nextRanked = SortRanked(nextResult);
            if (nextRanked.Length == 0)
                break;
            curBuilt = curBuilt with { Request = simReq };
            curResult = nextResult;
            curRanked = nextRanked;
        }
        return (curBuilt, curResult, curRanked);
    }

    public AdaptAdvice PredictCards(
        string variant,
        string? configuredDir,
        MatchState state,
        AdaptReading page,
        int round)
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

        if (round is < MinRound or > MaxRound)
            return Unavailable("当前回合未识别，无法推荐");


        var status = AlphaArkRuntime.CheckStatus(variant, configuredDir);
        if (!status.Available || status.Directory is null)
            return Unavailable(status.Reason ?? "AlphaArk 引擎不可用");

        var process = GetOrStartProcess(variant, status.Directory);
        if (process is null)
            return Unavailable("AlphaArk 引擎已关闭");

        var metadata = AlphaArkModelMetadata.Load(status.Directory);
        AlphaArkRankBuildResult? previous;
        lock (_gate) previous = process == _activeProcess ? _lastSeat : null;
        var (cardReq, slots, missing, fatal) = BuildCardRequest(state, page, metadata, previous);
        if (cardReq is null)
        {
            string reason = fatal switch
            {
                "availability" => "无法核实机变选项是否可选，请手动选择",
                "noReadableCards" => "当前选项未能识别或不在模型目录中",
                "economy" => "尚未读到完整的回合、等级、余额或生命值",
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

        var seen = new HashSet<int>();
        foreach (var row in rankedEl.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || GetActionKind(row) != "card"
                || !row.TryGetProperty("idx", out var index) || index.ValueKind != JsonValueKind.Number
                || !index.TryGetInt32(out int ordinal) || ordinal < 0 || ordinal >= slots.Length || !seen.Add(ordinal)
                || !row.TryGetProperty("logit", out var score) || score.ValueKind != JsonValueKind.Number || !double.IsFinite(score.GetDouble()))
                return Unavailable("AlphaArk 返回了无效的机变选项", missing);
        }
        var ranked = SortRanked(result);

        if (ranked.Length == 0)
            return Unavailable("没有可用的推荐结果", missing);

        double maxLogit = ranked[0].GetProperty("logit").GetDouble();
        double sumExp = ranked.Sum(el => Math.Exp(el.GetProperty("logit").GetDouble() - maxLogit));
        int rank = 0;
        foreach (var el in ranked)
        {
            int idx = slots[GetActionIdx(el)];
            double logit = el.GetProperty("logit").GetDouble();
            double share = Math.Exp(logit - maxLogit) / sumExp;
            baseCards[idx] = baseCards[idx] with { ClearRate = null, ReachedRound = null, Rank = ++rank, Logit = logit, Share = share };
        }

        if (missing.Count > 0)
            assumptions.Add($"缺失输入（由引擎内部处理或留空）：{string.Join("、", missing)}");
        return new("ok", null, round, page.Family, engineLabel, baseCards, assumptions.ToArray(), Engine: variant);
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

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
    private const int MaxPredictBudgetMs = 2500;
    private const int MaxMidshopFieldLayouts = 2;
    private const int RoundSeedMultiplier = 1009;
    private const int DisplayColOffset = 3;

    private static bool IsBudgetExceeded(Stopwatch? budget) =>
        budget is not null && budget.ElapsedMilliseconds >= MaxPredictBudgetMs;

    private readonly object _gate = new();
    private readonly AlphaArkLayoutCache _layoutCache = new();
    private AlphaArkProcess? _activeProcess;
    private string? _activeKey;
    private bool _disposed;

    internal void ClearLayoutCache() => _layoutCache.Clear();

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
        var (process, catalog, metadata, errorReason) = TryAcquireEngineContext(variant, configuredDir, "Catalog failed for");
        if (process is null || catalog is null || metadata is null)
            return new(revision, variant, "unavailable", [errorReason!], null, null);

        var built = BuildRankRequest(state, context, catalog, covenantIdToName, metadata);
        if (built.Request is null)
            return new(revision, variant, "unavailable", built.MissingInputs.ToArray(), null, null);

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
            topMoves,
            planSteps,
            placementPhase);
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

        if (round is < MinRound or > MaxRound)
            return Unavailable("当前回合未识别，无法推荐");
        if (state.Level.Value is not int level || level is < MinLevel or > MaxLevel)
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

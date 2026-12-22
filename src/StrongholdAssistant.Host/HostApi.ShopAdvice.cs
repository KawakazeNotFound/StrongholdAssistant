using System.Text.Json;
using ASPAssistant.Core.Models;
using Microsoft.ML.OnnxRuntime;

namespace StrongholdAssistant.Host;

public sealed partial class HostApi
{
    private Lazy<ShopPolicy> _shopPolicy = null!;
    private AlphaArkShopPolicy _alphaArkPolicy = null!;
    private readonly object _shopModelGate = new();
    private string? _shopAdviceKey;
    private ShopAdvice? _lastShopAdvice;
    private long _shopRevision;
    private bool _shopClosed;
    private bool _shopEconomyStable;
    private bool _alphaArkShopStable;
    private bool _alphaArkShopCurrentlyOpen;
    private int _alphaArkUnstableFrames;
    private string? _lastReadyShopSignature;
    private int? _lastReadyRound;
    private (int Round, int Value)? _lastKnownRemainingDeploy;
    private RestReading? _priorAdviceRest;
    private string? _priorAdviceMode;
    private int? _equipmentSlot;
    private int? _shopInitialHp;
    private MatchState? _countedShop;
    private int? _countedRound;
    private RestReading? _openingShopFrame, _pendingShopFrame;
    private bool _roundActionsComplete;
    private (int Round, int Hp)? _adviceHp;
    private int _shopActions, _shopBuys, _shopSells, _shopRefreshes;
    private readonly Dictionary<int, (int? Loss, int? Leaks)> _shopHistory = [];
    private string ActiveShopModelId => AlphaArkRuntime.IsAlphaArkEngine(Settings.ShopAdviceEngine)
        ? Settings.ShopAdviceEngine
        : ShopPolicy.ModelId;
    private bool AdviceMode => Settings.ShopAdvice && (
        AlphaArkRuntime.IsAlphaArkEngine(Settings.ShopAdviceEngine)
        || Match.Mode?.Id is string id
            && id.StartsWith("mode_single_", StringComparison.Ordinal)
            && int.TryParse(id.AsSpan(12), out int n) && n is >= 1 and <= 20);

    public ShopAdviceEngineStatus[] GetShopAdviceEngines()
    {
        var sp3Path = Path.Combine(_dataDirectory, "models", "garrison-sp3", "sp3.onnx");
        var sp3 = File.Exists(sp3Path)
            ? new ShopAdviceEngineStatus("garrison-sp3", "garrison-sp3（单人规程）", true, Version: ShopPolicy.ModelId, Directory: Path.GetDirectoryName(sp3Path))
            : new ShopAdviceEngineStatus("garrison-sp3", "garrison-sp3（单人规程）", false, Reason: "缺少 sp3.onnx", Directory: Path.GetDirectoryName(sp3Path));
        string configured = Settings.AlphaArkModelsDir;
        return [sp3, .. AlphaArkRuntime.Descriptors.Select(d => AlphaArkRuntime.CheckStatus(d.Id, configured))];
    }

    // 清除也是带版本的消息，订阅端能忽略排队中的旧建议。
    internal void LeaveAdviceShop(bool interrupted = true, bool clearMessage = true)
    {
        ShopAdvice? cleared = null;
        lock (_fieldGate)
        {
            if (interrupted)
            {
                _countedShop = null;
                _equipmentSlot = null;
                _openingShopFrame = _pendingShopFrame = null;
                _roundActionsComplete = false;
            }
            _priorAdviceRest = null;
            _shopEconomyStable = false;
            _alphaArkShopStable = false;
            if (clearMessage) cleared = ClearShopAdviceLocked();
        }
        NotifyShopAdviceCleared(cleared);
    }

    private (ShopAdvice Advice, string Engine)? PublishAlphaArkStatusLocked(string reason)
    {
        if (_shopClosed || !Settings.ShopAdvice || !AlphaArkRuntime.IsAlphaArkEngine(Settings.ShopAdviceEngine))
            return null;
        string engine = Settings.ShopAdviceEngine;
        string statusKey = $"status:{engine}:{reason}";
        if (_shopAdviceKey == statusKey) return null;
        _shopAdviceKey = statusKey;
        _lastShopAdvice = null;
        var advice = new ShopAdvice(++_shopRevision, engine, "unavailable", [reason], null, null);
        return (advice, engine);
    }

    private void NotifyAlphaArkStatus((ShopAdvice Advice, string Engine)? pending, string? reason)
    {
        if (pending is not { } p) return;
        ASPAssistant.Core.AppLogger.Info("AlphaArk", $"engine={p.Engine} status=unavailable reason={reason}");
        Changed?.Invoke("shopAdvice", p.Advice);
    }

    internal void PublishAlphaArkStatus(string reason)
    {
        (ShopAdvice Advice, string Engine)? pending;
        lock (_fieldGate) pending = PublishAlphaArkStatusLocked(reason);
        NotifyAlphaArkStatus(pending, reason);
    }

    private ShopAdvice? ClearShopAdviceLocked()
    {
        if (_shopAdviceKey == null && _lastShopAdvice == null) return null;
        _shopAdviceKey = null;
        _lastShopAdvice = null;
        _alphaArkShopCurrentlyOpen = false;
        _alphaArkUnstableFrames = 0;
        _lastReadyShopSignature = null;
        _lastReadyRound = null;
        return new ShopAdvice(++_shopRevision, ActiveShopModelId, "unavailable", [], null, null);
    }

    private void NotifyShopAdviceCleared(ShopAdvice? cleared)
    {
        if (cleared is null) return;
        Changed?.Invoke("shopAdvice", cleared);
        ClearAlphaArkPlacement(cleared.StateRevision);
    }

    internal void ClearShopAdvice()
    {
        ShopAdvice? cleared;
        lock (_fieldGate) cleared = ClearShopAdviceLocked();
        NotifyShopAdviceCleared(cleared);
    }

    private bool IsShopRevisionStale(long revision)
    {
        lock (_fieldGate) return revision != _shopRevision || _shopClosed;
    }

    private void ResetShopHistory()
    {
        _countedRound = _shopInitialHp = null;
        _matchHp = null;
        _battleRound = null;
        _adviceHp = null;
        _priorAdviceMode = null;
        _lastKnownRemainingDeploy = null;
        _shopHistory.Clear();
        _alphaArkPolicy?.ClearLayoutCache();
        LeaveAdviceShop();
    }

    private static bool SameShopFrame(RestReading a, RestReading b) =>
        a.Economy.Round == b.Economy.Round && a.Economy.Money == b.Economy.Money && a.Economy.Level == b.Economy.Level
        && a.Economy.UpgradeCost == b.Economy.UpgradeCost && a.Economy.RefreshCost == b.Economy.RefreshCost
        && a.Economy.Frozen == b.Economy.Frozen && a.Cards.SequenceEqual(b.Cards) && a.Empty.SequenceEqual(b.Empty);

    private static bool SameAlphaArkShopFrame(RestReading a, RestReading b) =>
        a.Economy.Round == b.Economy.Round && a.Economy.Money == b.Economy.Money
        && a.Economy.Level == b.Economy.Level && a.Cards.SequenceEqual(b.Cards) && a.Empty.SequenceEqual(b.Empty);

    internal void RecordAdviceHp(int round, int hp)
    {
        if (round == 1 && hp > 0) _shopInitialHp ??= hp;
        if (_adviceHp is { } previous && round == previous.Round + 1)
            _shopHistory[previous.Round] = (Math.Max(0, previous.Hp - hp), _shopHistory.GetValueOrDefault(previous.Round).Leaks);
        _adviceHp = (round, hp);
    }

    private void CountShop(MatchState state)
    {
        int round = state.Round.Value!.Value;
        if (_countedRound == round && ReferenceEquals(_countedShop, state)) return;
        if (_countedRound != round)
        {
            _countedShop = null;
            _countedRound = round;
            _equipmentSlot = null;
            _shopBuys = _shopSells = _shopActions = _shopRefreshes = 0;
            // 切自上一战，首个完整货架经复读且未售出过商品。中途打开助手不能确证起点。
            int first = Array.FindIndex(state.Shop, c => c.Kind.Value == "equipment");
            _roundActionsComplete = _openingShopFrame != null && first >= 0
                && state.Shop.Skip(first).All(c => c.Bought.Value == false) && Holdings(state) != null;
        }
        _openingShopFrame = _pendingShopFrame = null;
        if (_countedShop is { } prev)
        {
            var pairs = prev.Shop.Zip(state.Shop).ToArray();
            var purchases = pairs.Where(p => p.First.Bought.Value == false && p.Second.Bought.Value == true).ToArray();
            int upgrades = Math.Max(0, (state.Level.Value - prev.Level.Value) ?? 0);
            bool refreshed = upgrades == 0 && pairs.Any(p => p.Second.Bought.Value == false
                && p.Second.Card.Value?.Id.Value is string current && (p.First.Bought.Value == true
                    || p.First.Card.Value?.Id.Value is string prior && prior != current));
            int bought = refreshed ? 0 : purchases.Length;
            _shopBuys += bought; _shopActions += bought + upgrades;
            if (refreshed) { _shopRefreshes++; _shopActions++; _equipmentSlot = null; }
            if (prev.Frozen.Value == false && state.Frozen.Value == true) _shopActions++;
            int? spent = prev.Money.Value - state.Money.Value;
            int? expected = (refreshed ? prev.RefreshCost.Value : 0) + (upgrades > 0 ? prev.UpgradeCost.Value : 0);
            foreach (var p in purchases) expected += p.First.Price.Value;
            var before = Holdings(prev);
            var after = Holdings(state);
            bool sold = bought == 0 && !refreshed && upgrades == 0 && spent < 0 && before != null && after != null
                && before.Count == after.Count + 1 && after.All(before.Remove);
            if (sold) { _shopSells++; _shopActions++; }
            // 合成、奖励、跨帧复合动作可能改变库存或费用。保留可证明的计数，撤销完整标记。
            else
            {
                foreach (var p in purchases.Where(p => p.First.Kind.Value == "operator"))
                    before?.Add((p.First.Card.Value?.Id.Value, false));
                if (before == null || after == null || before.Count != after.Count || !after.All(before.Remove)
                    || !expected.HasValue || spent != expected || upgrades > 1 || refreshed && purchases.Length > 0)
                    _roundActionsComplete = false;
            }
        }
        _countedShop = state;
        int equipmentSlot = Array.FindIndex(state.Shop, c => c.Kind.Value == "equipment");
        if (equipmentSlot >= 0) _equipmentSlot = equipmentSlot;
    }

    private static List<(string?, bool?)>? Holdings(MatchState state)
    {
        if (state.Units.Value is not { } units || units.Any(u => u.Operator.Value?.Id.Value == null || u.Elite.Value == null)) return null;
        return units.Select(u => (u.Operator.Value!.Id.Value, u.Elite.Value)).ToList();
    }

    private static string? CurrentAlphaArkShopSignature(RestReading? rest) =>
        rest is null ? null : $"{rest.Economy.Round}|{string.Join(",", rest.Cards.Select(c => $"{c.Slot}:{c.Name}:{c.Price}"))}";

    internal ShopContext ShopInputs(MatchState state)
    {
        int round = state.Round.Value!.Value;
        CountShop(state);
        // 只接受正在追踪的阵容。多个核心目标没有主次标注时，不按数组顺序替玩家决定。
        var goals = _trackingStage is { GoalsInferred: false } stage
            ? stage.Goals.Where(g => g.Level > 0).Select(g => g.Id).Distinct().ToArray() : [];
        var core = goals.Where(id => _covenants.Any(c => c.BondType == "SEASON" && _ids[c.Name] == id)).ToArray();
        var secondary = goals.Where(id => _covenants.Any(c => c.BondType != "SEASON" && _ids[c.Name] == id)
            && !Match.Covenants.Any(c => c.Id == id && c.Incomplete)).ToArray();
        int? cap = state.Units.Value?.Count(u => u.Zone.Value == "board") + _matchRest?.Economy.RemainingDeploy;
        var history = Enumerable.Range(1, 3).Select(k => _shopHistory.GetValueOrDefault(round - k)).ToArray();
        return new(_shopInitialHp, core.Length == 1 ? core[0] : null, secondary.Length == 1 ? secondary[0] : null,
            _shopActions, _shopBuys, _shopRefreshes, cap, history.Select(h => h.Loss).ToArray(), history.Select(h => h.Leaks).ToArray(),
            _equipmentSlot, _roundActionsComplete, _shopSells, _matchRest?.Economy.FreeRefreshCount,
            _matchRest?.IsPromoOffer ?? false);
    }

    internal Task UpdateShopAdviceAsync()
    {
        bool delegateCollapsed = false;
        bool shouldRun = false;
        ShopAdvice? cleared = null;
        (ShopAdvice Advice, string Engine)? statusPending = null;
        string? statusReason = null;
        string engine = "";
        string modelsDir = "";
        bool useAlphaArk = false;
        MatchState state = null!;
        ShopContext context = null!;
        string? readySig = null;
        int? readyRound = null;
        long revision = 0;
        lock (_fieldGate)
        {
            if (_shopClosed || !AdviceMode)
            {
                cleared = ClearShopAdviceLocked();
            }
            else
            {
                engine = Settings.ShopAdviceEngine;
                modelsDir = Settings.AlphaArkModelsDir;
                useAlphaArk = AlphaArkRuntime.IsAlphaArkEngine(engine);
                bool ready = true;
                if (useAlphaArk)
                {
                    if (_matchRest?.Economy is not { IsRest: true, Round: not null })
                    {
                        cleared = ClearShopAdviceLocked();
                        ready = false;
                    }
                    else if (!_alphaArkShopStable)
                    {
                        ready = false;
                        if (!Volatile.Read(ref _alphaArkShopCurrentlyOpen))
                        {
                            delegateCollapsed = true;
                        }
                        else
                        {
                            string? currentSig = CurrentAlphaArkShopSignature(_matchRest);
                            bool keepWhileUnstable = _lastShopAdvice?.Status == "ready" && currentSig != null
                                && string.Equals(currentSig, _lastReadyShopSignature, StringComparison.Ordinal)
                                && ++_alphaArkUnstableFrames < 3;
                            if (!keepWhileUnstable)
                            {
                                statusReason = _matchRest.Economy.Money is null || _matchRest.Economy.Level is null
                                    ? "economy" : "shopWaiting";
                                statusPending = PublishAlphaArkStatusLocked(statusReason);
                            }
                        }
                    }
                    else
                    {
                        _alphaArkUnstableFrames = 0;
                    }
                }
                else if (_priorAdviceMode != Match.Mode?.Id || !_shopEconomyStable || _phase != "rest" || _matchRest?.Economy.Round == null)
                {
                    cleared = ClearShopAdviceLocked();
                    ready = false;
                }
                if (ready)
                {
                    state = GetMatchState();
                    context = ShopInputs(state);
                    var key = JsonSerializer.Serialize(new { engine, modelsDir, state, context }, JsonOptions);
                    if (_shopAdviceKey != key)
                    {
                        bool keepReadyWhileUpdating = useAlphaArk && _lastShopAdvice?.Status == "ready" && _lastReadyRound == state.Round.Value;
                        readySig = useAlphaArk ? CurrentAlphaArkShopSignature(_matchRest) : null;
                        readyRound = state.Round.Value;
                        if (!keepReadyWhileUpdating)
                        {
                            bool shopOpen = _alphaArkShopCurrentlyOpen;
                            cleared = ClearShopAdviceLocked();
                            _alphaArkShopCurrentlyOpen = shopOpen;
                        }
                        _shopAdviceKey = key;
                        revision = ++_shopRevision;
                        shouldRun = true;
                    }
                }
            }
        }
        if (delegateCollapsed) return UpdateCollapsedAlphaArkPlacementAsync();
        NotifyAlphaArkStatus(statusPending, statusReason);
        if (!shouldRun)
        {
            NotifyShopAdviceCleared(cleared);
            return Task.CompletedTask;
        }
        if (cleared is not null)
        {
            Changed?.Invoke("shopAdvice", cleared);
            ClearAlphaArkPlacement(revision);
        }
        return Task.Run(() =>
        {
            ShopAdvice advice;
            lock (_shopModelGate)
            {
                lock (_fieldGate) if (revision != _shopRevision || _shopClosed) return;
                if (useAlphaArk)
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    try { advice = _alphaArkPolicy.Predict(revision, engine, modelsDir, state, context, _names, _operatorCharIds, () => IsShopRevisionStale(revision)); }
                    catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or TimeoutException)
                    {
                        ASPAssistant.Core.AppLogger.Error("AlphaArk", $"Predict failed engine={engine}: {ex.Message}");
                        advice = new(revision, engine, "unavailable", ["alphaArkError"], null, null);
                    }
                    clock.Stop();
                    if (advice.Status == "ready" && advice.Action is { } act)
                    {
                        string missingSuffix = advice.MissingInputs.Length > 0
                            ? $" missing=[{string.Join(",", advice.MissingInputs)}]"
                            : "";
                        ASPAssistant.Core.AppLogger.Info("AlphaArk",
                            $"engine={engine} r={state.Round.Value} lv={state.Level.Value} money={state.Money.Value} action={act.Kind} label=\"{act.Label}\" share={advice.Preference?.TopShare:P1} elapsedMs={clock.ElapsedMilliseconds}{missingSuffix}");
                    }
                    else
                        ASPAssistant.Core.AppLogger.Info("AlphaArk",
                            $"engine={engine} r={state.Round.Value} lv={state.Level.Value} money={state.Money.Value} status={advice.Status} missing=[{string.Join(",", advice.MissingInputs)}] elapsedMs={clock.ElapsedMilliseconds}");
                }
                else
                {
                    try { advice = _shopPolicy.Value.Predict(revision, state, context); }
                    catch (Exception ex) when (ex is IOException or JsonException or OnnxRuntimeException)
                    { advice = new(revision, ShopPolicy.ModelId, "unavailable", ["model"], null, null); }
                }
            }
            CompleteShopAdvicePublish(revision, advice, useAlphaArk, readySig, readyRound, dedupeContent: false, collapsed: false);
        });
    }

    private void CompleteShopAdvicePublish(
        long revision,
        ShopAdvice advice,
        bool useAlphaArk,
        string? readySig,
        int? readyRound,
        bool dedupeContent,
        bool collapsed)
    {
        bool emit;
        lock (_fieldGate)
        {
            if (revision != _shopRevision || _shopClosed) return;
            emit = !dedupeContent || !SameAdviceContent(_lastShopAdvice, advice);
            _lastShopAdvice = advice;
            if (advice.Status == "ready")
            {
                _lastReadyShopSignature = readySig;
                _lastReadyRound = readyRound;
            }
            else
            {
                _lastReadyShopSignature = null;
                _lastReadyRound = null;
            }
        }
        if (emit) Changed?.Invoke("shopAdvice", advice);
        if (!useAlphaArk) return;
        if (advice is { Moves: { Length: > 0 } moves })
        {
            string placementLabel;
            if (advice.Status == "ready")
            {
                if (collapsed)
                {
                    placementLabel = advice.Action?.Label ?? "推荐站位";
                }
                else
                {
                    string actionLabel = advice.Action?.Label ?? advice.Action?.Kind ?? "决策";
                    placementLabel = advice.Action?.Kind is "field" or "bench" or "end"
                        ? actionLabel
                        : $"当前场上推荐站位（同时建议：{actionLabel}）";
                }
            }
            else
            {
                placementLabel = "当前场上推荐站位（展开商店后更新本步决策）";
            }
            PublishAlphaArkPlacement(moves, placementLabel, revision);
        }
        else
            ClearAlphaArkPlacement(revision);
    }

    private static bool SameAdviceContent(ShopAdvice? a, ShopAdvice b) =>
        a is not null
        && string.Equals(a.ModelId, b.ModelId, StringComparison.Ordinal)
        && string.Equals(a.Status, b.Status, StringComparison.Ordinal)
        && a.MissingInputs.SequenceEqual(b.MissingInputs, StringComparer.Ordinal)
        && a.Action == b.Action
        && a.Preference == b.Preference
        && Nullable.Equals(a.Value, b.Value)
        && (a.Candidates ?? []).SequenceEqual(b.Candidates ?? [])
        && (a.Moves ?? []).SequenceEqual(b.Moves ?? []);

    internal Task UpdateCollapsedAlphaArkPlacementAsync()
    {
        bool shouldRun = false;
        ShopAdvice? cleared = null;
        (ShopAdvice Advice, string Engine)? statusPending = null;
        string? statusReason = null;
        string engine = "";
        string modelsDir = "";
        MatchState state = null!;
        ShopContext context = null!;
        int? readyRound = null;
        long revision = 0;
        lock (_fieldGate)
        {
            if (_shopClosed || !AdviceMode)
            {
                cleared = ClearShopAdviceLocked();
            }
            else
            {
                engine = Settings.ShopAdviceEngine;
                modelsDir = Settings.AlphaArkModelsDir;
                if (AlphaArkRuntime.IsAlphaArkEngine(engine))
                {
                    if (_matchRest?.Economy is not { IsRest: true, Round: not null })
                    {
                        cleared = ClearShopAdviceLocked();
                    }
                    else
                    {
                        state = GetMatchState();
                        bool finishedSpending = state.Money.Value == 0 && (_matchRest.Economy.FreeRefreshCount ?? 0) == 0;
                        bool hasBoardForLayout = state.Units.Value?.Any(u => u.Zone.Value == "board") == true
                            && !string.IsNullOrEmpty(state.MapId.Value);

                        if (!finishedSpending && !hasBoardForLayout)
                        {
                            statusReason = "shopClosed";
                            statusPending = PublishAlphaArkStatusLocked(statusReason);
                        }
                        else
                        {
                            // Do NOT call CountShop(state) when the shop is collapsed, or empty slots would overwrite shop counters.
                            int? boardCount = state.Units.Value?.Count(u => u.Zone.Value == "board");
                            if (_matchRest.Economy.RemainingDeploy is int realRd && state.Round.Value is int rdRound)
                                _lastKnownRemainingDeploy = (rdRound, realRd);
                            int? effectiveRd = _matchRest.Economy.RemainingDeploy
                                ?? (_lastKnownRemainingDeploy is { } prevRd && prevRd.Round == state.Round.Value ? prevRd.Value : null);
                            int? cap = boardCount.HasValue && effectiveRd.HasValue ? boardCount.Value + effectiveRd.Value : null;
                            context = new ShopContext(
                                _shopInitialHp,
                                null,
                                null,
                                _shopActions,
                                _shopBuys,
                                _shopRefreshes,
                                cap,
                                EquipmentSlot: _equipmentSlot,
                                RoundActionsComplete: _roundActionsComplete,
                                Sells: _shopSells,
                                FreeRefreshCount: _matchRest.Economy.FreeRefreshCount,
                                IsPromoOffer: false);

                            var unitsKey = state.Units.Value is null ? null
                                : string.Join(";", state.Units.Value
                                    .Select(u => $"{u.Zone.Value}:{u.Col.Value}:{u.Row.Value}:{u.Operator.Value?.Name.Value}:{u.Elite.Value}:{string.Join(",", (u.Equipment.Value ?? []).Select(e => $"{e.Name.Value}:{e.Elite.Value}"))}")
                                    .Order(StringComparer.Ordinal));
                            var covKey = state.Covenants.Value is null ? null
                                : string.Join(",", state.Covenants.Value
                                    .Select(c => $"{c.Id.Value}:{(c.Incomplete.Value == true ? 1 : 0)}:{c.Layers.Value ?? 0}")
                                    .Order(StringComparer.Ordinal));
                            var bagKey = state.Bag.Value is null ? null
                                : string.Join(";", state.Bag.Value
                                    .OrderBy(b => b.Slot.Value ?? -1)
                                    .Select(b => $"{b.Slot.Value}:{b.Item.Value?.Name.Value}:{b.Elite.Value}:{(b.Occluded.Value == true ? 1 : 0)}"));
                            var key = JsonSerializer.Serialize(new
                            {
                                collapsed = true,
                                engine,
                                modelsDir,
                                mode = state.ModeId.Value,
                                round = state.Round.Value,
                                map = state.MapId.Value,
                                boss = state.BossId.Value,
                                band = state.StrategyId.Value,
                                level = state.Level.Value,
                                money = state.Money.Value,
                                hp = state.Hp.Value,
                                upgrade = state.UpgradeCost.Value,
                                free = context.FreeRefreshCount,
                                cap = context.DeployCap,
                                units = unitsKey,
                                bag = bagKey,
                                covenants = covKey,
                                steps = context.Actions,
                                buys = context.Buys,
                                sells = context.Sells,
                                refreshes = context.Refreshes
                            }, JsonOptions);
                            if (_shopAdviceKey != key)
                            {
                                bool keepReadyWhileUpdating = _lastShopAdvice?.Status == "ready" && _lastReadyRound == state.Round.Value;
                                readyRound = state.Round.Value;
                                if (!keepReadyWhileUpdating) cleared = ClearShopAdviceLocked();
                                _shopAdviceKey = key;
                                revision = ++_shopRevision;
                                shouldRun = true;
                            }
                        }
                    }
                }
            }
        }
        NotifyAlphaArkStatus(statusPending, statusReason);
        if (!shouldRun)
        {
            NotifyShopAdviceCleared(cleared);
            return Task.CompletedTask;
        }
        if (cleared is not null)
        {
            Changed?.Invoke("shopAdvice", cleared);
            ClearAlphaArkPlacement(revision);
        }
        return Task.Run(() =>
        {
            ShopAdvice advice;
            lock (_shopModelGate)
            {
                lock (_fieldGate) if (revision != _shopRevision || _shopClosed) return;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    advice = _alphaArkPolicy.PredictCollapsedPlacement(
                        revision, engine, modelsDir, state, context, _names, _operatorCharIds, () => IsShopRevisionStale(revision));
                }
                catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or TimeoutException)
                {
                    ASPAssistant.Core.AppLogger.Error("AlphaArk", $"Collapsed placement failed engine={engine}: {ex.Message}");
                    advice = new(revision, engine, "unavailable", ["shopClosed"], null, null);
                }
                clock.Stop();
                ASPAssistant.Core.AppLogger.Info("AlphaArk",
                    $"collapsed engine={engine} r={state.Round.Value} money={state.Money.Value} status={advice.Status} action={advice.Action?.Kind ?? "none"} moves={advice.Moves?.Length ?? 0} elapsedMs={clock.ElapsedMilliseconds}");
            }
            CompleteShopAdvicePublish(revision, advice, useAlphaArk: true, readySig: null, readyRound, dedupeContent: true, collapsed: true);
        });
    }

    internal void CloseShopAdvice()
    {
        lock (_fieldGate) { _shopClosed = true; _shopRevision++; _lastShopAdvice = null; }
        lock (_shopModelGate)
        {
            if (_shopPolicy.IsValueCreated) _shopPolicy.Value.Dispose();
            _alphaArkPolicy?.Dispose();
        }
    }
}


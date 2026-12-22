using System.Diagnostics;
using ASPAssistant.Core.Models;
using ASPAssistant.Core.Services;

namespace StrongholdAssistant.Host;

public sealed partial class HostApi
{
    private string _phase = "unknown";
    private string? _turnId;
    private (int? Round, string Phase)? _decision;
    private long _decisionSerial;
    private object? _options;
    private MatchStrategyReader.Option[]? _visibleStrategies;
    private CollectedResult? _settlement;

    private object GetSchedule()
    {
        var match = Match;
        if (match.Mode?.Id is not { } mode) return Array.Empty<object>();
        bool Adapt(int round) => mode switch
        {
            "mode_single_funny" => false,
            "mode_multi_funny" => round is 3 or 9,
            "mode_multi_normal" => round is 6 or 9,
            _ when mode.StartsWith("mode_single_") && int.TryParse(mode.AsSpan(12), out int n) && n <= 8 => round is 6 or 9,
            _ => round is 3 or 9 or 11
        };
        return _boardRouteStore.Schedule(mode).Select(r => new { round = r.Round, boss = r.Bosses.Length > 0,
            adapt = Adapt(r.Round), enemies = _placementAdapter.PossibleEnemies(r.SpawnRound, mode, match.EnemyTypes,
                r.Bosses, match.BossId) }).ToArray();
    }

    private sealed record LastRound(int Round, int? HpChange, int? Leaks, bool? Cleared);
    private LastRound? _lastRound;
    private RestReading? _previousShop;
    private readonly ShopStateStabilizer _turnShop = new();
    private int? _battleRound;
    private long _shopStateVersion;
    private string? _lastObservedShopStateSig;
    private DateTimeOffset _lastRealShopObservedAt;
    private TaskCompletionSource _turnChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private (bool ClearAdapt, ShopAdvice? ClearedAdvice) SetPhaseLocked(
        string phase,
        int? round = null,
        object? options = null,
        CollectedResult? result = null,
        bool shopTransition = false,
        bool clearAdvice = true)
    {
        bool clearAdapt = _phase == "adapt" && phase is "rest" or "battle" or "over" && Match.AdaptAdvice is not null;
        if (phase != "rest") _previousShop = null;
        if (phase != "unknown" && phase != "rest") _turnShop.Reset();
        if (phase == "battle") _battleRound = round;
        if (_turnId != null && phase is "adapt" or "over" && (_battleRound ?? _matchHp?.Round) is int completed)
        {
            _lastRound = new(completed, null, result?.RoundLeaks ?? (_lastRound?.Round == completed ? _lastRound.Leaks : null),
                result?.Cleared ?? (_lastRound?.Round == completed ? _lastRound.Cleared : null));
            if (result?.RoundLeaks is int leaks)
                _shopHistory[completed] = (_shopHistory.GetValueOrDefault(completed).Loss, leaks);
        }
        if (phase == "rest") _battleRound = null;
        var priorResult = _decision?.Phase == "over" ? _settlement : null;
        bool decision = phase is not ("unknown" or "battle");
        if (decision && (_decision != (round, phase) || _phase != phase))
        {
            if (_decision != (round, phase))
                _turnId = (round.HasValue ? $"r{round}-" : "") + $"{phase}-{++_decisionSerial}";
            _decision = (round, phase);
            _turnChanged.TrySetResult();
            _turnChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        if (phase == "battle") _decision = null;
        _settlement = result is null ? (phase == "unknown" ? priorResult : null) : result with
        {
            Cleared = result.Cleared ?? priorResult?.Cleared, FinalHp = result.FinalHp ?? priorResult?.FinalHp,
            ReachedRound = result.ReachedRound ?? priorResult?.ReachedRound
        };
        _phase = phase;
        if (phase != "strategy") _visibleStrategies = null;
        ShopAdvice? clearedAdvice = phase != "rest" ? LeaveAdviceShopLocked(!shopTransition, clearAdvice) : null;
        _options = options;
        return (clearAdapt, clearedAdvice);
    }

    private void ClearAdaptAdvice()
    {
        MatchInfo? updated = null;
        lock (_historyGate)
        {
            if (Match.AdaptAdvice is not null)
            {
                Match = Match with { AdaptAdvice = null };
                updated = Match;
            }
        }
        if (updated is not null) Changed?.Invoke("match", updated);
    }

    private void SetPhase(string phase, int? round = null, object? options = null, CollectedResult? result = null, bool shopTransition = false, bool clearAdvice = true)
    {
        bool clearAdapt;
        ShopAdvice? clearedAdvice;
        lock (_fieldGate)
            (clearAdapt, clearedAdvice) = SetPhaseLocked(phase, round, options, result, shopTransition, clearAdvice);
        NotifyShopAdviceCleared(clearedAdvice);
        if (clearAdapt) ClearAdaptAdvice();
    }

    private async Task<object> ReadTurnAsync(Uri uri, CancellationToken token)
    {
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        if (!int.TryParse(query["wait"] ?? "0", out int seconds) || seconds < 0)
            throw new LocalApiError(400, "等待秒数无效");
        var deadline = TimeSpan.FromSeconds(Math.Min(seconds, 600));
        var clock = Stopwatch.StartNew();
        bool waitedForField = false;
        while (true)
        {
            Task changed;
            TimeSpan left;
            lock (_fieldGate)
            {
                left = deadline - clock.Elapsed;
                bool decision = _phase is not ("unknown" or "battle");
                if (left <= TimeSpan.Zero || decision && _turnId != query["after"])
                {
                    var state = GetMatchState();
                    if (_phase != "rest" || state.Units.Value != null || waitedForField)
                        return new { turnId = decision ? _turnId : null, phase = _phase, state,
                            fieldReason = _phase == "rest" && state.Units.Value == null ? FieldTimeout : null,
                            lastRound = _lastRound, options = _options,
                            result = _phase != "over" || _settlement is null ? null : new { _settlement.Cleared, _settlement.ReachedRound, hp = _settlement.FinalHp } };
                    waitedForField = true;
                    var budget = seconds == 0 || left > FirstFieldWait ? FirstFieldWait : TimeSpan.FromTicks(Math.Max(0, left.Ticks));
                    changed = WaitForFieldAsync(state.Round.Value, budget, token);
                }
                else changed = _turnChanged.Task.WaitAsync(left, token);
            }
            try { await changed; }
            catch (TimeoutException) { }
        }
    }

    public Func<bool>? PromoBannerVisible { get; set; }
    public Func<bool>? DetailVisible { get; set; }

    internal async Task ObserveBoardTurn(byte[] frame, DateTimeOffset at, EconomyReading? economy, bool main, bool visible, IReadOnlyList<ShopItem> shop)
    {
        var cards = visible ? shop.Where(c => c.SlotIndex is >= 0 and <= 5 && c.Name.Length > 0)
            .OrderBy(c => c.SlotIndex).Select(c => (c.SlotIndex, c.Name, c.Price, PriceKnown: c.PriceKnown || c.Price > 0)).ToArray() : [];
        bool promoBanner = PromoBannerVisible?.Invoke() == true;
        bool detailVisible = DetailVisible?.Invoke() == true;
        bool isPromoOffer = visible && cards.Length is >= 1 and <= 3 && (promoBanner || cards.All(c => c.PriceKnown && c.Price == 0));
        var rest = (main || promoBanner) && economy is { IsRest: true }
            ? new RestReading(economy, cards, visible ? _shopReader?.EmptySlots ?? [] : [], isPromoOffer) : null;
        bool stable = false;
        bool earlyReturn = false;
        bool clearAdapt = false;
        ShopAdvice? clearedAdvice = null;
        lock (_fieldGate)
        {
            // 截图可能早于刚结束的动作，不能用迟到的旧帧恢复已购卡或原格。
            if (at < _actionsAppliedAt) return;
            bool alphaArk = AlphaArkRuntime.IsAlphaArkEngine(Settings.ShopAdviceEngine);
            // 用户正在点击/拖拽干员或查看干员详情（休整期）：
            // 冻结当前 _matchRest、_alphaArkShopStable、_priorAdviceRest、_countedShop、建议和推荐摆法，不清空也不推进 _shopStateVersion。
            if (alphaArk && AdviceMode && economy is { IsRest: true }
                && (detailVisible || (!main && !promoBanner) || Volatile.Read(ref _autoShopTransitionInFlight) != 0)
                && (_matchRest?.Economy.Round is null || economy.Round is null || economy.Round == _matchRest.Economy.Round))
            {
                return;
            }
            string obsSig = $"{rest?.Economy.Round}|{rest?.Economy.Money}|{string.Join(",", cards.Select(c => $"{c.SlotIndex}:{c.Name}"))}";
            if (!string.Equals(obsSig, _lastObservedShopStateSig, StringComparison.Ordinal))
            {
                _lastObservedShopStateSig = obsSig;
                Interlocked.Increment(ref _shopStateVersion);
            }
            if (_priorAdviceMode != null && _priorAdviceMode != Match.Mode?.Id
                || rest?.Economy.Round < _countedRound || rest?.Economy.Round < _adviceHp?.Round)
                clearedAdvice = ResetShopHistoryLocked() ?? clearedAdvice;
            _coveredHud = null;
            _matchRest = rest;
            if (visible && rest is not null && at > _lastRealShopObservedAt)
                _lastRealShopObservedAt = at;
            if (rest?.Economy.Round is not int round)
            {
                clearedAdvice = LeaveAdviceShopLocked() ?? clearedAdvice;
                if (economy is { IsRest: false, Round: not null })
                {
                    var (ca, cl) = SetPhaseLocked("battle", economy.Round);
                    clearAdapt |= ca;
                    clearedAdvice = cl ?? clearedAdvice;
                }
                else if (economy is { IsRest: true })
                {
                    var (ca, cl) = SetPhaseLocked("unknown");
                    clearAdapt |= ca;
                    clearedAdvice = cl ?? clearedAdvice;
                }
                earlyReturn = true;
            }
            else
            {
                _turnShop.TryUpdate(shop, out var stabilized, visible);
                var previous = _previousShop;
                stable = visible && stabilized.Count == cards.Length && rest.Economy.Money != null
                    && previous?.Economy.Round == round && previous.Economy.Money == rest.Economy.Money
                    && previous.Cards.SequenceEqual(cards) && cards.Length + rest.Empty.Length == 6;
                bool completeFrame = visible && rest.Cards.Length + rest.Empty.Length == 6 && rest.Economy.Money.HasValue
                    && rest.Economy.Level.HasValue && rest.Economy.Frozen.HasValue && rest.Economy.RefreshCost.HasValue;
                bool alphaArkShopOpen = visible || rest.Empty.Length > 0;
                bool alphaArkCompleteFrame = alphaArkShopOpen && rest.Economy.Round.HasValue
                    && rest.Economy.Money.HasValue && rest.Economy.Level.HasValue;
                if (alphaArk && AdviceMode)
                    Volatile.Write(ref _alphaArkShopCurrentlyOpen, alphaArkShopOpen);
                if (completeFrame && AdviceMode && _phase == "battle" && _battleRound == round - 1)
                    _openingShopFrame = rest;
                if (_openingShopFrame != null && !SameShopFrame(_openingShopFrame, rest)) _openingShopFrame = null;
                if (!stable)
                {
                    var (ca, cl) = SetPhaseLocked("unknown", shopTransition: completeFrame || (alphaArk && AdviceMode), clearAdvice: !(alphaArk && AdviceMode));
                    clearAdapt |= ca;
                    clearedAdvice = cl ?? clearedAdvice;
                }
                else if (!completeFrame && !(alphaArk && alphaArkCompleteFrame))
                    clearedAdvice = LeaveAdviceShopLocked(interrupted: true, clearMessage: !(alphaArk && AdviceMode)) ?? clearedAdvice;
                if (completeFrame && _pendingShopFrame != null && !SameShopFrame(_pendingShopFrame, rest))
                    _roundActionsComplete = false;
                _shopEconomyStable = completeFrame && stable && _priorAdviceMode == Match.Mode?.Id && previous != null
                    && ReferenceEquals(_priorAdviceRest, previous) && SameShopFrame(previous, rest);
                bool alphaArkModeReady = _priorAdviceMode == Match.Mode?.Id || _priorAdviceMode == null;
                bool allCardsPriced = rest.Cards.All(c => c.PriceKnown);
                bool alphaArkSingleFrameReady = alphaArkCompleteFrame && allCardsPriced && alphaArkModeReady;
                _alphaArkShopStable = alphaArkCompleteFrame && (
                    alphaArkSingleFrameReady
                    || (visible && stabilized.Count == cards.Length
                        && _priorAdviceMode == Match.Mode?.Id && previous != null
                        && ReferenceEquals(_priorAdviceRest, previous) && SameAlphaArkShopFrame(previous, rest)));
                if (!_shopEconomyStable && !(alphaArk && AdviceMode))
                    clearedAdvice = ClearShopAdviceLocked() ?? clearedAdvice;
                if (completeFrame && !_shopEconomyStable) _pendingShopFrame = rest;
                _priorAdviceRest = rest;
                _priorAdviceMode = Match.Mode?.Id;
                _previousShop = rest;
                if (_matchHp?.Round == round && _matchHp.Value.Hp != null)
                {
                    if (stable)
                    {
                        var (ca, cl) = SetPhaseLocked("rest", round);
                        clearAdapt |= ca;
                        clearedAdvice = cl ?? clearedAdvice;
                    }
                    earlyReturn = true;
                }
            }
        }
        NotifyShopAdviceCleared(clearedAdvice);
        if (clearAdapt) ClearAdaptAdvice();
        if (earlyReturn) return;

        int current = rest!.Economy.Round!.Value;
        var hp = _collectionHud is null ? null :
            (await _collectionHud.ReadVitals(frame, rest.Economy, Theme(Settings.GameTheme))).Hp;
        clearAdapt = false;
        clearedAdvice = null;
        lock (_fieldGate)
        {
            if (!ReferenceEquals(rest, _matchRest)) return;
            if (_matchHp?.Round != current)
                _lastRound = _turnId != null && _matchHp is { } old ? new(current - 1, current == old.Round + 1 ? hp - old.Hp : null, null, null) : null;
            if (hp.HasValue)
            {
                _matchHp = (current, hp);
                RecordAdviceHp(current, hp.Value);
            }
            if (stable) (clearAdapt, clearedAdvice) = SetPhaseLocked("rest", current);
        }
        NotifyShopAdviceCleared(clearedAdvice);
        if (clearAdapt) ClearAdaptAdvice();
    }

    internal async Task ObserveOtherTurn(byte[] frame, int width, int height)
    {
        var generation = _matchReadingGeneration;
        var picks = await _customPickReader.ReadAsync(frame, width, height);
        await ObserveOtherTurn(frame, width, height, picks, generation);
    }

    private async Task ObserveOtherTurn(byte[] frame, int width, int height, CustomPickReading? picks, int generation)
    {
        var result = await _collectionHud!.ReadResult(frame);
        if (generation != _matchReadingGeneration) return;
        if (result is not null) { SetPhase("over", result: result); return; }
        if (picks is { IsFinal: false })
        {
            SetPhase("custom", options: new { custom = picks.Cards.Where(c => c.State != CustomPickCardState.Banned)
                .GroupBy(c => c.Tier).Select(g => new { tier = g.Key, operators = g.Select(c => c.Name).ToArray() }).ToArray() });
            return;
        }
        // 开局快路径也要记录已选定的策略；等待跳页期间不再发布可操作的选择点。
        if (await _strategyReader.ReadSelectionAsync(frame, width, height) is { } selected)
        {
            if (generation != _matchReadingGeneration) return;
            if (Match.StrategySource == null)
            {
                ApplyRecognizedStrategy(selected);
                CollectOpening(frame, "info");
            }
            SetPhase("unknown");
            return;
        }
        var strategies = await _strategyReader.ReadOptionsAsync(frame, width, height);
        if (generation != _matchReadingGeneration) return;
        if (strategies != null)
        {
            lock (_fieldGate) _visibleStrategies = strategies;
            SetPhase("strategy", options: new { strategies });
            ScheduleStrategyAdvice();
            ScheduleAutoStrategy(strategies);
        }
        else SetPhase("unknown");
    }
}

using System.Text.Json;
using ASPAssistant.Core.Models;
using ASPAssistant.Core.Placement;
using ASPAssistant.Core.Services;
using Microsoft.ML.OnnxRuntime;

namespace StrongholdAssistant.Host;

public sealed partial class HostApi
{
    internal sealed record AlphaArkFinalLock(
        string Engine,
        string ModelsDir,
        int Round,
        string MapId,
        ShopAdvice Advice,
        PlacementMove[] TargetMoves,
        int TotalUnits,
        bool CapturedWhileShopOpen,
        string RosterSignature);

    private readonly record struct FinalLockCaptureContext(
        string Engine,
        string ModelsDir,
        int? Round,
        string? MapId,
        bool FinishedSpending,
        bool IsPromoOffer,
        int TotalUnits,
        bool CapturedWhileShopOpen,
        string RosterSignature);

    private Lazy<ShopPolicy> _shopPolicy = null!;
    private AlphaArkShopPolicy _alphaArkPolicy = null!;
    private readonly object _shopModelGate = new();
    private string? _shopAdviceKey;
    private ShopAdvice? _lastShopAdvice;
    private AlphaArkFinalLock? _alphaArkFinalLock;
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
    internal ShopAdvice? LeaveAdviceShopLocked(bool interrupted = true, bool clearMessage = true)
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
        return clearMessage ? ClearShopAdviceLocked() : null;
    }

    internal void LeaveAdviceShop(bool interrupted = true, bool clearMessage = true)
    {
        ShopAdvice? cleared;
        lock (_fieldGate) cleared = LeaveAdviceShopLocked(interrupted, clearMessage);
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
        if (string.Equals(reason, "shopClosed", StringComparison.Ordinal))
            ScheduleAutoExpandShopForModel();
    }

    private ShopAdvice? ClearShopAdviceLocked()
    {
        _alphaArkFinalLock = null;
        if (_shopAdviceKey == null && _lastShopAdvice == null) return null;
        _shopAdviceKey = null;
        _lastShopAdvice = null;
        _alphaArkShopCurrentlyOpen = false;
        _alphaArkUnstableFrames = 0;
        _lastReadyShopSignature = null;
        _lastReadyRound = null;
        return new ShopAdvice(++_shopRevision, ActiveShopModelId, "unavailable", [], null, null);
    }

    internal static bool IsFreeRefreshKnownZero(int? freeRefreshCount, int? refreshCost) =>
        freeRefreshCount == 0 || (freeRefreshCount is null && refreshCost is > 0);

    internal static bool IsFinishedSpending(MatchState state, int? freeRefreshCount) =>
        state.Money.Value == 0 && IsFreeRefreshKnownZero(freeRefreshCount, state.RefreshCost.Value);

    internal static string BuildRosterSignature(MatchState state)
    {
        // Deliberately excludes grid coordinates so repositioning the same roster keeps final lock intact.
        string unitsKey = state.Units.Value is null
            ? "null"
            : string.Join(";", state.Units.Value
                .Select(u =>
                {
                    string name = u.Operator.Value?.Name.Value ?? "";
                    string elite = u.Elite.Value is bool e ? (e ? "1" : "0") : "?";
                    string items = u.Equipment.Value is null
                        ? "?"
                        : string.Join(",", u.Equipment.Value
                            .Select(item => $"{item.Name.Value ?? ""}:{(item.Elite.Value is bool ie ? (ie ? "1" : "0") : "?")}")
                            .Order(StringComparer.Ordinal));
                    return $"{name}:{elite}:[{items}]";
                })
                .Order(StringComparer.Ordinal));
        string covKey = state.Covenants.Value is null
            ? "null"
            : string.Join(",", state.Covenants.Value
                .Where(c => c.Layers.Value is > 0)
                .Select(c => $"{c.Id.Value ?? ""}:{c.Layers.Value!.Value}")
                .Order(StringComparer.Ordinal));
        string bagKey = state.Bag.Value is null
            ? "null"
            : string.Join(";", state.Bag.Value
                .Select(b => $"{b.Item.Value?.Name.Value ?? ""}:{(b.Elite.Value is bool be ? (be ? "1" : "0") : "?")}:{(b.Occluded.Value == true ? "1" : "0")}")
                .Order(StringComparer.Ordinal));
        return $"u={unitsKey}|c={covKey}|b={bagKey}";
    }

    private AlphaArkFinalLock? TryGetActiveFinalLockLocked(
        string engine,
        string modelsDir,
        MatchState state,
        ShopContext context,
        bool shopCurrentlyOpen)
    {
        if (_alphaArkFinalLock is not { } locked)
            return null;
        bool freeZero = IsFreeRefreshKnownZero(context.FreeRefreshCount, state.RefreshCost.Value);
        string currRosterSig = BuildRosterSignature(state);
        bool valid =
            string.Equals(locked.Engine, engine, StringComparison.Ordinal)
            && string.Equals(locked.ModelsDir, modelsDir, StringComparison.Ordinal)
            && state.Round.Value == locked.Round
            && string.Equals(state.MapId.Value, locked.MapId, StringComparison.Ordinal)
            && state.Money.Value == 0
            && freeZero
            && !context.IsPromoOffer
            && shopCurrentlyOpen == locked.CapturedWhileShopOpen
            && string.Equals(currRosterSig, locked.RosterSignature, StringComparison.Ordinal);
        if (!valid)
        {
            _alphaArkFinalLock = null;
            return null;
        }
        return locked;
    }

    private bool IsAlphaArkFinalLockActiveLocked(int? round, EconomyReading? economy, bool isPromoOffer)
    {
        if (_alphaArkFinalLock is not { } locked)
            return false;
        int? effectiveRound = round ?? _matchRest?.Economy.Round ?? _fieldTracker.State?.Round;
        int? effectiveMoney = economy?.Money ?? Match.Economy?.Money;
        int? effectiveFreeRefresh = economy?.FreeRefreshCount ?? _matchRest?.Economy.FreeRefreshCount;
        int? effectiveRefreshCost = economy?.RefreshCost ?? _matchRest?.Economy.RefreshCost;
        return effectiveRound == locked.Round
            && economy is { IsRest: true }
            && effectiveMoney == 0
            && IsFreeRefreshKnownZero(effectiveFreeRefresh, effectiveRefreshCost)
            && !isPromoOffer
            && string.Equals(locked.Engine, Settings.ShopAdviceEngine, StringComparison.Ordinal)
            && string.Equals(locked.ModelsDir, Settings.AlphaArkModelsDir, StringComparison.Ordinal);
    }

    internal static PlacementMove[] RebaseLockedMoves(PlacementMove[] targetMoves, MatchUnit[]? liveUnits)
    {
        var live = new List<(string Name, FieldCell Cell, bool IsBoard)>();
        if (liveUnits is not null)
        {
            foreach (var u in liveUnits)
            {
                if (u.Operator.Value?.Name.Value is string opName
                    && u.Zone.Value is string zone
                    && u.Col.Value is int col
                    && u.Row.Value is int row)
                {
                    live.Add((opName, new FieldCell(zone, col, row), string.Equals(zone, "board", StringComparison.Ordinal)));
                }
            }
        }

        var result = new PlacementMove[targetMoves.Length];
        var targetMatched = new bool[targetMoves.Length];
        var liveMatched = new bool[live.Count];

        // Pass 1: exact in-place matches.
        for (int i = 0; i < targetMoves.Length; i++)
        {
            var target = targetMoves[i];
            for (int j = 0; j < live.Count; j++)
            {
                if (liveMatched[j]) continue;
                if (string.Equals(live[j].Name, target.Operator, StringComparison.Ordinal)
                    && live[j].Cell == target.To)
                {
                    result[i] = target with { From = target.To };
                    targetMatched[i] = true;
                    liveMatched[j] = true;
                    break;
                }
            }
        }

        // Pass 2: remaining board then bench matches, preferring smallest Manhattan distance to target.To.
        for (int i = 0; i < targetMoves.Length; i++)
        {
            if (targetMatched[i]) continue;
            var target = targetMoves[i];
            int bestIdx = -1;
            bool bestIsBoard = false;
            int bestDist = int.MaxValue;
            for (int j = 0; j < live.Count; j++)
            {
                if (liveMatched[j]) continue;
                if (!string.Equals(live[j].Name, target.Operator, StringComparison.Ordinal)) continue;
                bool isBoard = live[j].IsBoard;
                int dist = Math.Abs(live[j].Cell.Col - target.To.Col) + Math.Abs(live[j].Cell.Row - target.To.Row);
                if (bestIdx < 0
                    || (isBoard && !bestIsBoard)
                    || (isBoard == bestIsBoard && dist < bestDist))
                {
                    bestIdx = j;
                    bestIsBoard = isBoard;
                    bestDist = dist;
                }
            }
            if (bestIdx >= 0)
            {
                result[i] = target with { From = live[bestIdx].Cell };
                targetMatched[i] = true;
                liveMatched[bestIdx] = true;
            }
        }

        // Pass 3: unmatched targets (e.g. transient OCR miss / mid-drag) retain original slot.
        for (int i = 0; i < targetMoves.Length; i++)
        {
            if (!targetMatched[i])
                result[i] = targetMoves[i];
        }

        return result;
    }

    internal static ShopAdvice BuildLockedFinalAdvice(long revision, AlphaArkFinalLock locked, MatchUnit[]? liveUnits)
    {
        var rebased = RebaseLockedMoves(locked.TargetMoves, liveUnits);
        int remaining = rebased.Count(m => m.From != m.To);
        string label = remaining == 0
            ? "已按最终站位摆好，可点击准备"
            : "结束回合（已锁定最终站位）";
        return locked.Advice with
        {
            StateRevision = revision,
            Action = locked.Advice.Action! with { Label = label },
            Moves = rebased,
            PlacementPhase = "final"
        };
    }

    internal void NotifyShopAdviceCleared(ShopAdvice? cleared)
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

    internal ShopAdvice? ResetShopHistoryLocked()
    {
        _countedRound = _shopInitialHp = null;
        _matchHp = null;
        _battleRound = null;
        _adviceHp = null;
        _priorAdviceMode = null;
        _lastKnownRemainingDeploy = null;
        _shopHistory.Clear();
        _alphaArkRoundMemory.Reset();
        _alphaArkPolicy?.ResetMatch();
        return LeaveAdviceShopLocked();
    }

    private void ResetShopHistory()
    {
        var cleared = ResetShopHistoryLocked();
        NotifyShopAdviceCleared(cleared);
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

    private int? ResolveDeployCapLocked(MatchState state, int? round)
    {
        if (round is int r && _matchRest?.Economy.RemainingDeploy is int realRd)
            _lastKnownRemainingDeploy = (r, realRd);
        int? effectiveRd = _matchRest?.Economy.RemainingDeploy
            ?? (_lastKnownRemainingDeploy is { } prevRd && prevRd.Round == round ? prevRd.Value : null);
        int? boardCount = state.Units.Value?.Count(u => u.Zone.Value == "board");
        return boardCount.HasValue && effectiveRd.HasValue ? boardCount.Value + effectiveRd.Value : null;
    }

    private IReadOnlyList<(int Col, int Row, bool IsHigh)>? BuildDeployableTilesLocked(string? mapId, int? round = null)
    {
        if (string.IsNullOrEmpty(mapId) || _placementAdapter is null) return null;
        var summons = _fieldTracker.State?.Summons;
        if (summons is null || summons.Length == 0) return null;
        HashSet<(int Col, int Row)>? blocked = null;
        foreach (var s in summons)
        {
            if (s.Zone == "board")
                (blocked ??= []).Add((s.Col, s.Row));
        }
        if (blocked is null || blocked.Count == 0) return null;
        var map = _placementAdapter.Board.Find(mapId);
        if (map is null) return null;
        bool bossRound = round is int r && _boardRouteStore?.IsBossRound(r, Match.Solo, Match.Mode?.Id) == true;
        var tiles = new List<(int Col, int Row, bool IsHigh)>();
        for (int row = 0; row < 4; row++)
            for (int col = 0; col <= 6; col++)
            {
                if (blocked.Contains((col, row))) continue;
                var tile = map.At(new(col, row), bossRound);
                if (!GarrisonMap.CanDeploy(tile, melee: false)) continue;
                bool isHigh = tile == BoardCellType.High;
                tiles.Add((col, row, isHigh));
            }
        return tiles.Count > 0 ? tiles : null;
    }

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
        int? cap = ResolveDeployCapLocked(state, round);
        var history = Enumerable.Range(1, 3).Select(k => _shopHistory.GetValueOrDefault(round - k)).ToArray();
        var (roundFielded, roundBenched) = _alphaArkRoundMemory.Snapshot(round);
        var deployableTiles = BuildDeployableTilesLocked(state.MapId.Value, round);
        return new(_shopInitialHp, core.Length == 1 ? core[0] : null, secondary.Length == 1 ? secondary[0] : null,
            _shopActions, _shopBuys, _shopRefreshes, cap, history.Select(h => h.Loss).ToArray(), history.Select(h => h.Leaks).ToArray(),
            _equipmentSlot, _roundActionsComplete, _shopSells, _matchRest?.Economy.FreeRefreshCount,
            _matchRest?.IsPromoOffer ?? false,
            RoundFielded: roundFielded,
            RoundBenched: roundBenched,
            DeployableTiles: deployableTiles);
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
        MatchState? state = null;
        ShopContext? context = null;
        ShopAdvice? lockedAdviceToPublish = null;
        FinalLockCaptureContext? lockCapture = null;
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
                            bool keepWhileUnstable = _lastShopAdvice?.Status == "ready" && (
                                IsAlphaArkFinalLockActiveLocked(_matchRest.Economy.Round, _matchRest.Economy, _matchRest.IsPromoOffer)
                                || (currentSig != null
                                    && string.Equals(currentSig, _lastReadyShopSignature, StringComparison.Ordinal)
                                    && ++_alphaArkUnstableFrames < 3));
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
                    var activeLock = useAlphaArk
                        ? TryGetActiveFinalLockLocked(engine, modelsDir, state, context, _alphaArkShopCurrentlyOpen)
                        : null;
                    if (activeLock is not null)
                    {
                        readySig = CurrentAlphaArkShopSignature(_matchRest);
                        readyRound = state.Round.Value;
                        _shopAdviceKey = null;
                        var preview = BuildLockedFinalAdvice(_shopRevision, activeLock, state.Units.Value);
                        if (!SameAdviceContent(_lastShopAdvice, preview))
                        {
                            revision = ++_shopRevision;
                            lockedAdviceToPublish = preview with { StateRevision = revision };
                        }
                    }
                    else
                    {
                        if (useAlphaArk)
                        {
                            bool finishedSpending = IsFinishedSpending(state, context.FreeRefreshCount);
                            lockCapture = new FinalLockCaptureContext(
                                engine,
                                modelsDir,
                                state.Round.Value,
                                state.MapId.Value,
                                finishedSpending,
                                context.IsPromoOffer,
                                state.Units.Value?.Length ?? 0,
                                CapturedWhileShopOpen: _alphaArkShopCurrentlyOpen,
                                RosterSignature: BuildRosterSignature(state));
                        }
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
        }
        if (!shouldRun && useAlphaArk && state is not null && lockedAdviceToPublish is null) ResumeCurrentAutoAdvice();
        if (delegateCollapsed) return UpdateCollapsedAlphaArkPlacementAsync();
        NotifyAlphaArkStatus(statusPending, statusReason);
        if (lockedAdviceToPublish is not null)
        {
            CompleteShopAdvicePublish(
                revision, lockedAdviceToPublish, useAlphaArk: true, readySig, readyRound,
                dedupeContent: false, collapsed: false, capture: null, preserveFinalLock: true);
            return Task.CompletedTask;
        }
        if (!shouldRun)
        {
            NotifyShopAdviceCleared(cleared);
            return Task.CompletedTask;
        }
        if (state is null || context is null)
            throw new InvalidOperationException("商店决策缺少本次观测或上下文");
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
            CompleteShopAdvicePublish(revision, advice, useAlphaArk, readySig, readyRound, dedupeContent: false, collapsed: false, lockCapture);
        });
    }

    private void CompleteShopAdvicePublish(
        long revision,
        ShopAdvice advice,
        bool useAlphaArk,
        string? readySig,
        int? readyRound,
        bool dedupeContent,
        bool collapsed,
        FinalLockCaptureContext? capture = null,
        bool preserveFinalLock = false)
    {
        string? placementPhase = useAlphaArk && advice is { Moves: { Length: > 0 } }
            ? advice.PlacementPhase ?? (
                advice.Status == "ready" && advice.Action?.Kind == "end" ? "final"
                : advice.Status == "ready" && advice.Action?.Kind is "field" or "bench" ? "midshop"
                : "preview")
            : advice.PlacementPhase;
        if (!string.Equals(placementPhase, advice.PlacementPhase, StringComparison.Ordinal))
            advice = advice with { PlacementPhase = placementPhase };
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
                if (useAlphaArk && !preserveFinalLock && capture is { } c)
                {
                    if (advice.Action?.Kind == "end"
                        && string.Equals(advice.PlacementPhase, "final", StringComparison.Ordinal)
                        && advice.Moves is { Length: > 0 } lockMoves
                        && _fieldTracker.State is { } field && IsCompleteFinalLayout(lockMoves, field)
                        && c.FinishedSpending
                        && !c.IsPromoOffer
                        && c.Round is int lockRound
                        && !string.IsNullOrEmpty(c.MapId)
                        && c.TotalUnits > 0)
                    {
                        _alphaArkFinalLock = new AlphaArkFinalLock(
                            c.Engine,
                            c.ModelsDir,
                            lockRound,
                            c.MapId,
                            advice,
                            lockMoves.ToArray(),
                            c.TotalUnits,
                            c.CapturedWhileShopOpen,
                            c.RosterSignature);
                    }
                    else if (advice.Action?.Kind != "end")
                    {
                        _alphaArkFinalLock = null;
                    }
                }
            }
            else
            {
                _lastReadyShopSignature = null;
                _lastReadyRound = null;
            }
        }
        if (emit) Changed?.Invoke("shopAdvice", advice);
        if (!useAlphaArk)
        {
            ScheduleAutoActionFromAdvice(advice);
            return;
        }
        if (advice is { Moves: { Length: > 0 } moves })
        {
            string placementLabel;
            if (advice.Status == "ready")
            {
                string actionLabel = advice.Action?.Label ?? advice.Action?.Kind ?? "决策";
                placementLabel = placementPhase switch
                {
                    "midshop" => $"中途调整（先放空位，回合末再精摆）：{actionLabel}",
                    "final" => $"终局精摆（摆完开战）：{actionLabel}",
                    "preview" => $"当前场上参考站位（同时建议：{actionLabel}）",
                    _ => collapsed ? (advice.Action?.Label ?? "推荐站位") : actionLabel
                };
            }
            else
            {
                placementLabel = "当前场上参考站位（展开商店后更新本步决策）";
            }
            PublishAlphaArkPlacement(moves, placementLabel, revision, placementPhase);
        }
        else
            ClearAlphaArkPlacement(revision);
        ScheduleAutoActionFromAdvice(advice);
    }

    // An unchanged model key can still be the first real frame after a transaction or deployment sync.
    private void ResumeCurrentAutoAdvice()
    {
        if (!Settings.Control.AutoPlacement || _control?.Current?.State is "running" or "waitingConfirm")
            return;
        ShopAdvice advice;
        lock (_fieldGate)
        {
            if (_shopClosed || _lastShopAdvice is not { Status: "ready", Action: not null } current
                || current.StateRevision != _shopRevision || !AlphaArkRuntime.IsAlphaArkEngine(current.ModelId))
                return;
            advice = current;
            lock (_autoPlacementGate)
            {
                if (_autoPlacementDebounceCts is not null) return;
                var observedAt = _autoWaitRequiresFieldScan ? _lastRealFieldObservedAt : _lastRealShopObservedAt;
                if (_autoPlacementWaitAfterAt != default && observedAt <= _autoPlacementWaitAfterAt)
                    return;
                if (_lastDispatchedAutoAdvice == current.StateRevision) return;
            }
        }
        if (advice is { Moves: { Length: > 0 } moves, Action: { } action } && Placement?.BasedOn != Field?.UpdatedAt)
            PublishAlphaArkPlacement(moves, action.Label ?? action.Kind, advice.StateRevision, advice.PlacementPhase);
        ScheduleAutoActionFromAdvice(advice);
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
        && (a.Moves ?? []).SequenceEqual(b.Moves ?? [])
        && (a.PlanSteps ?? []).SequenceEqual(b.PlanSteps ?? [])
        && string.Equals(a.PlacementPhase, b.PlacementPhase, StringComparison.Ordinal);

    internal Task UpdateCollapsedAlphaArkPlacementAsync()
    {
        bool shouldRun = false;
        ShopAdvice? cleared = null;
        (ShopAdvice Advice, string Engine)? statusPending = null;
        string? statusReason = null;
        string engine = "";
        string modelsDir = "";
        MatchState? state = null;
        ShopContext? context = null;
        ShopAdvice? lockedAdviceToPublish = null;
        FinalLockCaptureContext? lockCapture = null;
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
                        bool finishedSpending = IsFinishedSpending(state, _matchRest.Economy.FreeRefreshCount);
                        bool hasBoardForLayout = state.Units.Value?.Any(u => u.Zone.Value == "board") == true
                            && !string.IsNullOrEmpty(state.MapId.Value);

                        if (!finishedSpending && !hasBoardForLayout)
                        {
                            _alphaArkFinalLock = null;
                            statusReason = "shopClosed";
                            statusPending = PublishAlphaArkStatusLocked(statusReason);
                        }
                        else
                        {
                            // Do NOT call CountShop(state) when the shop is collapsed, or empty slots would overwrite shop counters.
                            int? cap = ResolveDeployCapLocked(state, state.Round.Value);
                            var (roundFielded, roundBenched) = _alphaArkRoundMemory.Snapshot(state.Round.Value);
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
                                IsPromoOffer: false,
                                RoundFielded: roundFielded,
                                RoundBenched: roundBenched,
                                DeployableTiles: BuildDeployableTilesLocked(state.MapId.Value, state.Round.Value));

                            var activeLock = TryGetActiveFinalLockLocked(engine, modelsDir, state, context, _alphaArkShopCurrentlyOpen);
                            if (activeLock is not null)
                            {
                                readyRound = state.Round.Value;
                                _shopAdviceKey = null;
                                var preview = BuildLockedFinalAdvice(_shopRevision, activeLock, state.Units.Value);
                                if (!SameAdviceContent(_lastShopAdvice, preview))
                                {
                                    revision = ++_shopRevision;
                                    lockedAdviceToPublish = preview with { StateRevision = revision };
                                }
                            }
                            else
                            {
                                lockCapture = new FinalLockCaptureContext(
                                    engine,
                                    modelsDir,
                                    state.Round.Value,
                                    state.MapId.Value,
                                    finishedSpending,
                                    IsPromoOffer: false,
                                    state.Units.Value?.Length ?? 0,
                                    CapturedWhileShopOpen: false,
                                    RosterSignature: BuildRosterSignature(state));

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
                                var fieldedKey = string.Join(";", roundFielded.Select(r => $"{r.Name}:{r.Elite}:{r.LastCell?.Zone}:{r.LastCell?.Col}:{r.LastCell?.Row}"));
                                var benchedKey = string.Join(";", roundBenched.Select(r => $"{r.Name}:{r.Elite}:{r.LastCell?.Zone}:{r.LastCell?.Col}:{r.LastCell?.Row}"));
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
                                    fielded = fieldedKey,
                                    benched = benchedKey,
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
        }
        NotifyAlphaArkStatus(statusPending, statusReason);
        if (!shouldRun && state is not null && statusReason is null && lockedAdviceToPublish is null) ResumeCurrentAutoAdvice();
        if (string.Equals(statusReason, "shopClosed", StringComparison.Ordinal))
            ScheduleAutoExpandShopForModel();
        if (lockedAdviceToPublish is not null)
        {
            CompleteShopAdvicePublish(
                revision, lockedAdviceToPublish, useAlphaArk: true, readySig: null, readyRound,
                dedupeContent: false, collapsed: true, capture: null, preserveFinalLock: true);
            return Task.CompletedTask;
        }
        if (!shouldRun)
        {
            NotifyShopAdviceCleared(cleared);
            return Task.CompletedTask;
        }
        if (state is null || context is null)
            throw new InvalidOperationException("商店决策缺少本次观测或上下文");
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
            CompleteShopAdvicePublish(revision, advice, useAlphaArk: true, readySig: null, readyRound, dedupeContent: true, collapsed: true, lockCapture);
            if (advice.Status == "unavailable" && advice.MissingInputs.Contains("shopClosed", StringComparer.Ordinal))
                ScheduleAutoExpandShopForModel();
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


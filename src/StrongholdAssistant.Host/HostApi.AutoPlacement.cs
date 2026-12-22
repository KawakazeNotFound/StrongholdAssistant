using ASPAssistant.Core;
using ASPAssistant.Core.Control;
using ASPAssistant.Core.Models;
using ASPAssistant.Core.Placement;
using ASPAssistant.Core.Services;

namespace StrongholdAssistant.Host;

public sealed partial class HostApi
{
    private readonly object _autoPlacementGate = new();
    private CancellationTokenSource? _autoPlacementDebounceCts;
    private CancellationTokenSource? _autoExpandShopCts;
    private int _autoShopTransitionInFlight;
    private string? _lastAutoExpandKey;
    private long _lastAutoExpandTicks;
    private int? _lastAutoExpandRound;
    private DateTimeOffset _autoPlacementWaitAfterAt;
    private long? _lastDispatchedAutoAdvice;
    private bool _autoWaitRequiresFieldScan = true;
    private string? _autoPlacementBoardStateKey;
    private readonly HashSet<string> _attemptedAutoSignatures = new(StringComparer.Ordinal);
    private int _autoAttemptsOnUnchangedBoard;
    private const int AutoPlacementDebounceMs = 60;
    private const int AutoExpandShopCooldownMs = 2500;
    internal const int MaxAutoAttemptsPerUnchangedBoard = 2;

    internal bool IsAutoShopTransitionInFlight => Volatile.Read(ref _autoShopTransitionInFlight) != 0;

    internal void SetAutoShopTransitionInFlightForTest(bool inFlight) =>
        Volatile.Write(ref _autoShopTransitionInFlight, inFlight ? 1 : 0);

    internal static bool IsRestPhase(string matchPhase, bool isRestEconomy) =>
        matchPhase == "rest" || (matchPhase == "unknown" && isRestEconomy);

    internal bool CanAutoToggleShopLocked() => CanToggleShopForFieldScanLocked(allowDuringControl: false, allowManualRequest: false);

    internal bool CanAutoToggleShop() => CanToggleShopForFieldScan(allowDuringControl: false, allowManualRequest: false);

    internal bool CanToggleShopForFieldScanLocked(bool allowDuringControl = false, bool allowManualRequest = false)
    {
        if (Settings.Control is not { Enabled: true, Mode: "auto" })
            return false;
        if (!allowManualRequest && !Settings.Control.AutoPlacement)
            return false;
        if (Connection.State != "connected")
            return false;
        if (!allowDuringControl && _control?.Current?.State is "running" or "waitingConfirm")
            return false;
        bool isRestEconomy = _matchRest?.Economy.IsRest == true || Match.Economy != null;
        return IsRestPhase(_phase, isRestEconomy) && !_lastDetailVisible;
    }

    internal bool CanToggleShopForFieldScan(bool allowDuringControl = false, bool allowManualRequest = false)
    {
        bool lockedOk;
        lock (_fieldGate) lockedOk = CanToggleShopForFieldScanLocked(allowDuringControl, allowManualRequest);
        return lockedOk && DetailVisible?.Invoke() != true && PromoBannerVisible?.Invoke() != true;
    }

    internal static string BuildAutoPlacementBoardKey(FieldState field, int? remainingDeploy)
    {
        string units = string.Join(";", field.Units
            .OrderBy(u => u.Zone, StringComparer.Ordinal)
            .ThenBy(u => u.Row)
            .ThenBy(u => u.Col)
            .Select(u => $"{u.Zone}:{u.Col},{u.Row}:{u.Operator ?? ""}:{u.Status}"));
        return $"{field.Round}|{field.MapId ?? ""}|{remainingDeploy?.ToString() ?? "?"}|{units}";
    }

    internal static string BuildAutoStateKey(FieldState? field, MatchState? state, int? remainingDeploy)
    {
        int? round = field?.Round ?? state?.Round.Value;
        string map = field?.MapId ?? state?.MapId.Value ?? "";
        string money = state?.Money.Value?.ToString() ?? "?";
        string level = state?.Level.Value?.ToString() ?? "?";
        string frozen = state?.Frozen.Value?.ToString() ?? "?";
        string rem = remainingDeploy?.ToString() ?? "?";
        string shopCards = state is null ? ""
            : string.Join(",", state.Shop.Select((c, i) =>
                $"{i}:{(c.Bought.Value == true ? "_" : c.Card.Value?.Name.Value ?? c.Card.Value?.Id.Value ?? "")}"));
        string bagSlots = field?.Bag is null ? ""
            : string.Join(",", field.Bag.OrderBy(b => b.Slot)
                .Select(b => $"{b.Slot}:{(b.Occluded ? "?" : $"{b.Name ?? ""}{(b.Elite == true ? "+" : "")}")}"));
        string fieldUnits = field is null ? ""
            : string.Join(";", field.Units
                .OrderBy(u => u.Zone, StringComparer.Ordinal)
                .ThenBy(u => u.Row)
                .ThenBy(u => u.Col)
                .Select(u => $"{u.Zone}:{u.Col},{u.Row}:{u.Operator ?? ""}:{u.Status}"));
        return $"{round?.ToString() ?? "?"}|{map}|{money}|{level}|{frozen}|{rem}|{shopCards}|{bagSlots}|{fieldUnits}";
    }

    private static bool IsAutoStateBlocked(
        string stateKey,
        string signature,
        string? lastStateKey,
        IReadOnlySet<string>? attemptedSignatures,
        int attemptsOnState)
    {
        if (!string.Equals(stateKey, lastStateKey, StringComparison.Ordinal))
            return false;
        if (attemptedSignatures is not null && attemptedSignatures.Contains(signature))
            return true;
        return attemptsOnState >= MaxAutoAttemptsPerUnchangedBoard;
    }

    private static string FormatAutoActionKey(GameAction action) => action switch
    {
        MoveAction m => $"move:{m.From.Zone}:{m.From.Col},{m.From.Row}->{m.To.Zone}:{m.To.Col},{m.To.Row}:{m.Facing ?? ""}:{m.Expect ?? ""}",
        BuyAction b => $"buy:{b.Slot}:{b.Expect ?? ""}",
        SellAction s => $"sell:{s.From.Zone}:{s.From.Col},{s.From.Row}:{s.Expect ?? ""}",
        EquipAction e => $"equip:{e.BagSlot}->{e.Target.Zone}:{e.Target.Col},{e.Target.Row}:{e.ExpectItem ?? ""}:{e.ExpectOperator ?? ""}",
        RefreshAction => "refresh",
        UpgradeAction => "upgrade",
        FreezeAction f => $"freeze:{f.On}",
        ReadyAction r => $"ready:{r.On}",
        PickAdaptAction p => $"pickAdapt:{p.Index}",
        PickStrategyAction ps => $"pickStrategy:{ps.StrategyId}",
        _ => action.GetType().Name
    };

    internal static bool IsAlphaArkPlacementReady(ShopAdvice? advice, string? phase, bool deploySyncInFlight)
    {
        if (deploySyncInFlight) return false;
        if (advice is null || !string.Equals(advice.Status, "ready", StringComparison.Ordinal))
            return false;
        if (phase is not ("midshop" or "final"))
            return false;
        // 严格遵循模型当前要求的动作：仅在模型主建议为上场/下场/结束回合摆位时才自动执行，
        // 若模型当前建议买卡、卖人、刷新、升级、装备或冻结，则不插手摆位。
        return advice.Action?.Kind is "field" or "bench" or "end";
    }

    internal static (GameAction[] Actions, string Signature, string BoardKey)? PlanAutoPlacement(
        PlacementResult? result,
        string? phase,
        FieldState? field,
        ControlSettings control,
        string matchPhase,
        bool isRestEconomy,
        bool detailVisible,
        ShopAdvice? advice = null,
        bool deploySyncInFlight = false,
        int? remainingDeploy = null,
        DateTimeOffset lastRealFieldObservedAt = default,
        DateTimeOffset waitAfterAt = default,
        string? lastBoardStateKey = null,
        IReadOnlySet<string>? attemptedSignatures = null,
        int attemptsOnBoard = 0,
        bool autoShopTransitionInFlight = false)
    {
        if (!control.Enabled || !control.AutoPlacement || control.Mode != "auto")
            return null;
        if (detailVisible || autoShopTransitionInFlight)
            return null;
        if (!IsRestPhase(matchPhase, isRestEconomy))
            return null;
        if (result is null || field is null)
            return null;
        if (!string.Equals(result.BasedOn, field.UpdatedAt, StringComparison.Ordinal))
            return null;
        if (waitAfterAt != default && lastRealFieldObservedAt <= waitAfterAt)
            return null;
        if (string.Equals(result.Goal, "alphaark", StringComparison.Ordinal)
            && !IsAlphaArkPlacementReady(advice, phase, deploySyncInFlight))
            return null;

        var actions = PlacementActions.From(result, field).ToArray();
        if (actions.Length == 0)
            return null;

        string boardKey = BuildAutoPlacementBoardKey(field, remainingDeploy);
        string movesKey = string.Join(";", actions.Select(FormatAutoActionKey));
        string signature = $"{field.Round}|{field.MapId}|{result.Goal}|{phase ?? ""}|{movesKey}";

        if (IsAutoStateBlocked(boardKey, signature, lastBoardStateKey, attemptedSignatures, attemptsOnBoard))
            return null;

        return (actions, signature, boardKey);
    }

    internal static (GameAction[] Actions, string Signature, string StateKey)? PlanAutoAction(
        ShopAdvice? advice,
        PlacementResult? result,
        string? phase,
        FieldState? field,
        MatchState? state,
        ControlSettings control,
        string matchPhase,
        bool isRestEconomy,
        bool detailVisible,
        bool deploySyncInFlight = false,
        int? remainingDeploy = null,
        DateTimeOffset lastRealFieldObservedAt = default,
        DateTimeOffset waitAfterAt = default,
        string? lastStateKey = null,
        IReadOnlySet<string>? attemptedSignatures = null,
        int attemptsOnState = 0,
        bool autoShopTransitionInFlight = false,
        DateTimeOffset lastRealShopObservedAt = default,
        bool waitRequiresFieldScan = true)
    {
        if (!control.Enabled || !control.AutoPlacement || control.Mode != "auto")
            return null;
        if (detailVisible || autoShopTransitionInFlight)
            return null;
        if (!IsRestPhase(matchPhase, isRestEconomy))
            return null;
        DateTimeOffset observedAt = waitRequiresFieldScan ? lastRealFieldObservedAt : lastRealShopObservedAt;
        if (waitAfterAt != default && observedAt <= waitAfterAt)
            return null;
        if (advice is not { Status: "ready", Action: { } act })
            return null;

        GameAction[]? actions = null;
        switch (act.Kind)
        {
            case "buy":
            case "offer":
            {
                if (act.ShopSlot is not (int slot and >= 0 and <= 5))
                    return null;
                var card = state?.Shop.ElementAtOrDefault(slot);
                if (card?.Bought.Value == true)
                    return null;
                if (card?.Price.Value is int price && state?.Money.Value is int money && money < price)
                    return null;
                string? expectName = card?.Card.Value?.Name.Value;
                actions = [new BuyAction(slot, expectName)];
                break;
            }
            case "refresh":
                actions = [new RefreshAction()];
                break;
            case "upgrade":
                actions = [new UpgradeAction()];
                break;
            case "freeze":
                if (state?.Frozen.Value == true)
                    return null;
                actions = [new FreezeAction(true)];
                break;
            case "sell":
            {
                if (act.TargetCell is not { } sellCell
                    || field?.Units.FirstOrDefault(u => u.Cell == sellCell) is not { } sellUnit)
                    return null;
                actions = [new SellAction(sellCell, sellUnit.Operator)];
                break;
            }
            case "equip":
            {
                if (act.BagSlot is not (int bagSlot and >= 0 and < EquipmentBagReader.SlotCount)
                    || act.TargetCell is not { } equipTarget
                    || field?.Units.FirstOrDefault(u => u.Cell == equipTarget) is not { } equipUnit)
                    return null;
                actions = [new EquipAction(bagSlot, equipTarget, act.ItemName, equipUnit.Operator)];
                break;
            }
            case "field":
            case "bench":
            {
                if (deploySyncInFlight || result is null || field is null)
                    return null;
                if (!string.Equals(result.BasedOn, field.UpdatedAt, StringComparison.Ordinal))
                    return null;
                if (string.Equals(result.Goal, "alphaark", StringComparison.Ordinal)
                    && phase is not ("midshop" or "final"))
                    return null;
                var moves = PlacementActions.From(result, field).ToArray();
                if (moves.Length == 0)
                    return null;
                actions = moves;
                break;
            }
            case "end":
            {
                if (deploySyncInFlight)
                    return null;
                if (AlphaArkRuntime.IsAlphaArkEngine(advice.ModelId) || result?.Goal == "alphaark")
                {
                    if (phase != "final" || result is not { Goal: "alphaark" } || field is null
                        || !IsCompleteFinalLayout(result.Moves, field, allowBenchReturn: true))
                        return null;
                }
                if (result is not null)
                {
                    if (field is null || !string.Equals(result.BasedOn, field.UpdatedAt, StringComparison.Ordinal))
                        return null;
                    var moves = PlacementActions.From(result, field, out var skipped).ToArray();
                    if (skipped.Count != 0)
                        return null;
                    if (moves.Length > 0)
                    {
                        actions = moves;
                        break;
                    }
                }
                actions = [new ReadyAction(true)];
                break;
            }
            default:
                return null;
        }

        string stateKey = BuildAutoStateKey(field, state, remainingDeploy);
        string actionsKey = string.Join(";", actions.Select(FormatAutoActionKey));
        string signature = $"{field?.Round ?? state?.Round.Value}|{field?.MapId ?? state?.MapId.Value}|{advice.ModelId}|{phase ?? ""}|{act.Kind}|{actionsKey}";

        if (IsAutoStateBlocked(stateKey, signature, lastStateKey, attemptedSignatures, attemptsOnState))
            return null;

        return (actions, signature, stateKey);
    }

    // AlphaArk layouts contain every board target, including operators already in place.
    // An empty action list alone cannot distinguish a solved layout from a skipped move.
    private static bool IsCompleteFinalLayout(PlacementMove[] moves, FieldState field, bool allowBenchReturn = false)
    {
        if (moves.Length == 0 || string.IsNullOrEmpty(field.MapId))
            return false;
        var sources = new Dictionary<FieldCell, string>();
        foreach (var unit in field.Units)
        {
            if (unit.Zone != "board") continue;
            if (unit.Status is not ("sure" or "auto") || string.IsNullOrWhiteSpace(unit.Operator)
                || !sources.TryAdd(unit.Cell, unit.Operator))
                return false;
        }
        if (sources.Count == 0) return false;
        // A locked layout may now have one or more operators parked on the bench during a swap.
        // These are pending moves, never evidence that the board is already ready.
        if (allowBenchReturn && sources.Count < moves.Length)
        {
            foreach (var move in moves.Where(move => move.From.Zone == "bench"))
            {
                var unit = field.Units.FirstOrDefault(unit => unit.Cell == move.From);
                if (unit is not { Status: "sure" or "auto" } || string.IsNullOrWhiteSpace(unit.Operator)
                    || !sources.TryAdd(move.From, unit.Operator))
                    return false;
            }
        }
        if (sources.Count != moves.Length) return false;
        var targets = new HashSet<FieldCell>();
        foreach (var move in moves)
        {
            if (move.To.Zone != "board" || !targets.Add(move.To)
                || !sources.Remove(move.From, out var name) || name != move.Operator)
                return false;
        }
        return true;
    }

    internal static (GameAction[] Actions, string Signature, string StateKey)? PlanAutoAdapt(
        AdaptAdvice? adapt,
        ControlSettings control,
        string matchPhase,
        bool detailVisible,
        string? lastStateKey = null,
        IReadOnlySet<string>? attemptedSignatures = null,
        int attemptsOnState = 0,
        bool autoShopTransitionInFlight = false)
    {
        if (!control.Enabled || !control.AutoPlacement || control.Mode != "auto")
            return null;
        if (detailVisible || autoShopTransitionInFlight)
            return null;
        if (matchPhase != "adapt")
            return null;
        if (adapt is not { Status: "ok" })
            return null;
        var best = adapt.Cards.FirstOrDefault(c => c.Rank == 1);
        if (best is null || best.Index is < 0 or > 2)
            return null;

        string optionsKey = string.Join(",", adapt.Cards
            .OrderBy(c => c.Index)
            .Select(c => $"{c.Index}:{c.Id ?? c.Name ?? ""}"));
        string stateKey = $"adapt|{adapt.Round}|{adapt.Family ?? ""}|{optionsKey}";
        string signature = $"{stateKey}|pickAdapt:{best.Index}";

        if (IsAutoStateBlocked(stateKey, signature, lastStateKey, attemptedSignatures, attemptsOnState))
            return null;

        return ([new PickAdaptAction(best.Index)], signature, stateKey);
    }

    internal static (GameAction[] Actions, string Signature, string StateKey)? PlanAutoStrategy(
        MatchStrategyReader.Option[]? visibleOptions,
        StrategyAdvice? advice,
        string? shopAdviceEngine,
        ControlSettings control,
        string matchPhase,
        bool detailVisible,
        string? lastStateKey = null,
        IReadOnlySet<string>? attemptedSignatures = null,
        int attemptsOnState = 0,
        bool autoShopTransitionInFlight = false)
    {
        if (!control.Enabled || !control.AutoPlacement || control.Mode != "auto")
            return null;
        if (detailVisible || autoShopTransitionInFlight)
            return null;
        if (matchPhase != "strategy")
            return null;
        if (visibleOptions is null || visibleOptions.Length == 0)
            return null;

        var visibleIds = visibleOptions
            .Select(o => o.Id)
            .Where(id => !string.IsNullOrEmpty(id))
            .Cast<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (visibleIds.Length == 0)
            return null;

        var visibleSet = new HashSet<string>(visibleIds, StringComparer.Ordinal);
        string? bestId = null;
        if (advice is { Status: "ok", Items.Length: > 0 })
        {
            bestId = advice.Items.Select(x => x.StrategyId).FirstOrDefault(visibleSet.Contains);
        }
        else if (AlphaArkRuntime.IsAlphaArkEngine(shopAdviceEngine))
        {
            bestId = AlphaArkRuntime.GetDefaultStrategyPriority(shopAdviceEngine).FirstOrDefault(visibleSet.Contains)
                ?? visibleIds[0];
        }
        if (string.IsNullOrEmpty(bestId))
            return null;

        string optionsKey = string.Join(",", visibleIds.Order(StringComparer.Ordinal));
        string stateKey = $"strategy|{optionsKey}";
        string signature = $"{stateKey}|pickStrategy:{bestId}";

        if (IsAutoStateBlocked(stateKey, signature, lastStateKey, attemptedSignatures, attemptsOnState))
            return null;

        return ([new PickStrategyAction(bestId)], signature, stateKey);
    }

    internal void ResetAutoPlacementSignature()
    {
        lock (_autoPlacementGate)
        {
            _autoPlacementWaitAfterAt = default;
            _lastDispatchedAutoAdvice = null;
            _autoWaitRequiresFieldScan = true;
            _autoPlacementBoardStateKey = null;
            _attemptedAutoSignatures.Clear();
            _autoAttemptsOnUnchangedBoard = 0;
            _lastAutoExpandKey = null;
            _lastAutoExpandTicks = 0;
            _lastAutoExpandRound = null;
        }
    }

    private void ResetAutoPlacementStateLocked()
    {
        lock (_autoPlacementGate)
        {
            _autoPlacementDebounceCts?.Cancel();
            _autoPlacementDebounceCts?.Dispose();
            _autoPlacementDebounceCts = null;
            _autoExpandShopCts?.Cancel();
            _autoExpandShopCts?.Dispose();
            _autoExpandShopCts = null;
            _autoPlacementWaitAfterAt = default;
            _lastDispatchedAutoAdvice = null;
            _autoWaitRequiresFieldScan = true;
            _autoPlacementBoardStateKey = null;
            _attemptedAutoSignatures.Clear();
            _autoAttemptsOnUnchangedBoard = 0;
            _lastAutoExpandKey = null;
            _lastAutoExpandTicks = 0;
            _lastAutoExpandRound = null;
        }
    }

    internal void CancelPendingAutoPlacement()
    {
        lock (_autoPlacementGate)
        {
            _autoPlacementDebounceCts?.Cancel();
            _autoPlacementDebounceCts?.Dispose();
            _autoPlacementDebounceCts = null;
            _autoExpandShopCts?.Cancel();
            _autoExpandShopCts?.Dispose();
            _autoExpandShopCts = null;
        }
    }

    internal void ScheduleAutoExpandShopForModel() => _ = ScheduleAutoExpandShopForModelAsync();

    internal Task ScheduleAutoExpandShopForModelAsync()
    {
        if (!CanAutoToggleShop() || Volatile.Read(ref _autoShopTransitionInFlight) != 0)
            return Task.CompletedTask;
        if (!_fieldScanGate.Wait(0))
            return Task.CompletedTask;

        bool handedOff = false;
        bool acquiredTransition = false;
        CancellationTokenSource? cts = null;
        try
        {
            if (Interlocked.CompareExchange(ref _autoShopTransitionInFlight, 1, 0) != 0)
                return Task.CompletedTask;
            acquiredTransition = true;

            int? round;
            string expandKey;
            lock (_fieldGate)
            {
                round = _matchRest?.Economy.Round ?? _fieldTracker.State?.Round;
                int? money = _matchRest?.Economy.Money ?? Match.Economy?.Money;
                expandKey = $"{round?.ToString() ?? ""}|{money?.ToString() ?? ""}|{_fieldTracker.State?.UpdatedAt ?? ""}";
            }

            lock (_autoPlacementGate)
            {
                if (_lastAutoExpandRound != round)
                {
                    _lastAutoExpandRound = round;
                    _lastAutoExpandKey = null;
                    _lastAutoExpandTicks = 0;
                }
                long now = Environment.TickCount64;
                if (string.Equals(_lastAutoExpandKey, expandKey, StringComparison.Ordinal))
                    return Task.CompletedTask;
                if (_lastAutoExpandTicks != 0 && now - _lastAutoExpandTicks < AutoExpandShopCooldownMs)
                    return Task.CompletedTask;
                _lastAutoExpandKey = expandKey;
                _lastAutoExpandTicks = now;
                _autoExpandShopCts?.Cancel();
                _autoExpandShopCts?.Dispose();
                _autoExpandShopCts = cts = new CancellationTokenSource();
            }

            var token = cts.Token;
            handedOff = true;
            return Task.Run(async () =>
            {
                byte[]? expanded = null;
                try
                {
                    if (!token.IsCancellationRequested && CanAutoToggleShop())
                    {
                        expanded = await TrySetShopOpenForAutoAsync(
                            wantOpen: true, _shopReader?.UiScale, knownCurrentlyOpen: false, token);
                        if (expanded is not null)
                        {
                            Volatile.Write(ref _alphaArkShopCurrentlyOpen, true);
                            lock (_fieldGate) _actionsAppliedAt = DateTimeOffset.UtcNow;
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    AppLogger.Warn("AutoShop", $"auto expand on shopClosed failed: {ex.Message}");
                }
                finally
                {
                    Volatile.Write(ref _autoShopTransitionInFlight, 0);
                    _fieldScanGate.Release();
                    lock (_autoPlacementGate)
                    {
                        if (ReferenceEquals(_autoExpandShopCts, cts))
                            _autoExpandShopCts = null;
                    }
                    cts.Dispose();
                }
                if (expanded is not null && !token.IsCancellationRequested)
                {
                    _controlScanner?.RequestImmediateScan();
                    _ = UpdateShopAdviceAsync();
                }
            });
        }
        finally
        {
            if (!handedOff)
            {
                if (acquiredTransition) Volatile.Write(ref _autoShopTransitionInFlight, 0);
                _fieldScanGate.Release();
                cts?.Dispose();
            }
        }
    }

    internal void ScheduleAutoActionFromAdvice(ShopAdvice? advice)
    {
        var control = Settings.Control;
        if (!control.Enabled || !control.AutoPlacement || control.Mode != "auto")
        {
            CancelPendingAutoPlacement();
            return;
        }
        if (advice is not { Status: "ready", Action: not null } || Connection.State != "connected")
            return;
        if (_control?.Current?.State is "running" or "waitingConfirm")
            return;
        if (Volatile.Read(ref _autoShopTransitionInFlight) != 0)
            return;

        PlacementResult? plan;
        string? phase;
        lock (_placementGate)
        {
            plan = _placement;
            phase = _placement?.Goal == "alphaark" ? _alphaArkPlacementPhase : null;
        }
        ScheduleAutoDebounce(token => TryExecuteAutoActionAsync(advice, plan, phase, fromAdvice: true, token));
    }

    internal void ScheduleAutoAdapt(AdaptAdvice? adapt)
    {
        var control = Settings.Control;
        if (!control.Enabled || !control.AutoPlacement || control.Mode != "auto")
        {
            CancelPendingAutoPlacement();
            return;
        }
        if (adapt is not { Status: "ok" } || Connection.State != "connected")
            return;
        if (_control?.Current?.State is "running" or "waitingConfirm")
            return;
        if (Volatile.Read(ref _autoShopTransitionInFlight) != 0)
            return;

        ScheduleAutoDebounce(token =>
        {
            token.ThrowIfCancellationRequested();
            TryExecuteAutoAdapt(adapt);
            return Task.CompletedTask;
        });
    }

    internal void ScheduleAutoStrategy(MatchStrategyReader.Option[]? visibleOptions)
    {
        var control = Settings.Control;
        if (!control.Enabled || !control.AutoPlacement || control.Mode != "auto")
        {
            CancelPendingAutoPlacement();
            return;
        }
        if (visibleOptions is not { Length: > 0 } || Connection.State != "connected")
            return;
        if (_control?.Current?.State is "running" or "waitingConfirm")
            return;
        if (Volatile.Read(ref _autoShopTransitionInFlight) != 0)
            return;

        ScheduleAutoDebounce(token =>
        {
            token.ThrowIfCancellationRequested();
            TryExecuteAutoStrategy(visibleOptions);
            return Task.CompletedTask;
        });
    }

    private void ScheduleAutoDebounce(Func<CancellationToken, Task> work)
    {
        CancellationTokenSource cts;
        lock (_autoPlacementGate)
        {
            _autoPlacementDebounceCts?.Cancel();
            _autoPlacementDebounceCts?.Dispose();
            _autoPlacementDebounceCts = cts = new CancellationTokenSource();
        }

        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(AutoPlacementDebounceMs, token);
                token.ThrowIfCancellationRequested();
                await work(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception ex)
            {
                AppLogger.Warn("AutoPlacement", $"scheduled trigger failed: {ex.Message}");
            }
            finally
            {
                lock (_autoPlacementGate)
                {
                    if (ReferenceEquals(_autoPlacementDebounceCts, cts))
                        _autoPlacementDebounceCts = null;
                }
                cts.Dispose();
            }
        });
    }

    private void ScheduleAutoPlacement(PlacementResult? result, string? phase)
    {
        var control = Settings.Control;
        if (!control.Enabled || !control.AutoPlacement || control.Mode != "auto")
        {
            CancelPendingAutoPlacement();
            return;
        }
        // AlphaArk publishes its overlay and advice separately. Only the advice may enqueue
        // its action; a delayed overlay notification must not replace or cancel that job.
        if (result is null || result.Goal == "alphaark" || Connection.State != "connected")
            return;
        if (_control?.Current?.State is "running" or "waitingConfirm")
            return;
        bool autoShopTransition = Volatile.Read(ref _autoShopTransitionInFlight) != 0;
        if (autoShopTransition)
            return;

        FieldState? field;
        string matchPhase;
        bool isRestEconomy;
        bool detailVisible;
        ShopAdvice? advice;
        int? remainingDeploy;
        DateTimeOffset lastRealFieldAt;
        lock (_fieldGate)
        {
            field = _fieldTracker.State;
            matchPhase = _phase;
            isRestEconomy = _matchRest?.Economy.IsRest == true || Match.Economy != null;
            detailVisible = _lastDetailVisible;
            advice = _lastShopAdvice;
            remainingDeploy = _matchRest?.Economy.RemainingDeploy;
            lastRealFieldAt = _lastRealFieldObservedAt;
        }
        bool deploySyncInFlight = Volatile.Read(ref _alphaArkDeploySyncInFlight) != 0;

        (GameAction[] Actions, string Signature, string BoardKey)? planned;
        lock (_autoPlacementGate)
        {
            planned = PlanAutoPlacement(result, phase, field, control, matchPhase, isRestEconomy, detailVisible,
                advice, deploySyncInFlight, remainingDeploy, lastRealFieldAt, _autoPlacementWaitAfterAt,
                _autoPlacementBoardStateKey, _attemptedAutoSignatures, _autoAttemptsOnUnchangedBoard,
                autoShopTransition);
        }
        if (planned is null)
            return;

        ScheduleAutoDebounce(token => TryExecuteAutoActionAsync(advice, result, phase, fromAdvice: false, token));
    }

    private async Task TryExecuteAutoActionAsync(
        ShopAdvice? expectedAdvice,
        PlacementResult? expectedPlan,
        string? phase,
        bool fromAdvice,
        CancellationToken token)
    {
        var control = Settings.Control;
        if (!control.Enabled || !control.AutoPlacement || control.Mode != "auto") return;
        if (Connection.State != "connected") return;
        if (_control?.Current?.State is "running" or "waitingConfirm") return;
        bool autoShopTransition = Volatile.Read(ref _autoShopTransitionInFlight) != 0;
        if (autoShopTransition) return;

        PlacementResult? latestPlan;
        string? latestPhase;
        lock (_placementGate)
        {
            latestPlan = _placement;
            latestPhase = _placement?.Goal == "alphaark" ? _alphaArkPlacementPhase : null;
        }
        if (!fromAdvice && (!ReferenceEquals(latestPlan, expectedPlan) || !string.Equals(latestPhase, phase, StringComparison.Ordinal)))
            return;

        FieldState? field;
        MatchState? state;
        string matchPhase;
        bool isRestEconomy;
        bool detailVisible;
        ShopAdvice? advice;
        int? remainingDeploy;
        DateTimeOffset lastRealFieldAt;
        DateTimeOffset lastRealShopAt;
        DateTimeOffset lastControlAt;
        lock (_fieldGate)
        {
            if (fromAdvice && expectedAdvice?.StateRevision != _shopRevision) return;
            lastControlAt = _lastControlActionCompletedAt;
            field = _fieldTracker.State;
            state = GetMatchState();
            matchPhase = _phase;
            isRestEconomy = _matchRest?.Economy.IsRest == true || Match.Economy != null;
            detailVisible = _lastDetailVisible;
            advice = _lastShopAdvice;
            remainingDeploy = _matchRest?.Economy.RemainingDeploy;
            lastRealFieldAt = _lastRealFieldObservedAt;
            lastRealShopAt = _lastRealShopObservedAt;
        }
        if (fromAdvice && !ReferenceEquals(advice, expectedAdvice))
            return;
        bool deploySyncInFlight = Volatile.Read(ref _alphaArkDeploySyncInFlight) != 0;

        (GameAction[] Actions, string Signature, string StateKey)? planned;
        lock (_autoPlacementGate)
        {
            if (fromAdvice)
            {
                planned = PlanAutoAction(advice, latestPlan, latestPhase, field, state, control, matchPhase, isRestEconomy,
                    detailVisible, deploySyncInFlight, remainingDeploy, lastRealFieldAt, _autoPlacementWaitAfterAt,
                    _autoPlacementBoardStateKey, _attemptedAutoSignatures, _autoAttemptsOnUnchangedBoard,
                    autoShopTransition, lastRealShopAt, _autoWaitRequiresFieldScan);
            }
            else
            {
                var p = PlanAutoPlacement(latestPlan, latestPhase, field, control, matchPhase, isRestEconomy, detailVisible,
                    advice, deploySyncInFlight, remainingDeploy, lastRealFieldAt, _autoPlacementWaitAfterAt,
                    _autoPlacementBoardStateKey, _attemptedAutoSignatures, _autoAttemptsOnUnchangedBoard,
                    autoShopTransition);
                planned = p is { } v ? (v.Actions, v.Signature, v.BoardKey) : null;
            }
        }
        if (planned is null) return;

        bool targetsUnverifiedBuyUnit = field is not null && planned.Value.Actions.Any(a => a switch
        {
            MoveAction m => field.Units.Any(u => u.Cell == m.From && u.Source == "buy"),
            SellAction s => field.Units.Any(u => u.Cell == s.From && u.Source == "buy"),
            EquipAction e => field.Units.Any(u => u.Cell == e.Target && u.Source == "buy"),
            _ => false
        });
        if (targetsUnverifiedBuyUnit)
        {
            // A completed scan that still left an inferred slot is not evidence of its location.
            if (lastRealFieldAt > lastControlAt)
            {
                AppLogger.Warn("AutoPlacement", "实屏未确认新购干员格位，已暂停操作");
                return;
            }
            lock (_autoPlacementGate)
            {
                _autoPlacementWaitAfterAt = DateTimeOffset.UtcNow;
                _autoWaitRequiresFieldScan = true;
            }
            AppLogger.Info("AutoPlacement", "动作涉及尚未实屏定位的新购干员，先触发一次收店全盘扫描确认精确格位");
            _alphaArkFieldThrottle.InvalidateScan();
            _controlScanner?.RequestImmediateScan();
            return;
        }

        bool needsCollapse = planned.Value.Actions.OfType<MoveAction>()
            .Any(m => m.From.Zone == "board" && m.To.Zone == "board")
            && Volatile.Read(ref _alphaArkShopCurrentlyOpen)
            && CanAutoToggleShop();
        if (needsCollapse)
        {
            if (!_fieldScanGate.Wait(0)) return;
            if (Interlocked.CompareExchange(ref _autoShopTransitionInFlight, 1, 0) != 0)
            {
                _fieldScanGate.Release();
                return;
            }
            byte[]? collapsed = null;
            try
            {
                collapsed = await TrySetShopOpenForAutoAsync(wantOpen: false, _shopReader?.UiScale, knownCurrentlyOpen: true, token);
                if (collapsed is not null)
                {
                    Volatile.Write(ref _alphaArkShopCurrentlyOpen, false);
                    lock (_fieldGate) _actionsAppliedAt = DateTimeOffset.UtcNow;
                }
            }
            finally
            {
                Volatile.Write(ref _autoShopTransitionInFlight, 0);
                _fieldScanGate.Release();
            }
            if (collapsed is null || token.IsCancellationRequested)
                return;
        }

        bool isMoveBatch = planned.Value.Actions.All(a => a is MoveAction);
        bool isAlphaArk = fromAdvice && AlphaArkRuntime.IsAlphaArkEngine(advice?.ModelId);
        if (token.IsCancellationRequested || !IsPlanStillCurrent(true)) return;
        int attemptNumber;
        lock (_autoPlacementGate)
        {
            if (!string.Equals(_autoPlacementBoardStateKey, planned.Value.StateKey, StringComparison.Ordinal))
            {
                _autoPlacementBoardStateKey = planned.Value.StateKey;
                _attemptedAutoSignatures.Clear();
                _autoAttemptsOnUnchangedBoard = 0;
            }
            _attemptedAutoSignatures.Add(planned.Value.Signature);
            _lastDispatchedAutoAdvice = fromAdvice ? advice?.StateRevision : null;
            attemptNumber = ++_autoAttemptsOnUnchangedBoard;
        }

        bool IsPlanStillCurrent(bool beforeFirstStep)
        {
            var cfg = Settings.Control;
            if (!cfg.Enabled || !cfg.AutoPlacement || cfg.Mode != "auto") return false;
            if (fromAdvice)
            {
                ShopAdvice? curAdvice;
                lock (_fieldGate)
                {
                    curAdvice = _lastShopAdvice;
                    if (beforeFirstStep && (!ReferenceEquals(curAdvice, expectedAdvice)
                        || curAdvice?.StateRevision != _shopRevision))
                        return false;
                    if (beforeFirstStep && isAlphaArk && (isMoveBatch || curAdvice?.Action?.Kind == "end"))
                    {
                        if (Volatile.Read(ref _alphaArkDeploySyncInFlight) != 0
                            || _fieldTracker.State?.UpdatedAt != latestPlan?.BasedOn)
                            return false;
                        lock (_placementGate) return ReferenceEquals(_placement, latestPlan);
                    }
                }
                if (isMoveBatch && isAlphaArk && curAdvice is { Status: "ready" } && curAdvice.Action?.Kind is not ("field" or "bench" or "end"))
                    return false;
                return true;
            }
            if (beforeFirstStep)
            {
                PlacementResult? curPlan;
                string? curPhase;
                lock (_placementGate)
                {
                    curPlan = _placement;
                    curPhase = _placement?.Goal == "alphaark" ? _alphaArkPlacementPhase : null;
                }
                if (!ReferenceEquals(curPlan, expectedPlan) || !string.Equals(curPhase, phase, StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        try
        {
            string kindLabel = advice?.Action?.Kind ?? latestPlan?.Goal ?? "auto";
            AppLogger.Info("AutoPlacement",
                $"trigger mode={(fromAdvice ? "advice" : "plan")} goal={latestPlan?.Goal ?? "none"} phase={latestPhase ?? "none"} action={kindLabel} steps={planned.Value.Actions.Length} collapsedShop={needsCollapse} attempt={attemptNumber}/{MaxAutoAttemptsPerUnchangedBoard} fast={control.FastPlacement}");
            RunActions(planned.Value.Actions, "auto", source: "auto", isAutoPlanStillCurrent: IsPlanStillCurrent);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("AutoPlacement", $"RunActions skipped: {ex.Message}");
        }
    }

    private void TryExecuteAutoAdapt(AdaptAdvice expectedAdapt)
    {
        var control = Settings.Control;
        if (!control.Enabled || !control.AutoPlacement || control.Mode != "auto") return;
        if (Connection.State != "connected") return;
        if (_control?.Current?.State is "running" or "waitingConfirm") return;
        bool autoShopTransition = Volatile.Read(ref _autoShopTransitionInFlight) != 0;
        if (autoShopTransition) return;

        AdaptAdvice? latest;
        string matchPhase;
        bool detailVisible;
        lock (_historyGate) latest = Match.AdaptAdvice;
        lock (_fieldGate) { matchPhase = _phase; detailVisible = _lastDetailVisible; }
        if (!ReferenceEquals(latest, expectedAdapt)) return;

        (GameAction[] Actions, string Signature, string StateKey)? planned;
        int attemptNumber;
        lock (_autoPlacementGate)
        {
            planned = PlanAutoAdapt(latest, control, matchPhase, detailVisible,
                _autoPlacementBoardStateKey, _attemptedAutoSignatures, _autoAttemptsOnUnchangedBoard,
                autoShopTransition);
            if (planned is null) return;
            if (!string.Equals(_autoPlacementBoardStateKey, planned.Value.StateKey, StringComparison.Ordinal))
            {
                _autoPlacementBoardStateKey = planned.Value.StateKey;
                _attemptedAutoSignatures.Clear();
                _autoAttemptsOnUnchangedBoard = 0;
            }
            _attemptedAutoSignatures.Add(planned.Value.Signature);
            attemptNumber = ++_autoAttemptsOnUnchangedBoard;
        }

        bool IsAdaptStillCurrent(bool beforeFirstStep)
        {
            var cfg = Settings.Control;
            if (!cfg.Enabled || !cfg.AutoPlacement || cfg.Mode != "auto") return false;
            if (!beforeFirstStep) return true;
            lock (_historyGate) return ReferenceEquals(Match.AdaptAdvice, expectedAdapt);
        }

        try
        {
            var pick = (PickAdaptAction)planned.Value.Actions[0];
            AppLogger.Info("AutoPlacement",
                $"trigger mode=adapt round={expectedAdapt.Round} family={expectedAdapt.Family ?? "unknown"} pickIndex={pick.Index} attempt={attemptNumber}/{MaxAutoAttemptsPerUnchangedBoard}");
            RunActions(planned.Value.Actions, "auto", source: "auto", isAutoPlanStillCurrent: IsAdaptStillCurrent);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("AutoPlacement", $"adapt RunActions skipped: {ex.Message}");
        }
    }

    private void TryExecuteAutoStrategy(MatchStrategyReader.Option[] expectedVisible)
    {
        var control = Settings.Control;
        if (!control.Enabled || !control.AutoPlacement || control.Mode != "auto") return;
        if (Connection.State != "connected") return;
        if (_control?.Current?.State is "running" or "waitingConfirm") return;
        bool autoShopTransition = Volatile.Read(ref _autoShopTransitionInFlight) != 0;
        if (autoShopTransition) return;

        MatchStrategyReader.Option[]? latestVisible;
        string matchPhase;
        bool detailVisible;
        lock (_fieldGate)
        {
            latestVisible = _visibleStrategies;
            matchPhase = _phase;
            detailVisible = _lastDetailVisible;
        }
        if (latestVisible is not { Length: > 0 }) return;
        var advice = Match.StrategyAdvice;

        (GameAction[] Actions, string Signature, string StateKey)? planned;
        int attemptNumber;
        lock (_autoPlacementGate)
        {
            planned = PlanAutoStrategy(latestVisible, advice, Settings.ShopAdviceEngine, control, matchPhase, detailVisible,
                _autoPlacementBoardStateKey, _attemptedAutoSignatures, _autoAttemptsOnUnchangedBoard, autoShopTransition);
            if (planned is null) return;
            if (!string.Equals(_autoPlacementBoardStateKey, planned.Value.StateKey, StringComparison.Ordinal))
            {
                _autoPlacementBoardStateKey = planned.Value.StateKey;
                _attemptedAutoSignatures.Clear();
                _autoAttemptsOnUnchangedBoard = 0;
            }
            _attemptedAutoSignatures.Add(planned.Value.Signature);
            attemptNumber = ++_autoAttemptsOnUnchangedBoard;
        }

        bool IsStrategyStillCurrent(bool beforeFirstStep)
        {
            var cfg = Settings.Control;
            if (!cfg.Enabled || !cfg.AutoPlacement || cfg.Mode != "auto") return false;
            if (!beforeFirstStep) return true;
            lock (_fieldGate) return _phase == "strategy" && _visibleStrategies is { Length: > 0 };
        }

        try
        {
            var pick = (PickStrategyAction)planned.Value.Actions[0];
            AppLogger.Info("AutoPlacement",
                $"trigger mode=strategy pick={pick.StrategyId} visible={latestVisible.Length} attempt={attemptNumber}/{MaxAutoAttemptsPerUnchangedBoard}");
            RunActions(planned.Value.Actions, "auto", source: "auto", isAutoPlanStillCurrent: IsStrategyStillCurrent);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("AutoPlacement", $"strategy RunActions skipped: {ex.Message}");
        }
    }

    /// <summary>
    /// 监听自动执行任务结束：记录真实画面复核水位线防止死循环；
    /// 若被玩家手动接管（移动鼠标/按键/停止键/点击停止），自动切回人工模式。
    /// </summary>
    internal void OnControlJobChangedForAutoPlacement(ControlJob job)
    {
        if (job.Source != "auto") return;
        if (job.State is "done" or "failed" or "stopped")
        {
            bool receiptFailed = job.State == "failed" && job.Reason == "verify";
            bool executedAnyStep = receiptFailed || job.Steps.Any(s => s.State == "done");
            bool isOpeningOrAdaptOnly = job.Steps.Length > 0 && job.Steps.All(s => s.Action is PickAdaptAction or PickStrategyAction);
            bool hasNonMove = job.Steps.Any(s => s.Action is not MoveAction);
            bool shopOnly = job.Steps.Length > 0 && job.Steps.All(s => s.Action is RefreshAction or UpgradeAction or FreezeAction);
            bool committedInMemory;
            lock (_fieldGate)
            {
                committedInMemory = _lastAutoActionCommittedInMemory;
                _lastAutoActionCommittedInMemory = false;
            }
            bool allStepsVerified = job.State == "done"
                && job.Steps.Length > 0
                && job.Steps.All(s => s.State == "done" && s.Verified == true);
            int attempts;
            bool shouldWaitRealFrame = executedAnyStep && !isOpeningOrAdaptOnly && (hasNonMove || !allStepsVerified);
            bool needsFieldScan = shouldWaitRealFrame && !shopOnly && !committedInMemory;
            lock (_autoPlacementGate)
            {
                // 轻量实屏回执已全部核验通过的移动并即时更新棋盘，无需卡在全盘重扫水位线上；
                // 纯商店动作（刷新/升级/冻结）只需等待下一帧新商店快照，绝不触发多余收放商店全盘重扫。
                if (shouldWaitRealFrame)
                {
                    _autoPlacementWaitAfterAt = job.EndedAt ?? DateTimeOffset.UtcNow;
                    _autoWaitRequiresFieldScan = needsFieldScan;
                }
                attempts = _autoAttemptsOnUnchangedBoard;
                // 单次失败且未达到重试上限时允许同签名再试一次（仍受 MaxAutoAttemptsPerUnchangedBoard=2 硬上限保护）。
                if (job.State == "failed" && !receiptFailed && attempts < MaxAutoAttemptsPerUnchangedBoard)
                    _attemptedAutoSignatures.Clear();
            }
            if (shouldWaitRealFrame)
            {
                if (hasNonMove)
                {
                    _controlScanner?.InvalidateShop();
                    _controlScanner?.RequestImmediateScan();
                }
                if (needsFieldScan) _alphaArkFieldThrottle.InvalidateScan();
                if (attempts >= MaxAutoAttemptsPerUnchangedBoard && job.State == "done")
                    AppLogger.Info("AutoPlacement", $"completed attempt {attempts}/{MaxAutoAttemptsPerUnchangedBoard}; awaiting real state change before next auto action");
            }
        }
        if (job.State == "stopped" && job.Reason is "user" or "hotkey" or "input")
            DisableAutoPlacementFromInterrupt(job.Reason);
    }

    internal void DisableAutoPlacementFromInterrupt(string reason)
    {
        CancelPendingAutoPlacement();
        SettingsDto updated;
        lock (_fieldGate)
        {
            if (!Settings.Control.AutoPlacement) return;
            updated = Settings with { Control = Settings.Control with { AutoPlacement = false } };
            Settings = updated;
        }
        try { SettingsStore?.SaveSettings(updated); }
        catch (Exception ex) { AppLogger.Warn("AutoPlacement", $"save settings on manual handoff failed: {ex.Message}"); }
        AppLogger.Info("AutoPlacement", $"reverted to manual mode due to interrupt reason={reason}");
        Changed?.Invoke("settings", updated);
    }
}

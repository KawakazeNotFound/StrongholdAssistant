using ASPAssistant.Core.Control;
using ASPAssistant.Core.Models;
using ASPAssistant.Core.Services;

namespace StrongholdAssistant.Host;

public sealed partial class HostApi
{
    // 预检和完成回写使用同一套格子变化规则，跳过没有观测依据的落点。
    private sealed class ActionState(MatchState state, FieldState? field, int? remaining)
    {
        private readonly Dictionary<FieldCell, FieldUnit>? _units = field?.Units.ToDictionary(u => u.Cell);
        private readonly MatchCard[] _shop = state.Shop.ToArray();
        private int? _money = state.Money.Value, _upgrade = state.UpgradeCost.Value, _level = state.Level.Value;
        private int? _remaining = remaining;
        private bool _uncertainOccupancy;
        public FieldUnit[]? Units => _units?.Values.OrderBy(u => u.Zone).ThenBy(u => u.Row).ThenBy(u => u.Col).ToArray();

        public string? Apply(GameAction action, string phase, bool check)
        {
            string required = action switch { PickAdaptAction => "adapt", PickStrategyAction => "strategy",
                PickCustomAction => "custom", _ => "rest" };
            if (check && phase != "unknown" && phase != required) return $"当前阶段 {phase}，此动作需要 {required}";
            var from = action switch { MoveAction m => m.From, SellAction s => s.From, FaceAction f => f.At, _ => null };
            if (check && from != null && !_uncertainOccupancy && _units != null && !_units.ContainsKey(from))
                return "起点格没有干员";
            switch (action)
            {
                case BuyAction buy:
                    if (buy.Slot is < 0 or > 5) return "卡位超出范围";
                    var card = _shop[buy.Slot];
                    if (check && card.Bought.Value == true) return $"{buy.Slot + 1} 号卡位已买或为空";
                    if (check && _money < card.Price.Value) return $"资金 {_money}，买 {buy.Slot + 1} 号卡位要 {card.Price.Value}";
                    if (check && !_uncertainOccupancy && _units != null && card.Kind.Value == "operator"
                        && card.Card.Value?.Name.Value is { } target && _units.Values.Count(u => u.Zone == "bench") == 10
                        && _units.Values.All(u => u.Status is "sure" or "auto" && u.Operator != target))
                        return "整备区已满";
                    _money -= card.Price.Value;
                    _shop[buy.Slot] = new() { Bought = BoolFact(true, "inferred") };
                    if (_units == null || card.Kind.Value == "equipment") break;
                    if (card.Card.Value?.Name.Value is not { } name || card.Tier.Value is not int tier
                        || _units.Values.Count(u => u.Operator == name && u.Elite != true) >= 2)
                    { _uncertainOccupancy = true; break; }
                    var empty = Enumerable.Range(1, 10).Reverse().Select(c => new FieldCell("bench", c, 0))
                        .FirstOrDefault(c => !_units.ContainsKey(c));
                    if (empty != null && !_uncertainOccupancy)
                        _units[empty] = new("bench", empty.Col, 0, tier, name, "inferred")
                        {
                            Elite = card.Price.Value is > 0 ? false : null
                        };
                    break;
                case SellAction sell:
                    if (sell.From.Zone == "board") _remaining++;
                    _units?.Remove(sell.From);
                    _money = null;
                    break;
                case EquipAction equip:
                    if (check && equip.BagSlot is < 0 or >= EquipmentBagReader.SlotCount) return "装备槽超出范围";
                    if (check && !_uncertainOccupancy && _units != null && !_units.ContainsKey(equip.Target))
                        return "目标格没有干员";
                    break;
                case MoveAction move:
                    if (check && move.From.Zone == "bench" && move.To.Zone == "board" && _remaining <= 0)
                        return "场上没有剩余部署名额";
                    if (_units == null) { _remaining = null; break; }
                    bool occupied = _units.TryGetValue(move.To, out var other);
                    if (!occupied && move.From.Zone != move.To.Zone) _remaining += move.To.Zone == "board" ? -1 : 1;
                    if (_units.Remove(move.From, out var unit))
                    {
                        if (other != null) _units[move.From] = At(other, move.From);
                        _units[move.To] = At(unit, move.To);
                    }
                    break;
                case RefreshAction:
                    if (check && _money < state.RefreshCost.Value) return $"资金 {_money}，刷新要 {state.RefreshCost.Value}";
                    _money -= state.RefreshCost.Value;
                    Array.Fill(_shop, new MatchCard());
                    break;
                case UpgradeAction:
                    if (check && _level >= 6) return "调度中心已满级";
                    if (check && _money < _upgrade) return $"资金 {_money}，升级要 {_upgrade}";
                    _money -= _upgrade;
                    _upgrade = _level = null;
                    break;
            }
            return null;
        }

        private static FieldUnit At(FieldUnit u, FieldCell cell) =>
            u with { Zone = cell.Zone, Col = cell.Col, Row = cell.Row, Source = "inferred" };
    }

    private FieldState? _inferredState, _beforeActions;
    private MatchState? _beforeState;
    private int _actionGeneration;
    private DateTimeOffset _actionsAppliedAt;
    private bool _lastAutoActionCommittedInMemory;

    internal int ResolveOperatorMergeThreshold(string operatorName)
    {
        var op = _operators.FirstOrDefault(o => string.Equals(o.Name, operatorName, StringComparison.Ordinal));
        if (op?.Normal?.Traits is { Count: > 0 } traits)
        {
            foreach (var t in traits)
            {
                if (t.TraitDescription.Contains("只需两名", StringComparison.Ordinal)
                    || t.TraitDescription.Contains("只需2名", StringComparison.Ordinal))
                    return 2;
            }
        }
        return 3;
    }

    internal bool OperatorGrantsEquipmentOnBuy(string operatorName)
    {
        var op = _operators.FirstOrDefault(o => string.Equals(o.Name, operatorName, StringComparison.Ordinal));
        if (op is null) return false;
        foreach (var t in (op.Normal?.Traits ?? []).Concat(op.Elite?.Traits ?? []))
        {
            if (t.EquipmentDraw is not null) return true;
            if (t.TraitDescription.Contains("<获得时>", StringComparison.Ordinal)
                && (t.TraitDescription.Contains("获得一件", StringComparison.Ordinal)
                    || t.TraitDescription.Contains("获得两件", StringComparison.Ordinal)
                    || t.TraitDescription.Contains("获得1件", StringComparison.Ordinal)
                    || t.TraitDescription.Contains("获得2件", StringComparison.Ordinal)
                    || t.TraitDescription.Contains("装备", StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    internal bool OperatorSpawnsUnitOnSell(string operatorName)
    {
        var op = _operators.FirstOrDefault(o => string.Equals(o.Name, operatorName, StringComparison.Ordinal));
        if (op is null) return false;
        foreach (var t in (op.Normal?.Traits ?? []).Concat(op.Elite?.Traits ?? []))
        {
            if (t.TraitDescription.Contains("<售出时>", StringComparison.Ordinal)
                && (t.TraitDescription.Contains("招募", StringComparison.Ordinal)
                    || t.TraitDescription.Contains("获得一名", StringComparison.Ordinal)
                    || t.TraitDescription.Contains("获得1名", StringComparison.Ordinal)))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 恒定成立的买卡/卖人操作直接更新棋盘内存，无需收起商店花 5 秒全盘重扫：
    /// - 买普通干员且未达合成阈值、整备区有空位且不附赠装备 -> 直接放入整备区空位；
    /// - 买干员恰好触发 2 合 1（如星极）或 3 合 1 精锐合成且场上素材 ≤ 1 名 -> 确定性标记存活格 Elite=true 并移除消耗素材；
    /// - 卖出无售出召唤特效的干员 -> 直接移除该格并返还部署名额（若在场上）。
    /// 任何存在歧义的场景（场上 ≥ 2 同名素材合成、附赠装备、卖人召怪、整备区满）均返回 false 回退真实重扫。
    /// </summary>
    internal static bool TryProjectDeterministicShopMutation(
        FieldState before,
        MatchState beforeState,
        GameAction action,
        DateTimeOffset at,
        Func<string, int> mergeThreshold,
        Func<string, bool> grantsEquipOnBuy,
        Func<string, bool> spawnsUnitOnSell,
        out FieldState? projected,
        out int deployDelta)
    {
        projected = null;
        deployDelta = 0;
        var units = before.Units.ToDictionary(u => u.Cell);

        if (action is BuyAction buy)
        {
            if (buy.Slot is < 0 or > 5) return false;
            var card = beforeState.Shop.ElementAtOrDefault(buy.Slot);
            if (card is null || card.Bought.Value == true || card.Kind.Value != "operator")
                return false;
            string? opName = card.Card.Value?.Name.Value ?? buy.Expect;
            int? tier = card.Tier.Value;
            if (string.IsNullOrEmpty(opName) || tier is not (>= 1 and <= 6))
                return false;
            if (card.Price.Value is int price && beforeState.Money.Value is int money && money < price)
                return false;
            if (grantsEquipOnBuy(opName))
                return false;

            int threshold = Math.Max(2, mergeThreshold(opName));
            var existing = units.Values
                .Where(u => string.Equals(u.Operator, opName, StringComparison.Ordinal) && u.Elite != true)
                .ToArray();

            if (existing.Length < threshold - 1)
            {
                var empty = Enumerable.Range(1, 10).Reverse()
                    .Select(c => new FieldCell("bench", c, 0))
                    .FirstOrDefault(c => !units.ContainsKey(c));
                if (empty is null) return false;
                units[empty] = new FieldUnit("bench", empty.Col, 0, tier.Value, opName, "buy")
                {
                    Status = "sure",
                    Elite = card.Price.Value is > 0 ? false : null
                };
            }
            else if (existing.Length == threshold - 1)
            {
                var boardMats = existing.Where(u => u.Zone == "board").ToArray();
                var benchMats = existing.Where(u => u.Zone == "bench").OrderBy(u => u.Col).ToArray();
                if (boardMats.Length >= 2)
                    return false;
                FieldUnit survivor = boardMats.Length == 1 ? boardMats[0] : benchMats[0];
                foreach (var mat in existing)
                {
                    if (mat.Cell != survivor.Cell)
                        units.Remove(mat.Cell);
                }
                units[survivor.Cell] = survivor with { Elite = true, Status = "sure", Source = "drag" };
            }
            else
            {
                return false;
            }

            projected = before with
            {
                UpdatedAt = at.ToString("O"),
                Units = units.Values.OrderBy(u => u.Zone == "bench" ? 0 : 1).ThenBy(u => u.Row).ThenBy(u => u.Col).ToArray()
            };
            return true;
        }

        if (action is SellAction sell)
        {
            if (!units.TryGetValue(sell.From, out var sold)) return false;
            if (sold.Operator is { } opName && spawnsUnitOnSell(opName)) return false;
            units.Remove(sell.From);
            if (sell.From.Zone == "board") deployDelta = 1;
            projected = before with
            {
                UpdatedAt = at.ToString("O"),
                Units = units.Values.OrderBy(u => u.Zone == "bench" ? 0 : 1).ThenBy(u => u.Row).ThenBy(u => u.Col).ToArray()
            };
            return true;
        }

        return false;
    }

    private void BeginFieldActions()
    {
        lock (_fieldGate)
        {
            _beforeActions = Field;
            _beforeState = GetMatchState();
            _actionGeneration = _fieldGeneration;
        }
    }

    internal static FieldState ProjectVerifiedMove(FieldState before, MoveAction move, DateTimeOffset at)
    {
        var units = before.Units.ToDictionary(u => u.Cell);
        if (units.Remove(move.From, out var moved))
        {
            if (units.Remove(move.To, out var displaced))
                units[move.From] = displaced with { Zone = move.From.Zone, Col = move.From.Col, Row = move.From.Row, Source = "drag", Dir = null };
            units[move.To] = moved with
            {
                Zone = move.To.Zone,
                Col = move.To.Col,
                Row = move.To.Row,
                Source = "drag",
                Dir = move.To.Zone == "board" ? move.Facing : null
            };
        }
        return before with
        {
            UpdatedAt = at.ToString("O"),
            Units = units.Values.OrderBy(u => u.Zone == "bench" ? 0 : 1).ThenBy(u => u.Row).ThenBy(u => u.Col).ToArray()
        };
    }

    private void CompleteFieldActions(ControlJob job)
    {
        FieldState? verifiedFieldToPublish = null;
        FieldOverlayGeometry? verifiedOverlay = null;
        bool triggerAlphaArkRefresh = false;
        bool alphaArkShopOpen = false;
        lock (_fieldGate)
        {
            if (_beforeState == null || _actionGeneration != _fieldGeneration) return;
            var doneSteps = job.Steps.Where(s => s.State == "done").ToArray();
            var done = doneSteps.Select(s => s.Action).ToArray();
            if (!done.Any(a => a is BuyAction or MoveAction or SellAction or EquipAction or RefreshAction or UpgradeAction or FreezeAction)) return;
            var endedAt = job.EndedAt ?? DateTimeOffset.UtcNow;
            _actionsAppliedAt = endedAt;
            _lastControlActionCompletedAt = endedAt;
            _lastAutoActionCommittedInMemory = false;

            // 自动极速放置分支：严格区分“轻量实屏回执已确认（Verified == true）”与“未确认/歧义”。
            if (job.Source == "auto" && doneSteps.All(s => s.Action is MoveAction))
            {
                bool allVerified = doneSteps.Length > 0 && doneSteps.All(s => s.Verified == true);
                if (!allVerified)
                {
                    // 未获实屏回执确认时不伪造棋盘，立即放开全盘扫描节流复核真实画面。
                    _alphaArkFieldThrottle.InvalidateScan();
                    return;
                }
                if (_beforeActions is not { } verifiedBefore
                    || Field is not { } verifiedCurrent || verifiedCurrent.Round != verifiedBefore.Round)
                {
                    _alphaArkFieldThrottle.InvalidateScan();
                    return;
                }
                var projected = verifiedBefore;
                int deployDelta = 0;
                foreach (var move in done.OfType<MoveAction>())
                {
                    bool destOccupied = projected.Units.Any(u => u.Cell == move.To);
                    if (!destOccupied && move.From.Zone != move.To.Zone)
                        deployDelta += move.To.Zone == "board" ? -1 : 1;
                    projected = ProjectVerifiedMove(projected, move, endedAt);
                }
                if (_fieldTracker.ApplyInferredChanges(verifiedBefore, projected.Units, endedAt))
                {
                    _inferredState = null;
                    if (endedAt > _lastRealFieldObservedAt) _lastRealFieldObservedAt = endedAt;
                    if (_matchRest is { Economy.RemainingDeploy: int rd } verifiedRest && deployDelta != 0)
                    {
                        int updatedRd = Math.Max(0, rd + deployDelta);
                        _matchRest = verifiedRest with { Economy = verifiedRest.Economy with { RemainingDeploy = updatedRd } };
                        _alphaArkFieldThrottle.SyncVerifiedDeploy(updatedRd, Environment.TickCount64);
                    }
                    else
                    {
                        _alphaArkFieldThrottle.SyncVerifiedDeploy(_matchRest?.Economy.RemainingDeploy, Environment.TickCount64);
                    }
                    bool alphaArk = AlphaArkRuntime.IsAlphaArkEngine(Settings.ShopAdviceEngine);
                    if (alphaArk)
                    {
                        bool promoBanner = PromoBannerVisible?.Invoke() == true;
                        bool suppressMask = IsAlphaArkFinalLockActiveLocked(_fieldTracker.State?.Round, _matchRest?.Economy, promoBanner);
                        _alphaArkRoundMemory.Observe(_fieldTracker.State, suppressMaskRecording: suppressMask);
                        triggerAlphaArkRefresh = Settings.ShopAdvice;
                        alphaArkShopOpen = Volatile.Read(ref _alphaArkShopCurrentlyOpen);
                    }
                    verifiedFieldToPublish = _fieldTracker.State;
                    verifiedOverlay = _fieldOverlayGeometry;
                    ASPAssistant.Core.AppLogger.Info("Field", $"轻量回执确认 {doneSteps.Length} 步移动，已即时更新棋盘（deployDelta={deployDelta}）");
                }
                else
                {
                    _alphaArkFieldThrottle.InvalidateScan();
                }
                goto PublishVerified;
            }
            if (_matchRest is { } rest && rest.Economy.Round == _beforeState.Round.Value)
            {
                // 刷新会换一批商品，刷新前的购买记录不可套在新卡上。
                var buys = done.Skip(Array.FindLastIndex(done, a => a is RefreshAction) + 1)
                    .OfType<BuyAction>().Select(b => b.Slot).ToHashSet();
                var purchased = rest.Cards.Where(c => buys.Contains(c.Slot)).Select(c => c.Slot).ToArray();
                if (purchased.Length > 0)
                    _matchRest = rest with { Cards = rest.Cards.Where(c => !buys.Contains(c.Slot)).ToArray(),
                        Purchased = rest.Purchased.Concat(purchased).Distinct().ToArray() };
            }
            bool invalidateShop = done.Any(a => a is BuyAction or SellAction or EquipAction or RefreshAction or UpgradeAction or FreezeAction);
            bool mutatesField = done.Any(a => a is BuyAction or SellAction or EquipAction or MoveAction);
            if (job.Source == "auto" && job.State == "done" && done.Length == 1 && doneSteps[0].Verified == true
                && done[0] is BuyAction or SellAction
                && _beforeActions is { } memBefore && Field is { } memCurrent && memCurrent.Round == memBefore.Round
                && TryProjectDeterministicShopMutation(
                    memBefore, _beforeState, done[0], endedAt,
                    ResolveOperatorMergeThreshold, OperatorGrantsEquipmentOnBuy, OperatorSpawnsUnitOnSell,
                    out var memProjected, out int memDeployDelta)
                && memProjected is not null
                && _fieldTracker.ApplyInferredChanges(memBefore, memProjected.Units, endedAt))
            {
                _inferredState = null;
                _lastAutoActionCommittedInMemory = true;
                if (endedAt > _lastRealFieldObservedAt) _lastRealFieldObservedAt = endedAt;
                int? updatedRd = _matchRest?.Economy.RemainingDeploy;
                if (updatedRd is int rd && memDeployDelta != 0)
                {
                    updatedRd = Math.Max(0, rd + memDeployDelta);
                    _matchRest = _matchRest! with { Economy = _matchRest.Economy with { RemainingDeploy = updatedRd } };
                }
                // 卖出收益取决于实屏；未读到时不得用哨兵金额覆盖观测。
                int? syncedMoney = done[0] is SellAction ? null : _beforeState.Money.Value;
                _alphaArkFieldThrottle.SyncVerifiedDeploy(updatedRd, Environment.TickCount64, syncedMoney);
                bool alphaArk = AlphaArkRuntime.IsAlphaArkEngine(Settings.ShopAdviceEngine);
                if (alphaArk)
                {
                    bool promoBanner = PromoBannerVisible?.Invoke() == true;
                    bool suppressMask = IsAlphaArkFinalLockActiveLocked(_fieldTracker.State?.Round, _matchRest?.Economy, promoBanner);
                    _alphaArkRoundMemory.Observe(_fieldTracker.State, suppressMaskRecording: suppressMask);
                }
                if (invalidateShop) _controlScanner?.InvalidateShop();
                verifiedFieldToPublish = _fieldTracker.State;
                verifiedOverlay = _fieldOverlayGeometry;
                ASPAssistant.Core.AppLogger.Info("Field",
                    $"确定性内存提交 {done[0].GetType().Name}，跳过全盘重扫（deployDelta={memDeployDelta}）");
                goto PublishVerified;
            }
            if (_beforeActions is not { } before
                || Field is not { } current || current.Round != before.Round)
            {
                if (invalidateShop) _controlScanner?.InvalidateShop();
                if (mutatesField) _alphaArkFieldThrottle.InvalidateScan();
                return;
            }
            var projection = new ActionState(_beforeState, before, null);
            foreach (var action in done) projection.Apply(action, "unknown", false);
            if (_fieldTracker.ApplyInferredChanges(before, projection.Units!, endedAt))
                _inferredState = _fieldTracker.State;
            if (invalidateShop) _controlScanner?.InvalidateShop();
            if (mutatesField) _alphaArkFieldThrottle.InvalidateScan();
            return;
        }

    PublishVerified:
        if (verifiedFieldToPublish is not null)
        {
            RecomputeTracking(triggerAdvice: false);
            FieldOverlayChanged?.Invoke(verifiedFieldToPublish, verifiedOverlay);
            Changed?.Invoke("field", verifiedFieldToPublish);
            if (triggerAlphaArkRefresh)
                _ = alphaArkShopOpen ? UpdateShopAdviceAsync() : UpdateCollapsedAlphaArkPlacementAsync();
        }
    }
}

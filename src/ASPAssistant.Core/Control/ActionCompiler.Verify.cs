using ASPAssistant.Core.Services;
using ASPAssistant.Core.Models;

namespace ASPAssistant.Core.Control;

public sealed partial class ActionCompiler
{
    internal static bool? VerifyRefresh(int? beforeMoney, int? afterMoney, int? cost,
        int? beforeFree, int? afterFree, bool changed)
    {
        if (!changed && !(afterFree < beforeFree)) return false;
        if (beforeMoney is null || afterMoney is null) return null;
        if (beforeFree > 0 || cost == 0) return afterMoney >= beforeMoney;
        if (cost > 0) return beforeMoney - afterMoney == cost;
        return beforeFree == 0 ? afterMoney < beforeMoney : null;
    }

    public VerifyResult Verify(GameAction action, ControlFrame before, ControlFrame after)
    {
        if (action is StartSoloAction or LeaveResultAction) return VerifyMenu(action, before, after);
        return VerifyViews(action, Read(action, before, needGeometry: false), after);
    }

    public VerifyResult VerifyObservedAction(GameAction action, ControlFrame before, ControlFrame after, int? freeRefreshBefore = null)
    {
        if (before.State is null || action is not (BuyAction or RefreshAction or UpgradeAction or FreezeAction or SellAction or EquipAction))
            return new(null, "缺少操作前的真实观测");
        if (action is BuyAction buy && before.State.Shop.ElementAtOrDefault(buy.Slot)?.Card.Value?.Name.Value is null)
            return new(null, "缺少购买前卡位身份");
        return VerifyViews(action, new View(before) { Board = true, Free = freeRefreshBefore }, after);
    }

    public static bool? VerifyMoveIdentity(MoveAction move, FieldState before, FieldState after)
    {
        if (before.Round != after.Round || before.MapId != after.MapId) return null;
        var original = before.Units.FirstOrDefault(unit => unit.Cell == move.From);
        var replaced = before.Units.FirstOrDefault(unit => unit.Cell == move.To);
        var source = after.Units.FirstOrDefault(unit => unit.Cell == move.From);
        var target = after.Units.FirstOrDefault(unit => unit.Cell == move.To);
        if (original is null || move.Expect is not null && original.Operator != move.Expect) return false;
        if (original.Operator is null || replaced is { Operator: null } || target is { Operator: null } || source is { Operator: null }) return null;
        static bool Matches(FieldUnit? actual, FieldUnit? expected) => expected is null ? actual is null
            : actual?.Tier == expected.Tier && actual.Operator == expected.Operator;
        return move.From != move.To && !Matches(original, replaced) && Matches(target, original) && Matches(source, replaced);
    }

    private VerifyResult VerifyViews(GameAction action, View b, ControlFrame after)
    {
        var before = b.Frame;
        var a = Read(action, after, needGeometry: false);
        if (before.State?.Round.Value is int round && a.Economy?.Round is int currentRound && round != currentRound)
            return new(null, "回合已切换，无法核对上一回合的操作");
        if (action is ReadyAction { On: true })
        {
            if (a.ReadyConfirmation != null) return new(b.Board && b.ReadyConfirmation == null, "游戏正在等待确认进入战斗");
            if (a.Battle || a.Ready == true) return new(true, null) { Complete = true };
            return new(false, "未确认进入战斗或已就绪");
        }
        if (action is UpgradeAction && a.Board &&
            Join(Region(a, 0, (int)(a.H * .85), (int)(a.W * .65), (int)(a.H * .12))).Contains("确认升级"))
            return new(false, "游戏正在等待确认升级");
        if (action is PickAdaptAction adapt)
        {
            if (!AdaptPage(b)) return new(false, "操作前未认出机变页");
            if (!AdaptPage(a)) return new(a.Heading.Contains("回合") ? true : null, null) { Complete = true };
            if (AdaptConfirm(b, adapt.Index) == null) return new(AdaptConfirm(a, adapt.Index) != null, null);
            return new(AdaptConfirm(a, adapt.Index) == null && AdaptMarked(a, adapt.Index), null) { Complete = true };
        }
        bool? ok = Check();
        if (ok != true && action is BuyAction purchase)
            return new(ok, $"购买回执：卡位 {purchase.Slot + 1}，余额 {b.Money}→{a.Economy?.Money}，价格 {StateCard(b, purchase.Slot)?.Price.Value}，当前卡牌 {a.Cards.GetValueOrDefault(purchase.Slot)}，空位 {a.EmptySlots.Contains(purchase.Slot)}，商店 {a.Shop}");
        return new(ok, ok switch { true => null, false => "前后画面的变化与动作不符", null => "未能从画面核对结果" });

        bool? Check()
        {
            if (action is PickStrategyAction strategy)
            {
                if (!StrategyPage(b)) return false;
                var reader = new MatchStrategyReader(_ocr, _data, _strategies);
                string? id = reader.ReadSelectionAsync(after.Image, a.W, a.H).GetAwaiter().GetResult();
                if (id is not null) return id == strategy.StrategyId;
                if (StrategyPage(a)) return false;
                return after.State?.StrategyId.Value is { } current ? current == strategy.StrategyId : null;
            }
            if (action is PickCustomAction custom)
            {
                if (b.Custom is null || b.Custom.IsFinal) return false;
                bool ContainsRequested(IEnumerable<string?> names)
                {
                    var selected = names.ToHashSet();
                    return custom.Operators.Length == 0 ? selected.Count == 0 : custom.Operators.All(selected.Contains);
                }
                if (a.Custom is { IsFinal: true } final)
                    return ContainsRequested(final.Cards.Where(c => c.Tier == custom.Tier).Select(c => c.Name));
                if (a.Custom is not null) return false;
                if (after.State?.CustomPicks.Value is not { } picks) return null;
                return ContainsRequested((picks.GetValueOrDefault(custom.Tier) ?? []).Select(c => c.Name.Value));
            }
            if (!b.Board || !a.Board) return false;
            switch (action)
            {
                case ReadyAction ready:
                    return a.Ready.HasValue ? a.Ready == ready.On : null;
                case FreezeAction freeze:
                    return a.Frozen.HasValue ? a.Frozen == freeze.On : null;
                case MoveAction move:
                    if (before.Field is null || after.Field is null) return null;
                    return VerifyMoveIdentity(move, before.Field, after.Field);
                case FaceAction face:
                    if (before.Field != null && after.Field != null && b.Unit(face.At) != null && a.Unit(face.At) == null)
                        return false;
                    string? dir = after.State?.Units.Value?.FirstOrDefault(u =>
                        u.Zone.Value == face.At.Zone && u.Col.Value == face.At.Col && u.Row.Value == face.At.Row)?.Dir.Value;
                    return dir is null ? null : dir == face.Facing;
                case SellAction sell:
                    if (before.Field is null || after.Field is null || !b.Money.HasValue || a.Economy?.Money is null) return null;
                    return b.Unit(sell.From) is { } sold && (sell.Expect is null || sold.Operator == sell.Expect)
                        && a.Unit(sell.From) is null && a.Money > b.Money;
                case EquipAction equip:
                    if (before.Field is null || after.Field is null) return null;
                    if (b.Unit(equip.Target) is not { } beforeTarget
                        || (equip.ExpectOperator is not null && beforeTarget.Operator != equip.ExpectOperator))
                        return false;
                    var afterTarget = a.Unit(equip.Target);
                    if (afterTarget is null) return false;
                    var beforeBag = before.Field.Bag?.FirstOrDefault(x => x.Slot == equip.BagSlot);
                    var afterBag = after.Field.Bag?.FirstOrDefault(x => x.Slot == equip.BagSlot);
                    if (beforeTarget.Operator is not null && afterTarget.Operator != beforeTarget.Operator) return null;
                    bool? bagEmptied = (beforeBag is { Occluded: false } && after.Field.Bag is not null && afterBag is null) ? true
                        : (afterBag is { Occluded: false } && (beforeBag is null || (afterBag.Name == beforeBag.Name && afterBag.Elite == beforeBag.Elite))) ? false
                        : null;
                    var bEq = beforeTarget.Equipment;
                    var aEq = afterTarget.Equipment;
                    bool? equipChanged = bEq is not null && aEq is not null
                        ? aEq.Length > bEq.Length || !bEq.SequenceEqual(aEq)
                        : null;
                    if (bagEmptied == true || equipChanged == true) return true;
                    if (bagEmptied == false) return false;
                    if (equipChanged == false && beforeBag is null && afterBag is null) return false;
                    return null;
                case BuyAction buy:
                    if (buy.Slot is < 0 or > 5) return false;
                    string? name = Card(b, buy.Slot);
                    if (name is null || buy.Expect is not null && name != buy.Expect) return false;
                    if (a.Cards.ContainsKey(buy.Slot)) return false;
                    bool? empty = a.EmptySlots.Contains(buy.Slot) ? true : null;
                    var price = StateCard(b, buy.Slot)?.Price.Value;
                    bool? spent = a.Economy?.Money is int observed && b.Money is int previous
                        ? price is int expected ? previous - observed == expected : observed < previous
                        : null;
                    if (spent == false) return false;
                    // 售罄槽仍有卡框。扣款精确匹配且其余可见卡位逐一未变时，不依赖卡框消失。
                    if (empty is null && price > 0 && spent == true && a.Shop && before.State is { } prior
                        && a.Cards.Count > 0 && a.Cards.All(pair => Card(b, pair.Key) == pair.Value)
                        && Enumerable.Range(0, prior.Shop.Length)
                            .All(index => index == buy.Slot || Card(b, index) is null || a.Cards.ContainsKey(index)))
                        return true;
                    if (StateCard(b, buy.Slot)?.Price.Value == 0 && empty == true)
                        return a.Economy?.Money is int balance && b.Money is int initial ? balance == initial : null;
                    bool? gained = before.Field != null && after.Field != null && !ReferenceEquals(before.Field, after.Field) ?
                        after.Field.Units.Count(u => u.Zone == "bench") > before.Field.Units.Count(u => u.Zone == "bench") : null;
                    bool?[] signals = [empty, spent, gained];
                    return signals.Count(v => v == true) >= 2 ? true : signals.Count(v => v == false) >= 2 ? false : null;
                case RefreshAction:
                    if (!a.Shop) return null;
                    bool changed = Enumerable.Range(0, 6).Any(i => Card(a, i) is { } card && card != Card(b, i));
                    return VerifyRefresh(b.Money, a.Economy?.Money,
                        b.Economy?.RefreshCost ?? before.State?.RefreshCost.Value,
                        b.Economy?.FreeRefreshCount ?? b.Free, a.Economy?.FreeRefreshCount ?? a.Free, changed);
                case UpgradeAction:
                    var level = b.Economy?.Level ?? before.State?.Level.Value;
                    var next = a.Economy?.Level;
                    if (level.HasValue && next.HasValue) return next == level + 1;
                    if (a.Economy?.Money is int remaining && b.Money is int funds && before.State?.UpgradeCost.Value is > 0 and var cost)
                        return funds - remaining == cost;
                    return level.HasValue && next.HasValue || a.Money.HasValue && b.Money.HasValue ? false : null;
                default: throw new ArgumentOutOfRangeException(nameof(action));
            }
        }
    }
}

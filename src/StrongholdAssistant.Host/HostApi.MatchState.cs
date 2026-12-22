using System.Text.Json;
using ASPAssistant.Core.Models;
using ASPAssistant.Core.Services;

namespace StrongholdAssistant.Host;

public sealed partial class HostApi
{
    // 保存扫描器已有的休整期读数；取快照时无需访问游戏。
    private sealed record RestReading(EconomyReading Economy, (int Slot, string Name, int Price, bool PriceKnown)[] Cards, int[] Empty, bool IsPromoOffer = false)
    {
        public int[] Purchased { get; init; } = [];
    }
    private RestReading? _matchRest;
    private (int Round, int? Hp)? _matchHp;
    private (int? Round, int? Money)? _coveredHud;

    internal void CoverMatchHud(int? round = null, int? money = null)
    {
        lock (_fieldGate)
        {
            _matchRest = null;
            LeaveAdviceShop();
            _coveredHud = (round, money);
        }
    }

    private static MatchFact<string?> TextFact(string? value, string source = "read") =>
        MatchFact<string?>.Of(value, source);
    private static MatchFact<int?> NumberFact(int? value, string source = "read") =>
        MatchFact<int?>.Of(value, source);
    private static MatchFact<bool?> BoolFact(bool? value, string source = "read") =>
        MatchFact<bool?>.Of(value, source);
    private static MatchFact<T[]?> ListFact<T>(T[]? values, string source = "read") =>
        MatchFact<T[]?>.Of(values, source);

    private static string? Difficulty(string? id)
    {
        if (id == "mode_single_funny") return "FAST";
        if (id == "mode_training_2") return "TRAINING";
        if (id?.StartsWith("mode_multi_") == true) return id[11..].ToUpperInvariant();
        if (id?.StartsWith("mode_single_") != true || !int.TryParse(id[12..], out int level)) return null;
        return level switch { >= 1 and <= 4 => "FUNNY", >= 5 and <= 8 => "NORMAL",
            >= 9 and <= 14 => "HARD", >= 15 and <= 20 => "ABYSS", _ => null };
    }

    private sealed record MatchCatalogIndex(
        Dictionary<string, JsonElement> OpsByName,
        Dictionary<string, JsonElement> ItemsByName,
        Dictionary<string, string?> CovenantKindsById);

    private MatchCatalogIndex? _matchCatalogIndex;

    // Catalog is immutable after HostApi construction, so build lookup indexes once per instance.
    private MatchCatalogIndex GetMatchCatalogIndex()
    {
        var cached = Volatile.Read(ref _matchCatalogIndex);
        if (cached is not null) return cached;
        var opsByName = Catalog.GetProperty("operators").EnumerateArray()
            .ToDictionary(o => o.GetProperty("name").GetString()!);
        var itemsByName = Catalog.GetProperty("equipment").EnumerateArray()
            .ToDictionary(o => o.GetProperty("name").GetString()!);
        var covenantKindsById = Catalog.GetProperty("covenants").EnumerateArray()
            .ToDictionary(c => c.GetProperty("id").GetString()!, c => c.GetProperty("kind").GetString());
        var created = new MatchCatalogIndex(opsByName, itemsByName, covenantKindsById);
        return Interlocked.CompareExchange(ref _matchCatalogIndex, created, null) ?? created;
    }

    public MatchState GetMatchState()
    {
        var match = Match;
        FieldState? field;
        RestReading? rest;
        (int Round, int? Hp)? hp;
        (int? Round, int? Money)? covered;
        bool inferred;
        lock (_fieldGate)
        {
            field = _fieldTracker.State;
            inferred = field != null && ReferenceEquals(field, _inferredState);
            rest = _matchRest;
            hp = _matchHp;
            covered = _coveredHud;
        }
        var round = covered.HasValue ? covered.Value.Round : rest?.Economy.Round ?? match.Economy?.Round ?? field?.Round;
        if (field?.Round != round) field = null;
        if (rest?.Economy.Round != round) rest = null;
        var economy = !covered.HasValue && match.Economy?.Round == round ? match.Economy : null;
        var catalogIndex = GetMatchCatalogIndex();
        var ops = catalogIndex.OpsByName;
        var items = catalogIndex.ItemsByName;
        MatchEntity Entity(string name, string source = "read")
        {
            bool op = ops.TryGetValue(name, out var row);
            if (!op) items.TryGetValue(name, out row);
            var id = row.ValueKind == JsonValueKind.Object && row.TryGetProperty(op ? "charId" : "itemId", out var key)
                ? key.GetString() : null;
            return new() { Id = TextFact(id, source), Name = TextFact(name, source) };
        }
        MatchUnit Unit(FieldUnit u)
        {
            string source = u.Source switch { "manual" => "confirmed", "panel" => "read", _ => "inferred" };
            var op = u.Operator is not null && u.Status is "sure" or "auto" ? Entity(u.Operator, source) : null;
            var position = u.Source == "inferred" ? "inferred" : "read";
            return new() { Zone = TextFact(u.Zone, position), Col = NumberFact(u.Col, position), Row = NumberFact(u.Row, position),
                Operator = MatchFact<MatchEntity?>.Of(op, source), Tier = NumberFact(u.Tier, position), Elite = BoolFact(u.Elite),
                Dir = TextFact(u.Dir, position),
                Equipment = ListFact(u.Equipment?.Select(e => new MatchEquipment { Id = Entity(e.Name).Id,
                    Name = TextFact(e.Name), Elite = BoolFact(e.Elite) }).ToArray()) };
        }
        var cards = new MatchState().Shop;
        foreach (int slot in rest?.Empty ?? []) cards[slot] = new() { Bought = BoolFact(true) };
        foreach (int slot in rest?.Purchased ?? []) cards[slot] = new() { Bought = BoolFact(true, "inferred") };
        foreach (var (slot, name, price, priceKnown) in rest?.Cards ?? [])
        {
            bool op = ops.TryGetValue(name, out var row);
            bool item = !op && items.TryGetValue(name, out row);
            int? tier = (op || item) ? row.GetProperty("tier").GetInt32() : null;
            if (op && row.GetProperty("diy").GetBoolean())
            {
                var tiers = match.CustomPicks?.Where(p => p.Value.Contains(name)).Select(p => p.Key).ToArray();
                tier = tiers is { Length: 1 } ? tiers[0] : null;
            }
            var card = new MatchCard { Card = MatchFact<MatchEntity?>.Of(Entity(name)),
                Kind = TextFact(op ? "operator" : item ? "equipment" : null, "inferred"),
                Tier = NumberFact(tier, "inferred"),
                Price = NumberFact(priceKnown || price > 0 ? price : null), Bought = BoolFact(false) };
            cards[slot] = card;
        }
        var kinds = catalogIndex.CovenantKindsById;
        var selection = match.Source == "none" ? [] : match.Covenants.Where(c => c.SelectionSource != null).ToArray();
        var bar = match.CovenantBar.Where(c => c.Round == round && round.HasValue).ToDictionary(c => c.Id);
        var covenants = selection.Select(c => c.Id).Union(bar.Keys).Select(id =>
        {
            var ban = selection.FirstOrDefault(c => c.Id == id);
            var reading = bar.GetValueOrDefault(id);
            return new MatchCovenant { Id = TextFact(id), Kind = TextFact(kinds.GetValueOrDefault(id), "inferred"),
                Incomplete = BoolFact(ban?.Incomplete, ban?.SelectionSource ?? "read"),
                Level = NumberFact(reading?.Level), Layers = NumberFact(reading?.Layers) };
        }).ToArray();
        return new() { GameDataVersion = TextFact(_gameDataVersion, "inferred"), ModeId = TextFact(match.Mode?.Id),
            Difficulty = TextFact(Difficulty(match.Mode?.Id), "inferred"), Round = NumberFact(round, covered.HasValue ? "inferred" : "read"),
            MapId = TextFact(field?.MapId ?? _boardMap), BossId = TextFact(match.BossId),
            StrategyId = TextFact(match.StrategyId, match.StrategySource == "manual" ? "confirmed" : "read"),
            Enemies = ListFact(match.RoundEnemies is { } enemies && enemies.Round == round ? enemies.Enemies.Select(e =>
            { var source = e.Source == "manual" ? "confirmed" : "read"; return new MatchEntity
                { Id = TextFact(e.Id, source), Name = TextFact(e.Name, source) }; }).ToArray() : null),
            BannedOperators = ListFact(match.Source == "none" && match.BannedOperators.Length == 0 ? null :
                match.BannedOperators.Select(n => Entity(n, _manualBans.ContainsKey(n) ? "confirmed" :
                    _avatarBans.Contains(n) ? "read" : "inferred")).ToArray(), "inferred"),
            CustomPicks = MatchFact<Dictionary<int, MatchEntity[]>?>.Of(match.CustomPicks?.ToDictionary(
                p => p.Key, p => p.Value.Select(n => Entity(n)).ToArray())),
            Covenants = ListFact(covenants.Length == 0 ? null : covenants),
            Hp = NumberFact(!covered.HasValue && hp?.Round == round ? hp?.Hp : null),
            Money = NumberFact(covered.HasValue ? covered.Value.Money : rest?.Economy.Money ?? economy?.Money),
            Level = NumberFact(rest?.Economy.Level ?? economy?.Level ?? _lastKnownShopLevel),
            Frozen = BoolFact(rest?.Economy.Frozen), RefreshCost = NumberFact(rest?.Economy.RefreshCost),
            UpgradeProgress = NumberFact(rest?.Economy.UpgradeProgress),
            UpgradeCost = NumberFact(rest?.Economy.UpgradeCost ?? economy?.UpgradeCost),
            Units = ListFact(field?.Units.Select(Unit).ToArray(), inferred ? "inferred" : "read"),
            Bag = ListFact(field?.Bag?.Select(slot => new MatchBagSlot
            {
                Slot = NumberFact(slot.Slot),
                Item = slot.Name is null ? MatchFact<MatchEntity?>.Unknown : MatchFact<MatchEntity?>.Of(Entity(slot.Name)),
                Elite = BoolFact(slot.Elite),
                Occluded = BoolFact(slot.Occluded)
            }).ToArray(), inferred ? "inferred" : "read"),
            Shop = cards };
    }
}

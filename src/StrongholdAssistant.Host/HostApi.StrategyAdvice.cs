using ASPAssistant.Core.Models;

namespace StrongholdAssistant.Host;

public sealed record StrategyAdviceItem(string StrategyId, double ClearRate, double ReachedRound, int? Rank = null);
public sealed record StrategyAdviceAverage(double ClearRate, double ReachedRound);
public sealed record StrategyAdvice(string Status, string? Reason, string Basis, StrategyAdviceItem[] Items,
    StrategyAdviceAverage Average, string[] Assumptions, string? Engine = null);

public sealed partial class HostApi
{
    private List<Strategy> _openingStrategies = [];
    private readonly object _adviceGate = new();
    private sealed record OpeningInput(string? Mode, string? Boss, string? Map, CovenantState[] Covenants, string[] Bans,
        string Engine, string ModelsDir);
    private OpeningInput? _adviceInput;

    private void ResetStrategyAdvice()
    {
        lock (_adviceGate)
        {
            _adviceInput = null;
            _match = _match with { StrategyAdvice = null };
        }
    }

    private void ScheduleStrategyAdvice(bool mapOnly = false)
    {
        var map = Field?.MapId ?? _boardMap;
        string engine = Settings.ShopAdviceEngine;
        string modelsDir = Settings.AlphaArkModelsDir;
        lock (_adviceGate)
        {
            var last = _adviceInput;
            if (mapOnly && last is null) return;
            var match = _match;
            var covenants = match.Source == "none" ? [] : match.Covenants;
            if (last is not null && last.Mode == match.Mode?.Id && last.Map == map && last.Boss == match.BossId
                && last.Engine == engine && last.ModelsDir == modelsDir
                && last.Covenants.SequenceEqual(covenants) && last.Bans.SequenceEqual(match.BannedOperators)) return;

            var input = new OpeningInput(match.Mode?.Id, match.BossId, map, covenants, match.BannedOperators, engine, modelsDir);
            _adviceInput = input;
            _match = match with { StrategyAdvice = null };
            _ = ComputeStrategyAdviceAsync(input);
        }
    }

    private async Task ComputeStrategyAdviceAsync(OpeningInput input)
    {
        // 连续补录只计算最后一个快照。模型可能在计算时换局，发布前再次核对。
        await Task.Delay(120).ConfigureAwait(false);
        lock (_adviceGate)
            if (!ReferenceEquals(input, _adviceInput)) return;
        var state = new MatchState { GameDataVersion = TextFact(_gameDataVersion), ModeId = TextFact(input.Mode),
            MapId = TextFact(input.Map), BossId = TextFact(input.Boss),
            Covenants = ListFact(input.Covenants.Select(c => new MatchCovenant
                { Id = TextFact(c.Id), Incomplete = BoolFact(c.Incomplete) }).ToArray()),
            BannedOperators = ListFact(input.Bans.Select(name => new MatchEntity { Name = TextFact(name) }).ToArray()) };
        var result = BuildStrategyAdvice(state, input.Engine, input.ModelsDir);

        void Publish()
        {
            MatchInfo match;
            lock (_adviceGate)
            {
                if (!ReferenceEquals(input, _adviceInput)) return;
                match = _match = _match with { StrategyAdvice = result };
            }
            Changed?.Invoke("match", match);
            ASPAssistant.Core.Services.MatchStrategyReader.Option[]? visible;
            string phase;
            lock (_fieldGate) { visible = _visibleStrategies; phase = _phase; }
            if (phase == "strategy" && visible is { Length: > 0 })
                ScheduleAutoStrategy(visible);
        }
        if (System.Windows.Application.Current?.Dispatcher is { } dispatcher) await dispatcher.InvokeAsync(Publish);
        else Publish();
    }

    internal StrategyAdvice BuildStrategyAdvice(MatchState state) =>
        BuildStrategyAdvice(state, Settings.ShopAdviceEngine, Settings.AlphaArkModelsDir);

    internal StrategyAdvice BuildStrategyAdvice(MatchState state, string engine, string? modelsDir)
    {
        var mode = state.ModeId.Value;
        if (AlphaArkRuntime.IsAlphaArkEngine(engine))
            return BuildAlphaArkStrategyAdvice(state, engine, modelsDir, mode);

        var basis = StrategyBasis(mode) ?? "";
        if (mode?.StartsWith("mode_multi_", StringComparison.Ordinal) == true)
            return new("unavailable", "多人模式的推荐还在训练，暂不提供", basis, [], new(0, 0), []);

        var candidates = _openingStrategies.Where(s => !s.InactiveModes.Contains(mode!)).Select(s => s.Id).ToArray();
        var recommendation = RecommendOpeningStrategies(state, candidates);
        if (recommendation.Candidates.Length == 0)
            return new("unavailable", recommendation.Assumptions[0], basis, [], new(0, 0), []);
        var items = recommendation.Candidates.Select((s, idx) =>
            new StrategyAdviceItem(s.StrategyId, s.ClearProbability, s.ExpectedRound, idx + 1)).ToArray();
        return new("ok", null, basis, items, new(items.Average(s => s.ClearRate), items.Average(s => s.ReachedRound)),
            recommendation.Assumptions);
    }

    private StrategyAdvice BuildAlphaArkStrategyAdvice(MatchState state, string engine, string? modelsDir, string? mode)
    {
        var descriptor = AlphaArkRuntime.GetDescriptor(engine);
        string modeLabel = StrategyBasis(mode) is { } mb ? $" · {mb}" : "";
        string basis = $"{descriptor?.Label ?? engine}{modeLabel}";

        AlphaArkModelMetadata? metadata = null;
        var status = AlphaArkRuntime.CheckStatus(engine, modelsDir);
        if (status.Available && status.Directory is not null)
        {
            try { metadata = AlphaArkModelMetadata.Load(status.Directory); }
            catch (Exception ex) { ASPAssistant.Core.AppLogger.Warn("StrategyAdvice", $"load bands.json failed: {ex.Message}"); }
        }

        var available = _openingStrategies
            .Where(s => mode is null || !s.InactiveModes.Contains(mode, StringComparer.Ordinal))
            .Where(s => metadata is null || metadata.BandsById.Count == 0 || metadata.BandsById.ContainsKey(s.Id))
            .Where(s => mode is null || metadata is null || !metadata.BandsById.TryGetValue(s.Id, out var bm)
                || !bm.InactiveModes.Contains(mode, StringComparer.Ordinal))
            .ToArray();

        if (available.Length == 0)
            return new("unavailable", "当前模式下没有可用的 AlphaArk 策略", basis, [], new(0, 0), [], Engine: engine);

        var incompleteBonds = new HashSet<string>(
            (state.Covenants.Value ?? [])
                .Where(c => c.Incomplete.Value == true && !string.IsNullOrEmpty(c.Id.Value))
                .Select(c => c.Id.Value!),
            StringComparer.OrdinalIgnoreCase);

        static string NormalizeBondId(string bondId) =>
            bondId.EndsWith("Ship", StringComparison.Ordinal) ? bondId[..^4] : bondId;

        bool HasIncompleteBond(string strategyId)
        {
            if (incompleteBonds.Count == 0 || metadata is null) return false;
            if (!metadata.BandsById.TryGetValue(strategyId, out var bandMeta) || bandMeta.BondIds.Length == 0)
                return false;
            return bandMeta.BondIds.Any(b => incompleteBonds.Contains(NormalizeBondId(b)));
        }

        var priorityList = AlphaArkRuntime.GetDefaultStrategyPriority(engine);
        var priorityIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < priorityList.Count; i++)
            priorityIndex[priorityList[i]] = i;

        var ordered = available
            .Select((s, catalogIdx) => (
                Strategy: s,
                CatalogIdx: catalogIdx,
                BondIncomplete: HasIncompleteBond(s.Id),
                Priority: priorityIndex.TryGetValue(s.Id, out int p) ? p : int.MaxValue))
            .OrderBy(x => x.BondIncomplete ? 1 : 0)
            .ThenBy(x => x.Priority)
            .ThenByDescending(x => x.Strategy.InitialHp)
            .ThenBy(x => x.CatalogIdx)
            .Select((x, idx) => new StrategyAdviceItem(x.Strategy.Id, 0, 0, Rank: idx + 1))
            .ToArray();

        var assumptions = new List<string>
        {
            $"按 {descriptor?.Label ?? engine} 官方兼容顺位排序（支持单人与联机，不捏造胜率百分比）。",
            "若本局有盟约阵容不完整，依赖该盟约的策略会自动顺延靠后。"
        };
        if (metadata is not null && metadata.BandsById.Count > 0)
            assumptions.Add($"已核对模型数据目录 bands.json（共 {metadata.BandsById.Count} 个策略）。");

        return new("ok", null, basis, ordered, new(0, 0), assumptions.ToArray(), Engine: engine);
    }
}

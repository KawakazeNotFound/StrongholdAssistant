using ASPAssistant.Core.Models;
using ASPAssistant.Core.Services;

namespace StrongholdAssistant.Host;

public sealed partial class HostApi
{
    private readonly object _fieldGate = new();
    private readonly SemaphoreSlim _fieldScanGate = new(1, 1);
    public Func<Task<FieldState>>? ReadCurrentField { get; set; }

    public async Task<FieldState> RecognizeFieldAsync()
    {
        using var timing = Settings.Collect ? new FieldRecognitionTiming() : null;
        var clock = Settings.Collect ? System.Diagnostics.Stopwatch.StartNew() : null;
        try
        {
            if (Connection.State != "connected" || ReadCurrentField is null) throw new RecognitionException("还没连上游戏");
            var result = await ReadCurrentField();
            timing?.Mark("namesReady");
            if (clock is not null) CollectRecognition(clock.Elapsed.TotalMilliseconds, result, null, timing!);
            return result;
        }
        catch (Exception e)
        {
            if (clock is not null) CollectRecognition(clock.Elapsed.TotalMilliseconds, null, e.Message, timing!);
            // 保留核心的画面校验提示；采集只旁观，不改变异常处理结果。
            if (e is InvalidOperationException && (e.Message == "还没连上游戏" || e.Message.EndsWith("再点")))
                throw new RecognitionException(e.Message);
            throw;
        }
    }

    public void PublishFieldHotkey() => Changed?.Invoke("fieldHotkey", null!);
    private readonly FieldTracker _fieldTracker = new() { RecognitionLog = line => ASPAssistant.Core.AppLogger.Info("Field", line) };
    private FieldReader? _fieldReader;
    private int _fieldGeneration;
    private int _fieldReaderGeneration;
    private Task _fieldIdentityWork = Task.CompletedTask;
    private CancellationTokenSource? _fieldIdentityCts;
    private int? _fieldRestRound;
    private bool _lastDetailVisible;
    private long _fieldSurfaceGeneration;
    private readonly AlphaArkFieldThrottle _alphaArkFieldThrottle = new();
    private readonly AlphaArkRoundMemory _alphaArkRoundMemory = new();
    private int _alphaArkDeploySyncInFlight;

    internal static bool ShouldRunAlphaArkFieldScan(
        int? fieldRound,
        int? economyRound,
        string? lastShopKey,
        string shopKey,
        int lastRemainingDeploy,
        int? remainingDeploy,
        long lastScanTicks,
        long nowTicks) =>
        AlphaArkFieldThrottle.ShouldRun(
            fieldRound, economyRound, lastShopKey, shopKey,
            lastRemainingDeploy, remainingDeploy, lastScanTicks, nowTicks);

    private void ObserveFieldPhase(EconomyReading? reading)
    {
        if (reading is null) return;
        lock (_collectionGate)
        {
            if (!reading.IsRest || reading.Round is { } round && _fieldRestRound is { } previous && round != previous)
                _confirmedFieldSource = null;
            _fieldRestRound = reading.IsRest ? reading.Round ?? _fieldRestRound : null;
        }
    }
    private SpriteMatcher? _fieldSprites;
    private SpriteModelMatcher? _fieldSpriteModel;
    public event Action<FieldState?, FieldOverlayGeometry?>? FieldOverlayChanged;
    private FieldOverlayGeometry? _fieldOverlayGeometry;

    internal void HideFieldOverlay()
    {
        _fieldOverlayGeometry = null;
        FieldOverlayChanged?.Invoke(Field, null);
    }

    public Func<System.Drawing.RectangleF?> FieldCursorRegion { get; set; } = () => null;

    public FieldState? Field { get { lock (_fieldGate) return _fieldTracker.State; } }

    private static readonly TimeSpan FirstFieldWait = TimeSpan.FromSeconds(4);
    private const string FieldTimeout = "等待场上识别超时，尚未取得本回合的棋盘结果";
    private TaskCompletionSource<FieldState?>? _nextField;
    private int _fieldWaiters;

    private async Task<FieldState?> WaitForFieldAsync(int? round, TimeSpan timeout, CancellationToken token)
    {
        TaskCompletionSource<FieldState?> next;
        lock (_fieldGate)
        {
            if (Field is { } field && (round == null || field.Round == round)) return field;
            next = _nextField ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            _fieldWaiters++;
        }
        try
        {
            var field = await next.Task.WaitAsync(timeout, token);
            return round == null || field?.Round == round ? field : null;
        }
        catch (TimeoutException) { return null; }
        finally
        {
            lock (_fieldGate)
                if (--_fieldWaiters == 0) _nextField = null;
        }
    }

    public void InitializeField(string directory, IOcrEngine ocr)
    {
        _fieldReader?.Dispose();
        _fieldReader = new(directory, ocr, _operators.Select(o => o.Name));
        _fieldTracker.ConfigureSummons(SummonCatalog.Load(directory));
        using var maps = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "garrison_maps.json")));
        _fieldTracker.ConfigureMaps(ASPAssistant.Core.Placement.GarrisonBoardStore.Parse(maps.RootElement));
        _fieldSprites?.Dispose();
        _fieldSpriteModel?.Dispose();
        _fieldSpriteModel = new(Path.Combine(directory, "sprite-model.onnx"), Path.Combine(directory, "sprite-model-classes.json"));
        _fieldSprites = new(Path.Combine(directory, "sprite-templates.bin.gz"));
        _fieldTracker.ConfigureIdentity(_operators, (patch, tier, names) =>
        {
            var skins = FieldAppearances();
            return _fieldSprites.MatchCellWidth(patch, tier, names, skins);
        }, _fieldSpriteModel, (patch, foreground) =>
        {
            var skins = FieldAppearances();
            return _fieldSprites.WithOcclusion(patch, foreground, skins);
        }, (patch, tier, names) => _fieldSprites.CropModelInput(patch, tier, names,
            FieldAppearances()));
        InitializeFieldPrototypes(directory);
        _shopReader!.ReadUntracked = true;
    }

    public Task ObserveFieldAsync(byte[] frame, DateTimeOffset at, EconomyReading? economy,
        bool mainScreen, bool shopVisible, IReadOnlyList<ShopItem> shop) =>
        ObserveFieldAsync(frame, at, economy, mainScreen, shopVisible, shop, true);

    internal async Task ObserveFieldAsync(byte[] frame, DateTimeOffset at, EconomyReading? economy,
        bool mainScreen, bool shopVisible, IReadOnlyList<ShopItem> shop, bool adviceSurface)
    {
        if (economy is { IsFinalRound: true, Round: null } && Match.Mode is { } mode)
            economy = economy with { Round = _boardRouteStore.LastRound(Match.Solo, mode.Id) };
        bool alphaArkEngine = AlphaArkRuntime.IsAlphaArkEngine(Settings.ShopAdviceEngine);
        int emptyCount = _shopReader?.EmptySlots.Length ?? 0;
        bool effectiveShopVisible = shopVisible || emptyCount == 6 || (alphaArkEngine && emptyCount > 0);
        bool fieldShopVisible = alphaArkEngine ? effectiveShopVisible : (shopVisible || emptyCount == 6);
        bool promoBanner = PromoBannerVisible?.Invoke() == true;
        bool detailVisible = DetailVisible?.Invoke() == true;
        bool boardSurface = mainScreen || promoBanner;
        lock (_fieldGate)
        {
            if (detailVisible != _lastDetailVisible)
            {
                _lastDetailVisible = detailVisible;
                _fieldSurfaceGeneration++;
            }
        }
        bool advice = AdviceMode && adviceSurface && !detailVisible && boardSurface
            && fieldShopVisible
            && economy is { IsRest: true };
        bool alphaArkRest = AdviceMode && adviceSurface && !detailVisible && boardSurface && economy is { IsRest: true } && alphaArkEngine;
        bool alphaArkFreeze = AdviceMode && alphaArkEngine && economy is { IsRest: true }
            && (detailVisible || !adviceSurface || !boardSurface);
        await ObserveBoardTurn(frame, at, economy, mainScreen, fieldShopVisible, shop);
        // 命令等待首份结果时消费下一张正常扫描的休整帧；自动认人设置可以保持关闭。
        bool requested;
        lock (_fieldGate) requested = _fieldReader != null && _nextField != null && economy is { IsRest: true } && mainScreen;
        int? remainingDeploy = economy?.RemainingDeploy;
        bool deployChanged = alphaArkEngine && _alphaArkFieldThrottle.IsDeployChanged(remainingDeploy);
        bool deploySyncPending = alphaArkEngine && (deployChanged || Volatile.Read(ref _alphaArkDeploySyncInFlight) != 0);
        bool finalLocked;
        lock (_fieldGate)
            finalLocked = alphaArkEngine && IsAlphaArkFinalLockActiveLocked(economy?.Round, economy, promoBanner);
        if (!advice)
        {
            if (alphaArkFreeze)
            {
                // 休整期查看详情或拖拽期间保持建议和覆盖层不变，但允许下方继续向 _fieldTracker 输送观测。
            }
            else if (alphaArkRest)
            {
                Volatile.Write(ref _alphaArkShopCurrentlyOpen, false);
                LeaveAdviceShop(interrupted: true, clearMessage: false);
                if (deploySyncPending && !finalLocked)
                    PublishAlphaArkStatus("fieldSyncing");
                else
                    _ = UpdateCollapsedAlphaArkPlacementAsync();
            }
            else
            {
                Volatile.Write(ref _alphaArkShopCurrentlyOpen, false);
                LeaveAdviceShop();
            }
        }
        else if (alphaArkEngine)
        {
            Volatile.Write(ref _alphaArkShopCurrentlyOpen, true);
        }
        if (!Settings.FieldAuto && !Settings.Collect && !requested && !advice && !alphaArkRest && !alphaArkFreeze) return;
        if ((advice || alphaArkRest) && alphaArkEngine && !Settings.Collect && !requested)
        {
            // Fire AlphaArk immediately without waiting ~2.1s for board/bench OCR, unless remainingDeploy just changed and Field is stale.
            if (advice)
            {
                if (deploySyncPending && !finalLocked)
                    PublishAlphaArkStatus("fieldSyncing");
                else
                    _ = UpdateShopAdviceAsync();
            }
            string shopKey = advice
                ? string.Join("|", shop.OrderBy(c => c.SlotIndex).Select(c => $"{c.SlotIndex}:{c.Name}"))
                : "collapsed";
            long nowTicks = Environment.TickCount64;
            bool needFieldScan = _alphaArkFieldThrottle.ShouldScan(
                Field?.Round, economy?.Round, shopKey, remainingDeploy, nowTicks);
            if (_fieldReader is null || !needFieldScan || !await _fieldScanGate.WaitAsync(0)) return;
            _alphaArkFieldThrottle.RecordScan(shopKey, remainingDeploy, nowTicks);
            if (deployChanged) Volatile.Write(ref _alphaArkDeploySyncInFlight, 1);
            var frameCopy = (byte[])frame.Clone();
            var shopCopy = shop.ToArray();
            long startShopVersion = Volatile.Read(ref _shopStateVersion);
            long startSurfaceGeneration;
            lock (_fieldGate) startSurfaceGeneration = _fieldSurfaceGeneration;
            bool scanAdvice = advice;
            bool scanShopVisible = fieldShopVisible;
            _ = Task.Run(async () =>
            {
                try
                {
                    await ReadFieldCoreAsync(frameCopy, at, economy, mainScreen, scanShopVisible, shopCopy, false, false,
                        expectedShopVersion: startShopVersion, expectedSurfaceGeneration: startSurfaceGeneration);
                    if (Volatile.Read(ref _shopStateVersion) != startShopVersion)
                    {
                        _alphaArkFieldThrottle.InvalidateScan();
                        return;
                    }
                    bool nowFrozen;
                    int? latestRemainingDeploy;
                    lock (_fieldGate)
                    {
                        nowFrozen = _fieldSurfaceGeneration != startSurfaceGeneration || _lastDetailVisible;
                        latestRemainingDeploy = _matchRest?.Economy.RemainingDeploy;
                    }
                    if (nowFrozen)
                    {
                        _alphaArkFieldThrottle.InvalidateScan();
                        return;
                    }
                    if (_alphaArkFieldThrottle.IsDeployChanged(latestRemainingDeploy))
                    {
                        _alphaArkFieldThrottle.InvalidateScan();
                        return;
                    }
                    _ = scanAdvice ? UpdateShopAdviceAsync() : UpdateCollapsedAlphaArkPlacementAsync();
                }
                catch (Exception ex)
                {
                    _alphaArkFieldThrottle.InvalidateScan();
                    ASPAssistant.Core.AppLogger.Warn("Field", $"AlphaArk background field scan failed: {ex.Message}");
                }
                finally
                {
                    Volatile.Write(ref _alphaArkDeploySyncInFlight, 0);
                    _fieldScanGate.Release();
                }
            });
            return;
        }
        if (_fieldReader is null || !await _fieldScanGate.WaitAsync(0)) return;
        try
        {
            await ReadFieldCoreAsync(frame, at, economy, mainScreen, fieldShopVisible, shop, false, requested);
            if (advice) _ = UpdateShopAdviceAsync();
        }
        finally { _fieldScanGate.Release(); }
    }

    public async Task<FieldState> RecognizeFieldFrameAsync(byte[] frame, DateTimeOffset at, EconomyReading? economy,
        bool mainScreen, bool shopVisible, IReadOnlyList<ShopItem> shop)
    {
        if (economy is not { IsRest: true } || !mainScreen)
            throw new RecognitionException("现在不在休整期的棋盘画面，先关掉干员详情等面板、回到棋盘再点");
        using (FieldRecognitionTiming.Measure("fieldWait")) await _fieldScanGate.WaitAsync();
        try
        {
            lock (_fieldGate) _alphaArkFinalLock = null;
            await ReadFieldCoreAsync(frame, at, economy, mainScreen, shopVisible, shop, true);
            if (Settings.ShopAdvice && AlphaArkRuntime.IsAlphaArkEngine(Settings.ShopAdviceEngine))
                _ = shopVisible ? UpdateShopAdviceAsync() : UpdateCollapsedAlphaArkPlacementAsync();
            return Field!;
        }
        finally { _fieldScanGate.Release(); }
    }

    private async Task ReadFieldCoreAsync(byte[] frame, DateTimeOffset at, EconomyReading? economy,
        bool mainScreen, bool shopVisible, IReadOnlyList<ShopItem> shop, bool force, bool requested = false,
        long? expectedShopVersion = null, long? expectedSurfaceGeneration = null)
    {
        var collectionClock = Settings.Collect ? System.Diagnostics.Stopwatch.StartNew() : null;
        var capturedEconomy = economy;
        ObserveFieldPhase(economy);
        if (economy is { IsRest: true, Round: null })
            economy = economy with { Round = _fieldRestRound };
        int generation;
        lock (_fieldGate) generation = _fieldGeneration;
        if (_fieldReaderGeneration != generation) { _fieldReader!.Reset(); _fieldReaderGeneration = generation; }
        _fieldReader!.Theme = Theme(Settings.GameTheme);
        var fieldMap = Field?.MapId;
        lock (_boardGate) _fieldReader.KnownMap = fieldMap ?? _boardMap;
        _fieldReader.HasPithStrategy = Match.StrategyId is { } strategyId ? strategyId == "band_pith" : null;
        _fieldReader.BossRound = economy?.IsFinalRound == true || economy?.Round is { } round
            && _boardRouteStore?.IsBossRound(round, Match.Solo, Match.Mode?.Id) == true;
        var cursor = FieldCursorRegion();
        var observation = await _fieldReader!.ReadAsync(frame, at, economy, mainScreen, shopVisible, shop, cursor, readShop: !force);
        var match = Match;
        string? strategy = Catalog.GetProperty("strategies").EnumerateArray()
            .FirstOrDefault(s => s.GetProperty("id").GetString() == match.StrategyId) is var selected
            && selected.ValueKind == System.Text.Json.JsonValueKind.Object ? selected.GetProperty("name").GetString() : null;
        var custom = match.CustomPicks?.Values.SelectMany(v => v).ToArray() ?? [];
        // 169：问号和推荐框的锚点用这一帧读到的角标和投影，随定人结果一起推给覆盖层
        var geometry = _fieldReader.OverlayGeometry;
        var rest = !force && Settings.Collect && observation is { IsRest: true, MainScreen: true }
            ? await ReadCollectionRest(frame, capturedEconomy, shopVisible, shop, match) : null;
        var identityCts = new CancellationTokenSource();
        var identityToken = identityCts.Token;
        lock (_fieldGate)
        {
            // No callbacks are registered on identityCts, so Cancel flips state atomically before disposal in finally.
            _fieldIdentityCts?.Cancel();
            _fieldIdentityCts = identityCts;
        }
        var identityWork = Task.Run(() =>
        {
            try
            {
                identityToken.ThrowIfCancellationRequested();
                FieldState? changed = null;
                bool publish = Settings.FieldAuto || force;
                bool promoBanner = PromoBannerVisible?.Invoke() == true;
                lock (_fieldGate)
                {
                    if (identityToken.IsCancellationRequested
                        || generation != _fieldGeneration || at < _actionsAppliedAt
                        || (expectedShopVersion.HasValue && Volatile.Read(ref _shopStateVersion) != expectedShopVersion.Value)
                        || (expectedSurfaceGeneration.HasValue && _fieldSurfaceGeneration != expectedSurfaceGeneration.Value)) return;
                    if (observation.MainScreen && observation.IsRest && (publish || requested)) _inferredState = null;
                    _fieldTracker.ConfigureCandidatePool(match.BannedOperators, match.CustomPicks is null ? null : custom);
                    _fieldTracker.SeedRoster(strategy, custom, observation.Round, at);
                    var before = Settings.Collect ? _fieldTracker.State : null;
                    _comparingObservation = observation;
                    _collectionComparisons = Settings.Collect ? [] : null;
                    using (FieldRecognitionTiming.Measure("tracker"))
                        if (_fieldTracker.Observe(observation, Settings.FieldAuto || AdviceMode || force || requested, force || requested)) changed = _fieldTracker.State;
                    if (AlphaArkRuntime.IsAlphaArkEngine(Settings.ShopAdviceEngine))
                    {
                        bool suppressMask = IsAlphaArkFinalLockActiveLocked(_fieldTracker.State?.Round, economy, promoBanner);
                        _alphaArkRoundMemory.Observe(_fieldTracker.State, suppressMaskRecording: suppressMask);
                    }
                    if (observation.MainScreen && observation.IsRest && _fieldTracker.State is { } current && current.Round == observation.Round)
                    {
                        _nextField?.TrySetResult(current);
                        _nextField = null;
                    }
                    if (Settings.Collect) CollectObservation(frame, observation, before, _fieldTracker.State,
                        _collectionComparisons?.ToArray() ?? [], force, collectionClock?.Elapsed.TotalMilliseconds ?? 0, rest);
                    _collectionComparisons = null; _comparingObservation = null;
                    if (publish) _fieldOverlayGeometry = geometry;
                }
                identityToken.ThrowIfCancellationRequested();
                if (fieldMap != Field?.MapId) ScheduleStrategyAdvice(mapOnly: true);
                using var publishTiming = FieldRecognitionTiming.Measure("publish");
                if (publish) FieldOverlayChanged?.Invoke(Field, geometry);
                if (changed is not null && publish)
                {
                    RecomputeTracking();
                    _publishingManualField = force;
                    try { Changed?.Invoke("field", changed); }
                    finally { _publishingManualField = false; }
                }
                if (force) SchedulePlacementCore(force: true);
            }
            catch (OperationCanceledException)
            {
                ASPAssistant.Core.AppLogger.Info("Field", "Field identity work canceled by newer frame or reset.");
            }
            catch (Exception ex)
            {
                ASPAssistant.Core.AppLogger.Warn("Field", $"Field identity work failed: {ex.Message}");
            }
            finally
            {
                lock (_fieldGate)
                {
                    if (ReferenceEquals(_fieldIdentityCts, identityCts)) _fieldIdentityCts = null;
                }
                identityCts.Dispose();
            }
        });
        _fieldIdentityWork = identityWork;
        await identityWork;
    }

    public FieldState SetFieldOperator(FieldCell cell, string? name)
    {
        if (!(cell.Zone == "bench" && cell.Col is >= 1 and <= 10 && cell.Row == 0
            || cell.Zone == "board" && cell.Col is >= 0 and <= 6 && cell.Row is >= 0 and <= 4))
            throw new ArgumentException("格坐标无效。");
        if (name is not null && !_operators.Any(o => o.Name == name)) throw new ArgumentException("干员名无效。");
        FieldState state; bool changed;
        lock (_fieldGate)
        {
            var before = _fieldTracker.State?.Units.FirstOrDefault(u => u.Cell == cell)?.Operator;
            changed = _fieldTracker.SetOperator(cell, name, DateTimeOffset.UtcNow);
            if (changed) _alphaArkFinalLock = null;
            CollectAnswer("answer", cell, before, name, _fieldTracker.State);
            state = _fieldTracker.State!;
            if (AlphaArkRuntime.IsAlphaArkEngine(Settings.ShopAdviceEngine))
                _alphaArkRoundMemory.Observe(state);
        }
        if (changed)
        {
            RecomputeTracking();
            FieldOverlayChanged?.Invoke(state, _fieldOverlayGeometry);
            _publishingManualField = true;
            try { Changed?.Invoke("field", state); }
            finally { _publishingManualField = false; }
            SchedulePlacementCore(force: true);
        }
        return state;
    }

    private void ResetField()
    {
        InvalidateCollectionFrame();
        _fieldRestRound = null;
        _alphaArkFieldThrottle.Reset();
        Volatile.Write(ref _alphaArkDeploySyncInFlight, 0);
        Volatile.Write(ref _lastObservedShopStateSig, null);
        Interlocked.Increment(ref _shopStateVersion);
        ResetPlacement();
        bool hadState;
        ShopAdvice? clearedAdvice;
        bool clearAdapt;
        lock (_fieldGate)
        {
            _fieldGeneration++;
            _fieldIdentityCts?.Cancel();
            _fieldIdentityCts = null;
            _nextField?.TrySetResult(null);
            _nextField = null;
            _inferredState = null;
            _actionsAppliedAt = default;
            _matchRest = null;
            _coveredHud = null;
            _matchHp = null;
            clearedAdvice = ResetShopHistoryLocked();
            _lastRound = null;
            _battleRound = null;
            _turnShop.Reset();
            _decision = null;
            _turnId = null;
            (clearAdapt, var phaseCleared) = SetPhaseLocked("unknown");
            clearedAdvice = phaseCleared ?? clearedAdvice;
            hadState = _fieldTracker.State is not null;
            _fieldTracker.Reset();
        }
        NotifyShopAdviceCleared(clearedAdvice);
        if (clearAdapt) ClearAdaptAdvice();
        HideFieldOverlay();
        RecomputeTracking();
        // 接口事件不允许 null，用空状态通知清除；field() 仍返回未识别的 null。
        if (hadState) Changed?.Invoke("field", new FieldState(null, null, DateTimeOffset.UtcNow.ToString("O"), [], []));
    }
}

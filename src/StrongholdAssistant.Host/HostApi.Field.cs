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
    private int? _pendingDeployCandidate;
    private long _lastAutoCollapseScanTicks;
    private DateTimeOffset _lastControlActionCompletedAt;
    private const int AutoCollapseScanCooldownMs = 2500;
    private readonly AlphaArkFieldThrottle _alphaArkFieldThrottle = new();
    private readonly AlphaArkRoundMemory _alphaArkRoundMemory = new();
    private int _alphaArkDeploySyncInFlight;
    private Task _alphaArkFieldScanTask = Task.CompletedTask;
    internal Task PendingAlphaArkFieldScan => Volatile.Read(ref _alphaArkFieldScanTask);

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
    private sealed record CachedFieldGeometry(FieldOverlayGeometry Geometry, int Width, int Height, int? Round, DateTimeOffset At);
    private CachedFieldGeometry? _latestExpandedGeometry, _latestCollapsedGeometry;
    private DateTimeOffset _lastRealFieldObservedAt;

    internal FieldOverlayGeometry? GetFreshFieldGeometry(int width, int height, bool shopOpen, int? round)
    {
        lock (_fieldGate)
        {
            var cached = shopOpen ? _latestExpandedGeometry : _latestCollapsedGeometry;
            if (cached is null) return null;
            if (cached.Width != width || cached.Height != height) return null;
            if (round.HasValue && cached.Round.HasValue && cached.Round != round) return null;
            if (DateTimeOffset.UtcNow - cached.At > TimeSpan.FromMinutes(3)) return null;
            if (cached.Geometry.Camera is { } cam && (cam == BoardCamera.Expanded) != shopOpen) return null;
            return cached.Geometry;
        }
    }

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
        _fieldTracker.ConfigureMaps(_placementAdapter.Board);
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
        bool leftDetail = false;
        lock (_fieldGate)
        {
            if (detailVisible != _lastDetailVisible)
            {
                leftDetail = _lastDetailVisible && !detailVisible;
                _lastDetailVisible = detailVisible;
                _fieldSurfaceGeneration++;
            }
        }
        // 玩家手动拖动、卖备战席、穿装备或点选干员后会先出现详情面板再关闭；
        // 退出详情时主动放开场上扫描节流，确保人工操作后立刻重扫同步棋盘与模型建议。
        if (leftDetail && alphaArkEngine && economy is { IsRest: true })
            _alphaArkFieldThrottle.InvalidateScan();
        bool autoShopTransition = Volatile.Read(ref _autoShopTransitionInFlight) != 0;
        bool advice = AdviceMode && adviceSurface && !detailVisible && !autoShopTransition && boardSurface
            && fieldShopVisible
            && economy is { IsRest: true };
        bool alphaArkRest = AdviceMode && adviceSurface && !detailVisible && !autoShopTransition && boardSurface && economy is { IsRest: true } && alphaArkEngine;
        bool alphaArkFreeze = AdviceMode && alphaArkEngine && economy is { IsRest: true }
            && (detailVisible || !adviceSurface || !boardSurface || autoShopTransition);
        await ObserveBoardTurn(frame, at, economy, mainScreen, fieldShopVisible, shop);
        // 命令等待首份结果时消费下一张正常扫描的休整帧；自动认人设置可以保持关闭。
        bool requested;
        lock (_fieldGate) requested = _fieldReader != null && _nextField != null && economy is { IsRest: true } && mainScreen;
        int? rawRemainingDeploy = economy?.RemainingDeploy;
        // 防止单帧 OCR 噪点造成 remainingDeploy 抖动并反复触发收店全盘重扫：
        // 若与上次已扫描值不同，需连续 2 帧一致（或刚在 2.5s 内执行过动作）才认定为真实变化。
        int? remainingDeploy = rawRemainingDeploy;
        bool deployChanged = false;
        if (alphaArkEngine && rawRemainingDeploy is int rd)
        {
            if (_alphaArkFieldThrottle.IsDeployChanged(rd))
            {
                bool recentAction = (DateTimeOffset.UtcNow - _lastControlActionCompletedAt).TotalMilliseconds <= 2500;
                if (recentAction || _pendingDeployCandidate == rd)
                {
                    deployChanged = true;
                    _pendingDeployCandidate = null;
                }
                else
                {
                    _pendingDeployCandidate = rd;
                    remainingDeploy = null;
                }
            }
            else
            {
                _pendingDeployCandidate = null;
            }
        }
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
        if (autoShopTransition && !requested) return;
        if (!Settings.FieldAuto && !Settings.Collect && !requested && !advice && !alphaArkRest && !alphaArkFreeze) return;
        if ((advice || alphaArkRest) && alphaArkEngine && !Settings.Collect && !requested)
        {
            MatchState? previousShop;
            int previousRefreshes;
            lock (_fieldGate)
            {
                if (at < _actionsAppliedAt) return;
                previousShop = _countedShop;
                previousRefreshes = _shopRefreshes;
            }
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
            lock (_fieldGate)
            {
                // 使用 CountShop 的货架转换判定。漏读、已购或复合消费无法证明是纯刷新。
                bool refreshOnly = advice && !promoBanner && _alphaArkShopStable
                    && _shopRefreshes == previousRefreshes + 1 && previousShop is not null
                    && _countedShop is { } current && previousShop.Round.Value == current.Round.Value
                    && current.Round.Value == economy?.Round && current.Money.Value == economy?.Money
                    && previousShop.Level.Value == current.Level.Value
                    && previousShop.RefreshCost.Value is int cost
                    && previousShop.Money.Value - current.Money.Value == cost
                    && current.Shop.Length > 0 && current.Shop.All(slot => slot.Bought.Value == false);
                _alphaArkFieldThrottle.ObserveShop(shopKey, economy?.Money,
                    refreshOnly ? previousShop?.Money.Value : null);
            }
            bool needFieldScan = _alphaArkFieldThrottle.ShouldScan(
                Field?.Round, economy?.Round, shopKey, remainingDeploy, nowTicks, economy?.Money);
            if (needFieldScan && fieldShopVisible && !deployChanged && Field?.Round == economy?.Round)
            {
                long lastCollapse = Volatile.Read(ref _lastAutoCollapseScanTicks);
                if (lastCollapse != 0 && nowTicks - lastCollapse < AutoCollapseScanCooldownMs)
                    needFieldScan = false;
            }
            if (_fieldReader is null || !needFieldScan || (fieldShopVisible && (promoBanner || !CanAutoToggleShop()))
                || !await _fieldScanGate.WaitAsync(0)) return;
            if (deployChanged) Volatile.Write(ref _alphaArkDeploySyncInFlight, 1);
            long startShopVersion = Volatile.Read(ref _shopStateVersion);
            long startSurfaceGeneration;
            lock (_fieldGate) startSurfaceGeneration = _fieldSurfaceGeneration;
            double? shopUiScale = _shopReader?.UiScale;
            Volatile.Write(ref _alphaArkFieldScanTask, Task.Run(async () =>
            {
                try
                {
                    byte[] scanFrame = frame;
                    var scanAt = at;
                    if (fieldShopVisible)
                    {
                        Volatile.Write(ref _autoShopTransitionInFlight, 1);
                        var collapsedFrame = await TrySetShopOpenForAutoAsync(
                            wantOpen: false, shopUiScale, knownCurrentlyOpen: true, CancellationToken.None);
                        Volatile.Write(ref _lastAutoCollapseScanTicks, Environment.TickCount64);
                        if (collapsedFrame is null) return;
                        Volatile.Write(ref _alphaArkShopCurrentlyOpen, false);
                        scanFrame = collapsedFrame;
                        scanAt = DateTimeOffset.UtcNow;
                        if (scanAt < at) scanAt = at;
                    }
                    _alphaArkFieldThrottle.RecordScan(shopKey, remainingDeploy, nowTicks, economy?.Money);
                    var accepted = await ReadFieldCoreAsync(scanFrame, scanAt, economy, mainScreen, shopVisible: false,
                        shop: [], force: false, expectedShopVersion: startShopVersion,
                        expectedSurfaceGeneration: startSurfaceGeneration, requireComplete: true);
                    bool shopOrSurfaceInvalidated = accepted is null || Volatile.Read(ref _shopStateVersion) != startShopVersion;
                    bool nowFrozen;
                    int? latestRemainingDeploy;
                    lock (_fieldGate)
                    {
                        nowFrozen = _fieldSurfaceGeneration != startSurfaceGeneration || _lastDetailVisible;
                        latestRemainingDeploy = _matchRest?.Economy.RemainingDeploy;
                    }
                    bool invalidated = shopOrSurfaceInvalidated || nowFrozen || _alphaArkFieldThrottle.IsDeployChanged(latestRemainingDeploy);
                    if (invalidated) _alphaArkFieldThrottle.InvalidateScan();
                    else _alphaArkFieldThrottle.CommitScan();
                    if (fieldShopVisible)
                    {
                        MatchState latestState;
                        int? freeRefreshCount;
                        lock (_fieldGate)
                        {
                            latestState = GetMatchState();
                            freeRefreshCount = _matchRest?.Economy.FreeRefreshCount ?? economy?.FreeRefreshCount;
                        }
                        bool finishedSpending = IsFinishedSpending(latestState, freeRefreshCount);
                        if (!finishedSpending)
                        {
                            var expandedFrame = await TrySetShopOpenForAutoAsync(
                                wantOpen: true, shopUiScale, knownCurrentlyOpen: false, CancellationToken.None);
                            Volatile.Write(ref _alphaArkShopCurrentlyOpen, expandedFrame is not null);
                            if (expandedFrame is not null)
                            {
                                // 丢弃展开动画期间抓到的旧帧（可见卡片=False），避免误触发二次收放抖动。
                                lock (_fieldGate) _actionsAppliedAt = DateTimeOffset.UtcNow;
                            }
                            Volatile.Write(ref _autoShopTransitionInFlight, 0);
                            if (expandedFrame is not null) _controlScanner?.RequestImmediateScan();
                            if (!invalidated)
                                _ = expandedFrame is not null ? UpdateShopAdviceAsync() : UpdateCollapsedAlphaArkPlacementAsync();
                        }
                        else
                        {
                            Volatile.Write(ref _alphaArkShopCurrentlyOpen, false);
                            Volatile.Write(ref _autoShopTransitionInFlight, 0);
                            if (!invalidated) _ = UpdateCollapsedAlphaArkPlacementAsync();
                        }
                    }
                    else if (!invalidated)
                    {
                        _ = UpdateCollapsedAlphaArkPlacementAsync();
                    }
                }
                catch (Exception ex)
                {
                    _alphaArkFieldThrottle.InvalidateScan();
                    ASPAssistant.Core.AppLogger.Warn("Field", $"AlphaArk background field scan failed: {ex.Message}");
                }
                finally
                {
                    Volatile.Write(ref _autoShopTransitionInFlight, 0);
                    Volatile.Write(ref _alphaArkDeploySyncInFlight, 0);
                    _fieldScanGate.Release();
                }
            }));
            return;
        }
        if (mainScreen && !detailVisible && fieldShopVisible && !Settings.FieldAuto && !Settings.Collect && !requested && Settings.Control.AutoPlacement)
        {
            if (advice) _ = UpdateShopAdviceAsync();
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

    public Task<FieldState> RecognizeFieldFrameAsync(byte[] frame, DateTimeOffset at, EconomyReading? economy,
        bool mainScreen, bool shopVisible, IReadOnlyList<ShopItem> shop) =>
        RecognizeFieldFrameAsync(frame, at, economy, mainScreen, shopVisible, shop, allowShopToggleDuringControl: false);

    internal async Task<FieldState> RecognizeFieldFrameAsync(byte[] frame, DateTimeOffset at, EconomyReading? economy,
        bool mainScreen, bool shopVisible, IReadOnlyList<ShopItem> shop, bool allowShopToggleDuringControl,
        Action<byte[], DateTimeOffset>? onScanFrame = null)
    {
        if (economy is not { IsRest: true } || !mainScreen)
            throw new RecognitionException("现在不在休整期的棋盘画面，先关掉干员详情等面板、回到棋盘再点");
        using (FieldRecognitionTiming.Measure("fieldWait")) await _fieldScanGate.WaitAsync();
        bool collapsedForScan = false;
        double? shopUiScale = _shopReader?.UiScale;
        try
        {
            byte[] scanFrame = frame;
            DateTimeOffset scanAt = at;
            bool scanShopVisible = shopVisible;
            IReadOnlyList<ShopItem> scanShop = shop;
            if (shopVisible)
            {
                if (CanToggleShopForFieldScan(allowDuringControl: allowShopToggleDuringControl, allowManualRequest: true))
                {
                    Volatile.Write(ref _autoShopTransitionInFlight, 1);
                    var collapsedFrame = await TrySetShopOpenForAutoAsync(
                        wantOpen: false, shopUiScale, knownCurrentlyOpen: true, CancellationToken.None,
                        allowDuringControl: allowShopToggleDuringControl, allowManualRequest: true);
                    if (collapsedFrame is not null)
                    {
                        collapsedForScan = true;
                        scanFrame = collapsedFrame;
                        scanAt = DateTimeOffset.UtcNow;
                        if (scanAt < at) scanAt = at;
                        scanShopVisible = false;
                        scanShop = [];
                        Volatile.Write(ref _alphaArkShopCurrentlyOpen, false);
                        lock (_fieldGate) _actionsAppliedAt = scanAt;
                    }
                    else
                    {
                        throw new RecognitionException("未能确认收起商店，请待画面稳定后重新识别");
                    }
                }
                if (scanShopVisible && allowShopToggleDuringControl)
                    throw new RecognitionException("识别干员前必须先收起商店展示完整棋盘（展开商店会遮挡棋盘第一排）");
            }
            var recognized = await ReadFieldCoreAsync(scanFrame, scanAt, economy, mainScreen, scanShopVisible, scanShop,
                force: true, requireComplete: allowShopToggleDuringControl || collapsedForScan,
                controlCapture: allowShopToggleDuringControl)
                ?? throw new RecognitionException("本次未取得有效棋盘，请回到休整期棋盘再识别");
            if (!allowShopToggleDuringControl)
            {
                lock (_fieldGate)
                {
                    _alphaArkFinalLock = null;
                    _shopAdviceKey = null;
                }
                _controlScanner?.InvalidateShop();
                ResetAutoPlacementSignature();
            }
            onScanFrame?.Invoke(scanFrame, scanAt);
            bool reexpanded = false;
            if (collapsedForScan && !allowShopToggleDuringControl)
            {
                MatchState latestState;
                int? freeRefreshCount;
                lock (_fieldGate)
                {
                    latestState = GetMatchState();
                    freeRefreshCount = _matchRest?.Economy.FreeRefreshCount ?? economy.FreeRefreshCount;
                }
                if (!IsFinishedSpending(latestState, freeRefreshCount))
                {
                    var expandedFrame = await TrySetShopOpenForAutoAsync(
                        wantOpen: true, shopUiScale, knownCurrentlyOpen: false, CancellationToken.None,
                        allowDuringControl: false, allowManualRequest: true);
                    if (expandedFrame is not null)
                    {
                        reexpanded = true;
                        Volatile.Write(ref _alphaArkShopCurrentlyOpen, true);
                        lock (_fieldGate) _actionsAppliedAt = DateTimeOffset.UtcNow;
                    }
                }
            }
            Volatile.Write(ref _autoShopTransitionInFlight, 0);
            if (!allowShopToggleDuringControl && Settings.ShopAdvice && AlphaArkRuntime.IsAlphaArkEngine(Settings.ShopAdviceEngine))
                _ = reexpanded || scanShopVisible ? UpdateShopAdviceAsync() : UpdateCollapsedAlphaArkPlacementAsync();
            return recognized;
        }
        finally
        {
            Volatile.Write(ref _autoShopTransitionInFlight, 0);
            _fieldScanGate.Release();
        }
    }

    private async Task<FieldState?> ReadFieldCoreAsync(byte[] frame, DateTimeOffset at, EconomyReading? economy,
        bool mainScreen, bool shopVisible, IReadOnlyList<ShopItem> shop, bool force, bool requested = false,
        long? expectedShopVersion = null, long? expectedSurfaceGeneration = null, bool requireComplete = false,
        bool controlCapture = false)
    {
        int generation;
        lock (_fieldGate)
        {
            if (at < _actionsAppliedAt || at < _lastRealFieldObservedAt) return null;
            generation = _fieldGeneration;
        }
        var collectionClock = Settings.Collect ? System.Diagnostics.Stopwatch.StartNew() : null;
        var capturedEconomy = economy;
        ObserveFieldPhase(economy);
        if (economy is { IsRest: true, Round: null })
            economy = economy with { Round = _fieldRestRound };
        if (_fieldReaderGeneration != generation) { _fieldReader!.Reset(); _fieldReaderGeneration = generation; }
        _fieldReader!.Theme = Theme(Settings.GameTheme);
        var fieldMap = Field?.MapId;
        lock (_boardGate) _fieldReader.KnownMap = fieldMap ?? _boardMap;
        _fieldReader.HasPithStrategy = Match.StrategyId is { } strategyId ? strategyId == "band_pith" : null;
        bool routeBossRound = economy?.IsFinalRound == true || economy?.Round is { } round
            && _boardRouteStore?.IsBossRound(round, Match.Solo, Match.Mode?.Id) == true;
        var cursor = FieldCursorRegion();
        var observation = await _fieldReader!.ReadAsync(frame, at, economy, mainScreen, shopVisible, shop, cursor,
            readShop: !force, routeBossRound: routeBossRound);
        bool boardObserved = observation.MainScreen && observation.IsRest;
        bool complete = boardObserved && !shopVisible
            && observation.Geometry is { Camera: BoardCamera.Collapsed } measured
            && (!measured.BossRound || measured.BoardMatched);
        if ((requireComplete && !complete) || (force && !boardObserved))
        {
            string reason = $"棋盘观测不完整：主画面={observation.MainScreen}，休整={observation.IsRest}，商店展开={shopVisible}，镜头={observation.Geometry?.Camera}，首领回合={_fieldReader.BossRound}，地图={observation.MapId}";
            if (force) throw new RecognitionException(reason);
            ASPAssistant.Core.AppLogger.Warn("Field", reason);
            return null;
        }
        var match = Match;
        string? strategy = Catalog.GetProperty("strategies").EnumerateArray()
            .FirstOrDefault(s => s.GetProperty("id").GetString() == match.StrategyId) is var selected
            && selected.ValueKind == System.Text.Json.JsonValueKind.Object ? selected.GetProperty("name").GetString() : null;
        var custom = match.CustomPicks?.Values.SelectMany(v => v).ToArray() ?? [];
        // 169：问号和推荐框的锚点用这一帧读到的角标和投影，随定人结果一起推给覆盖层
        var geometry = _fieldReader.OverlayGeometry;
        (int FrameW, int FrameH) frameDims = default;
        if (geometry is not null)
        {
            using var dimStream = new MemoryStream(frame);
            using var dimImg = System.Drawing.Image.FromStream(dimStream, useEmbeddedColorManagement: false, validateImageData: false);
            frameDims = (dimImg.Width, dimImg.Height);
        }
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
        FieldState? accepted = null;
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
                        || generation != _fieldGeneration || at < _actionsAppliedAt || at < _lastRealFieldObservedAt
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
                    if (boardObserved && _fieldTracker.State is { } current && current.Round == observation.Round)
                    {
                        accepted = current;
                        _nextField?.TrySetResult(current);
                        _nextField = null;
                    }
                    if (Settings.Collect) CollectObservation(frame, observation, before, _fieldTracker.State,
                        _collectionComparisons?.ToArray() ?? [], force, collectionClock?.Elapsed.TotalMilliseconds ?? 0, rest);
                    _collectionComparisons = null; _comparingObservation = null;
                    if (observation.MainScreen && observation.IsRest)
                    {
                        // 展开镜头只能发布可见区域，不可充当自动控制的全盘回执。
                        if (complete && accepted is not null && at > _lastRealFieldObservedAt) _lastRealFieldObservedAt = at;
                        if (!complete && (force || requested || Settings.FieldAuto)) _alphaArkFieldThrottle.InvalidateScan();
                        if (accepted is not null && geometry is not null && frameDims.FrameW > 0
                            && (complete || geometry.Camera == BoardCamera.Expanded))
                        {
                            var entry = new CachedFieldGeometry(geometry, frameDims.FrameW, frameDims.FrameH, observation.Round, DateTimeOffset.UtcNow);
                            if (geometry.Camera == BoardCamera.Expanded) _latestExpandedGeometry = entry;
                            else _latestCollapsedGeometry = entry;
                        }
                    }
                    if (publish) _fieldOverlayGeometry = geometry;
                }
                identityToken.ThrowIfCancellationRequested();
                if (fieldMap != Field?.MapId) ScheduleStrategyAdvice(mapOnly: true);
                using var publishTiming = FieldRecognitionTiming.Measure("publish");
                if (publish) FieldOverlayChanged?.Invoke(Field, geometry);
                if (changed is not null && publish)
                {
                    RecomputeTracking(triggerAdvice: !controlCapture);
                    _publishingManualField = force && !controlCapture;
                    try { Changed?.Invoke("field", changed); }
                    finally { _publishingManualField = false; }
                }
                if (force && !controlCapture) SchedulePlacementCore(force: true);
            }
            catch (OperationCanceledException)
            {
                accepted = null;
                ASPAssistant.Core.AppLogger.Info("Field", "Field identity work canceled by newer frame or reset.");
            }
            catch (Exception ex)
            {
                ASPAssistant.Core.AppLogger.Warn("Field", $"Field identity work failed: {ex.Message}");
                throw;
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
        return accepted;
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
        _pendingDeployCandidate = null;
        Volatile.Write(ref _lastAutoCollapseScanTicks, 0);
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
            _lastControlActionCompletedAt = default;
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
            _fieldOverlayGeometry = null;
            _latestExpandedGeometry = null;
            _latestCollapsedGeometry = null;
            _lastRealFieldObservedAt = default;
            ResetAutoPlacementStateLocked();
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

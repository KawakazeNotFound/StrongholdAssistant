using System.Drawing;
using ASPAssistant.Core;
using ASPAssistant.Core.Control;
using ASPAssistant.Core.Interop;
using ASPAssistant.Core.Models;
using ASPAssistant.Core.Services;

namespace StrongholdAssistant.Host;

public sealed record ControlSettings(bool Enabled = false, int Consent = 0, bool External = false,
    string Mode = "dryRun", string StopHotkey = "Ctrl+Alt+Q", bool Api = false,
    bool AutoPlacement = false, bool FastPlacement = true)
{
    // TODO(design): 风险页上线时与界面的首版说明版本对齐。
    public const int ConsentVersion = 1;
    public ControlSettings Local()
    {
        bool enabled = Enabled && Consent == ConsentVersion;
        return this with
        {
            Enabled = enabled,
            External = enabled && External,
            AutoPlacement = enabled && AutoPlacement
        };
    }
}

public sealed partial class HostApi
{
    private ControlRunner? _control;
    private ActionCompiler? _actionCompiler;
    private ScreenCaptureService? _controlCapture;
    private OcrScannerService? _controlScanner;
    private IOcrEngine? _controlOcr;
    private GameConnectionState? _controlTarget;
    private EmulatorDevice? _controlDevice;
    internal sealed record AutoShopToggleContext(
        Func<byte[]?> CaptureFrame,
        Func<Task<IGameInput>> CreateInput,
        bool IsKeyboard,
        Func<bool> CheckTarget,
        Func<byte[], int, int, Task<bool>>? IsCollapseLabelVisible = null);
    internal Func<AutoShopToggleContext?>? AutoShopContextProvider { get; set; }
    private static readonly int[] AutoShopPollDelaysMs = [180, 100, 100, 100];
    internal string ControlDirectory => Path.Combine(DataDirectory, "control");

    internal void InitializeControl(ScreenCaptureService capture, OcrScannerService scanner, IOcrEngine ocr, string data)
    {
        _controlCapture = capture;
        _controlScanner = scanner;
        _controlOcr = ocr;
        scanner.PauseBackgroundScan = () =>
            _control?.Current?.State is "running" or "waitingConfirm"
            || Volatile.Read(ref _autoShopTransitionInFlight) != 0;
        SetControlCompiler(new ActionCompiler(ocr, data), ControlPreview.Render);
        capture.Connection.Changed += state =>
        {
            if (_controlTarget is { } target && (target.Window != state.Window || target.Source != state.Source
                || state.Problem != null || capture.Connection.ConnectedDevice != _controlDevice
                || _controlDevice != null && (target.Width != state.Width || target.Height != state.Height)))
                StopControl("lost");
        };
    }

    internal void SetControlCompiler(IActionCompiler compiler, Func<ControlFrame, CompiledAction, byte[]> preview)
    {
        _actionCompiler = compiler as ActionCompiler;
        if (_actionCompiler is not null)
        {
            _actionCompiler.ConfirmedUiScale = () => _shopReader?.UiScale;
            _actionCompiler.ConfirmedTheme = () => Theme(Settings.GameTheme);
        }
        _control = new(ControlDirectory, compiler, preview);
        _control.Changed += RecordControlJob;
        _control.Changed += OnControlJobChangedForAutoPlacement;
        _control.Changed += job => Changed?.Invoke("controlJob", job);
    }

    internal ControlJob RunActions(GameAction[] actions, string? mode, string source = "ui") =>
        RunActions(actions, mode, source, null);

    internal ControlJob RunActions(GameAction[] actions, string? mode, string source,
        Func<bool, bool>? isAutoPlanStillCurrent)
    {
        var settings = Settings.Control;
        if (!settings.Enabled) throw new InvalidOperationException("先在设置里打开自动操作");
        if (source == "api" && !settings.External) throw new InvalidOperationException("外部操作已关闭。");
        if (_control?.Current?.State is "running" or "waitingConfirm") throw new InvalidOperationException("上一批操作还没做完");
        if (Connection.State != "connected" || _controlCapture is null) throw new InvalidOperationException("还没连上游戏");
        var connection = _controlCapture.Connection;
        var target = connection.State;
        var device = connection.ConnectedDevice;
        var pc = target.Source == "pc";
        if (pc && ProcessElevation.ForWindow(target.Window) && !ProcessElevation.Current)
            throw new InvalidOperationException("游戏是以管理员身份运行的，助手也要以管理员身份运行才能执行操作。");
        if (_control is null) throw new InvalidOperationException("动作编译器尚未就绪。");

        string effectiveRequested = mode ?? settings.Mode;
        bool useFastPlacement = settings.FastPlacement
            && effectiveRequested == "auto"
            && settings.Mode == "auto"
            && _actionCompiler is not null
            && actions.Length > 0
            && (actions.All(a => a is MoveAction)
                || actions is [BuyAction or RefreshAction or UpgradeAction or FreezeAction or SellAction or EquipAction]);
        bool needsBoardGeometry = actions.Any(a => a is MoveAction or SellAction or EquipAction);

        void CheckTarget()
        {
            var now = connection.State;
            if (now.Source != target.Source || now.Window != target.Window || now.Problem != null ||
                (pc ? !User32.IsWindow(target.Window) || User32.IsIconic(target.Window) :
                    device is null || device != connection.ConnectedDevice || now.Width != target.Width || now.Height != target.Height))
                throw new ControlLostException("游戏连接已变化。");
        }

        FieldOverlayGeometry? fastGeometry = null;
        double fastUiScale = 1d;
        GameShopTheme fastTheme = Theme(Settings.GameTheme);
        bool fastShopOpen = false;
        RectangleF? fastUpgradeButton = null;
        int? freeRefreshBefore = null;
        int fastGuardIndex = 0;
        bool firstStandardCapture = true;

        async Task<ControlFrame> CaptureFast(GameAction action, CancellationToken token)
        {
            CheckTarget();
            token.ThrowIfCancellationRequested();
            if (isAutoPlanStillCurrent is not null && !isAutoPlanStillCurrent(true))
                throw new ControlScreenException("模型决策已更新，已取消过期自动操作。");
            var bytes = pc ? _controlCapture.CaptureWindowScreen() : connection.CaptureAdbScreen(int.MaxValue);
            if (bytes == null) throw new ControlLostException("游戏截图失败。");
            using var stream = new MemoryStream(bytes);
            using var bmp = new Bitmap(stream);
            var surface = FieldReader.InspectSurface(bmp);
            if (surface.Obscured || surface.Detail || surface.ConfirmationCandidate)
                throw new ControlScreenException("当前画面被面板或弹窗遮挡，已取消自动操作。");

            fastTheme = Theme(Settings.GameTheme);
            int frameW = bmp.Width, frameH = bmp.Height;
            fastUiScale = ActionCompiler.ResolveEffectiveShopUiScale(bmp, fastTheme, _shopReader?.UiScale, out bool shopOpen);
            if (!shopOpen && !needsBoardGeometry && Volatile.Read(ref _alphaArkShopCurrentlyOpen))
            {
                var (x, y, width, height) = ActionCompiler.ShopCollapseLabelRegion(frameW, frameH);
                var labels = await _controlOcr!.RecognizeRegionAsync(bytes, x, y, width, height);
                if (!labels.Any(label => label.Text.Contains("收起", StringComparison.Ordinal)))
                    throw new ControlScreenException("未确认商店展开状态，已取消当前动作。");
                shopOpen = true;
            }
            fastShopOpen = shopOpen;
            lock (_fieldGate)
            {
                fastUpgradeButton = _matchRest?.Economy.UpgradeButton;
                freeRefreshBefore = _matchRest?.Economy.FreeRefreshCount;
            }
            FieldState? field = Field;
            if (!needsBoardGeometry)
            {
                lock (_fieldGate)
                    if (_beforeActions == null && field != null) _beforeActions = field;
                CheckTarget();
                token.ThrowIfCancellationRequested();
                return new(bytes, frameW, frameH, field, GetMatchState(), pc);
            }
            var cached = GetFreshFieldGeometry(frameW, frameH, shopOpen, Field?.Round);
            if (cached is not null)
            {
                fastGeometry = cached;
            }
            else
            {
                // 识别干员/标定棋盘前必须收起商店以展示完整棋盘（含顶部第一排）。
                if (shopOpen)
                {
                    var collapsedBytes = await TrySetShopOpenForAutoAsync(
                        wantOpen: false, fastUiScale, knownCurrentlyOpen: true, token,
                        allowDuringControl: true, allowManualRequest: true);
                    if (collapsedBytes is null)
                        throw new ControlScreenException("识别棋盘前必须先收起商店，未能自动收起，已取消本次操作。");
                    bytes = collapsedBytes;
                    fastShopOpen = shopOpen = false;
                    Volatile.Write(ref _alphaArkShopCurrentlyOpen, false);
                    lock (_fieldGate) _actionsAppliedAt = DateTimeOffset.UtcNow;
                    using var collapsedStream = new MemoryStream(bytes);
                    using var collapsedBmp = new Bitmap(collapsedStream);
                    frameW = collapsedBmp.Width;
                    frameH = collapsedBmp.Height;
                    cached = GetFreshFieldGeometry(frameW, frameH, shopOpen: false, Field?.Round);
                }
                if (cached is not null)
                {
                    fastGeometry = cached;
                }
                else
                {
                    // 缓存镜头与当前商店收起状态不一致时，仅在批次开始前做一次完整棋盘标定。
                    try
                    {
                        field = await _controlScanner!.ReadCurrentFieldAsync(
                            () => Task.FromResult<byte[]?>(bytes),
                            (f, t, eco, main, shopVis, sh) => RecognizeFieldFrameAsync(f, t, eco, main, shopVis, sh,
                                allowShopToggleDuringControl: true, onScanFrame: (actual, _) => bytes = actual));
                    }
                    catch (Exception e) when (e is RecognitionException or InvalidOperationException)
                    {
                        throw new ControlScreenException(e.Message);
                    }
                    fastGeometry = GetFreshFieldGeometry(frameW, frameH, shopOpen: false, field?.Round);
                    if (fastGeometry is null)
                        throw new ControlScreenException("未能标定当前棋盘坐标，请先回到休整期棋盘再试。");
                }
            }
            lock (_fieldGate)
                if (_beforeActions == null && field != null) _beforeActions = field;
            CheckTarget();
            token.ThrowIfCancellationRequested();
            return new(bytes, frameW, frameH, field, GetMatchState(), pc);
        }

        async Task<ControlFrame> Capture(GameAction action, CancellationToken token)
        {
            CheckTarget();
            token.ThrowIfCancellationRequested();
            if (firstStandardCapture)
            {
                firstStandardCapture = false;
                if (isAutoPlanStillCurrent is not null && !isAutoPlanStillCurrent(true))
                    throw new ControlScreenException("模型决策已更新，已取消过期自动操作。");
            }
            byte[]? bytes = null;
            Task<byte[]?> Read()
            {
                bytes = pc ? _controlCapture.CaptureWindowScreen() : connection.CaptureAdbScreen(int.MaxValue);
                if (bytes == null) throw new ControlLostException("游戏截图失败。");
                return Task.FromResult<byte[]?>(bytes);
            }
            FieldState? field = Field;
            // BuyAction 在商店展开状态下执行，严禁在展开商店时扫描棋盘干员；仅棋盘操作前执行完整收店扫描。
            if (action is SellAction or EquipAction or MoveAction or FaceAction)
            {
                try
                {
                    field = await _controlScanner!.ReadCurrentFieldAsync(
                        Read,
                        (f, t, eco, main, shopVis, sh) => RecognizeFieldFrameAsync(f, t, eco, main, shopVis, sh,
                                allowShopToggleDuringControl: true, onScanFrame: (actual, _) => bytes = actual));
                }
                catch (Exception e) when (e is RecognitionException or InvalidOperationException)
                { throw new ControlScreenException(e.Message); }
            }
            else await Read();
            // 第一次下发时可能还没有场上快照，用首次动作前识别补齐基线。
            lock (_fieldGate)
                if (_beforeActions == null && field != null) _beforeActions = field;
            CheckTarget();
            token.ThrowIfCancellationRequested();
            using var stream = new MemoryStream(bytes!);
            using var image = System.Drawing.Image.FromStream(stream);
            return new(bytes!, image.Width, image.Height, field, GetMatchState(), pc);
        }

        _controlTarget = target;
        _controlDevice = device;

        if (useFastPlacement)
        {
            var compiler = _actionCompiler!;
            FieldState? projectedField = null;
            return _control.Start(
                source,
                effectiveRequested,
                settings.Mode,
                actions,
                CaptureFast,
                () =>
                {
                    CheckTarget();
                    return pc ? new PcGameInput(target.Window) : connection.CreateControlInput(device!, target);
                },
                new ControlRunOptions(FastPlacement: true, IsShopExpanded: () => fastGeometry?.Camera == BoardCamera.Expanded || fastShopOpen),
                fastCompile: (action, frame) =>
                    compiler.CompileActionFast(action, frame, fastUiScale, fastTheme, fastShopOpen, fastGeometry, fastUpgradeButton),
                preStepGuard: token =>
                {
                    token.ThrowIfCancellationRequested();
                    CheckTarget();
                    if (isAutoPlanStillCurrent is not null && !isAutoPlanStillCurrent(fastGuardIndex == 0))
                        throw new ControlScreenException("模型决策已更新，已取消过期自动放置。");
                    fastGuardIndex++;
                    if (pc && User32.GetForegroundWindow() != target.Window)
                        throw new ControlLostException("游戏窗口已离开前台。");
                    return Task.CompletedTask;
                },
                fastVerify: async (action, plan, batchFrame, input, token) =>
                {
                    if (action is not MoveAction move)
                    {
                        // 商店单步复用决策时的观测；仅解析动作后的新图，不再对前帧做 OCR。
                        firstStandardCapture = false;
                        var clock = System.Diagnostics.Stopwatch.StartNew();
                        async Task<bool?> ReadReceiptAsync()
                        {
                            var after = await Capture(action, token);
                            var receipt = compiler.VerifyObservedAction(action, batchFrame, after, freeRefreshBefore);
                            AppLogger.Info("Control", $"receipt {plan.Text} verified={receipt.Ok?.ToString() ?? "unknown"} problem={receipt.Problem} elapsedMs={clock.ElapsedMilliseconds}");
                            return receipt.Ok;
                        }
                        var result = await ReadReceiptAsync();
                        if (result == true || action is EquipAction or SellAction) return result;
                        // 动画可能跨过首张回执帧。只重新取证，不再次点击交易按钮。
                        return await ReadReceiptAsync();
                    }
                    if (_fieldReader is null || fastGeometry is null) return null;
                    projectedField ??= batchFrame.Field ?? Field;
                    if (projectedField is null) return null;
                    var receiptClock = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        byte[]? CaptureAfter() => pc ? _controlCapture.CaptureWindowScreen() : connection.CaptureAdbScreen(int.MaxValue);
                        var afterBytes = CaptureAfter();
                        if (afterBytes is null) return null;

                        async Task<(MoveReceiptStatus Status, bool ShopOpen)> CheckFrameAsync(byte[] bytes)
                        {
                            int w, h;
                            bool clear, shopOpen;
                            var theme = Theme(Settings.GameTheme);
                            using (var stream = new MemoryStream(bytes))
                            using (var bmp = new Bitmap(stream))
                            {
                                w = bmp.Width;
                                h = bmp.Height;
                                var surface = FieldReader.InspectSurface(bmp);
                                clear = !surface.Obscured && !surface.Detail && !surface.ConfirmationCandidate;
                                ActionCompiler.ResolveEffectiveShopUiScale(bmp, theme, fastUiScale, out shopOpen);
                            }
                            if (!clear) return (MoveReceiptStatus.Ambiguous, shopOpen);

                            bool facingCancel = false;
                            if (move.To.Zone == "board" && plan.Steps.OfType<DragStep>().LastOrDefault() is { } aimDrag)
                                facingCancel = await compiler.IsFacingCancelVisibleAsync(bytes, w, h, new(aimDrag.X1, aimDrag.Y1));
                            if (facingCancel) return (MoveReceiptStatus.FacingPending, shopOpen);

                            var verifyGeo = GetFreshFieldGeometry(w, h, shopOpen, projectedField.Round);
                            if (verifyGeo is null) return (MoveReceiptStatus.Ambiguous, shopOpen);
                            var badges = _fieldReader.VerifyCellsByBadge(bytes, verifyGeo, [move.From, move.To]);
                            var status = ActionCompiler.EvaluateMoveReceipt(move, projectedField, badges, facingCancelVisible: false);
                            if (status != MoveReceiptStatus.Confirmed)
                                AppLogger.Info("Control", $"move receipt camera={verifyGeo.Camera} source={badges.GetValueOrDefault(move.From, -1)} target={badges.GetValueOrDefault(move.To, -1)}");
                            return (status, shopOpen);
                        }

                        var (status, _) = await CheckFrameAsync(afterBytes);
                        if (status is MoveReceiptStatus.Ambiguous or MoveReceiptStatus.Unchanged)
                        {
                            token.ThrowIfCancellationRequested();
                            CheckTarget();
                            afterBytes = CaptureAfter();
                            if (afterBytes is null) return null;
                            (status, _) = await CheckFrameAsync(afterBytes);
                        }
                        // 落格成功但朝向环仍未关闭时，立即单补一次朝向划动并复核。
                        if (status == MoveReceiptStatus.FacingPending
                            && move.To.Zone == "board"
                            && plan.Steps.OfType<DragStep>().LastOrDefault() is { } recoveryAim)
                        {
                            AppLogger.Info("Control", $"receipt facing pending for {plan.Text}; retrying aim swipe");
                            await input.RunAsync(recoveryAim, token);
                            await Task.Delay(140, token);
                            afterBytes = CaptureAfter();
                            if (afterBytes is not null)
                                (status, _) = await CheckFrameAsync(afterBytes);
                        }

                        if (status == MoveReceiptStatus.Ambiguous)
                        {
                            // 同阶交换和角标遮挡不能靠阶数确认，只在此时按真实身份复核两格。
                            firstStandardCapture = false;
                            var observed = await Capture(move, token);
                            if (observed.Field?.Round != projectedField.Round || observed.Field is null) return null;
                            var verified = ActionCompiler.VerifyMoveIdentity(move, projectedField, observed.Field);
                            AppLogger.Info("Control", $"move identity receipt {plan.Text} verified={verified} elapsedMs={receiptClock.ElapsedMilliseconds}");
                            if (verified == true) projectedField = observed.Field;
                            return verified;
                        }
                        receiptClock.Stop();
                        AppLogger.Info("Control", $"receipt {plan.Text} status={status} elapsedMs={receiptClock.ElapsedMilliseconds}");
                        if (status == MoveReceiptStatus.Confirmed)
                        {
                            projectedField = ProjectVerifiedMove(projectedField, move, DateTimeOffset.UtcNow);
                            return true;
                        }
                        if (status == MoveReceiptStatus.Unchanged)
                            return false;
                        return null;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (ControlLostException) { throw; }
                    catch (Exception ex)
                    {
                        AppLogger.Warn("Control", $"receipt verification failed: {ex.Message}");
                        return null;
                    }
                });
        }

        return _control.Start(source, effectiveRequested, settings.Mode, actions, Capture, () =>
        {
            CheckTarget();
            return pc ? new PcGameInput(target.Window) : connection.CreateControlInput(device!, target);
        });
    }

    internal void StopControl(string reason) => _control?.Stop(reason);
    internal Task StopControlAsync()
    {
        StopControl("user");
        return _control?.Completion ?? Task.CompletedTask;
    }

    internal void ObserveControlInput()
    {
        if (_controlTarget?.Source == "pc" && _control?.Current is { State: "running", Mode: not "dryRun" })
            StopControl("input");
    }

    private AutoShopToggleContext? CreateAutoShopToggleContext()
    {
        if (AutoShopContextProvider is { } provider) return provider();
        if (_controlCapture is null) return null;
        var connection = _controlCapture.Connection;
        var target = connection.State;
        var device = connection.ConnectedDevice;
        bool pc = target.Source == "pc";
        if (pc && ProcessElevation.ForWindow(target.Window) && !ProcessElevation.Current)
            return null;
        bool CheckTarget()
        {
            var now = connection.State;
            if (now.Source != target.Source || now.Window != target.Window || now.Problem != null)
                return false;
            if (pc)
            {
                return User32.IsWindow(target.Window)
                    && !User32.IsIconic(target.Window)
                    && User32.GetForegroundWindow() == target.Window
                    && (!ProcessElevation.ForWindow(target.Window) || ProcessElevation.Current);
            }
            return device is not null && device == connection.ConnectedDevice
                && now.Width == target.Width && now.Height == target.Height;
        }
        Func<byte[], int, int, Task<bool>>? collapseCheck = _controlOcr is not { } ocr
            ? null
            : async (image, width, height) =>
            {
                var (x, y, w, h) = ActionCompiler.ShopCollapseLabelRegion(width, height);
                var lines = await ocr.RecognizeRegionAsync(image, x, y, w, h);
                return string.Concat(lines.Select(l => l.Text.Replace(" ", ""))).Contains("收起");
            };
        return new AutoShopToggleContext(
            CaptureFrame: () => pc ? _controlCapture.CaptureWindowScreen() : connection.CaptureAdbScreen(int.MaxValue),
            CreateInput: () =>
            {
                if (!CheckTarget()) throw new ControlLostException("游戏窗口状态已变化。");
                // 不调用 PcGameInput.Activate()，避免抢占前台焦点。
                IGameInput input = pc ? new PcGameInput(target.Window) : connection.CreateControlInput(device!, target);
                return Task.FromResult(input);
            },
            IsKeyboard: pc,
            CheckTarget: CheckTarget,
            IsCollapseLabelVisible: collapseCheck);
    }

    internal async Task<byte[]?> TrySetShopOpenForAutoAsync(
        bool wantOpen,
        double? uiScaleHint,
        bool? knownCurrentlyOpen,
        CancellationToken token,
        bool allowDuringControl = false,
        bool allowManualRequest = false)
    {
        if (token.IsCancellationRequested || !CanToggleShopForFieldScan(allowDuringControl, allowManualRequest)) return null;
        var context = CreateAutoShopToggleContext();
        if (context is null || !context.CheckTarget()) return null;

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var theme = Theme(Settings.GameTheme);
        byte[]? initialBytes = context.CaptureFrame();
        if (initialBytes is null) return null;

        bool initialOpen;
        bool initialEmptyOpenLabel = false;
        double effectiveK;
        int initialWidth;
        int initialHeight;
        using (var stream = new MemoryStream(initialBytes))
        using (var bmp = new Bitmap(stream))
        {
            var surface = FieldReader.InspectSurface(bmp);
            if (surface.Obscured || surface.Detail || surface.ConfirmationCandidate) return null;
            initialWidth = bmp.Width;
            initialHeight = bmp.Height;
            effectiveK = ActionCompiler.ResolveEffectiveShopUiScale(bmp, theme, uiScaleHint, out bool hasCards);
            initialOpen = hasCards;
        }
        if (!initialOpen && knownCurrentlyOpen == true && context.IsCollapseLabelVisible is not null)
        {
            initialOpen = await context.IsCollapseLabelVisible(initialBytes, initialWidth, initialHeight);
            initialEmptyOpenLabel = initialOpen;
        }

        if (initialOpen == wantOpen)
            return initialBytes;

        if (token.IsCancellationRequested || !CanToggleShopForFieldScan(allowDuringControl, allowManualRequest) || !context.CheckTarget())
            return null;

        var step = ActionCompiler.ShopToggleStep(initialWidth, initialHeight, effectiveK, context.IsKeyboard);
        try
        {
            var input = await context.CreateInput();
            try { await input.RunAsync(step, token); }
            finally { (input as IDisposable)?.Dispose(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is ControlLostException or InvalidOperationException or NotSupportedException)
        {
            AppLogger.Warn("AutoShop", $"toggle input failed wantOpen={wantOpen}: {ex.Message}");
            return null;
        }

        byte[]? verifiedBytes = null;
        foreach (int delayMs in AutoShopPollDelaysMs)
        {
            try { await Task.Delay(delayMs, token); }
            catch (OperationCanceledException) { return null; }
            if (!CanToggleShopForFieldScan(allowDuringControl, allowManualRequest) || !context.CheckTarget()) return null;
            byte[]? frame = context.CaptureFrame();
            if (frame is null) continue;
            bool clear;
            bool open;
            int w;
            int h;
            using (var stream = new MemoryStream(frame))
            using (var bmp = new Bitmap(stream))
            {
                var surface = FieldReader.InspectSurface(bmp);
                clear = !surface.Obscured && !surface.Detail && !surface.ConfirmationCandidate;
                if (!clear) { open = false; w = bmp.Width; h = bmp.Height; }
                else
                {
                    ActionCompiler.ResolveEffectiveShopUiScale(bmp, theme, effectiveK, out open);
                    w = bmp.Width;
                    h = bmp.Height;
                }
            }
            if (!clear) continue;
            if (!open && context.IsCollapseLabelVisible is not null && (wantOpen || initialEmptyOpenLabel))
                open = await context.IsCollapseLabelVisible(frame, w, h);
            if (open == wantOpen)
            {
                verifiedBytes = frame;
                break;
            }
        }

        clock.Stop();
        AppLogger.Info("AutoShop",
            $"wantOpen={wantOpen} initialOpen={initialOpen} verified={verifiedBytes is not null} k={effectiveK:F3} keyboard={context.IsKeyboard} elapsedMs={clock.ElapsedMilliseconds}");
        return verifiedBytes;
    }
}

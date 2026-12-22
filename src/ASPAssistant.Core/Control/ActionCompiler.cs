using ASPAssistant.Core;
using System.Drawing;
using System.Text.Json;
using System.Text.RegularExpressions;
using ASPAssistant.Core.Models;
using ASPAssistant.Core.Placement;
using ASPAssistant.Core.Services;

namespace ASPAssistant.Core.Control;

public sealed partial class ActionCompiler : IActionCompiler, IDisposable
{
    private readonly IOcrEngine _ocr;
    private readonly string _data;
    private readonly string[] _operators;
    private readonly string[] _cards;
    private readonly GarrisonBoardData _maps;
    private readonly BoardProjection _expandedCamera;
    private readonly BoardProjection _collapsedCamera;
    private readonly HashSet<string> _melee;
    private readonly ASPAssistant.Core.Data.BoardRouteStore _routes;
    private readonly Dictionary<string, string> _strategies;
    private readonly bool _ownsEngine;

    public ActionCompiler() : this(Path.Combine(PackageLayout.Root, "data")) { }
    private ActionCompiler(string data) : this(new MaaOcrEngine(data), data) => _ownsEngine = true;
    public ActionCompiler(IOcrEngine ocr, string dataDirectory)
    {
        _ocr = ocr;
        _data = dataDirectory;
        JsonElement[] Rows(string file, string key)
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(_data, file + ".json")));
            return doc.RootElement.GetProperty(key).EnumerateArray().Select(x => x.Clone()).ToArray();
        }
        _operators = Rows("operators", "operators").Select(x => x.GetProperty("name").GetString()!).ToArray();
        _cards = _operators.Concat(Rows("equipment", "equipment").Select(x => x.GetProperty("name").GetString()!)).ToArray();
        _strategies = Rows("strategies", "strategies").ToDictionary(x => x.GetProperty("id").GetString()!,
            x => x.GetProperty("initiator").GetString()!);
        using var profiles = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(_data, "operator_profiles.json")));
        _melee = profiles.RootElement.GetProperty("operators").EnumerateObject()
            .Where(p => p.Value.GetProperty("position").GetString() == "近战").Select(p => p.Name).ToHashSet();
        using var maps = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(_data, "garrison_maps.json")));
        _maps = GarrisonBoardStore.Parse(maps.RootElement);
        BoardProjection Camera(string name) => new(maps.RootElement.GetProperty("cameras").GetProperty(name)
            .EnumerateArray().Select(v => ((v[0][0].GetDouble(), v[0][1].GetDouble()),
                (v[1][0].GetDouble(), v[1][1].GetDouble()))).ToArray());
        _expandedCamera = Camera("expanded");
        _collapsedCamera = Camera("collapsed");
        _routes = new(_data);
    }

    public void Dispose() { if (_ownsEngine) ((MaaOcrEngine)_ocr).Dispose(); }

    /// <summary>复用扫描器已确认的商店 UI 缩放（如 1.105），防止空卡位导致测得 1.000 引起刷新/购卡坐标偏移。</summary>
    public Func<double?>? ConfirmedUiScale { get; set; }
    /// <summary>复用宿主已确认的商店主题，省去每次动作前重复主题 OCR。</summary>
    public Func<GameShopTheme>? ConfirmedTheme { get; set; }

    public static double ResolveEffectiveShopUiScale(Bitmap bmp, GameShopTheme theme, double? confirmedUiScale, out bool hasCards) =>
        ShopLayout.ResolveUiScale(bmp, GameUiScale.Shop(bmp), theme, confirmedUiScale, out hasCards);

    private sealed class View(ControlFrame frame)
    {
        public ControlFrame Frame => frame;
        public int W => frame.Width;
        public int H => frame.Height;
        public double S => Math.Min(W / 1920d, H / 1080d);
        public double K = 1;
        public GameShopTheme Theme;
        public bool Board, Shop;
        public TapStep? ReadyConfirmation;
        public bool UpgradePending, Battle;
        public bool? Ready, Frozen;
        public string Heading = "";
        public EconomyReading? Economy;
        public int? Remaining, Free;
        public Dictionary<int, string> Cards = [];
        public int[] EmptySlots = [];
        public FieldOverlayGeometry? Geometry;
        public FieldObservation? Observation;
        public CustomPickReading? Custom;
        public int? Money => Economy?.Money ?? frame.State?.Money.Value;
        public TapStep Hud(double right, double y, bool bottom = true) =>
            new(1 - right * S * K / W, bottom ? 1 - y * S * K / H : y * S * K / H);
        public TapStep Center(double x, double y) =>
            new(.5 + (x - 960) * S / W, .5 + (y - 540) * S / H);
        public FieldUnit? Unit(FieldCell cell) => frame.Field?.Units.FirstOrDefault(u => u.Cell == cell);
        public TapStep? Position(FieldCell cell, bool start) =>
            Geometry is null ? null : ResolveCellPosition(Geometry, cell, start);
    }

    internal static TapStep? ResolveCellPosition(FieldOverlayGeometry geometry, FieldCell cell, bool start)
    {
        if (cell.Zone == "bench")
        {
            if (!geometry.Anchors.TryGetValue(cell, out var anchor)) return null;
            return new(anchor.X + 35d / 1920, anchor.Y + (start ? 108d : 132d) / 1080);
        }
        if (cell.Zone == "board" && cell.Col is >= 0 and <= 6 && cell.Row is >= 0 and <= 3)
        {
            var p = geometry.Projection.Project(cell.Col + .5, cell.Row + (start ? .56 : .5));
            return new(p.X, p.Y);
        }
        return null;
    }

    internal static TapStep? ResolveBagPosition(FieldOverlayGeometry geometry, int bagSlot)
    {
        if (bagSlot is < 0 or >= EquipmentBagReader.SlotCount) return null;
        var p = geometry.Projection.Project(bagSlot + 1.5, EquipmentBagReader.EquipRow);
        return new(p.X, p.Y);
    }

    private static string Join(IEnumerable<OcrTextResult> lines) =>
        string.Concat(lines.Select(l => l.Text.Replace(" ", "")));

    private IReadOnlyList<OcrTextResult> Region(View v, int x, int y, int w, int h) =>
        _ocr.RecognizeRegionAsync(v.Frame.Image, x, y, w, h).GetAwaiter().GetResult();

    private static bool Opening(GameAction a) => a is PickStrategyAction or PickAdaptAction or PickCustomAction;

    private View Read(GameAction action, ControlFrame frame, bool needGeometry = true)
    {
        var v = new View(frame);
        byte[] image = frame.Image;
        using var stream = new MemoryStream(image);
        using var bmp = new Bitmap(stream);
        if (Opening(action))
        {
            v.Heading = Join(Region(v, 0, 0, v.W, (int)(125 * v.S)));
            if (action is PickCustomAction)
                v.Custom = new CustomPickReader(_ocr, _operators).ReadAsync(image, v.W, v.H).GetAwaiter().GetResult();
            return v;
        }

        var surface = FieldReader.InspectSurface(bmp);
        if (action is ReadyAction)
        {
            var title = Join(Region(v, (int)(v.W * .32), (int)(v.H * .33), (int)(v.W * .36), (int)(v.H * .17)));
            if (title.Contains("确认准备"))
            {
                var button = Region(v, v.W / 2, (int)(v.H * .58), v.W / 2, (int)(v.H * .16))
                    .FirstOrDefault(t => t.Text.Replace(" ", "") == "确认");
                if (button != null) v.ReadyConfirmation = new((button.Box.X + button.Box.W * .5) / v.W,
                    (button.Box.Y + button.Box.H * .5) / v.H);
                return v;
            }
            var top = Join(Region(v, v.W / 3, 0, v.W / 4, v.H / 10));
            v.Battle = top.Contains("作战") || top.Contains("战斗")
                || Regex.IsMatch(top, @"\d+/\d+")
                || ScanHudPixels.HasCombatCountdown(bmp)
                || ScanHudPixels.CombatRound(bmp, out _) != null
                || ScanHudPixels.CombatRound(bmp, out _, 100d / 90) != null;
        }
        if (surface.Obscured || surface.Detail) return v;
        if (surface.ConfirmationCandidate && Join(Region(v, (int)(650 * v.S), (int)(400 * v.S),
            (int)(620 * v.S), (int)(150 * v.S))).Contains("确认准备")) return v;
        var board = new BoardSurfaceReader(_ocr);
        bool main = board.IsMainScreenAsync(image, v.W, v.H).GetAwaiter().GetResult();
        string ready = board.RawText.Replace(" ", "");
        v.Ready = ready.Contains("取消") || ready.Contains("已就绪") ? true :
            ready.Contains("就绪") ? false : null;
        v.Board = main || v.Ready == true;
        if (!v.Board && ready is "不足" or "资金不足")
            v.Board = new EconomyReader(_ocr).ReadFieldAsync(image, v.W, v.H, false).GetAwaiter().GetResult().IsRest;
        if (!v.Board) return v;
        if (action is ReadyAction or SellAction or EquipAction)
            v.UpgradePending = Join(Region(v, 0, (int)(v.H * .85), (int)(v.W * .65), (int)(v.H * .12))).Contains("确认升级");
        v.Theme = ConfirmedTheme?.Invoke()
            ?? new GameThemeDetector(_ocr).ReadAsync(image, v.W, v.H).GetAwaiter().GetResult()?.Theme
            ?? GameShopTheme.Terminal;
        v.K = ResolveEffectiveShopUiScale(bmp, v.Theme, ConfirmedUiScale?.Invoke(), out v.Shop);
        if (action is BuyAction or RefreshAction or UpgradeAction or SellAction or FreezeAction)
        {
            v.Economy = new EconomyReader(_ocr, v.Theme).ReadAsync(image, bmp, v.K, readUpgrade: true, mainScreen: main).GetAwaiter().GetResult();
            v.Shop |= v.Economy.UpgradeButton is not null;
        }
        if (!v.Shop && action is BuyAction or RefreshAction or UpgradeAction or FreezeAction)
        {
            // 已购的空卡位会让卡边检测漏判；人物卡底部的「收起」仍然可见。
            var (rx, ry, rw, rh) = ShopCollapseLabelRegion(v.W, v.H);
            v.Shop = Join(Region(v, rx, ry, rw, rh)).Contains("收起");
        }
        if (action is BuyAction or RefreshAction && v.Shop)
        {
            var reader = new ShopReader(_ocr, _cards) { Theme = v.Theme, ReadUntracked = true };
            reader.SeedConfirmedUiScale(v.K, v.W, v.H);
            reader.ReadAsync(image, v.W, v.H, [], bmp).GetAwaiter().GetResult();
            v.EmptySlots = reader.EmptySlots;
            v.Cards = reader.AllItems.GroupBy(c => c.SlotIndex).Where(g => g.Count() == 1)
                .ToDictionary(g => g.Key, g => g.Single().Name);
        }
        v.Frozen = v.Economy?.Frozen;
        v.Free = v.Economy?.FreeRefreshCount;
        if (action is MoveAction && needGeometry || action is FreezeAction && v.Frozen is null
            || action is RefreshAction && v.Free is null)
        {
            string buttons = Join(Region(v, (int)(v.W - 475 * v.S * v.K), (int)(v.H - 520 * v.S * v.K),
                (int)(475 * v.S * v.K), (int)(230 * v.S * v.K)));
            v.Frozen = buttons.Contains("解冻") ? true : buttons.Contains("冻结") ? false : null;
            v.Remaining = Counter(buttons, @"剩余可放置角色[：:]?(\d+)");
            v.Free = Counter(buttons, @"免费[×xX]?(\d+)");
        }
        if (needGeometry && action is MoveAction or FaceAction or SellAction or EquipAction)
        {
            var mode = frame.State?.ModeId.Value;
            var round = frame.Field?.Round ?? frame.State?.Round.Value;
            using var field = new FieldReader(_data, _ocr, _operators)
            {
                Theme = v.Theme,
                KnownMap = frame.Field?.MapId ?? frame.State?.MapId.Value,
                BossRound = round.HasValue && _routes.IsBossRound(round.Value, mode?.Contains("single") == true, mode)
            };
            v.Observation = field.ReadAsync(image, DateTimeOffset.UnixEpoch, new(round, null, null, null, true),
                true, v.Shop, [], readShop: false).GetAwaiter().GetResult();
            v.Geometry = field.OverlayGeometry;
        }
        return v;
    }

    private static int? Counter(string text, string pattern) =>
        Regex.Match(text, pattern) is { Success: true } m ? int.Parse(m.Groups[1].Value) : null;
    private static MatchCard? StateCard(View v, int slot) => v.Frame.State is not { } state ? null :
        state.Shop.ElementAtOrDefault(slot); // 364 起商店是按卡位 0～5 的六格数组
    private static string? Card(View v, int slot)
    {
        if (v.Shop) return v.Cards.GetValueOrDefault(slot);
        var state = StateCard(v, slot);
        if (state?.Bought.Value == true) return null;
        return state?.Card.Value?.Name.Value;
    }
    private static string Cell(FieldCell c) => c.Zone == "bench" ? $"整备区第 {c.Col} 格" : PlacementCells.Code(new(c.Col, c.Row));
    private static string? Direction(string? f) => f switch
    { "left" => "左", "right" => "右", "up" => "上", "down" => "下", _ => null };

    /// <summary>
    /// 参考 MAA BattleSwipeOper（tasks.json：preDelay=400, specialParams=[400,100,20,0,300]）：
    /// 按 720p 距离缩放拖动时长（最小 300ms），使用初速度 2.0 / 末速度 0.0 的三次样条减速轨迹与 50ms 按压保持。
    /// </summary>
    internal static DragStep FastMoveDrag(TapStep a, TapStep b)
    {
        double dist720 = double.Hypot((b.X - a.X) * 1280d, (b.Y - a.Y) * 720d);
        int moveMs = Math.Clamp((int)Math.Round(dist720 * 0.4), 300, 440);
        return new(a.X, a.Y, b.X, b.Y, ControlGesture.TouchHoldMs, moveMs, 60,
            SlopeIn: 2.0, SlopeOut: 0.0, IntervalMs: ControlGesture.SwipeIntervalMs);
    }

    /// <summary>参考 MAA BattleSwipeOper（postDelay=150ms）：落格后沿朝向长距离快划确认部署。</summary>
    internal static DragStep FastAimDrag(TapStep a, TapStep b) =>
        new(a.X, a.Y, b.X, b.Y, ControlGesture.TouchHoldMs, 160, 40, SlopeIn: 1.5, SlopeOut: 0.5, IntervalMs: ControlGesture.SwipeIntervalMs);

    /// <summary>商店展开/收起按钮的唯一输入源（PC 使用键盘 A 键，触控按 UI 缩放定位右下角按钮）。</summary>
    public static InputStep ShopToggleStep(int width, int height, double uiScale, bool keyboard)
    {
        if (keyboard) return new KeyStep("A");
        double s = Math.Min(width / 1920d, height / 1080d);
        double k = Math.Clamp(uiScale, 1d, 100d / 90d);
        return new TapStep(1 - 121 * s * k / width, 1 - 121 * s * k / height);
    }

    /// <summary>商店展开时右下角「收起」文字的 OCR 检测区域（供空货架判定复用）。</summary>
    public static (int X, int Y, int W, int H) ShopCollapseLabelRegion(int width, int height) =>
        ((int)(width * .84), (int)(height * .88), (int)(width * .16), (int)(height * .12));

    /// <summary>
    /// 参考 MAA StrongholdProtocol@FacingCancelOcr（720p 下相对目标格中心 [-230, -158, 155, 75]）：
    /// 返回朝向环「点击取消」的局部 OCR 区域。
    /// </summary>
    public static (int X, int Y, int W, int H) FacingCancelRegion(TapStep target, int width, int height)
    {
        double s = height / 720d;
        int cx = (int)Math.Round(target.X * width);
        int cy = (int)Math.Round(target.Y * height);
        int x = Math.Clamp((int)Math.Round(cx - 230 * s), 0, Math.Max(0, width - 1));
        int y = Math.Clamp((int)Math.Round(cy - 158 * s), 0, Math.Max(0, height - 1));
        int w = Math.Clamp((int)Math.Round(155 * s), 1, Math.Max(1, width - x));
        int h = Math.Clamp((int)Math.Round(75 * s), 1, Math.Max(1, height - y));
        return (x, y, w, h);
    }

    public async Task<bool> IsFacingCancelVisibleAsync(byte[] frame, int width, int height, TapStep target)
    {
        var (x, y, w, h) = FacingCancelRegion(target, width, height);
        var lines = await _ocr.RecognizeRegionAsync(frame, x, y, w, h);
        return string.Concat(lines.Select(l => l.Text.Replace(" ", ""))).Contains("取消");
    }

    /// <summary>
    /// 基于单帧轻量实屏回执（朝向环取消提示 + 起终点双格等阶角标 + 可选剩余可放置计数）判定移动是否真实生效。
    /// 绝不盲猜：仅在观测明确证明落位时返回 Confirmed，未移出返回 Unchanged，存在合成或同阶换位等歧义时返回 Ambiguous。
    /// </summary>
    public static MoveReceiptStatus EvaluateMoveReceipt(
        MoveAction move,
        FieldState beforeField,
        IReadOnlyDictionary<FieldCell, int> afterBadges,
        bool facingCancelVisible,
        int? beforeRemainingDeploy = null,
        int? afterRemainingDeploy = null)
    {
        if (move.To.Zone == "board" && facingCancelVisible)
            return MoveReceiptStatus.FacingPending;
        if (move.From == move.To)
            return MoveReceiptStatus.Confirmed;
        var beforeFrom = beforeField.Units.FirstOrDefault(u => u.Cell == move.From);
        if (beforeFrom is null)
            return MoveReceiptStatus.Ambiguous;
        var beforeTo = beforeField.Units.FirstOrDefault(u => u.Cell == move.To);
        bool hasFrom = afterBadges.TryGetValue(move.From, out int afterFromTier);
        bool hasTo = afterBadges.TryGetValue(move.To, out int afterToTier);

        if (beforeTo is null)
        {
            int expectedDeployDelta = (move.From.Zone, move.To.Zone) switch
            {
                ("bench", "board") => -1,
                ("board", "bench") => 1,
                _ => 0
            };
            if (hasFrom && afterFromTier == 0)
            {
                if (hasTo && afterToTier == beforeFrom.Tier)
                    return MoveReceiptStatus.Confirmed;
                if (expectedDeployDelta != 0
                    && beforeRemainingDeploy.HasValue
                    && afterRemainingDeploy.HasValue
                    && afterRemainingDeploy.Value - beforeRemainingDeploy.Value == expectedDeployDelta)
                    return MoveReceiptStatus.Confirmed;
            }
            if (hasFrom && afterFromTier == beforeFrom.Tier && (!hasTo || afterToTier == 0))
                return MoveReceiptStatus.Unchanged;
            return MoveReceiptStatus.Ambiguous;
        }

        if (beforeFrom.Tier != beforeTo.Tier && hasFrom && hasTo)
        {
            if (afterFromTier == beforeTo.Tier && afterToTier == beforeFrom.Tier)
                return MoveReceiptStatus.Confirmed;
            if (afterFromTier == beforeFrom.Tier && afterToTier == beforeTo.Tier)
                return MoveReceiptStatus.Unchanged;
        }
        return MoveReceiptStatus.Ambiguous;
    }

    private static bool Inside(double x, double y) => x is >= 0 and <= 1 && y is >= 0 and <= 1;

    private static bool AllStepsInside(IEnumerable<InputStep> steps) => steps.All(s => s switch
    {
        TapStep t => Inside(t.X, t.Y),
        DragStep d => Inside(d.X1, d.Y1) && Inside(d.X2, d.Y2),
        _ => true
    });

    private (double Dx, double Dy) ProjectCollapsedShift(double col, double row, BoardCamera? camera, bool bossRound, int width, int height)
    {
        if (camera == BoardCamera.Expanded && !bossRound && width * 9 == height * 16)
        {
            var expanded = _expandedCamera.Project(col, row);
            var collapsed = _collapsedCamera.Project(col, row);
            return (collapsed.X - expanded.X, collapsed.Y - expanded.Y);
        }
        return (0, 0);
    }

    private TapStep AdjustExpandedDropTarget(MoveAction move, TapStep target, BoardCamera? camera, bool bossRound, int width, int height)
    {
        // 商店展开时从整备区上场或拖动棋盘干员，按住后镜头都会切到收起视角；松手和选朝向都用切换后的落点。
        if (move.To.Zone == "board")
        {
            var (dx, dy) = ProjectCollapsedShift(move.To.Col + .5, move.To.Row + .5, camera, bossRound, width, height);
            if (dx != 0 || dy != 0)
                return new(target.X + dx, target.Y + dy);
        }
        return target;
    }

    private static void AppendAimSteps(List<InputStep> steps, BoardProjection projection, TapStep at, FieldCell cell,
        string facing, int width, int height)
    {
        // 参考 MAA StrongholdProtocolTaskPlugin::drag_from_bench/set_facing 与 tasks.json BattleUseOper/BattleSwipeOper：
        // 落格后等待 220ms 让朝向环完全展开，再沿投影方向划出 360px@720p（1080p 约 540px）确保越过取消死区，
        // 并按屏幕边界 [0.02, 0.98] 沿射线截断，边缘格也不会越界。
        int dc = facing == "left" ? -1 : facing == "right" ? 1 : 0;
        int dr = facing == "up" ? -1 : facing == "down" ? 1 : 0;
        var start = projection.Project(cell.Col + .5, cell.Row + .5);
        var end = projection.Project(cell.Col + .5 + dc, cell.Row + .5 + dr);
        double dx = (end.X - start.X) * width, dy = (end.Y - start.Y) * height;
        double len = double.Hypot(dx, dy);
        if (len < 1e-6) return;
        double targetPx = 360d * height / 720d;
        double nx = (dx / len) * targetPx / width;
        double ny = (dy / len) * targetPx / height;
        double tMax = 1d;
        if (nx > 1e-9) tMax = Math.Min(tMax, (0.98 - at.X) / nx);
        else if (nx < -1e-9) tMax = Math.Min(tMax, (0.02 - at.X) / nx);
        if (ny > 1e-9) tMax = Math.Min(tMax, (0.98 - at.Y) / ny);
        else if (ny < -1e-9) tMax = Math.Min(tMax, (0.02 - at.Y) / ny);
        tMax = Math.Clamp(tMax, 0d, 1d);
        steps.Add(new WaitStep(220));
        steps.Add(FastAimDrag(at, new(at.X + nx * tMax, at.Y + ny * tMax)));
    }

    /// <summary>
    /// 极速放置模式编译单个 MoveAction：复用单次标定的 FieldOverlayGeometry，跳过逐格重复 OCR 与 FieldReader。
    /// </summary>
    public CompileResult CompileMoveFast(MoveAction move, FieldOverlayGeometry geometry, int width, int height,
        string? operatorName = null)
    {
        if (move.Facing is not null && Direction(move.Facing) is null)
            return Mismatch("朝向无效");
        if (ResolveCellPosition(geometry, move.From, start: true) is not { } startPos ||
            ResolveCellPosition(geometry, move.To, start: false) is not { } rawTarget)
            return Mismatch("起点或目标格坐标不在当前标定几何内");
        var target = AdjustExpandedDropTarget(move, rawTarget, geometry.Camera, geometry.BossRound, width, height);
        List<InputStep> steps = [FastMoveDrag(startPos, target)];
        if (move.To.Zone == "board")
            AppendAimSteps(steps, geometry.Projection, target, move.To, move.Facing ?? "right", width, height);
        if (!AllStepsInside(steps))
            return Mismatch("目标在画面外");
        string name = operatorName ?? move.Expect ?? "干员";
        string text = $"把 {name} 从{Cell(move.From)}拖到{Cell(move.To)}" +
            (move.To.Zone == "board" ? $"，朝{Direction(move.Facing ?? "right")}" : "");
        return new(new(move, text, steps, SettleMs: 150), null, null);
    }

    /// <summary>
    /// 极速执行模式编译商店与棋盘动作：直接复用已确认的 UI 缩放、主题与标定几何，跳过逐动作 ~4s OCR。
    /// </summary>
    public CompileResult CompileActionFast(
        GameAction action,
        ControlFrame frame,
        double uiScale,
        GameShopTheme theme,
        bool shopOpen,
        FieldOverlayGeometry? geometry,
        RectangleF? upgradeButton = null)
    {
        int w = frame.Width, h = frame.Height;
        double s = Math.Min(w / 1920d, h / 1080d);
        double k = Math.Clamp(uiScale, 1d, 100d / 90d);
        TapStep Hud(double right, double y, bool bottom = true) =>
            new(1 - right * s * k / w, bottom ? 1 - y * s * k / h : y * s * k / h);
        List<InputStep> steps = [];
        void EnsureShopOpen()
        {
            if (shopOpen) return;
            steps.Add(ShopToggleStep(w, h, k, frame.Keyboard));
            steps.Add(new WaitStep(320));
        }
        void Button(string key, TapStep point) => steps.Add(frame.Keyboard ? new KeyStep(key) : point);
        CompileResult Finish(string text, int settleMs) => !AllStepsInside(steps)
            ? Mismatch("目标在画面外")
            : new(new(action, text, steps, SettleMs: settleMs), null, null);

        switch (action)
        {
            case MoveAction move:
                if (geometry is null) return Mismatch("未能标定当前棋盘坐标");
                return CompileMoveFast(move, geometry, w, h, move.Expect);
            case RefreshAction:
                EnsureShopOpen();
                Button("D", Hud(120, 352));
                return Finish("刷新商店", 280);
            case FreezeAction freeze:
                EnsureShopOpen();
                Button("S", Hud(320, 352));
                return Finish(freeze.On ? "冻结商店" : "解冻商店", 160);
            case BuyAction buy:
            {
                if (buy.Slot is < 0 or > 5) return Mismatch("卡位超出范围");
                EnsureShopOpen();
                var rect = ShopLayout.Card(buy.Slot, w, h, k, theme);
                var tap = new TapStep((rect.Left + rect.Width / 2) / w, (rect.Top + rect.Height * .64) / h);
                steps.Add(tap);
                steps.Add(new WaitStep(240));
                steps.Add(tap);
                return Finish($"买第 {buy.Slot + 1} 张卡（{buy.Expect ?? "商品"}）", 180);
            }
            case UpgradeAction:
            {
                EnsureShopOpen();
                if (frame.Keyboard)
                {
                    steps.Add(new KeyStep("G"));
                    steps.Add(new WaitStep(240));
                    steps.Add(new KeyStep("G"));
                    return Finish("升级商店", 220);
                }
                TapStep btn;
                if (upgradeButton is { } b)
                {
                    btn = new(b.X + b.Width / 2, b.Y + b.Height / 2);
                }
                else
                {
                    int first = Enumerable.Range(0, 6).FirstOrDefault(i =>
                        frame.State?.Shop.ElementAtOrDefault(i)?.Card.Value is not null, -1);
                    if (first < 0) return Mismatch("读不到升级卡的位置");
                    var firstCard = ShopLayout.Card(first, w, h, k, theme);
                    btn = new((firstCard.Left - 85 * s * k) / w, 1 - 140 * s * k / h);
                }
                steps.Add(btn);
                steps.Add(new WaitStep(240));
                steps.Add(btn);
                return Finish("升级商店", 220);
            }
            case SellAction sell:
            {
                if (geometry is null || ResolveCellPosition(geometry, sell.From, start: true) is not { } origin)
                    return Mismatch("未能标定出售格坐标");
                steps.Add(FastMoveDrag(origin, Hud(120, 105)) with { ReleaseMs = 80 });
                return Finish($"卖出{Cell(sell.From)}的{sell.Expect ?? "干员"}", 180);
            }
            case EquipAction equip:
            {
                if (geometry is null || ResolveBagPosition(geometry, equip.BagSlot) is not { } bagPos
                    || ResolveCellPosition(geometry, equip.Target, start: false) is not { } targetPos)
                    return Mismatch("装备槽位或目标格坐标无效");
                if (shopOpen)
                {
                    steps.Add(ShopToggleStep(w, h, k, frame.Keyboard));
                    steps.Add(new WaitStep(320));
                    var (bdx, bdy) = ProjectCollapsedShift(equip.BagSlot + 1.5, EquipmentBagReader.EquipRow, geometry.Camera, geometry.BossRound, w, h);
                    bagPos = new(bagPos.X + bdx, bagPos.Y + bdy);
                    if (equip.Target.Zone == "board")
                    {
                        var (tdx, tdy) = ProjectCollapsedShift(equip.Target.Col + .5, equip.Target.Row + .5, geometry.Camera, geometry.BossRound, w, h);
                        targetPos = new(targetPos.X + tdx, targetPos.Y + tdy);
                    }
                }
                steps.Add(FastMoveDrag(bagPos, targetPos));
                return Finish($"把 {equip.ExpectItem ?? $"装备槽 {equip.BagSlot + 1}"} 装备到{Cell(equip.Target)}的{equip.ExpectOperator ?? "干员"}", 180);
            }
            default:
                return Mismatch("当前动作不支持极速编译");
        }
    }

    private static CompileResult WrongScreen() => new(null, "screen", "当前画面不能执行这个动作");
    private static CompileResult Mismatch(string why) => new(null, "mismatch", why);

    public CompileResult Compile(GameAction action, ControlFrame now)
    {
        if (action is StartSoloAction or LeaveResultAction) return CompileMenu(action, now);
        if (action is FaceAction) return Mismatch("实机不能原地转身，挪位时用 move --facing 定朝向");
        var v = Read(action, now);
        List<InputStep> steps = [];
        CompileResult Plan(string text) => !AllStepsInside(steps)
            ? Mismatch("目标在画面外") : new(new(action, text, steps, steps.Count == 0 ? 0 : 650), null, null);
        if (Opening(action)) return CompileOpening(action, v, steps, Plan);
        if (action is ReadyAction { On: true } && v.ReadyConfirmation is { } confirm)
            return new(new(action, "确认准备", [confirm], 2200), null, null);
        if (!v.Board || v.Ready == true && action is not ReadyAction) return WrongScreen();
        void Button(string key, TapStep point) => steps.Add(now.Keyboard ? new KeyStep(key) : point);
        void OpenShop()
        {
            if (v.Shop) return;
            steps.Add(ShopToggleStep(v.W, v.H, v.K, now.Keyboard));
            steps.Add(new WaitStep(400));
        }
        bool Source(FieldCell cell, string? expect) => v.Unit(cell) is { } u &&
            (expect is null || u.Operator == expect) && v.Observation?.Cells.GetValueOrDefault(cell) > 0 &&
            v.Position(cell, true) is not null;
        bool CanPlace(MoveAction move)
        {
            if (v.Frame.Field?.Summons?.Any(s => new FieldCell(s.Zone, s.Col, s.Row) == move.To) == true) return false;
            if (move.To.Zone != "board") return true;
            if (move.From.Zone == "bench" && v.Remaining == 0) return false;
            string? mapId = v.Observation?.MapId ?? now.Field?.MapId;
            if (mapId is null || _maps.Find(mapId) is not { } map) return true;
            bool melee = v.Unit(move.From)?.Operator is { } op && _melee.Contains(op);
            bool bossRound = v.Observation?.Geometry?.BossRound ?? false;
            return GarrisonMap.CanDeploy(map.At(new(move.To.Col, move.To.Row), bossRound), melee);
        }
        void Aim(TapStep at, FieldCell cell, string facing) =>
            AppendAimSteps(steps, v.Geometry!.Projection, at, cell, facing, v.W, v.H);
        switch (action)
        {
            case ReadyAction a:
                if (v.Ready is null) return Mismatch("读不到准备状态");
                if (v.UpgradePending && a.On) { steps.Add(v.Hud(120, 155, false)); steps.Add(new WaitStep(400)); }
                if (v.Ready != a.On) Button("C", v.Hud(120, 155, false));
                var ready = Plan(a.On ? "准备就绪" : "取消准备");
                return a.On && ready.Plan != null ? ready with { Plan = ready.Plan with { Continue = true } } : ready;
            case FreezeAction a:
                if (v.Frozen is null) return Mismatch("读不到冻结状态");
                if (v.Frozen != a.On) { OpenShop(); Button("S", v.Hud(320, 352)); }
                return Plan(a.On ? "冻结商店" : "解冻商店");
            case RefreshAction:
                OpenShop(); Button("D", v.Hud(120, 352)); return Plan("刷新商店");
            case UpgradeAction:
                OpenShop();
                var box = v.Economy?.UpgradeButton;
                if (!now.Keyboard && box is null && v.Shop) return Mismatch("读不到升级卡的位置");
                // 待实机：收起时只能从宿主快照估计升级卡在最左商品左侧的位置。
                int first = Enumerable.Range(0, 6).FirstOrDefault(i => StateCard(v, i)?.Card.Value is not null, -1);
                if (!now.Keyboard && box is null && first < 0) return Mismatch("读不到展开后的升级卡位");
                var firstCard = ShopLayout.Card(first, v.W, v.H, v.K, v.Theme);
                Button("G", box is { } b ? new(b.X + b.Width / 2, b.Y + b.Height / 2) :
                    new((firstCard.Left - 85 * v.S * v.K) / v.W, 1 - 140 * v.S * v.K / v.H));
                var confirmUpgrade = steps[^1];
                steps.Add(new WaitStep(400)); steps.Add(confirmUpgrade);
                return Plan("升级商店");
            case BuyAction a:
                if (a.Slot is < 0 or > 5 || Card(v, a.Slot) is not { } name || a.Expect is not null && a.Expect != name)
                    return Mismatch("卡位为空或卡名不符");
                OpenShop();
                var rect = ShopLayout.Card(a.Slot, v.W, v.H, v.K, v.Theme);
                var tap = new TapStep((rect.Left + rect.Width / 2) / v.W, (rect.Top + rect.Height * .64) / v.H);
                steps.Add(tap); steps.Add(new WaitStep(350)); steps.Add(tap);
                return Plan($"买第 {a.Slot + 1} 张卡（{name}）");
            case SellAction a:
                if (!Source(a.From, a.Expect)) return Mismatch("出售格没有目标干员");
                // 挂起的升级卡会吃掉下一次触摸，先点棋盘的空白边缘收起。
                if (v.UpgradePending) { steps.Add(v.Center(440, 660)); steps.Add(new WaitStep(400)); }
                var origin = v.Position(a.From, true)!;
                var sale = v.Hud(120, 105);
                steps.Add(FastMoveDrag(origin, sale) with { ReleaseMs = 80 });
                return Plan($"卖出{Cell(a.From)}的{v.Unit(a.From)!.Operator ?? "干员"}");
            case EquipAction a:
                if (v.Geometry is null || ResolveBagPosition(v.Geometry, a.BagSlot) is not { } bagPos)
                    return Mismatch("装备槽位无效或未能标定棋盘坐标");
                if (v.Unit(a.Target) is not { } targetUnit ||
                    (a.ExpectOperator is not null && targetUnit.Operator != a.ExpectOperator) ||
                    v.Position(a.Target, false) is not { } equipTarget)
                    return Mismatch("目标格没有干员或干员不符");
                if (!v.Shop && v.Frame.Field?.Bag is { } bagSlots)
                {
                    var slotInfo = bagSlots.FirstOrDefault(x => x.Slot == a.BagSlot);
                    if (slotInfo is { Occluded: false, Name: not null } && a.ExpectItem is not null && slotInfo.Name != a.ExpectItem)
                        return Mismatch("装备槽道具与预期不符");
                }
                if (v.UpgradePending) { steps.Add(v.Center(440, 660)); steps.Add(new WaitStep(400)); }
                if (v.Shop)
                {
                    // 收起商店以暴露第 4 行装备袋，并同步换算至收起视角坐标。
                    steps.Add(ShopToggleStep(v.W, v.H, v.K, now.Keyboard));
                    steps.Add(new WaitStep(350));
                    var camera = v.Observation?.Geometry?.Camera;
                    bool boss = v.Observation?.Geometry?.BossRound ?? false;
                    var (bdx, bdy) = ProjectCollapsedShift(a.BagSlot + 1.5, EquipmentBagReader.EquipRow, camera, boss, v.W, v.H);
                    bagPos = new(bagPos.X + bdx, bagPos.Y + bdy);
                    if (a.Target.Zone == "board")
                    {
                        var (tdx, tdy) = ProjectCollapsedShift(a.Target.Col + .5, a.Target.Row + .5, camera, boss, v.W, v.H);
                        equipTarget = new(equipTarget.X + tdx, equipTarget.Y + tdy);
                    }
                }
                steps.Add(FastMoveDrag(bagPos, equipTarget));
                return Plan($"把 {a.ExpectItem ?? $"装备槽 {a.BagSlot + 1}"} 装备到{Cell(a.Target)}的{targetUnit.Operator ?? "干员"}");
            case MoveAction a:
                if (!Source(a.From, a.Expect) || v.Position(a.To, false) is not { } target ||
                    a.Facing is not null && Direction(a.Facing) is null || !CanPlace(a))
                    return Mismatch("起点、目标格或可上场人数不符");
                target = AdjustExpandedDropTarget(a, target, v.Observation?.Geometry?.Camera,
                    v.Observation?.Geometry?.BossRound ?? false, v.W, v.H);
                steps.Add(FastMoveDrag(v.Position(a.From, true)!, target));
                if (a.To.Zone == "board") Aim(target, a.To, a.Facing ?? "right");
                return Plan($"把 {v.Unit(a.From)!.Operator ?? "干员"} 从{Cell(a.From)}拖到{Cell(a.To)}" +
                    (a.To.Zone == "board" ? $"，朝{Direction(a.Facing ?? "right")}" : ""));
            default: throw new ArgumentOutOfRangeException(nameof(action));
        }
    }
}

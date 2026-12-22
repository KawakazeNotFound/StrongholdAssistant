using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using ASPAssistant.Core.Models;
using System.Text.RegularExpressions;

namespace ASPAssistant.Core.Services;

public sealed record EconomyReading(int? Round, int? Money, int? Level, int? UpgradeCost, bool IsRest)
{
    public int? RemainingDeploy { get; init; }
    public int? RefreshCost { get; init; }
    public int? FreeRefreshCount { get; init; }
    public bool? Frozen { get; init; }
    public int? UpgradeProgress { get; init; }
    public bool IsFinalRound { get; init; }
    public RectangleF? UpgradeButton { get; init; }
}

/// <summary>复用商店截图；顶部读回合，右下读资金，LEVEL 标签定位升级面板。</summary>
public sealed class EconomyReader(IOcrEngine ocr, GameShopTheme theme = GameShopTheme.Terminal)
{
    public string RoundRawText { get; private set; } = "";
    private readonly Dictionary<(Rectangle Region, bool Line), (byte[] Pixels, IReadOnlyList<OcrTextResult> Text)> _regions = [];
    private OcrTextResult? _levelLabel;
    private readonly ScanRegionPixels _labelPixels = new();
    private Rectangle _labelBounds;
    private IReadOnlyList<OcrTextResult> _panelText = [];
    private Rectangle? _upgradeLabelRegion;
    private (int Width, int Height, double Scale) _layout;
    // 「回合」标签的右边界：取本布局下见过的最大值。换回合的动画里标签框偶尔量窄几个像素，
    // 数字框跟着左移会把「合」字最右一竖读成 1，第 2 回合读成 12（v1.0.4 玩家诊断包）
    private int? _roundDigitsX;

    public Task<EconomyReading> ReadAsync(byte[] png, int width, int height, double? uiScale = null)
        => ReadCoreAsync(png, width, height, uiScale, true, null);

    // 手动认人只消费回合和阶段；等级与升级价格仍由正常经济扫描读取。
    public Task<EconomyReading> ReadFieldAsync(byte[] png, int width, int height, bool mainScreen)
        => ReadCoreAsync(png, width, height, null, false, mainScreen);

    private async Task<EconomyReading> ReadCoreAsync(byte[] png, int width, int height, double? uiScale, bool readUpgrade, bool? mainScreen)
    {
        using var stream = new MemoryStream(png);
        using var bitmap = new Bitmap(stream);
        return await ReadAsync(png, bitmap, uiScale, readUpgrade, mainScreen);
    }

    internal async Task<EconomyReading> ReadAsync(byte[] png, Bitmap bitmap, double? uiScale, bool readUpgrade, bool? mainScreen)
    {
        int width = bitmap.Width, height = bitmap.Height;
        double scale = Math.Min(width / 1920.0, height / 1080.0) * (uiScale ?? GameUiScale.Shop(bitmap));
        var layout = (width, height, Math.Round(scale, 2));
        if (_layout != layout)
        {
            _regions.Clear();
            _levelLabel = null;
            _labelBounds = Rectangle.Empty;
            _upgradeLabelRegion = null;
            _roundDigitsX = null;
            _layout = layout;
        }
        Task<IReadOnlyList<OcrTextResult>> Read(int x, int y, int w, int h, bool line = false)
            => ReadRegionAsync(bitmap, png, new(x, y, w, h), line);
        // 阶段标牌的动画会改变 OCR 包围框；休整主画面已知时先只扫左侧回合号区（避开右侧动效徽标），未读到再回退全框。
        IReadOnlyList<OcrTextResult> top = [];
        string heading = "", roundText = "";
        int? round = null;
        async Task ParseTopAsync(int cropWidth)
        {
            top = await Read((int)(width * .32), 0, cropWidth, (int)(height * .09));
            heading = string.Join("", top.OrderBy(t => t.Box.X).Select(t => t.Text));
            var roundLabel = top.FirstOrDefault(t => t.Text.Trim() == "回合");
            var combinedRound = top.Select(t => Regex.Match(t.Text, @"^回合\s*([\d?？﹖\s]+)$")).FirstOrDefault(m => m.Success);
            roundText = combinedRound?.Groups[1].Value ?? "";
            if (roundLabel is not null)
            {
                int candidateX = roundLabel.Box.X + roundLabel.Box.W + 5;
                // 换回合动画里标签框偶发量窄数像素，允许沿用略偏右的旧值，但不得偏离当前标签超过 12*scale 像素。
                if (_roundDigitsX is int prev && prev >= candidateX && prev - candidateX <= (int)(12 * scale))
                    candidateX = prev;
                _roundDigitsX = candidateX;
                var digits = await Read(candidateX, roundLabel.Box.Y, (int)(52 * scale), roundLabel.Box.H, true);
                roundText = string.Join("", digits.Select(t => t.Text));
            }
            if (roundText.Length == 0 && SmallHudText.NeedsEnlargement(width, height))
            {
                var small = await SmallHudText.ReadRoundAsync(ocr, bitmap);
                roundText = small.Digits;
                heading += small.Phase;
            }
            round = Number(roundText);
            if (round is < 1 or > 20) round = null;
        }
        bool skipWideRetry = false;
        if (mainScreen == true)
        {
            await ParseTopAsync((int)(width * .12));
            skipWideRetry = round is null && ShouldSkipWideTopRetry(heading, roundText, top.Count > 0);
        }
        if (round is null && !skipWideRetry)
            await ParseTopAsync((int)(width * .25));
        RoundRawText = string.Join(" | ", top.Select(t => t.Text)) + $"; digits={roundText}";
        // 动画标牌会让顶部文字漏检；只用本帧就绪控件补证，不沿用上一帧阶段。
        bool isRest = heading.Contains("休息") || heading.Contains("休整")
            || (mainScreen ?? await new BoardSurfaceReader(ocr).IsMainScreenAsync(png, width, height));
        bool isFinalRound = isRest && Regex.IsMatch(roundText.Trim(), @"^[?？﹖](\s*[?？﹖])?$");
        if (!readUpgrade) return new(round, null, null, null, isRest) { IsFinalRound = isFinalRound };
        var moneyBox = new Rectangle((int)(width - 130 * scale), (int)(height - 273 * scale),
            (int)(65 * scale), (int)(38 * scale));
        // 可露希尔的收店背景会透过资金牌。以金色边框定位，只给识别器数字笔画。
        int? money = theme == GameShopTheme.Closure
            ? await ReadClosureMoneyAsync(ocr, bitmap)
            : Number(string.Concat((await Read(moneyBox.X, moneyBox.Y, moneyBox.Width, moneyBox.Height, true)).Select(t => t.Text)));
        if (theme != GameShopTheme.Closure && money is null && isRest)
        {
            // 720p / 移动端缩放下资金左位数字可能被主框裁掉或贴着棱形图标；仅在失败时放宽窄距重读一次并按资金锚点筛选。
            var fallback = await Read(width - (int)(150 * scale), height - (int)(278 * scale),
                (int)(88 * scale), (int)(44 * scale), false);
            money = PickMoneyFallback(fallback, moneyBox, scale);
        }
        // 卡面动画也在底部大框里。已有定位时只核对标签和按钮，等级、价格仍各读本帧。
        if (_labelBounds.IsEmpty || !_labelPixels.Unchanged(bitmap, _labelBounds))
        {
            static OcrTextResult? FindLevelLabel(IReadOnlyList<OcrTextResult> texts) =>
                texts.FirstOrDefault(t => t.Text.Contains("LEVEL", StringComparison.OrdinalIgnoreCase) || t.Text == "LEUEL")
                ?? texts.FirstOrDefault(t => t.Text is "升级" or "已满级");

            IReadOnlyList<OcrTextResult>? panelScan = null;
            OcrTextResult? foundLabel = null;
            if (_levelLabel is { } prevAnchor)
            {
                // 按钮发光会使像素校验失效；优先只重扫上一帧锚点附近窄列，找不到再回退整条底部。
                int prevCenterX = prevAnchor.Box.X + prevAnchor.Box.W / 2;
                int narrowX = Math.Max(0, prevCenterX - (int)(105 * scale));
                var narrow = await Read(narrowX, (int)(height * .72), (int)(210 * scale), (int)(height * .28));
                if (FindLevelLabel(narrow) is { } narrowLabel)
                {
                    panelScan = narrow;
                    foundLabel = narrowLabel;
                }
            }
            if (panelScan is null)
            {
                panelScan = await Read(0, (int)(height * .72), (int)(width * .85), (int)(height * .28));
                foundLabel = FindLevelLabel(panelScan);
            }
            _panelText = panelScan;
            _levelLabel = foundLabel;
            _labelBounds = Rectangle.Empty;
            if (_levelLabel is { } anchor)
            {
                int centerX = anchor.Box.X + anchor.Box.W / 2;
                _labelBounds = Rectangle.Intersect(new(0, 0, width, height),
                    Rectangle.FromLTRB(centerX - (int)(70 * scale), anchor.Box.Y,
                        centerX + (int)(70 * scale), height));
                _labelPixels.Unchanged(bitmap, _labelBounds);
            }
        }
        var panel = _panelText;
        var label = _levelLabel;
        bool? frozen = null;
        int? refreshCost = null, freeRefreshCount = null, progress = null, remaining = null;
        if (isRest)
        {
            var controls = await Read((int)(width - 475 * scale), (int)(height - 525 * scale),
                (int)(475 * scale), (int)(235 * scale));
            var labels = controls.Select(t => t.Text.Replace(" ", "")).ToArray();
            var deploy = Regex.Match(string.Concat(labels), @"剩余可放置角色[：:]?(\d+)");
            if (deploy.Success) remaining = Number(deploy.Groups[1].Value);
            if (remaining is < 0 or > 12) remaining = null;
            if (remaining is null)
            {
                var deployLabel = controls.FirstOrDefault(t =>
                {
                    string compact = t.Text.Replace(" ", "");
                    return compact.Contains("剩余可放置角色", StringComparison.Ordinal)
                        || compact.Contains("可放置角色", StringComparison.Ordinal);
                });
                if (deployLabel is not null)
                {
                    int dx = Math.Clamp(deployLabel.Box.X + deployLabel.Box.W, 0, width);
                    int dy = Math.Clamp(deployLabel.Box.Y - (int)(4 * scale), 0, height);
                    int dw = Math.Clamp((int)(56 * scale), 0, width - dx);
                    int dh = Math.Clamp(deployLabel.Box.H + (int)(8 * scale), 0, height - dy);
                    if (dw > 0 && dh > 0)
                    {
                        var digits = await Read(dx, dy, dw, dh, true);
                        remaining = Number(string.Concat(digits.Select(t => t.Text)));
                        if (remaining is < 0 or > 12) remaining = null;
                    }
                }
            }
            frozen = labels.Any(t => t.Contains("解冻")) ? true : labels.Any(t => t.Contains("冻结")) ? false : null;
            int freeIndex = -1;
            Match freeMatch = Match.Empty;
            for (int i = 0; i < labels.Length; i++)
            {
                var m = Regex.Match(labels[i], @"^(?:免费|FREE)(?:[×xX*]?([1-9]\d*))?$", RegexOptions.IgnoreCase);
                if (m.Success) { freeIndex = i; freeMatch = m; break; }
            }
            if (freeIndex >= 0)
            {
                refreshCost = 0;
                if (freeMatch.Groups[1].Success && int.TryParse(freeMatch.Groups[1].Value, out int n) && n > 0)
                    freeRefreshCount = n;
                else
                {
                    var freeBox = controls[freeIndex].Box;
                    int? adjacentCount = null;
                    for (int i = 0; i < labels.Length; i++)
                    {
                        if (i == freeIndex) continue;
                        var countMatch = Regex.Match(labels[i], @"^[×xX*]?([1-9]\d*)$");
                        if (!countMatch.Success || !int.TryParse(countMatch.Groups[1].Value, out int adj) || adj <= 0)
                            continue;
                        var box = controls[i].Box;
                        bool sameRow = Math.Abs((box.Y + box.H / 2) - (freeBox.Y + freeBox.H / 2)) <= Math.Max(freeBox.H, box.H);
                        bool toRight = box.X >= freeBox.X + freeBox.W - (int)(8 * scale)
                            && box.X - (freeBox.X + freeBox.W) <= (int)(80 * scale);
                        if (sameRow && toRight) { adjacentCount = adj; break; }
                    }
                    freeRefreshCount = adjacentCount ?? 1;
                }
            }
            else if (controls.FirstOrDefault(t => t.Text.Replace(" ", "") == "刷新") is { } refresh)
            {
                // 刷新键正上方的独立费用牌，避开右上方的剩余人数。
                var digits = await Read(refresh.Box.X - (int)(12 * scale), refresh.Box.Y - (int)(32 * scale),
                    (int)(24 * scale), (int)(27 * scale), true);
                refreshCost = Number(string.Concat(digits.Select(t => t.Text)));
                if (refreshCost is > 0) freeRefreshCount = 0;
            }
        }
        int? level = null, cost = null;
        RectangleF? button = null;
        if (label is not null)
        {
            int center = label.Box.X + label.Box.W / 2;
            var fraction = panel.Where(t => Math.Abs(t.Box.X + t.Box.W / 2 - center) < 65 * scale)
                .Select(t => Regex.Match(t.Text.Replace(" ", ""), @"^(\d+)/(\d+)$")).FirstOrDefault(m => m.Success);
            if (fraction != null) progress = Number(fraction.Groups[1].Value);
            // 三主题均为 150px 宽面板；可露希尔上缘比另两款低 12px。
            int buttonTop = theme == GameShopTheme.Closure ? 817 : 805;
            button = new RectangleF((float)((center - 75 * scale) / width),
                (float)((height - (1080 - buttonTop) * scale) / height),
                (float)(150 * scale / width), (float)((1070 - buttonTop) * scale / height));
            var maxLabel = panel.FirstOrDefault(t => t.Text == "已满级" && Math.Abs(t.Box.X + t.Box.W / 2 - center) < 60 * scale);
            var upgradeLabel = maxLabel ?? panel.FirstOrDefault(t => t.Text == "升级" && Math.Abs(t.Box.X + t.Box.W / 2 - center) < 60 * scale);
            if (upgradeLabel is not null)
                _upgradeLabelRegion = new(center - (int)(55 * scale), upgradeLabel.Box.Y - 4, (int)(110 * scale), upgradeLabel.Box.H + 8);
            if (maxLabel is not null || (_upgradeLabelRegion is { } max &&
                (await Read(max.X, max.Y, max.Width, max.Height)).Any(t => t.Text.Contains("已满级"))))
                return new(round, money, 6, null, isRest) { IsFinalRound = isFinalRound, UpgradeButton = button,
                    Frozen = frozen, RefreshCost = refreshCost, FreeRefreshCount = freeRefreshCount, UpgradeProgress = progress, RemainingDeploy = remaining };
            bool closure = theme == GameShopTheme.Closure;
            // 可露希尔未检出 LEVEL 时，从底部定位完整等级字形，并避开两侧箭头。
            bool bottomLabel = label.Text is "升级" or "已满级";
            bool closureUpgrade = closure && bottomLabel;
            int levelWidth = closureUpgrade ? 48 : closure ? 74 : 96;
            var levelText = await Read(center - (int)(levelWidth / 2 * scale),
                (bottomLabel ? (int)(height - (closure ? 199 : 183) * scale) : label.Box.Y + label.Box.H + (closure ? 5 : 0)), (int)(levelWidth * scale), (int)((closure ? 48 : 58) * scale), true);
            string text = string.Join("", levelText.Select(t => t.Text)).Trim().ToUpperInvariant();
            level = ParseRomanLevel(text);
            if (level is null && !closure)
            {
                int levelTop = bottomLabel ? (int)(height - 178 * scale) : label.Box.Y + label.Box.H + (int)(2 * scale);
                var tightLevel = await Read(center - (int)(32 * scale), levelTop, (int)(64 * scale), (int)(52 * scale), true);
                string tightText = string.Join("", tightLevel.Select(t => t.Text)).Trim().ToUpperInvariant();
                level = ParseRomanLevel(tightText);
            }
            var price = await Read(center - (int)(26 * scale),
                (int)(height - 273 * scale), (int)(52 * scale), (int)(38 * scale), true);
            cost = level == 6 ? null : Number(string.Join("", price.Select(t => t.Text)));
        }
        if (theme == GameShopTheme.Closure && isRest && ClosureUpgradeCard.Locate(bitmap) is { } card)
        {
            // 确认升级时卡上预览的是下一级；按钮文字来自同一帧。
            var caption = card.Caption;
            var words = string.Concat((await Read(caption.X, caption.Y, caption.Width, caption.Height, true))
                .Select(t => t.Text)).Replace(" ", "");
            level = words.Contains("确认") ? card.Level - 1 : words.Contains("升级") || card.Level == 1 ? card.Level : level;
            if (level < 1) level = null;
            cost = level == 6 ? null : await ShopBadge.ReadAsync(ocr, bitmap, card.PriceArea, money: false) ?? cost;
            button ??= new RectangleF((float)((card.Center - 75 * card.Scale) / width),
                (float)((height - 263 * card.Scale) / height), (float)(150 * card.Scale / width), (float)(253 * card.Scale / height));
        }
        return new(round, money, level, cost, isRest) { IsFinalRound = isFinalRound, UpgradeButton = button,
                    Frozen = frozen, RefreshCost = refreshCost, FreeRefreshCount = freeRefreshCount, UpgradeProgress = progress, RemainingDeploy = remaining };
    }

    public static async Task<int?> ReadClosureMoneyAsync(IOcrEngine ocr, Bitmap bitmap)
    {
        int width = bitmap.Width, height = bitmap.Height;
        double s = Math.Min(width / 1920d, height / 1080d);
        var area = new Rectangle(width - (int)(235 * s), height - (int)(330 * s), (int)(216 * s), (int)(109 * s));
        return await ShopBadge.ReadAsync(ocr, bitmap, area, money: true);
    }

    private async Task<IReadOnlyList<OcrTextResult>> ReadRegionAsync(Bitmap bitmap, byte[] png, Rectangle region, bool line)
    {
        region = Rectangle.Intersect(region, new(0, 0, bitmap.Width, bitmap.Height));
        using var crop = bitmap.Clone(region, PixelFormat.Format32bppArgb);
        var bits = crop.LockBits(new(0, 0, crop.Width, crop.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        var pixels = new byte[bits.Stride * bits.Height];
        Marshal.Copy(bits.Scan0, pixels, 0, pixels.Length);
        crop.UnlockBits(bits);
        var key = (region, line);
        if (_regions.TryGetValue(key, out var cached) && SameTextPixels(pixels, cached.Pixels, crop.Width, crop.Height)) return cached.Text;
        var text = line
            ? await ocr.RecognizeLineAsync(png, region.X, region.Y, region.Width, region.Height)
            : await ocr.RecognizeRegionAsync(png, region.X, region.Y, region.Width, region.Height);
        _regions[key] = (pixels, text);
        return text;
    }

    private static bool SameTextPixels(byte[] current, byte[] previous, int width, int height)
    {
        if (current.AsSpan().SequenceEqual(previous)) return true;
        // 局部小块比较亮度，容忍录屏压缩和底色微动；单个数字变化不能被整片平均值稀释。
        for (int y = 0; y < height; y += 8)
        for (int x = 0; x < width; x += 8)
        {
            int difference = 0, count = 0;
            for (int row = y; row < Math.Min(y + 8, height); row++)
            for (int col = x; col < Math.Min(x + 8, width); col++)
            {
                int i = (row * width + col) * 4;
                int a = (current[i] * 114 + current[i + 1] * 587 + current[i + 2] * 299) / 1000;
                int b = (previous[i] * 114 + previous[i + 1] * 587 + previous[i + 2] * 299) / 1000;
                difference += Math.Abs(a - b);
                count++;
            }
            if (difference > count * 10) return false;
        }
        return true;
    }

    private static int? ParseRomanLevel(string text) => text switch
    {
        "I" or "Ⅰ" or "1" => 1,
        "II" or "Ⅱ" => 2,
        "III" or "Ⅲ" => 3,
        "IV" or "Ⅳ" => 4,
        "V" or "Ⅴ" => 5,
        "VI" or "Ⅵ" => 6,
        _ => null,
    };

    private static bool ShouldSkipWideTopRetry(string heading, string roundText, bool hasTopText)
    {
        string compactHeading = string.Concat(heading.Where(c => !char.IsWhiteSpace(c)));
        if (compactHeading.Contains("作战", StringComparison.Ordinal)
            || compactHeading.Contains("战斗", StringComparison.Ordinal))
            return true;
        string compactRound = NormalizeCircledDigits(roundText.Trim());
        if (Regex.IsMatch(compactRound, @"^\d+$") && Number(compactRound) is null or < 1 or > 20)
            return true;
        if (!hasTopText || compactHeading.Length == 0)
            return false;
        bool hasRoundOrRestCue = compactHeading.Contains('回')
            || compactHeading.Contains('合')
            || compactHeading.Contains('休')
            || compactHeading.Contains('息')
            || compactHeading.Contains('整')
            || compactHeading.Contains('?')
            || compactHeading.Contains('？')
            || compactHeading.Contains('﹖')
            || compactHeading.Any(char.IsDigit);
        return !hasRoundOrRestCue;
    }

    private static int? PickMoneyFallback(IReadOnlyList<OcrTextResult> results, Rectangle moneyBox, double scale)
    {
        double anchorX = moneyBox.X + moneyBox.Width / 2.0;
        double anchorY = moneyBox.Y + moneyBox.Height / 2.0;
        double minCenterX = moneyBox.Left - 24 * scale;
        double maxCenterX = moneyBox.Right + 8 * scale;
        double minCenterY = moneyBox.Top - 8 * scale;
        double maxCenterY = moneyBox.Bottom + 8 * scale;

        int? bestValue = null;
        double bestDistanceSq = double.MaxValue;
        foreach (var item in results)
        {
            if (item.Box.W <= 0 || item.Box.H <= 0) continue;
            double cx = item.Box.X + item.Box.W / 2.0;
            double cy = item.Box.Y + item.Box.H / 2.0;
            if (cx < minCenterX || cx > maxCenterX || cy < minCenterY || cy > maxCenterY)
                continue;

            string normalized = NormalizeCircledDigits(item.Text.Trim());
            var match = Regex.Match(normalized, @"^[^\p{L}\d]{0,2}(\d{1,3})[^\p{L}\d]{0,2}$");
            if (!match.Success || !int.TryParse(match.Groups[1].Value, out int parsed))
                continue;

            double dx = cx - anchorX;
            double dy = cy - anchorY;
            double distanceSq = dx * dx + dy * dy;
            if (distanceSq < bestDistanceSq)
            {
                bestDistanceSq = distanceSq;
                bestValue = parsed;
            }
        }
        return bestValue;
    }

    internal static int? Number(string text)
    {
        var normalized = NormalizeCircledDigits(text.Trim());
        return Regex.IsMatch(normalized, @"^\d{1,3}$") && int.TryParse(normalized, out int value) ? value : null;
    }

    private static string NormalizeCircledDigits(string text)
    {
        if (text.Length == 0) return text;
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c == '\u24EA') sb.Append('0');
            else if (c is >= '\u2460' and <= '\u2468') sb.Append((char)('1' + (c - '\u2460')));
            else if (c is >= '\u2469' and <= '\u2473') sb.Append(10 + (c - '\u2469'));
            else sb.Append(c);
        }
        return sb.ToString();
    }
}

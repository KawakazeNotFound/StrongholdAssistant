// 2026-11-12：高画面商店按宽度缩放并锚定底部；忽略单字名称旁被识别为 △ 的职业图标。
// 2026-11-11：从卡片间距测量 UI 缩放，以右下角为基准换算名称栏。
// Modified for ASP Assistant Regulation on 2026-11-09; see NOTICE.
using System.Drawing;
// 2026-11-12：输出商店识别失败步骤及测得缩放，供宿主保存诊断。
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using ASPAssistant.Core.Models;

namespace ASPAssistant.Core.Services;

/// <summary>
/// Reads the shop's bottom name strip, independently of card colour and slot count.
/// Uses the selected game's name band and colour preprocessing.
/// Gold light on an operator is not evidence of an elite upgrade.
/// </summary>
public sealed class ShopReader(IOcrEngine engine, IReadOnlyList<string> catalogNames)
{
    // 2026-11-15：可见商店连续两次名称读空才报告失败。
    private int _emptyReadings;
    private byte[]? _lastNameInput;
    private IReadOnlyList<OcrTextResult> _lastNameTexts = [];
    private byte[]? _lastFastInput;
    private (int Width, int Height) _lastFastSize;
    private double _lastFastScale;
    private ShopItem[] _lastFastItems = [];
    private double? _confirmedUiScale;
    private (int Width, int Height) _confirmedSize;
    internal void InvalidateNames()
    {
        _lastNameInput = null;
        _lastFastInput = null;
    }
    private double? TryGetConfirmedUiScale(int width, int height)
        => _confirmedSize == (width, height) ? _confirmedUiScale : null;
    public void SeedConfirmedUiScale(double uiScale, int width, int height)
    {
        if (uiScale is >= 1d and <= 100d / 90d && width > 0 && height > 0)
        {
            _confirmedUiScale = uiScale;
            _confirmedSize = (width, height);
        }
    }
    public bool ReadPrices { get; set; }
    public int[] EmptySlots { get; private set; } = [];
    internal bool NeedsEmptyConfirmation => _emptyReadings == 1;
    private readonly string[] _names = catalogNames.OrderByDescending(n => n.Length).ToArray();
    private readonly (string Name, string Normalized)[] _normalizedNames = catalogNames
        .OrderByDescending(n => n.Length)
        .Select(n => (n, CardNameMatcher.Normalize(n)))
        .Where(p => p.Item2.Length > 0)
        .ToArray();
    private readonly CardNameMatcher _matcher = new(catalogNames);
    private volatile GameShopTheme _theme = GameShopTheme.Terminal;
    public GameShopTheme Theme { get => _theme; set => _theme = value; }
    public bool HasVisibleCards { get; private set; }
    public string? Failure { get; private set; }
    public double? UiScale { get; private set; }
    public bool ReadUntracked { get; set; }
    public IReadOnlyList<ShopItem> AllItems { get; private set; } = [];

    internal void ClearFrame()
    {
        HasVisibleCards = false;
        Failure = null;
        UiScale = null;
        AllItems = [];
        EmptySlots = [];
    }

    public async Task<IReadOnlyList<ShopItem>> ReadAsync(
        byte[] screenshot, int width, int height, IReadOnlyList<string> trackedNames, Bitmap? bitmap = null)
    {
        ClearFrame();
        if (trackedNames.Count == 0 && !ReadUntracked)
        {
            _emptyReadings = 0;
            return [];
        }
        var theme = Theme;

        using var stream = bitmap is null ? new MemoryStream(screenshot) : null;
        using var decoded = stream is null ? null : new Bitmap(stream);
        var source = bitmap ?? decoded!;
        // 居中的 16:9 录屏黑边不属于游戏视口；实际宽屏商店则锚定视口右下角。
        int contentWidth = (int)Math.Round(height * 16.0 / 9);
        int padding = (width - contentWidth) / 2;
        if (padding > 0 && Enumerable.Range(0, 20).All(n =>
            source.GetPixel(padding / 2, n * height / 20).ToArgb() == Color.Black.ToArgb()
            && source.GetPixel(width - 1 - padding / 2, n * height / 20).ToArgb() == Color.Black.ToArgb()))
        {
            using var cropped = source.Clone(new Rectangle(padding, 0, contentWidth, height), PixelFormat.Format32bppArgb);
            using var croppedBytes = new MemoryStream();
            cropped.Save(croppedBytes, ImageFormat.Bmp);
            var croppedItems = await ReadAsync(croppedBytes.ToArray(), contentWidth, height, trackedNames);
            foreach (var item in AllItems.Concat(croppedItems).Distinct())
            {
                var ocr = item.OcrRegion;
                item.OcrRegion = ((padding + ocr.X * contentWidth) / width, ocr.Y, ocr.Width * contentWidth / width, ocr.Height);
                var card = item.CardRegion;
                item.CardRegion = ((padding + card.X * contentWidth) / width, card.Y, card.Width * contentWidth / width, card.Height);
            }
            return croppedItems;
        }
        // Small captures lose thin strokes in the frozen white labels. Normalize
        // their working height before cropping; output coordinates remain ratios.
        using var enlarged = height < 1080 ? new Bitmap((int)Math.Round(width * 1080.0 / height), 1080) : null;
        if (enlarged != null)
        {
            using var graphics = Graphics.FromImage(enlarged);
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.SetClip(new Rectangle(0, enlarged.Height / 2, enlarged.Width, enlarged.Height - enlarged.Height / 2));
            graphics.DrawImage(source, new Rectangle(0, 0, enlarged.Width, enlarged.Height), new Rectangle(0, 0, source.Width, source.Height), GraphicsUnit.Pixel);
            width = enlarged.Width;
            height = enlarged.Height;
        }
        var workingImage = enlarged ?? source;
        double measuredK = GameUiScale.Shop(workingImage);
        double scale = Math.Min(width / 1920.0, height / 1080.0);
        double? prevK = TryGetConfirmedUiScale(width, height);
        double k = ShopLayout.ResolveUiScale(workingImage, measuredK, theme, prevK, out bool hasCards);
        if (hasCards)
        {
            if (Math.Abs(k - measuredK) > 1e-3)
                AppLogger.Info("Shop", $"UI 缩放修正: 测得={measuredK:F3} -> 实测卡边={k:F3}");
            _confirmedUiScale = k;
            _confirmedSize = (width, height);
        }
        UiScale = k;
        HasVisibleCards = hasCards;
        int ShopY(double y) => (int)Math.Round(height - (1080 - y) * scale * k);
        int ShopX(double offset) => (int)Math.Round(width - (960 - offset) * scale * k);
        int Size(double size) => (int)Math.Round(size * scale * k);
        // Isolate and enlarge small, dim text. Including the snowflakes below this
        // strip makes the detector merge or lose frozen card names.
        int top = ShopY(theme == GameShopTheme.Terminal ? 1014 : 990);
        int stripHeight = Size(theme == GameShopTheme.Terminal ? 34 : 50);
        int canvasTop = height * 3 / 4;
        int nameTop = ShopY(theme == GameShopTheme.Terminal ? 1018 : 1006);
        int nameHeight = Size(theme == GameShopTheme.Terminal ? 26 : 30);
        // 卡片向右对齐。灰色升级栏上方是亮面板，下方是深灰按钮，这一栏及左侧都没有卡名。
        bool UpgradePanel(int slot)
        {
            int x = ShopX(slot * 220 - 500);
            if (x < 0 || x >= width) return false;
            bool Gray(int y, int low, int high)
            {
                int py = ShopY(y);
                if (py < 0 || py >= height) return false;
                var c = workingImage.GetPixel(x, py);
                return c.R >= low && c.R <= high && Math.Abs(c.R - c.G) <= 5 && Math.Abs(c.B - c.G) <= 5;
            }
            return Gray(880, 175, 250) && Gray(950, 175, 250) && Gray(980, 60, 100) && Gray(1025, 92, 122);
        }
        // 售出槽的名字带接近纯黑。只有整片采样都很暗时才省略单行识别。
        bool IsSlotNameDark(int left)
        {
            int inset = Size(32);
            for (int y = Math.Max(0, nameTop); y < Math.Min(height, nameTop + nameHeight); y += Math.Max(1, Size(4)))
            for (int x = Math.Max(0, left + inset); x < Math.Min(width, left + inset + Size(140)); x += Math.Max(1, Size(4)))
            {
                var c = workingImage.GetPixel(x, y);
                if (Math.Max(c.R, Math.Max(c.G, c.B)) > 48) return false;
            }
            return true;
        }
        List<ShopItem> items = [];
        IReadOnlyList<OcrTextResult> texts = [];
        bool fastMatched = false;
        if (theme == GameShopTheme.Terminal && HasVisibleCards && enlarged is null)
        {
            int inset = Size(32);
            int controlLeft = Math.Clamp(ShopX(762), 0, width);
            int controlTop = Math.Clamp(ShopY(1000), 0, height);
            int controlW = Math.Clamp(Size(136), 0, width - controlLeft);
            int controlH = Math.Clamp(Size(54), 0, height - controlTop);
            int nameX = Math.Clamp(ShopX(-600) + inset, 0, width);
            int nameRight = Math.Clamp(ShopX(5 * 220 - 600) + inset + Size(180), nameX, width);
            int nameY = Math.Clamp(nameTop, 0, height);
            int nameBottom = Math.Clamp(nameTop + nameHeight, nameY, height);
            var controlRect = new Rectangle(controlLeft, controlTop, controlW, controlH);
            var nameRect = new Rectangle(nameX, nameY, nameRight - nameX, nameBottom - nameY);
            if (controlW > 0 && controlH > 0 && nameRect.Width > 0 && nameRect.Height > 0)
            {
                var fastSignature = CaptureFastSignature(workingImage, nameRect, controlRect);
                if (_lastFastItems.Length > 0 && _lastFastSize == (width, height)
                    && Math.Abs(_lastFastScale - k) < 1e-6 && fastSignature.AsSpan().SequenceEqual(_lastFastInput))
                {
                    items = _lastFastItems.Select(i => new ShopItem { Name = i.Name, OcrRegion = i.OcrRegion }).ToList();
                    fastMatched = true;
                }
                else
                {
                    var controlLines = await engine.RecognizeLineAsync(screenshot, controlLeft, controlTop, controlW, controlH);
                    if (controlLines.Any(t => t.Text.Contains("收起", StringComparison.Ordinal)))
                    {
                        var fastItems = new List<ShopItem>();
                        bool fastIncomplete = false;
                        for (int slot = 5; slot >= 0; slot--)
                        {
                            if (UpgradePanel(slot)) break;
                            int left = ShopX(slot * 220 - 600);
                            if (IsSlotNameDark(left)) continue;
                            int boxX = Math.Clamp(left + inset, 0, width);
                            int boxY = Math.Clamp(nameTop, 0, height);
                            int boxW = Math.Clamp(Size(180), 0, width - boxX);
                            int boxH = Math.Clamp(nameHeight, 0, height - boxY);
                            if (boxW == 0 || boxH == 0)
                            {
                                if (ShopLayout.HasCard(workingImage, k, theme, slot)) { fastIncomplete = true; break; }
                                continue;
                            }
                            var lineResults = await engine.RecognizeLineAsync(screenshot, boxX, boxY, boxW, boxH);
                            string? matched = _matcher.MatchSingleSlot(string.Concat(lineResults.Select(t => t.Text)));
                            if (matched is null)
                            {
                                using var enhancedCrop = RenderTerminalEnhancedCrop(workingImage, boxX, boxY, boxW, boxH);
                                using var enhancedBytes = new MemoryStream();
                                enhancedCrop.Save(enhancedBytes, ImageFormat.Bmp);
                                var enhancedResults = await engine.RecognizeLineAsync(
                                    enhancedBytes.ToArray(), 0, 0, enhancedCrop.Width, enhancedCrop.Height);
                                matched = _matcher.MatchSingleSlot(string.Concat(enhancedResults.Select(t => t.Text)));
                            }
                            if (matched is not null)
                            {
                                fastItems.Add(new ShopItem
                                {
                                    Name = matched,
                                    OcrRegion = ((double)boxX / width, (double)boxY / height, (double)boxW / width, (double)boxH / height),
                                });
                            }
                            else if (ShopLayout.HasCard(workingImage, k, theme, slot))
                            {
                                fastIncomplete = true;
                                break;
                            }
                        }
                        if (!fastIncomplete && fastItems.Count > 0)
                        {
                            items = fastItems.OrderBy(i => i.OcrRegion.X).ToList();
                            _lastFastInput = fastSignature;
                            _lastFastSize = (width, height);
                            _lastFastScale = k;
                            _lastFastItems = items.Select(i => new ShopItem { Name = i.Name, OcrRegion = i.OcrRegion }).ToArray();
                            fastMatched = true;
                        }
                        else
                        {
                            _lastFastInput = null;
                        }
                    }
                    else
                    {
                        _lastFastInput = null;
                    }
                }
            }
        }
        if (!fastMatched)
        {
        // Keep vertical padding: a very wide, 50px-high input makes PaddleOCR's
        // detector resize away the frozen text strokes.
        using var strip = new Bitmap(width * 2, (height - canvasTop) * 2, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(strip))
        {
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.Clear(Color.Black);
            graphics.DrawImage(workingImage, new Rectangle(0, (top - canvasTop) * 2, strip.Width, stripHeight * 2),
                0, top, width, stripHeight, GraphicsUnit.Pixel);
        }

        if (theme != GameShopTheme.Closure)
        using (var originalStrip = (Bitmap)strip.Clone())
        using (var graphics = Graphics.FromImage(strip))
        {
            // Terminal/Ursus white names become dim under the blue freezing overlay.
            // Red-channel contrast suppresses that blue background. Keep the original
            // band as well: the same enhancement can erase Closure's dark letters.
            using var attributes = new ImageAttributes();
            attributes.SetColorMatrix(new ColorMatrix([
                [5, 5, 5, 0, 0],
                [0, 0, 0, 0, 0],
                [0, 0, 0, 0, 0],
                [0, 0, 0, 1, 0],
                [theme == GameShopTheme.Terminal ? -1.3f : -1.72f,
                 theme == GameShopTheme.Terminal ? -1.3f : -1.72f,
                 theme == GameShopTheme.Terminal ? -1.3f : -1.72f, 0, 1]]));
            // These skins use up to six right-aligned 220px slots at 1080p.
            // Alternate rows prevent the detector joining neighbouring frozen labels.
            // Empty/sold slots are harmless; the original band remains layout-independent.
            for (int slot = 0; slot < 6; slot++)
            {
                int left = ShopX(slot * 220 - 600);
                int bandTop = (int)Math.Round(height * (slot % 2 == 0 ? 60 : 200) / 1080.0);
                int slotWidth = Size(220);
                graphics.DrawImage(originalStrip, new Rectangle(left * 2, bandTop, slotWidth * 2, nameHeight * 2),
                    left * 2, (nameTop - canvasTop) * 2, slotWidth * 2, nameHeight * 2, GraphicsUnit.Pixel, attributes);
            }
            // Isolate the shop control too: on wide captures it can merge with
            // the adjacent card and lose "收起", incorrectly hiding all markers.
            int controlLeft = ShopX(770);
            int controlWidth = Size(120);
            int controlHeight = Size(theme == GameShopTheme.Terminal ? 42 : 35);
            graphics.DrawImage(workingImage,
                new Rectangle(controlLeft * 2, (int)Math.Round(height * 60 / 1080.0), controlWidth * 2, controlHeight * 2),
                controlLeft, ShopY(theme == GameShopTheme.Terminal ? 1006 : 980),
                controlWidth, controlHeight, GraphicsUnit.Pixel);
        }
        using var encoded = new MemoryStream();
        strip.Save(encoded, ImageFormat.Bmp);
        var ocrInput = encoded.ToArray();
        // 高分辨率缩小后，空槽纹理可能被检测成横跨整张卡片的单个 W。
        // 只排除过宽的单个英文字符；「砾」这类单字干员名不受影响。
        // 只复用完全相同的OCR输入；卡名、冻结状态或主题改变都会重新识别。
        // 空结果仍交给下一次OCR，保留原有的连续空读确认。
        IReadOnlyList<OcrTextResult> nameTexts;
        if (_lastNameTexts.Count > 0 && ocrInput.AsSpan().SequenceEqual(_lastNameInput))
            nameTexts = _lastNameTexts;
        else
        {
            nameTexts = await engine.RecognizeRegionAsync(ocrInput, 0, 0, strip.Width, strip.Height);
            _lastNameInput = ocrInput;
            _lastNameTexts = nameTexts;
        }
        texts = nameTexts
            .Where(t => t.Text.Trim() is not [< (char)128] || t.Box.W <= t.Box.H * 2).ToList();
        bool opened = texts.Any(t => t.Text.Contains("收起", StringComparison.Ordinal) && t.Box.X + t.Box.W > width * 1.6);
        if (!opened && theme == GameShopTheme.Closure && SmallHudText.NeedsEnlargement(source.Width, source.Height))
        {
            double unit = Math.Min(source.Width / 1920d, source.Height / 1080d) * k;
            var control = new Rectangle(source.Width - (int)(202 * unit), source.Height - (int)(96 * unit),
                (int)(108 * unit), (int)(48 * unit));
            opened = await SmallHudText.ReadLineAsync(engine, source, control) == "收起";
        }
        if (!opened)
        {
            if (!HasVisibleCards && TryGetConfirmedUiScale(width, height) is double closedK)
                UiScale = closedK;
            // 没找到「收起」时商店未打开，属于正常画面，不上报识别失败。
            _emptyReadings = 0;
            return [];
        }
        var originalTexts = texts.Where(t => t.Box.Y + t.Box.H / 2.0 >= height * 300 / 1080.0
            || t.Text.Contains("收起", StringComparison.Ordinal)).ToList();
        items = MatchNames(originalTexts, width, height, canvasTop, _names).ToList();
        var enhancedTexts = texts.Where(t => t.Box.Y + t.Box.H / 2.0 < height * 300 / 1080.0)
            .Select(t => new OcrTextResult(t.Text, (t.Box.X,
                t.Box.Y + (nameTop - canvasTop) * 2
                    - (int)Math.Round(height * (t.Box.Y + t.Box.H / 2.0 < height * 170 / 1080.0 ? 60 : 200) / 1080.0),
                t.Box.W, t.Box.H))).ToList();
        foreach (var item in MatchNames(enhancedTexts, width, height, canvasTop, _names))
        {
            if (items.Any(i => i.Name == item.Name && Math.Abs(
                i.OcrRegion.X + i.OcrRegion.Width / 2 - item.OcrRegion.X - item.OcrRegion.Width / 2)
                < height * 110.0 / (1080 * width)))
                continue;
            items.Add(item);
        }
        if (theme == GameShopTheme.Closure && SmallHudText.NeedsEnlargement(source.Width, source.Height))
        {
            // 卡名约 7 px 高。白色名字条左侧有蓝色职业图标，只在该条上补读缺失的槽。
            double unit = Math.Min(source.Width / 1920d, source.Height / 1080d) * k;
            for (int slot = 0; slot < 6; slot++)
            {
                var card = ShopLayout.Card(slot, source.Width, source.Height, k, theme);
                if (items.Any(i => card.Contains((float)((i.OcrRegion.X + i.OcrRegion.Width / 2) * source.Width),
                        (float)((i.OcrRegion.Y + i.OcrRegion.Height / 2) * source.Height)))) continue;
                int y = source.Height - (int)(60 * unit);
                bool blueIcon = false;
                for (int x = Math.Max(0, (int)card.Left); x < Math.Min(source.Width, card.Left + 28 * unit); x++)
                {
                    var c = source.GetPixel(x, y);
                    if (c.B > c.R + 60) { blueIcon = true; break; }
                }
                if (!blueIcon) continue;
                var box = new Rectangle((int)(card.Left + 43 * unit), source.Height - (int)Math.Round(78 * unit),
                    (int)(144 * unit), (int)Math.Round(37 * unit));
                var name = await SmallHudText.ReadLineAsync(engine, source, box);
                if (_names.Contains(name))
                    items.Add(new ShopItem { Name = name, OcrRegion = ((double)box.X / source.Width,
                        (double)box.Y / source.Height, (double)box.Width / source.Width, (double)box.Height / source.Height) });
            }
        }
        if (theme == GameShopTheme.Terminal)
        {
            // Freezing can hide the entire word from the detector. Precisely read
            // the missing card's name line instead of guessing from a partial name.
            for (int slot = 5; slot >= 0; slot--)
            {
                if (UpgradePanel(slot)) break;
                int left = ShopX(slot * 220 - 600);
                int slotWidth = Size(220);
                if (items.Any(i => (i.OcrRegion.X + i.OcrRegion.Width / 2) * width >= left
                    && (i.OcrRegion.X + i.OcrRegion.Width / 2) * width < left + slotWidth))
                    continue;
                int inset = Size(32);
                if (IsSlotNameDark(left)) continue;
                // The wide crop retains long names; the narrow crop removes
                // snowflake texture to the right of short, dim names.
                foreach (int lineWidthPx in new[] { 180, 110 })
                {
                    int lineWidth = Size(lineWidthPx);
                    var results = await engine.RecognizeLineAsync(ocrInput, (left + inset) * 2,
                        (nameTop - canvasTop) * 2, lineWidth * 2, nameHeight * 2);
                    // 常见错字归一化统一由 CardNameMatcher.Normalize 处理。
                    var lines = results.Select(t => new OcrTextResult(
                        t.Text,
                        ((left + inset) * 2, (nameTop - canvasTop) * 2, lineWidth * 2, nameHeight * 2))).ToList();
                    var matches = MatchNames(lines, width, height, canvasTop, _names);
                    if (matches.Count == 0) continue;
                    items.AddRange(matches);
                    break;
                }
            }
        }
        }
        _emptyReadings = HasVisibleCards && items.Count == 0 ? Math.Min(2, _emptyReadings + 1) : 0;
        if (_emptyReadings >= 2) Failure = $"商店卡片的名字没读出来。\n{OcrSummary(texts)}";
        AppLogger.Info("Shop", $"UI 缩放={k:F3}; 可见卡片={HasVisibleCards}; 识别名称={string.Join('|', items.Select(i => i.Name))}");
        AllItems = ShopLayout.Snap(items, width, height, k, theme);
        // 卡片少时长边检测会漏掉整个商店；已读到收起控件和槽内名称也能确认展开。
        HasVisibleCards |= AllItems.Count > 0;
        if (!HasVisibleCards && AllItems.Count == 0 && TryGetConfirmedUiScale(width, height) is double soldOutK)
        {
            k = soldOutK;
            UiScale = soldOutK;
        }
        // 本分支已经确认“收起”控件；全买空仍是展开的商店。
        EmptySlots = Enumerable.Range(0, 6).Where(slot => AllItems.All(i => i.SlotIndex != slot)
            && !ShopLayout.HasCard(workingImage, k, theme, slot)).ToArray();
        if (ReadPrices)
        {
            double priceScale = Math.Min(source.Width / 1920d, source.Height / 1080d) * k;
            foreach (var card in AllItems)
            {
                var box = card.CardRegion;
                int center = (int)((box.X + box.Width / 2) * source.Width);
                if (theme == GameShopTheme.Closure)
                {
                    double screenScale = Math.Min(source.Width / 1920d, source.Height / 1080d);
                    var region = Rectangle.Intersect(new(0, 0, source.Width, source.Height),
                        new(center - (int)(45 * priceScale), source.Height - (int)(313 * screenScale),
                            (int)(150 * priceScale), (int)(92 * screenScale)));
                    if (await ShopBadge.ReadAsync(engine, source, region, money: false) is int closurePrice && closurePrice is >= 0 and < 100)
                    {
                        card.Price = closurePrice;
                        card.PriceKnown = true;
                    }
                    continue;
                }
                var price = await engine.RecognizeLineAsync(screenshot, center - (int)(13 * priceScale),
                    (int)(source.Height - 273 * priceScale), (int)(26 * priceScale), (int)(38 * priceScale));
                if (int.TryParse(string.Concat(price.Select(t => t.Text)), out int amount) && amount is >= 0 and < 100)
                {
                    card.Price = amount;
                    card.PriceKnown = true;
                }
            }
        }
        return AllItems.Where(i => trackedNames.Contains(i.Name)).ToArray();
    }

    private static byte[] CaptureFastSignature(Bitmap source, Rectangle nameRect, Rectangle controlRect)
    {
        int nameLen = nameRect.Width * nameRect.Height * 4;
        int controlLen = controlRect.Width * controlRect.Height * 4;
        var buffer = new byte[nameLen + controlLen];
        CopyRect(source, nameRect, buffer, 0);
        CopyRect(source, controlRect, buffer, nameLen);
        return buffer;

        static void CopyRect(Bitmap image, Rectangle rect, byte[] destination, int offset)
        {
            var data = image.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int rowBytes = rect.Width * 4;
                for (int y = 0; y < rect.Height; y++)
                    Marshal.Copy(data.Scan0 + y * data.Stride, destination, offset + y * rowBytes, rowBytes);
            }
            finally
            {
                image.UnlockBits(data);
            }
        }
    }

    private static Bitmap RenderTerminalEnhancedCrop(Bitmap source, int boxX, int boxY, int boxW, int boxH)
    {
        var enhanced = new Bitmap(boxW * 2, boxH * 2, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(enhanced);
        graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
        graphics.Clear(Color.Black);
        using var attributes = new ImageAttributes();
        attributes.SetColorMatrix(new ColorMatrix([
            [5, 5, 5, 0, 0],
            [0, 0, 0, 0, 0],
            [0, 0, 0, 0, 0],
            [0, 0, 0, 1, 0],
            [-1.3f, -1.3f, -1.3f, 0, 1]]));
        graphics.DrawImage(source, new Rectangle(0, 0, enhanced.Width, enhanced.Height),
            boxX, boxY, boxW, boxH, GraphicsUnit.Pixel, attributes);
        return enhanced;
    }

    private static string OcrSummary(IReadOnlyList<OcrTextResult> texts)
    {
        var text = string.Join(" | ", texts.Select(t => t.Text));
        return $"OCR：{text[..Math.Min(text.Length, 240)]}";
    }

    public IReadOnlyList<ShopItem> Match(IReadOnlyList<OcrTextResult> texts,
        int width, int height, int stripTop, IReadOnlyList<string> trackedNames)
    {
        // Do not leave markers on menus/closed shops with unrelated bottom text.
        if (!texts.Any(t => t.Text.Contains("收起", StringComparison.Ordinal) && t.Box.X + t.Box.W > width * 1.6))
            return [];
        return ShopLayout.Snap(MatchNames(texts, width, height, stripTop, trackedNames), width, height, 1, Theme);
    }

    private IReadOnlyList<ShopItem> MatchNames(IReadOnlyList<OcrTextResult> texts,
        int width, int height, int stripTop, IReadOnlyList<string> trackedNames)
    {
        var items = new List<ShopItem>();
        var occurrences = new Dictionary<string, int>();
        foreach (var text in texts.OrderBy(t => t.Box.X))
        {
            var value = CardNameMatcher.Normalize(text.Text);
            // Resolve against the whole catalogue before filtering tracking. Otherwise
            // tracking 维式重锤 would also match an untracked 终极维式重锤.
            var matches = new List<(string Name, int Start, int Length)>();
            foreach (var (name, candidate) in _normalizedNames)
            {
                int start = value.IndexOf(candidate, StringComparison.Ordinal);
                while (start >= 0)
                {
                    if ((candidate.Length > 1 || value.Trim('M', 'X', '入', 'λ', '×', '△') == candidate)
                        && !matches.Any(m => start < m.Start + m.Length && start + candidate.Length > m.Start))
                        matches.Add((name, start, candidate.Length));
                    start = value.IndexOf(candidate, start + candidate.Length, StringComparison.Ordinal);
                }
            }
            if (matches.Count == 0 && text.Box.W <= width * 0.30
                && _matcher.MatchSingleSlot(text.Text) is string fuzzyName)
                matches.Add((fuzzyName, 0, value.Length));

            // Wide images can merge neighbouring labels (or 鸿雪 + 收起). Split
            // their OCR bounds by character span instead of discarding a slot.
            foreach (var match in matches.OrderBy(m => m.Start))
            {
                if (!trackedNames.Contains(match.Name))
                    continue;
                // The shopkeeper panel can resemble a one-character operator
                // (e.g. "山"); only accept names within the merchandise area.
                if (text.Box.X + text.Box.W * (match.Start + match.Length / 2.0) / value.Length
                    > width + height * 1440 / 1080.0)
                    continue;
                occurrences.TryGetValue(match.Name, out int occurrence);
                occurrences[match.Name] = occurrence + 1;
                items.Add(new ShopItem
                {
                    Id = $"{match.Name}@{occurrence}",
                    Name = match.Name,
                    OcrRegion = ((text.Box.X + text.Box.W * match.Start / (double)value.Length) / (2 * width),
                        (stripTop + text.Box.Y / 2.0) / height,
                        text.Box.W * match.Length / (double)value.Length / (2 * width), text.Box.H / (2.0 * height)),
                });
            }
        }
        return items;
    }
}

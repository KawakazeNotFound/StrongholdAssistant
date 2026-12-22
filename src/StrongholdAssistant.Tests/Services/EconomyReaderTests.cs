using System.Drawing;
using System.Drawing.Imaging;
using ASPAssistant.Core.Services;
using ASPAssistant.Core.Models;

namespace StrongholdAssistant.Tests.Services;

[Collection("Shop OCR")]
public sealed class EconomyReaderTests(ASPAssistant.Tests.Services.EnemyRecognitionFixture fixture)
{
    private readonly IOcrEngine _ocr = fixture.Engine;

    [Fact]
    public async Task ReadsClosure1600x1024()
    {
        var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory,
            "TestData", "shop-closure-round1-1600x1024.png"));
        var result = await new EconomyReader(_ocr, GameShopTheme.Closure).ReadAsync(bytes, 1600, 1024);
        Assert.NotNull(result.UpgradeButton);
        Assert.Equal((1, 4, 1, 5, true), (result.Round, result.Money, result.Level, result.UpgradeCost, result.IsRest));
    }

    public sealed class CollapsedShopFrameAttribute : FactAttribute
    {
        public CollapsedShopFrameAttribute()
        {
            if (!File.Exists(Environment.GetEnvironmentVariable("STRONGHOLD_COLLAPSED_SHOP_FRAME")))
                Skip = "未提供收店资金为 2 的现场帧（STRONGHOLD_COLLAPSED_SHOP_FRAME）";
        }
    }

    [CollapsedShopFrame]
    public async Task ReadsTwoOnCollapsedClosureShop()
    {
        var bytes = await File.ReadAllBytesAsync(Environment.GetEnvironmentVariable("STRONGHOLD_COLLAPSED_SHOP_FRAME")!);
        var result = await new EconomyReader(_ocr, GameShopTheme.Closure).ReadAsync(bytes, 1920, 1080);
        Assert.Equal(2, result.Money);
    }

    [Theory]
    [InlineData("shop-terminal-ui100-2000x1125.png")]
    [InlineData("shop-ursus-ui100-2000x1125.png")]
    [InlineData("shop-ui100-2000x1125.png")]
    public async Task ReadsThreeShopThemes(string file)
    {
        var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "TestData", file));
        var result = await new EconomyReader(_ocr, file.Contains("terminal") ? GameShopTheme.Terminal : file.Contains("ursus") ? GameShopTheme.Ursus : GameShopTheme.Closure).ReadAsync(bytes, 2000, 1125);
        Assert.NotNull(result.UpgradeButton);
        Assert.Equal((1, 4, 1, 5, true), (result.Round, result.Money, result.Level, result.UpgradeCost, result.IsRest));
    }

    [Theory]
    [InlineData("shop-terminal-tier4-gray.png", 0, 4, 12)]
    [InlineData("shop-tier6-glow-a.png", 11, 6, null)]
    public async Task ReadsHigherLevelsAndLeavesMissingRoundNull(string file, int money, int level, int? cost)
    {
        var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "TestData", file));
        var reader = new EconomyReader(_ocr, file.Contains("terminal") ? GameShopTheme.Terminal : file.Contains("ursus") ? GameShopTheme.Ursus : GameShopTheme.Closure);
        var result = await reader.ReadAsync(bytes, 1920, 1080);
        Assert.NotNull(result.UpgradeButton);
        Assert.Equal(new EconomyReading(null, money, level, cost, false), result with { UpgradeButton = null });
        Assert.Equal(result, await reader.ReadAsync(bytes, 1920, 1080));
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("3", 3)]
    public async Task ReadsRemainingDeployFromTightLineCropWhenControlsOmitsDigit(string digitText, int expectedDeploy)
    {
        var frame = CreateBlankFrame(1920, 1080);
        var ocr = new ScriptedOcrEngine
        {
            OnRegion = (x, y, w, h) => (x, y, w, h) switch
            {
                (614, 0, 480, 97) => [new("回合2", (650, 20, 80, 32)), new("休息一下", (750, 20, 100, 32))],
                (1445, 555, 475, 235) =>
                [
                    new("冻结", (1500, 580, 50, 28)),
                    new("剩余可放置角色：", (1500, 620, 180, 28)),
                    new("江", (1685, 620, 24, 28)),
                    new("刷新", (1750, 720, 48, 28)),
                ],
                _ => [],
            },
            OnLine = (x, y, w, h) => (x, y, w, h) switch
            {
                (1680, 616, 56, 36) => [new(digitText, (x, y, w, h))],
                (1738, 688, 24, 27) => [new("1", (x, y, w, h))],
                _ => [],
            },
        };

        var result = await new EconomyReader(ocr, GameShopTheme.Terminal).ReadAsync(frame, 1920, 1080, uiScale: 1.0);

        Assert.Equal(2, result.Round);
        Assert.True(result.IsRest);
        Assert.Equal(expectedDeploy, result.RemainingDeploy);
        Assert.Equal(1, result.RefreshCost);
        Assert.Equal(0, result.FreeRefreshCount);
        Assert.Contains((1680, 616, 56, 36), ocr.LineCalls);
    }

    [Fact]
    public async Task RejectsOutOfRangeRemainingDeployFromTightLineCrop()
    {
        var frame = CreateBlankFrame(1920, 1080);
        var ocr = new ScriptedOcrEngine
        {
            OnRegion = (x, y, w, h) => (x, y, w, h) switch
            {
                (614, 0, 480, 97) => [new("回合2", (650, 20, 80, 32)), new("休息一下", (750, 20, 100, 32))],
                (1445, 555, 475, 235) =>
                [
                    new("剩余可放置角色：", (1500, 620, 180, 28)),
                    new("刷新", (1750, 720, 48, 28)),
                ],
                _ => [],
            },
            OnLine = (x, y, w, h) => (x, y, w, h) switch
            {
                (1680, 616, 56, 36) => [new("15", (x, y, w, h))],
                _ => [],
            },
        };

        var result = await new EconomyReader(ocr, GameShopTheme.Terminal).ReadAsync(frame, 1920, 1080, uiScale: 1.0);

        Assert.Null(result.RemainingDeploy);
    }

    [Theory]
    [InlineData("FREEx2", 0, 2)]
    [InlineData("免费", 0, 1)]
    public async Task ParsesFreeRefreshCountOnControls(string freeText, int expectedCost, int expectedFreeCount)
    {
        var frame = CreateBlankFrame(1920, 1080);
        var ocr = new ScriptedOcrEngine
        {
            OnRegion = (x, y, w, h) => (x, y, w, h) switch
            {
                (614, 0, 480, 97) => [new("回合3", (650, 20, 80, 32)), new("休息一下", (750, 20, 100, 32))],
                (1445, 555, 475, 235) =>
                [
                    new("剩余可放置角色：2", (1500, 620, 200, 28)),
                    new(freeText, (1710, 680, 70, 24)),
                    new("刷新", (1750, 720, 48, 28)),
                ],
                _ => [],
            },
        };

        var result = await new EconomyReader(ocr, GameShopTheme.Terminal).ReadAsync(frame, 1920, 1080, uiScale: 1.0);

        Assert.Equal(expectedCost, result.RefreshCost);
        Assert.Equal(expectedFreeCount, result.FreeRefreshCount);
    }

    [Fact]
    public async Task ParsesSplitFreeAndMultiplierTokens()
    {
        var frame = CreateBlankFrame(1920, 1080);
        var ocr = new ScriptedOcrEngine
        {
            OnRegion = (x, y, w, h) => (x, y, w, h) switch
            {
                (614, 0, 480, 97) => [new("回合3", (650, 20, 80, 32)), new("休息一下", (750, 20, 100, 32))],
                (1445, 555, 475, 235) =>
                [
                    new("剩余可放置角色：4", (1500, 620, 200, 28)),
                    new("FREE", (1700, 680, 50, 24)),
                    new("x3", (1752, 680, 28, 24)),
                    new("刷新", (1750, 720, 48, 28)),
                ],
                _ => [],
            },
        };

        var result = await new EconomyReader(ocr, GameShopTheme.Terminal).ReadAsync(frame, 1920, 1080, uiScale: 1.0);

        Assert.Equal(0, result.RefreshCost);
        Assert.Equal(3, result.FreeRefreshCount);
    }

    [Fact]
    public async Task SetsFreeRefreshCountZeroForPaidRefreshAndNullWhenMissing()
    {
        var frame = CreateBlankFrame(1920, 1080);
        var paidOcr = new ScriptedOcrEngine
        {
            OnRegion = (x, y, w, h) => (x, y, w, h) switch
            {
                (614, 0, 480, 97) => [new("回合4", (650, 20, 80, 32)), new("休息一下", (750, 20, 100, 32))],
                (1445, 555, 475, 235) => [new("刷新", (1750, 720, 48, 28))],
                _ => [],
            },
            OnLine = (x, y, w, h) => (x, y, w, h) switch
            {
                (1738, 688, 24, 27) => [new("1", (x, y, w, h))],
                _ => [],
            },
        };

        var paid = await new EconomyReader(paidOcr, GameShopTheme.Terminal).ReadAsync(frame, 1920, 1080, uiScale: 1.0);
        Assert.Equal(1, paid.RefreshCost);
        Assert.Equal(0, paid.FreeRefreshCount);

        var missingOcr = new ScriptedOcrEngine
        {
            OnRegion = (x, y, w, h) => (x, y, w, h) switch
            {
                (614, 0, 480, 97) => [new("回合4", (650, 20, 80, 32)), new("休息一下", (750, 20, 100, 32))],
                (1445, 555, 475, 235) => [new("冻结", (1500, 580, 50, 28))],
                _ => [],
            },
        };

        var missing = await new EconomyReader(missingOcr, GameShopTheme.Terminal).ReadAsync(frame, 1920, 1080, uiScale: 1.0);
        Assert.Null(missing.RefreshCost);
        Assert.Null(missing.FreeRefreshCount);
    }

    [Fact]
    public async Task PreservesFreeRefreshCountOnMaxLevelEarlyReturn()
    {
        var frame = CreateBlankFrame(1920, 1080);
        var ocr = new ScriptedOcrEngine
        {
            OnRegion = (x, y, w, h) => (x, y, w, h) switch
            {
                (614, 0, 480, 97) => [new("回合10", (650, 20, 80, 32)), new("休息一下", (750, 20, 100, 32))],
                (0, 777, 1632, 302) => [new("已满级", (100, 960, 80, 30))],
                (1445, 555, 475, 235) =>
                [
                    new("剩余可放置角色：3", (1500, 620, 200, 28)),
                    new("FREEx2", (1710, 680, 70, 24)),
                    new("刷新", (1750, 720, 48, 28)),
                ],
                _ => [],
            },
        };

        var result = await new EconomyReader(ocr, GameShopTheme.Terminal).ReadAsync(frame, 1920, 1080, uiScale: 1.0);

        Assert.Equal(6, result.Level);
        Assert.Null(result.UpgradeCost);
        Assert.Equal(3, result.RemainingDeploy);
        Assert.Equal(0, result.RefreshCost);
        Assert.Equal(2, result.FreeRefreshCount);
    }

    [Fact]
    public async Task RoundDigitsXReusesSmallNarrowingButResetsAfterLargeDrift()
    {
        int frameIndex = 0;
        var ocr = new ScriptedOcrEngine
        {
            OnRegion = (x, y, w, h) => (x, y, w, h) switch
            {
                (614, 0, 480, 97) => frameIndex switch
                {
                    0 => [new("回合", (650, 20, 60, 32)), new("休息一下", (750, 20, 100, 32))],
                    1 => [new("回合", (650, 20, 56, 32)), new("休息一下", (750, 20, 100, 32))],
                    2 => [new("回合", (764, 20, 80, 32)), new("休息一下", (880, 20, 100, 32))],
                    _ => [new("回合", (650, 20, 60, 32)), new("休息一下", (750, 20, 100, 32))],
                },
                _ => [],
            },
            OnLine = (x, y, w, h) => (x, y, w, h) switch
            {
                (715, 20, 52, 32) => [new("3", (x, y, w, h))],
                (849, 20, 52, 32) => [new("4", (x, y, w, h))],
                _ => [],
            },
        };

        var reader = new EconomyReader(ocr, GameShopTheme.Terminal);

        frameIndex = 0;
        var r0 = await reader.ReadAsync(CreateBlankFrame(1920, 1080, 0), 1920, 1080, uiScale: 1.0);
        Assert.Equal(3, r0.Round);
        Assert.Equal((715, 20, 52, 32), ocr.LineCalls.Last(c => c.Y < 100));

        // 4px narrower animation box reuses previous offset (715 instead of 711).
        frameIndex = 1;
        var r1 = await reader.ReadAsync(CreateBlankFrame(1920, 1080, 40), 1920, 1080, uiScale: 1.0);
        Assert.Equal(3, r1.Round);
        Assert.Equal((715, 20, 52, 32), ocr.LineCalls.Last(c => c.Y < 100));

        // Outlier wide/shifted frame temporarily moves to 849.
        frameIndex = 2;
        var r2 = await reader.ReadAsync(CreateBlankFrame(1920, 1080, 80), 1920, 1080, uiScale: 1.0);
        Assert.Equal(4, r2.Round);
        Assert.Equal((849, 20, 52, 32), ocr.LineCalls.Last(c => c.Y < 100));

        // Subsequent normal frame resets back to 715 instead of staying stuck at 849.
        frameIndex = 3;
        var r3 = await reader.ReadAsync(CreateBlankFrame(1920, 1080, 120), 1920, 1080, uiScale: 1.0);
        Assert.Equal(3, r3.Round);
        Assert.Equal((715, 20, 52, 32), ocr.LineCalls.Last(c => c.Y < 100));
    }

    [Theory]
    [InlineData("I", 1)]
    [InlineData("Lo", null)]
    public async Task RetriesTightInnerBoxForGlowingTerminalLevelOne(string tightText, int? expectedLevel)
    {
        var frame = CreateBlankFrame(1920, 1080);
        var ocr = new ScriptedOcrEngine
        {
            OnRegion = (x, y, w, h) => (x, y, w, h) switch
            {
                (614, 0, 480, 97) => [new("回合1", (650, 20, 80, 32)), new("休息一下", (750, 20, 100, 32))],
                (0, 777, 1632, 302) => [new("升级", (100, 960, 80, 30))],
                _ => [],
            },
            OnLine = (x, y, w, h) => (x, y, w, h) switch
            {
                (92, 897, 96, 58) => [new("Lo", (x, y, w, h))],
                (108, 902, 64, 52) => [new(tightText, (x, y, w, h))],
                _ => [],
            },
        };

        var result = await new EconomyReader(ocr, GameShopTheme.Terminal).ReadAsync(frame, 1920, 1080, uiScale: 1.0);

        Assert.Equal(expectedLevel, result.Level);
        Assert.Contains((92, 897, 96, 58), ocr.LineCalls);
        Assert.Contains((108, 902, 64, 52), ocr.LineCalls);
    }

    [Theory]
    [InlineData("战斗中")]
    [InlineData("作战开始")]
    [InlineData("干员详情")]
    [InlineData("回合99")]
    public async Task MainScreenSkipsWideTopRetryOnExplicitNonRestOrInvalidHeader(string narrowText)
    {
        var frame = CreateBlankFrame(1920, 1080);
        var ocr = new ScriptedOcrEngine
        {
            OnRegion = (x, y, w, h) => (x, y, w, h) switch
            {
                (614, 0, 230, 97) => [new(narrowText, (650, 20, 120, 32))],
                (614, 0, 480, 97) => [new("回合5", (650, 20, 80, 32)), new("休息一下", (750, 20, 100, 32))],
                _ => [],
            },
        };

        var result = await new EconomyReader(ocr, GameShopTheme.Terminal).ReadFieldAsync(frame, 1920, 1080, mainScreen: true);

        Assert.Null(result.Round);
        Assert.Contains((614, 0, 230, 97), ocr.RegionCalls);
        Assert.DoesNotContain((614, 0, 480, 97), ocr.RegionCalls);
    }

    [Fact]
    public async Task MainScreenFallsBackToWideTopWhenNarrowCropIsEmpty()
    {
        var frame = CreateBlankFrame(1920, 1080);
        var ocr = new ScriptedOcrEngine
        {
            OnRegion = (x, y, w, h) => (x, y, w, h) switch
            {
                (614, 0, 230, 97) => [],
                (614, 0, 480, 97) => [new("回合5", (880, 20, 80, 32)), new("休息一下", (970, 20, 100, 32))],
                _ => [],
            },
        };

        var result = await new EconomyReader(ocr, GameShopTheme.Terminal).ReadFieldAsync(frame, 1920, 1080, mainScreen: true);

        Assert.Equal(5, result.Round);
        Assert.True(result.IsRest);
        Assert.Contains((614, 0, 230, 97), ocr.RegionCalls);
        Assert.Contains((614, 0, 480, 97), ocr.RegionCalls);
    }

    [Fact]
    public async Task MoneyFallbackUsesTightRegionAndPicksCandidateNearestMoneyAnchor()
    {
        var frame = CreateBlankFrame(1920, 1080);
        var ocr = new ScriptedOcrEngine
        {
            OnRegion = (x, y, w, h) => (x, y, w, h) switch
            {
                (614, 0, 480, 97) => [new("回合3", (650, 20, 80, 32)), new("休息一下", (750, 20, 100, 32))],
                (1770, 802, 88, 44) =>
                [
                    // Far-left noise digit (listed first) must lose to the candidate centered in moneyBox (1790, 807, 65, 38).
                    new("9", (1765, 805, 16, 20)),
                    new("14", (1800, 810, 44, 30)),
                ],
                _ => [],
            },
            OnLine = (x, y, w, h) => (x, y, w, h) switch
            {
                (1790, 807, 65, 38) => [],
                _ => [],
            },
        };

        var result = await new EconomyReader(ocr, GameShopTheme.Terminal).ReadAsync(frame, 1920, 1080, uiScale: 1.0);

        Assert.Equal(14, result.Money);
        Assert.Contains((1770, 802, 88, 44), ocr.RegionCalls);
    }

    [Theory]
    [InlineData("1234", 1800, 810, 48, 30)]
    [InlineData("LV5", 1800, 810, 48, 30)]
    [InlineData("7", 1740, 810, 20, 28)]
    [InlineData("7", 1800, 770, 20, 24)]
    public async Task MoneyFallbackRejectsInvalidTokensAndOutOfBoundsBoxes(string text, int x, int y, int w, int h)
    {
        var frame = CreateBlankFrame(1920, 1080);
        var ocr = new ScriptedOcrEngine
        {
            OnRegion = (rx, ry, rw, rh) => (rx, ry, rw, rh) switch
            {
                (614, 0, 480, 97) => [new("回合3", (650, 20, 80, 32)), new("休息一下", (750, 20, 100, 32))],
                (1770, 802, 88, 44) => [new(text, (x, y, w, h))],
                _ => [],
            },
        };

        var result = await new EconomyReader(ocr, GameShopTheme.Terminal).ReadAsync(frame, 1920, 1080, uiScale: 1.0);

        Assert.Null(result.Money);
    }

    [Theory]
    [InlineData(GameShopTheme.Terminal, "I", 1)]
    [InlineData(GameShopTheme.Terminal, "II", 2)]
    [InlineData(GameShopTheme.Terminal, "III", 3)]
    [InlineData(GameShopTheme.Terminal, "IV", 4)]
    [InlineData(GameShopTheme.Terminal, "V", 5)]
    [InlineData(GameShopTheme.Terminal, "VI", 6)]
    [InlineData(GameShopTheme.Ursus, "I", 1)]
    [InlineData(GameShopTheme.Ursus, "II", 2)]
    [InlineData(GameShopTheme.Ursus, "III", 3)]
    [InlineData(GameShopTheme.Ursus, "IV", 4)]
    [InlineData(GameShopTheme.Ursus, "V", 5)]
    [InlineData(GameShopTheme.Ursus, "VI", 6)]
    public void ReadsAllLightRomanNumeralsForTerminalAndUrsus(GameShopTheme theme, string glyph, int expected)
    {
        bool ursus = theme == GameShopTheme.Ursus;
        double shear = ursus ? EconomyReader.UrsusRomanShear : 0;
        var bg = ursus ? Color.FromArgb(80, 80, 80) : Color.FromArgb(34, 48, 46);
        var fg = ursus ? Color.FromArgb(227, 227, 227) : Color.FromArgb(95, 244, 213);
        using var bitmap = RenderRomanGlyphFrame(1920, 1080, centerX: 336, topY: 897, width: 96, height: 58,
            scale: 1.0, glyph, bg, fg, shear, withInnerBorders: ursus);

        var level = EconomyReader.ReadLightRomanLevel(bitmap, new Rectangle(288, 897, 96, 58), 1.0, shear);

        Assert.Equal(expected, level);
    }

    [Fact]
    public async Task PrefersStrokeGeometryOverMisleadingOcrForGlowingTerminalLevelTwo()
    {
        // Reproduces live host.log geometry: 1920x1080, scale=1.105, levelRect=(283, 877, 106, 64), glowing cyan II.
        const double scale = 1.105;
        var rect = new Rectangle(283, 877, (int)(96 * scale), (int)(58 * scale));
        using var bitmap = RenderRomanGlyphFrame(1920, 1080, centerX: 336, topY: rect.Y, width: rect.Width, height: rect.Height,
            scale: scale, "II", Color.FromArgb(18, 48, 44), Color.FromArgb(95, 244, 213), shear: 0, withInnerBorders: true);
        using var ms = new MemoryStream();
        bitmap.Save(ms, ImageFormat.Png);
        var frame = ms.ToArray();

        var ocr = new ScriptedOcrEngine
        {
            OnRegion = (x, y, w, h) => (x, y, w, h) switch
            {
                (614, 0, 480, 97) => [new("回合6", (660, 20, 80, 32)), new("休息一下", (760, 20, 100, 32))],
                (0, 777, 1632, 302) => [new("升级", (296, 955, 80, 32))],
                _ => [],
            },
            OnLine = (x, y, w, h) => y >= 870 && y <= 900
                ? [new("I", (x, y, w, h))] // Simulate PaddleOCR misreading II as I.
                : [],
        };

        var result = await new EconomyReader(ocr, GameShopTheme.Terminal).ReadAsync(frame, 1920, 1080, uiScale: scale);

        Assert.Equal(2, result.Level);
        Assert.DoesNotContain(ocr.LineCalls, c => c.Y >= 870 && c.Y <= 900 && c.X < 400);
    }

    [Theory]
    [InlineData("shop-terminal-ui100-2000x1125.png", GameShopTheme.Terminal, 742, 1)]
    [InlineData("shop-terminal-tier1-color.png", GameShopTheme.Terminal, 713, 1)]
    [InlineData("shop-terminal-tier2-duplicates.png", GameShopTheme.Terminal, 493, 2)]
    [InlineData("shop-terminal-tier4-gray.png", GameShopTheme.Terminal, 276, 4)]
    [InlineData("shop-terminal-tier4-frozen-gray.png", GameShopTheme.Terminal, 276, 4)]
    [InlineData("shop-terminal-frozen-1610.png", GameShopTheme.Terminal, 275, 5)]
    [InlineData("shop-frontier-tier1-color.png", GameShopTheme.Ursus, 713, 1)]
    [InlineData("shop-frontier-tier2-frozen-gray.png", GameShopTheme.Ursus, 495, 2)]
    [InlineData("shop-frontier-tier2-glow.png", GameShopTheme.Ursus, 495, 2)]
    [InlineData("shop-frontier-tier4-gray-glow.png", GameShopTheme.Ursus, 276, 4)]
    [InlineData("shop-ursus-ui100-2000x1125.png", GameShopTheme.Ursus, 742, 1)]
    public void ReadsLightRomanLevelFromRealTerminalAndUrsusScreenshots(string file, GameShopTheme theme, int centerX, int expected)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", file);
        using var bitmap = new Bitmap(path);
        double scale = Math.Min(bitmap.Width / 1920.0, bitmap.Height / 1080.0);
        double shear = theme == GameShopTheme.Ursus ? EconomyReader.UrsusRomanShear : 0;
        var rect = new Rectangle(centerX - (int)(48 * scale), (int)(bitmap.Height - 183 * scale),
            (int)(96 * scale), (int)(58 * scale));

        Assert.Equal(expected, EconomyReader.ReadLightRomanLevel(bitmap, rect, scale, shear));
    }

    [Theory]
    [InlineData("shop-terminal-tier2-duplicates.png", GameShopTheme.Terminal, 2)]
    [InlineData("shop-frontier-tier2-glow.png", GameShopTheme.Ursus, 2)]
    [InlineData("shop-terminal-frozen-1610.png", GameShopTheme.Terminal, 5)]
    public async Task ReadsLevelTwoAndFiveThroughEconomyReaderWithoutMisread(string file, GameShopTheme theme, int expectedLevel)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", file);
        var bytes = await File.ReadAllBytesAsync(path);
        using var bitmap = new Bitmap(path);

        var result = await new EconomyReader(_ocr, theme).ReadAsync(bytes, bitmap.Width, bitmap.Height);

        Assert.Equal(expectedLevel, result.Level);
    }

    private static Bitmap RenderRomanGlyphFrame(int frameWidth, int frameHeight, int centerX, int topY, int width, int height,
        double scale, string glyph, Color bg, Color fg, double shear, bool withInnerBorders)
    {
        var bitmap = new Bitmap(frameWidth, frameHeight, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.Black);
        using var bgBrush = new SolidBrush(bg);
        g.FillRectangle(bgBrush, centerX - width / 2, topY, width, height);
        if (withInnerBorders)
        {
            using var borderPen = new Pen(fg, Math.Max(1f, (float)(2 * scale)));
            int left = centerX - width / 2 + 1;
            int right = centerX + width / 2 - 2;
            g.DrawLine(borderPen, left, topY, left, topY + height);
            g.DrawLine(borderPen, right, topY, right, topY + height);
        }

        double glyphH = 44 * scale;
        double glyphTop = topY + (height - glyphH) / 2.0;
        double strokeW = 9 * scale;
        double gap = 9 * scale;
        double vSpan = 29 * scale;

        var segments = new List<(double TopX, double BottomX)>();
        double cursor = 0;
        for (int i = 0; i < glyph.Length; i++)
        {
            if (glyph[i] == 'I')
            {
                double x = cursor + strokeW / 2.0;
                segments.Add((x, x));
                cursor += strokeW + gap;
            }
            else if (glyph[i] == 'V')
            {
                double leftTop = cursor + strokeW / 2.0;
                double midBottom = cursor + strokeW / 2.0 + vSpan / 2.0;
                double rightTop = cursor + strokeW / 2.0 + vSpan;
                segments.Add((leftTop, midBottom));
                segments.Add((rightTop, midBottom));
                cursor += vSpan + strokeW + gap;
            }
        }
        double totalWidth = cursor - gap;
        double originX = centerX - totalWidth / 2.0;
        using var fgBrush = new SolidBrush(fg);
        foreach (var (topX, bottomX) in segments)
        {
            double tx = originX + topX - shear * glyphH / 2.0;
            double bx = originX + bottomX + shear * glyphH / 2.0;
            var poly = new PointF[]
            {
                new((float)(tx - strokeW / 2.0), (float)glyphTop),
                new((float)(tx + strokeW / 2.0), (float)glyphTop),
                new((float)(bx + strokeW / 2.0), (float)(glyphTop + glyphH)),
                new((float)(bx - strokeW / 2.0), (float)(glyphTop + glyphH)),
            };
            g.FillPolygon(fgBrush, poly);
        }
        return bitmap;
    }

    private static byte[] CreateBlankFrame(int width, int height, byte shade = 0)
    {
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        if (shade > 0)
        {
            using var g = Graphics.FromImage(bitmap);
            g.Clear(Color.FromArgb(255, shade, shade, shade));
        }
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    private sealed class ScriptedOcrEngine : IOcrEngine
    {
        public Func<int, int, int, int, IReadOnlyList<OcrTextResult>> OnRegion { get; init; } = (_, _, _, _) => [];
        public Func<int, int, int, int, IReadOnlyList<OcrTextResult>> OnLine { get; init; } = (_, _, _, _) => [];
        public List<(int X, int Y, int W, int H)> RegionCalls { get; } = [];
        public List<(int X, int Y, int W, int H)> LineCalls { get; } = [];

        public Task<IReadOnlyList<OcrTextResult>> RecognizeRegionAsync(byte[] pngBytes, int x, int y, int width, int height)
        {
            RegionCalls.Add((x, y, width, height));
            return Task.FromResult(OnRegion(x, y, width, height));
        }

        public Task<IReadOnlyList<OcrTextResult>> RecognizeLineAsync(byte[] pngBytes, int x, int y, int width, int height)
        {
            LineCalls.Add((x, y, width, height));
            return Task.FromResult(OnLine(x, y, width, height));
        }

        public Task<string?> FindCandidateInRegionAsync(byte[] pngBytes, int x, int y, int width, int height,
            IReadOnlyList<string> candidates)
            => Task.FromResult<string?>(null);
    }
}

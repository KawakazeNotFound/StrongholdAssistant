using System.Drawing;
using System.Text.Json;
using System.Text.Json.Nodes;
using ASPAssistant.Core.Services;
using ASPAssistant.Tests.Services;

namespace StrongholdAssistant.Tests;

[Collection("Native OCR")]
public sealed class AdaptReaderTests(EnemyRecognitionFixture fixture)
{
    private static string Data => Path.Combine(AppContext.BaseDirectory, "data");
    private static string Sample(string name) => Path.Combine(AppContext.BaseDirectory, "TestData", name);

    private static (JsonElement Catalog, AdaptChoice[] Tactics) LoadCatalog()
    {
        var tactics = JsonSerializer.Deserialize<AdaptChoice[]>(
            File.ReadAllText(Path.Combine(Data, "adapt_tactics.json")),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var bounties = JsonNode.Parse(File.ReadAllText(Path.Combine(Data, "bounties.json")))!;
        var equipment = JsonNode.Parse(File.ReadAllText(Path.Combine(Data, "equipment.json")))!["equipment"]!.AsArray();
        var extraEq = JsonNode.Parse(File.ReadAllText(Path.Combine(Data, "codex_extra.json")))!["equipment"]!.AsObject();
        var items = new JsonArray();
        foreach (var entry in equipment)
        {
            string name = entry!["name"]!.GetValue<string>();
            if (extraEq[name] is not JsonObject extra || extra["itemId"] is not JsonNode itemId) continue;
            items.Add(new JsonObject
            {
                ["itemId"] = itemId.DeepClone(),
                ["name"] = name,
                ["normal"] = entry["normal"]!["effectDescription"]!.GetValue<string>(),
                ["tier"] = entry["tier"]!.GetValue<int>()
            });
        }
        var catalog = JsonSerializer.SerializeToElement(new JsonObject
        {
            ["equipment"] = items,
            ["bounties"] = bounties
        });
        return (catalog, tactics);
    }

    private AdaptReader CreateReader()
    {
        var (catalog, tactics) = LoadCatalog();
        return new AdaptReader(fixture.Engine, catalog, tactics);
    }

    [Theory]
    [InlineData("live398/03.jpg", true)]
    [InlineData("live398/22.jpg", true)]
    [InlineData("live398/23.jpg", true)]
    [InlineData("live398/46.jpg", true)]
    [InlineData("info-ingame-1920x1080.png", false)]
    [InlineData("gameplay-markers-1920x1080.png", false)]
    [InlineData("shop-terminal-ui100-2000x1125.png", false)]
    [InlineData("solo-opening-level1-1920x1080.png", false)]
    [InlineData("ban-sample-1920x1080.png", false)]
    public void TitleVisibleMatchesAdaptScreensAndRejectsNonAdapt(string relativePath, bool expected)
    {
        using var bitmap = new Bitmap(Sample(relativePath));
        Assert.Equal(expected, AdaptReader.TitleVisible(bitmap));
    }

    [Fact]
    public void TitleVisibleDetectsTerminalMintHeaderAtScale111()
    {
        using var bitmap = new Bitmap(1920, 1080);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.FromArgb(24, 26, 25));
        // Measured Terminal theme 悬赏决策 glyph RGB (~27,255,191) across k~1.11 header box (285..530, 50..105).
        using var mint = new SolidBrush(Color.FromArgb(27, 255, 191));
        g.FillRectangle(mint, 285, 50, 245, 55);
        Assert.True(AdaptReader.TitleVisible(bitmap));
    }

    [Fact]
    public void TitleVisibleRejectsStrongCyanAndNarrowBadgeNonAdaptFrames()
    {
        // Solid bright cyan screen (no dark header background).
        using (var solidCyan = new Bitmap(1920, 1080))
        using (var g = Graphics.FromImage(solidCyan))
        {
            g.Clear(Color.FromArgb(7, 209, 255));
            Assert.False(AdaptReader.TitleVisible(solidCyan));
        }

        // Strong cyan wash occupying most of the header strip with only a small dark band.
        using (var mostlyCyan = new Bitmap(1920, 1080))
        using (var g = Graphics.FromImage(mostlyCyan))
        {
            g.Clear(Color.FromArgb(20, 24, 26));
            using var cyan = new SolidBrush(Color.FromArgb(12, 220, 250));
            g.FillRectangle(cyan, 220, 42, 340, 62);
            Assert.False(AdaptReader.TitleVisible(mostlyCyan));
        }

        // Narrow bright cyan icon/badge on dark background (fewer than 12 columns wide).
        using (var narrowBadge = new Bitmap(1920, 1080))
        using (var g = Graphics.FromImage(narrowBadge))
        {
            g.Clear(Color.FromArgb(20, 22, 24));
            using var cyan = new SolidBrush(Color.FromArgb(27, 255, 191));
            g.FillRectangle(cyan, 300, 48, 80, 60);
            Assert.False(AdaptReader.TitleVisible(narrowBadge));
        }
    }

    [Theory]
    [InlineData("悬")]
    [InlineData("商")]
    [InlineData("决策")]
    [InlineData("商店")]
    [InlineData("补给")]
    [InlineData("请不要随意打开机密商店查看说明")]
    public async Task ReadAsyncRejectsShortNoiseAndLongUnrelatedHeaderText(string headerText)
    {
        var (catalog, tactics) = LoadCatalog();
        var ocr = new StubHeaderOcrEngine([new(headerText, (250, 48, 120, 40))]);
        var reading = await new AdaptReader(ocr, catalog, tactics).ReadAsync([], 1920, 1080, solo: true);
        Assert.Null(reading);
    }

    private sealed class StubHeaderOcrEngine(IReadOnlyList<OcrTextResult> headerLines) : IOcrEngine
    {
        public Task<IReadOnlyList<OcrTextResult>> RecognizeRegionAsync(byte[] pngBytes, int x, int y, int width, int height)
            => Task.FromResult(headerLines);

        public Task<IReadOnlyList<OcrTextResult>> RecognizeLineAsync(byte[] pngBytes, int x, int y, int width, int height)
            => Task.FromResult<IReadOnlyList<OcrTextResult>>([]);

        public Task<string?> FindCandidateInRegionAsync(byte[] pngBytes, int x, int y, int width, int height,
            IReadOnlyList<string> candidates)
            => Task.FromResult<string?>(null);
    }

    [Theory]
    [InlineData("live398/03.jpg", true, "bounty", "enemyeffect_20_7,enemyeffect_13_9,enemyeffect_17_7")]
    [InlineData("live398/22.jpg", true, "supply", "chess_item_1_07_e_a,chess_item_1_02_e_a,chess_item_2_09_e_a")]
    [InlineData("live398/23.jpg", true, "supply", "chess_item_1_07_e_a,chess_item_1_02_e_a,chess_item_2_09_e_a")]
    [InlineData("live398/46.jpg", false, "shop", "chess_item_4_01_e_a,chess_item_4_08_e_a,chess_item_5_03_e_a,chess_item_4_08_e_a,chess_item_5_09_e_a,chess_item_3_16_e_a")]
    public async Task ReadsAdaptFamilyAndCardIdsOnLive398(string relativePath, bool solo, string expectedFamily, string expectedIds)
    {
        var bytes = File.ReadAllBytes(Sample(relativePath));
        using var bitmap = new Bitmap(new MemoryStream(bytes));
        var reading = await CreateReader().ReadAsync(bytes, bitmap.Width, bitmap.Height, solo);
        Assert.NotNull(reading);
        Assert.Equal(expectedFamily, reading!.Family);
        Assert.Equal(expectedIds.Split(','), reading.Cards.Select(c => c?.Id).ToArray());
    }
}

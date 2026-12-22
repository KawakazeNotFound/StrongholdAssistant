using ASPAssistant.Core.Models;
using ASPAssistant.Core.Services;
using ASPAssistant.Tests.Services;
using StrongholdAssistant.Host;

namespace StrongholdAssistant.Tests;

[Collection("Native OCR")]
public sealed class FieldScanCommitTests(EnemyRecognitionFixture fixture)
{
    [Fact]
    public async Task ControlPublishesOnlyCurrentCompleteFrameAndManualCanReadVisibleArea()
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string data = Path.Combine(AppContext.BaseDirectory, "data");
            var api = await HostApi.CreateAsync(data, directory.FullName);
            api.CreateShopReader(fixture.Engine);
            api.InitializeField(data, fixture.Engine);
            api.InitializeBoardRoutes(data);
            api.ApplyRecognizedMatch(api.Match with { Solo = false }, []);
            byte[] ReadFrame(string camera) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,
                "TestData", $"board-boss-right-{camera}-r14.jpg"));
            var expanded = ReadFrame("expanded");
            var collapsed = ReadFrame("collapsed");
            var at = DateTimeOffset.UtcNow;
            var economy = new EconomyReading(14, null, null, null, true);
            var manual = await api.RecognizeFieldFrameAsync(expanded, at, economy, true, true, []);
            Assert.Equal(economy.Round, manual.Round);
            var frames = new List<(byte[] Frame, DateTimeOffset At)>();
            Task<FieldState> Control(byte[] image, DateTimeOffset time, bool open) =>
                api.RecognizeFieldFrameAsync(image, time, economy, true, open, [], allowShopToggleDuringControl: true,
                    onScanFrame: (actual, captured) => frames.Add((actual, captured)));
            var latest = at.AddSeconds(1);
            using var stream = new MemoryStream(expanded);
            using var image = new System.Drawing.Bitmap(stream);
            Assert.Equal(BoardCamera.Expanded, api.GetFreshFieldGeometry(image.Width, image.Height, true, economy.Round)?.Camera);
            var current = await Control(collapsed, latest, false);
            Assert.Same(current, api.Field);
            await Assert.ThrowsAsync<RecognitionException>(() => Control(expanded, latest.AddSeconds(1), true));
            await Assert.ThrowsAsync<RecognitionException>(() => Control(collapsed, at, false));
            Assert.Same(current, api.Field);
            var accepted = Assert.Single(frames);
            Assert.Same(collapsed, accepted.Frame);
            Assert.Equal(latest, accepted.At);
            Assert.Equal(BoardCamera.Collapsed, api.GetFreshFieldGeometry(image.Width, image.Height, false, economy.Round)?.Camera);
            await Assert.ThrowsAsync<RecognitionException>(() => Control(expanded, latest.AddSeconds(2), false));
            Assert.Single(frames);
            FieldOverlayGeometry? reopenedGeometry = null;
            api.FieldOverlayChanged += (_, geometry) => reopenedGeometry = geometry;
            var reopened = await api.RecognizeFieldFrameAsync(expanded, latest.AddSeconds(3), economy, true, true, []);
            Assert.Equal(manual.MapId, reopened.MapId);
            Assert.Equal(BoardCamera.Expanded, reopenedGeometry?.Camera);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public void OnlyReconciledRefreshCanReplaceShopWithoutScanning()
    {
        var throttle = new AlphaArkFieldThrottle();
        throttle.RecordScan("before", 2, 100, 8);
        throttle.CommitScan();
        throttle.ObserveShop("refreshed", 7, confirmedRefreshFrom: 8);
        Assert.False(throttle.ShouldScan(3, 3, "refreshed", 2, 101, 7));
        Assert.True(throttle.ShouldScan(3, 4, "refreshed", 2, 102, 7));
        Assert.True(throttle.ShouldScan(3, 3, "refreshed", 1, 103, 7));
        throttle.ObserveShop("purchased", 5, confirmedRefreshFrom: null);
        Assert.True(throttle.ShouldScan(3, 3, "purchased", 2, 104, 5));
        throttle.ObserveShop("later", 4, confirmedRefreshFrom: 5);
        Assert.True(throttle.ShouldScan(3, 3, "later", 2, 105, 4));
        throttle.InvalidateScan();
        throttle.ObserveShop("later", 6, confirmedRefreshFrom: 7);
        Assert.True(throttle.ShouldScan(3, 3, "later", 2, 106, 6));
    }

    [Fact]
    public void UnknownSaleBalanceIsRelearnedOnceAndNextSaleTriggersScan()
    {
        var throttle = new AlphaArkFieldThrottle();
        throttle.RecordScan("shop", 1, 10, 3);
        throttle.CommitScan();
        throttle.SyncVerifiedDeploy(1, 11, money: null);
        throttle.ObserveShop("shop", 5, confirmedRefreshFrom: null);
        Assert.False(throttle.ShouldScan(2, 2, "shop", 1, 12, 5));
        throttle.ObserveShop("shop", 7, confirmedRefreshFrom: null);
        Assert.True(throttle.ShouldScan(2, 2, "shop", 1, 13, 7));
    }
}

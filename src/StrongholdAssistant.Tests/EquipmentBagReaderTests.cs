using System.Text.Json;
using ASPAssistant.Core.Models;
using ASPAssistant.Core.Services;
using OpenCvSharp;
using Xunit.Abstractions;

namespace StrongholdAssistant.Tests;

public sealed class EquipmentBagReaderTests(ITestOutputHelper output)
{
    private static string Data => Path.Combine(AppContext.BaseDirectory, "data");
    private static string RepoRoot => Path.GetFullPath(Path.Combine(Data, "..", "..", "..", "..", ".."));
    private static string IconsDir =>
        Directory.Exists(Path.Combine(AppContext.BaseDirectory, "ui", "assets", "data", "equipment"))
            ? Path.Combine(AppContext.BaseDirectory, "ui", "assets", "data", "equipment")
            : Path.Combine(RepoRoot, "src", "ui", "public", "assets", "data", "equipment");

    private static BoardProjection LoadProjection(string camera)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Data, "garrison_board_refs.json")));
        return new BoardProjection(doc.RootElement.GetProperty("cameras").GetProperty(camera).EnumerateArray()
            .Select(v => ((v[0][0].GetDouble(), v[0][1].GetDouble()), (v[1][0].GetDouble(), v[1][1].GetDouble()))).ToArray());
    }

    private static void PasteWebpIcon(Mat canvas, string name, double cx, double cy, int maxSide)
    {
        string path = Path.Combine(IconsDir, $"{name}.webp");
        using var raw = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Unchanged);
        Cv2.Split(raw, out Mat[] ch);
        try
        {
            using var alphaBin = new Mat();
            Cv2.Threshold(ch[3], alphaBin, 128, 255, ThresholdTypes.Binary);
            using var nz = new Mat();
            Cv2.FindNonZero(alphaBin, nz);
            var bb = Cv2.BoundingRect(nz);
            using var bgrAll = new Mat();
            Cv2.Merge([ch[0], ch[1], ch[2]], bgrAll);
            using var cropBgr = new Mat(bgrAll, bb);
            using var cropMask = new Mat(alphaBin, bb);
            double aspect = bb.Width / (double)bb.Height;
            int nw = aspect >= 1 ? maxSide : Math.Max(8, (int)Math.Round(maxSide * aspect));
            int nh = aspect >= 1 ? Math.Max(8, (int)Math.Round(maxSide / aspect)) : maxSide;
            using var rtBgr = new Mat();
            using var rtMask = new Mat();
            Cv2.Resize(cropBgr, rtBgr, new Size(nw, nh), 0, 0, InterpolationFlags.Area);
            Cv2.Resize(cropMask, rtMask, new Size(nw, nh), 0, 0, InterpolationFlags.Nearest);
            var dstRect = new Rect((int)Math.Round(cx - nw / 2.0), (int)Math.Round(cy - nh / 2.0), nw, nh);
            using var roi = new Mat(canvas, dstRect);
            rtBgr.CopyTo(roi, rtMask);
        }
        finally
        {
            foreach (var c in ch) c.Dispose();
        }
    }

    [Fact]
    public void SyntheticWoodenRow_IdentifiesMultipleIconsAndIgnoresEmptySlots()
    {
        using var reader = new EquipmentBagReader(Data, IconsDir);
        Assert.True(reader.LoadedIconCount >= 70);

        var proj = LoadProjection("expanded");
        using var canvas = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(72, 90, 112));
        var targets = new (int Slot, string Name)[]
        {
            (0, "随身身份牌"),
            (2, "盟约之币"),
            (4, "虹彩活血饮料")
        };
        foreach (var (slot, name) in targets)
        {
            var pt = proj.Project(slot + 1.5, 4.22);
            var ptL = proj.Project(slot + 1.0, 4.22);
            var ptR = proj.Project(slot + 2.0, 4.22);
            int iconSize = (int)Math.Round(Math.Abs(ptR.X - ptL.X) * 1920 * 0.70);
            PasteWebpIcon(canvas, name, pt.X * 1920, pt.Y * 1080, iconSize);
        }

        var diag = new List<BagSlotDiagnostic>();
        var result = reader.Read(canvas, proj, diagnostics: diag);
        foreach (var d in diag)
            output.WriteLine($"slot={d.Slot} occ={d.Occupied} occl={d.Occluded} edge={d.EdgeEnergy:F1} std={d.ColorStd:F1} score={d.Score:F1} top={d.TopName}:{d.TopScore:F3} gap={d.Gap:F3}");

        Assert.Equal(3, result.Length);
        foreach (var (slot, name) in targets)
        {
            var found = Assert.Single(result, r => r.Slot == slot);
            Assert.Equal(name, found.Name);
            Assert.False(found.Occluded);
        }
        Assert.DoesNotContain(result, r => r.Slot is 1 or 3);
    }

    [Fact]
    public void BenchOcclusionMarksOnlyCoveredSlotAsOccluded()
    {
        using var reader = new EquipmentBagReader(Data, IconsDir);
        var proj = LoadProjection("expanded");
        using var canvas = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(72, 90, 112));
        var s3 = proj.Project(4.5, 4.22);
        // 模拟整备格站在槽位 3 正下方 (|dx|<=72, by+18-175 <= cy <= by+18+20)。
        var result = reader.Read(canvas, proj, occupiedBenchFeet: [(s3.X * 1920, s3.Y * 1080 + 135)]);
        var occluded = Assert.Single(result);
        Assert.Equal(3, occluded.Slot);
        Assert.True(occluded.Occluded);
        Assert.Null(occluded.Name);
    }

    [Fact]
    public void MissingIconsDirectory_DegradesGracefullyWithoutCrashing()
    {
        string emptyDir = Path.Combine(Path.GetTempPath(), $"sa-no-icons-{Guid.NewGuid():N}");
        Directory.CreateDirectory(emptyDir);
        try
        {
            using var reader = new EquipmentBagReader(Data, emptyDir);
            Assert.Equal(0, reader.LoadedIconCount);
            var proj = LoadProjection("expanded");
            using var canvas = new Mat(1080, 1920, MatType.CV_8UC3, new Scalar(72, 90, 112));
            var s1 = proj.Project(2.5, 4.22);
            PasteWebpIcon(canvas, "随身身份牌", s1.X * 1920, s1.Y * 1080, 78);
            var result = reader.Read(canvas, proj);
            var slot = Assert.Single(result);
            Assert.Equal(1, slot.Slot);
            Assert.Null(slot.Name);
            Assert.False(slot.Occluded);
        }
        finally
        {
            Directory.Delete(emptyDir, true);
        }
    }

    private sealed class NativeMuMuTheoryAttribute : TheoryAttribute
    {
        public NativeMuMuTheoryAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MUMU_FRAMES_DIR")))
                Skip = "Set MUMU_FRAMES_DIR to run native MuMu frame tests.";
        }
    }

    [NativeMuMuTheory]
    [InlineData("mumu_live_r4_shop.png", true)]
    [InlineData("mumu_live_r4_loop.png", true)]
    [InlineData("mumu_live_1046.png", false)]
    public void NativeMuMuFrames_IdentifyIdTagAndRejectEmptyAndSummonSlots(string fileName, bool shopExpanded)
    {
        string framePath = Path.Combine(Environment.GetEnvironmentVariable("MUMU_FRAMES_DIR")!, fileName);

        using var reader = new EquipmentBagReader(Data, IconsDir);
        var br = new BoardRecognizer(Data);
        byte[] bytes = File.ReadAllBytes(framePath);
        using var img = Cv2.ImDecode(bytes, ImreadModes.Color);
        var detailed = br.RecognizeDetailed(bytes, null);
        var proj = detailed.Match?.Projection ?? LoadProjection(shopExpanded ? "expanded" : "collapsed");

        var diag = new List<BagSlotDiagnostic>();
        var result = reader.Read(img, proj, diagnostics: diag);
        output.WriteLine($"=== {fileName} (expanded={shopExpanded}, board={detailed.Match?.MapId}/{detailed.Match?.Camera}) ===");
        foreach (var d in diag)
            output.WriteLine($"  slot={d.Slot} pt=({d.CenterX:F1},{d.CenterY:F1}) tileW={d.TileWidth:F1} edge={d.EdgeEnergy:F1} std={d.ColorStd:F1} score={d.Score:F1} occ={d.Occupied} occl={d.Occluded} top={d.TopName}:{d.TopScore:F3} gap={d.Gap:F3} matched={d.MatchedName ?? "NONE"}");

        Assert.DoesNotContain(result, r => r.Slot is 0 or 1 or 2);
        var slot3 = Assert.Single(result, r => r.Slot == 3);
        Assert.Equal("随身身份牌", slot3.Name);
        Assert.False(slot3.Occluded);
        Assert.DoesNotContain(result, r => r.Slot == 4 && r.Name is not null);
    }
}

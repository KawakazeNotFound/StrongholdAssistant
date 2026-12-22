// 颜色采样、距离截断与裁剪均值改编自 bingyunhe/asp-assistant-arknights BoardRecognizer.cs（Apache-2.0）。
// 2026-12-09：亮色棋盘对准后重新估计偏色，用最接近参考色的一半采样复核（#22）。
// 2026-12-08：普通棋盘整体变亮时复核地图分差和投影，保留最终位置的原始颜色分。
// 2026-11-19：联机首领展开镜头两侧难以区分时等待下一帧，避免整局锁错方向。
// 2026-11-17：宽高屏共用场上画幅转换，投影还原到原截图；采样明确使用像素单位。
// 2026-11-17：普通回合允许有界的整体偏色，保留原始地图区分度和投影拟合。
// 2026-11-15：首领回合使用本局地图，比较两侧镜头并排除地形变化格。
// 2026-11-13：支持现有 PNG 截图；按画面拟合镜头的缩放与偏移，输出关卡地图 id 和投影。
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using ASPAssistant.Core.Models;

namespace ASPAssistant.Core.Services;

public sealed record BoardRecognition(BoardMatch? Match, string MapId, BoardCamera Camera,
    double Score, double? Gap, string? Rejection, int Width, int Height, double? LeftScore = null, double? RightScore = null);

public sealed class BoardRecognizer
{
    private readonly Dictionary<BoardCamera, ((double, double) Grid, (double, double) Screen)[]> _corners;
    private readonly Dictionary<string, Dictionary<BoardCamera, byte[][]>> _references;

    private readonly Dictionary<BoardCamera, ((double, double) Grid, (double, double) Screen)[]> _bossCorners;
    private readonly Dictionary<string, Dictionary<string, HashSet<(int Col, int Row)>>> _bossExcluded;

    public BoardRecognizer(string directory)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "garrison_board_refs.json")));
        static BoardCamera Camera(string s) => s == "expanded" ? BoardCamera.Expanded : BoardCamera.Collapsed;
        _corners = doc.RootElement.GetProperty("cameras").EnumerateObject().ToDictionary(p => Camera(p.Name),
            p => p.Value.EnumerateArray().Select(v =>
                ((v[0][0].GetDouble(), v[0][1].GetDouble()), (v[1][0].GetDouble(), v[1][1].GetDouble()))).ToArray());
        _bossCorners = doc.RootElement.GetProperty("bossCameras").EnumerateObject().ToDictionary(p => Camera(p.Name),
            p => p.Value.EnumerateArray().Select(v =>
                ((v[0][0].GetDouble(), v[0][1].GetDouble()), (v[1][0].GetDouble(), v[1][1].GetDouble()))).ToArray());
        _bossExcluded = doc.RootElement.GetProperty("bossTerrain").EnumerateObject().ToDictionary(p => p.Name,
            p => new[] { "left", "right" }.ToDictionary(side => side, side => ChangedCells(p.Value, side)));
        _references = doc.RootElement.GetProperty("maps").EnumerateObject().ToDictionary(p => p.Name,
            p => p.Value.EnumerateObject().ToDictionary(c => Camera(c.Name), c => c.Value.EnumerateArray()
                .Select(v => v.EnumerateArray().Select(n => n.GetByte()).ToArray()).ToArray()));
    }

    public BoardMatch? Recognize(byte[] image) => Recognize(image, null, null);

    // 已知地图后只拟合目标镜头，舍弃偏差最大的三成采样，避免覆盖线拉偏投影。
    public BoardMatch? Recognize(byte[] image, string? mapId, BoardCamera? targetCamera)
        => RecognizeDetailed(image, mapId, targetCamera).Match;

    public BoardRecognition RecognizeDetailed(byte[] image, string? mapId = null, BoardCamera? targetCamera = null, bool bossRound = false, string? playerSide = null)
    {
        using var stream = new MemoryStream(image);
        using var original = new Bitmap(stream);
        var (boardFrame, viewport) = FieldReader.NormalizeBoardViewport(image, original.Width, original.Height);
        using var boardStream = new MemoryStream(boardFrame);
        using var source = new Bitmap(boardStream);
        // 与上游 400 像素宽的颜色样本保持相同采样面积，避免分辨率影响边界颜色。
        using var bitmap = new Bitmap(400, (int)Math.Round(source.Height * 400.0 / source.Width), PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bitmap)) g.DrawImage(source, new Rectangle(0, 0, bitmap.Width, bitmap.Height), new Rectangle(0, 0, source.Width, source.Height), GraphicsUnit.Pixel);
        var pixels = new Pixels(bitmap);
        bool boss = bossRound && mapId is not null;
        // 已缓存的侧边只在看不清防守门时沿用。
        string? gateSide = boss ? pixels.DefenseGateSide() : null;
        if (playerSide is not null && gateSide is not null) playerSide = gateSide;
        var candidates = FindFits(pixels, mapId, targetCamera, boss, playerSide);
        double Rank(Fit fit) => mapId is null ? fit.Full : fit.Trimmed;
        // 蓝色防守门随玩家侧镜像，地板颜色则可能近似对称。只在两侧中恰有一扇门时采信。
        var winner = candidates.Where(f => gateSide is null || f.Side == gateSide).MinBy(Rank)!;
        double? gap = mapId is null ? candidates.Where(f => f.Map != winner.Map).Min(f => f.Full) - winner.Full : null;
        bool colorMatch = winner.Trimmed <= (boss ? 40 : 11);
        if (!boss && !colorMatch)
        {
            var reference = Reference(winner.Map, winner.Camera);
            var samples = Sample(pixels, winner.Projection, null);
            var offset = MedianOffset(samples, reference);
            if (!(gap < 5) && offset.Sum(value => value * value) <= 20 * 20)
                colorMatch = Distance(samples, reference, null, offset).Trimmed <= 11;
            // 棋盘变亮会拉偏原始投影，干员遮挡又会影响偏色估计。
            if (!colorMatch && BrightRefit(pixels, samples, reference, offset, winner, targetCamera) is { } bright)
            {
                winner = bright.Fit;
                gap = mapId is null ? bright.Margin : null;
                colorMatch = true;
            }
        }
        string? rejection = !colorMatch ? (boss ? "score>40" : "score>11") : gap < 5 ? "gap<5" : null;
        double? left = boss ? candidates.Where(f => f.Side == "left").Min(f => (double?)f.Trimmed) : null;
        double? right = boss ? candidates.Where(f => f.Side == "right").Min(f => (double?)f.Trimmed) : null;
        if (rejection is null && gateSide is null && winner.Camera == BoardCamera.Expanded && left is { } l && right is { } r
            && !CanConfirmBossSide(l, r))
            rejection = "首领左右侧分差不足";
        var projection = winner.Projection;
        if (viewport.Width != 1 || viewport.Height != 1)
            projection = new BoardProjection(new[] { (0d, 0d), (7d, 0d), (7d, 5d), (0d, 5d) }.Select(p =>
            {
                var point = winner.Projection.Project(p.Item1, p.Item2);
                return (p, (viewport.X + point.X * viewport.Width, viewport.Y + point.Y * viewport.Height));
            }).ToArray());
        BoardMatch? match = rejection is null ? new(winner.Map, winner.Camera, projection, winner.Trimmed, winner.Side) : null;
        return new(match, winner.Map, winner.Camera, winner.Trimmed, gap, rejection, original.Width, original.Height, left, right);
    }

    /// <summary>
    /// 仅在已通过回合数确认为首领回合（如第 14/15 回合）且尚未锁定普通回合 mapId（例如中途重启接入）时调用：
    /// 逐图使用各自的首领排除格集合（_bossExcluded）与蓝门侧向进行匹配，同时要求 score &lt;= 40 且跨图分差 &gt;= 4，
    /// 避免普通回合误用首领阈值或首领回合猜错地图。
    /// </summary>
    public BoardRecognition RecognizeBossWithoutMap(byte[] image, BoardCamera? targetCamera = null, string? playerSide = null)
    {
        using var stream = new MemoryStream(image);
        using var original = new Bitmap(stream);
        var (boardFrame, viewport) = FieldReader.NormalizeBoardViewport(image, original.Width, original.Height);
        using var boardStream = new MemoryStream(boardFrame);
        using var source = new Bitmap(boardStream);
        using var bitmap = new Bitmap(400, (int)Math.Round(source.Height * 400.0 / source.Width), PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bitmap)) g.DrawImage(source, new Rectangle(0, 0, bitmap.Width, bitmap.Height), new Rectangle(0, 0, source.Width, source.Height), GraphicsUnit.Pixel);
        var pixels = new Pixels(bitmap);
        string? gateSide = pixels.DefenseGateSide();
        if (playerSide is not null && gateSide is not null) playerSide = gateSide;

        // 第一阶段：保留防守门外侧背景与玩家半区地板（col -1..4, row 0..3），仅排除右侧首领躯干（col 5..7）与装备行（row 4），
        // 避免首领身体颜色偏向某张深色地图，再以 Trimmed 剔除我方干员遮挡，公平选出最匹配地图。
        var bossAreaExcluded = new HashSet<(int Col, int Row)>();
        for (int r = 0; r <= 4; r++)
            for (int c = -1; c <= 7; c++)
                if (c > 4 || r > 3)
                    bossAreaExcluded.Add((c, r));

        var allFits = new List<Fit>();
        foreach (var side in playerSide is null ? new[] { "left", "right" } : [playerSide])
        foreach (var camera in _corners.Keys.Where(c => targetCamera is null || c == targetCamera))
        {
            var corners = side == "right" ? _bossCorners[camera] : _corners[camera];
            for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                {
                    var projection = new BoardProjection(corners.Select(p => (p.Grid,
                        ((p.Screen.Item1 - .5) + .5 + x * .005 / 3,
                         (p.Screen.Item2 - .5) * 225 / pixels.Height + .5 + y * .005 / 3))).ToArray());
                    var samples = Sample(pixels, projection, bossAreaExcluded);
                    foreach (var map in _references.Keys)
                    {
                        var reference = Reference(map, camera);
                        var (full, trimmed) = Distance(samples, reference, bossAreaExcluded, null);
                        allFits.Add(new Fit(map, camera, projection, full, trimmed, 1, x * .005 / 3, y * .005 / 3, side));
                    }
                }
        }

        var eligible = allFits.Where(f => gateSide is null || f.Side == gateSide).ToList();
        if (eligible.Count == 0) eligible = allFits;
        var bestByMap = eligible
            .GroupBy(f => f.Map, StringComparer.Ordinal)
            .Select(g => g.MinBy(f => f.Trimmed)!)
            .OrderBy(f => f.Trimmed)
            .ToArray();
        var top = bestByMap[0];
        double? gap = bestByMap.Length > 1 ? bestByMap[1].Trimmed - top.Trimmed : null;
        if (top.Trimmed > 40 || gap < 2.5)
        {
            string rej = top.Trimmed > 40 ? "score>40" : "gap<2.5";
            return new(null, top.Map, top.Camera, top.Trimmed, gap, rej, original.Width, original.Height);
        }
        // 第二阶段：复用官方单图首领精拟合（含 _bossExcluded 与左右侧分差校验），保证输出投影与已知 mapId 路径完全一致。
        var refined = RecognizeDetailed(image, top.Map, top.Camera, bossRound: true, playerSide: gateSide ?? playerSide);
        return refined with { Gap = gap };
    }

    // 每轮用同一个偏色重拟合所有地图，再在最佳投影处估计偏色。已知地图也要能和其他地图拉开分差。
    private (Fit Fit, double Margin)? BrightRefit(Pixels pixels, byte[][] samples, byte[][] reference, int[] median,
        Fit winner, BoardCamera? targetCamera)
    {
        static bool InRange(int[] offset) => offset.All(value => value is >= 0 and <= 30);
        static int[] Estimate(byte[][] colors, byte[][] expected, int[] medianOffset)
        {
            var robust = RobustOffset(colors, expected, medianOffset);
            // 投影偏离较远时，部分采样可能恰好接近另一种颜色。此时沿用全部采样的中位数。
            return InRange(robust) ? robust : medianOffset;
        }
        var offset = Estimate(samples, reference, median);
        if (!InRange(offset)) return null;
        var corrected = FindFits(pixels, null, targetCamera, false, null, offset);
        var best = corrected.MinBy(fit => fit.Full)!;
        for (int round = 0; round < 3; round++)
        {
            var bestSamples = Sample(pixels, best.Projection, null);
            var bestReference = Reference(best.Map, best.Camera);
            var next = Estimate(bestSamples, bestReference, MedianOffset(bestSamples, bestReference));
            if (next.SequenceEqual(offset) || !InRange(next)) break;
            offset = next;
            corrected = FindFits(pixels, null, targetCamera, false, null, offset);
            best = corrected.MinBy(fit => fit.Full)!;
        }
        double margin = corrected.Where(fit => fit.Map != best.Map).Min(fit => fit.Full) - best.Full;
        // 开场巡览也能看清同图地板，但镜头有整档平移。额外校色只采信居中休整镜头的细调范围。
        bool centered = Math.Abs(best.X) < .025 / 2 && Math.Abs(best.Y) < .03 / 2;
        if (offset.Max() < 12 || !centered || best.Map != winner.Map || best.Camera != winner.Camera || margin < 5)
            return null;
        var aligned = Sample(pixels, best.Projection, null);
        if (Distance(aligned, reference, null, offset, .5).Trimmed > 11) return null;
        // 对外报告最终投影处未经校色的原始分。
        return (best with { Trimmed = Distance(aligned, reference, null).Trimmed }, margin);
    }

    private byte[][] Reference(string map, BoardCamera camera)
    {
        // m01 上游只有展开镜头样本；两镜头采同一格，沿用上游的跨镜头颜色复用。
        var references = _references[map];
        return references.GetValueOrDefault(camera) ?? references.Values.First();
    }

    private List<Fit> FindFits(Pixels pixels, string? mapId, BoardCamera? targetCamera,
        bool boss, string? playerSide, int[]? offset = null)
    {
        var candidates = new List<Fit>();
        foreach (var side in boss ? (playerSide is null ? new string?[] { "left", "right" } : [playerSide]) : [null])
        foreach (var camera in _corners.Keys.Where(c => targetCamera is null || c == targetCamera))
        {
            var corners = side == "right" ? _bossCorners[camera] : _corners[camera];
            var excluded = boss ? _bossExcluded[mapId!][side!] : null;
            Fit? best = null;
            // 以宽度保持 3D 场景比例；其余偏移与尺度直接从棋盘颜色样本拟合。
            if (boss)
            {
                // 首领镜头保留基础标定尺度，只在普通细调步长内平移。
                for (int x = -1; x <= 1; x++)
                    for (int y = -1; y <= 1; y++)
                        Evaluate(1, x * .005 / 3, y * .005 / 3);
            }
            else
            {
                for (int s = -1; s <= 2; s++)
                    for (int x = -1; x <= 1; x++)
                        for (int y = -1; y <= 1; y++)
                            Evaluate(1 + s * .08, x * .025, y * .03);
                foreach (var step in new[] { .02, .005 })
                {
                    var center = best!;
                    for (int s = -1; s <= 1; s++)
                        for (int x = -1; x <= 1; x++)
                            for (int y = -1; y <= 1; y++)
                                Evaluate(center.Scale + s * step, center.X + x * step / 3, center.Y + y * step / 3);
                }
            }
            void Evaluate(double scale, double dx, double dy)
            {
                var projection = new BoardProjection(corners.Select(p => (p.Grid,
                    ((p.Screen.Item1 - .5) * scale + .5 + dx,
                     (p.Screen.Item2 - .5) * scale * 225 / pixels.Height + .5 + dy))).ToArray());
                var samples = Sample(pixels, projection, excluded);
                foreach (var map in _references.Keys.Where(map => mapId is null || map == mapId))
                {
                    var reference = Reference(map, camera);
                    var (full, trimmed) = Distance(samples, reference, excluded, offset);
                    var fit = new Fit(map, camera, projection, full, trimmed, scale, dx, dy, side);
                    candidates.Add(fit);
                    if (best is null || Rank(fit) < Rank(best)) best = fit;
                }
            }
        }
        double Rank(Fit fit) => mapId is null ? fit.Full : fit.Trimmed;
        return candidates;
    }

    internal static bool CanConfirmBossSide(double left, double right) => Math.Abs(left - right) >= 3;

    private sealed record Fit(string Map, BoardCamera Camera, BoardProjection Projection,
        double Full, double Trimmed, double Scale, double X, double Y, string? Side);

    private static byte[][] Sample(Pixels px, BoardProjection projection, HashSet<(int Col, int Row)>? excluded)
    {
        var samples = new List<byte[]>();
        for (int r = 0; r <= 4; r++)
            for (int c = -1; c <= 7; c++)
                foreach (var (sx, sy) in new[] { (.32, .72), (.72, .32) })
                {
                    if (excluded?.Contains((c, r)) == true) { samples.Add([]); continue; }
                    var (x, y) = projection.Project(c + sx, r + sy);
                    var (x2, _) = projection.Project(c + sx + .1, r + sy);
                    samples.Add(px.Mean((int)(x * px.Width), (int)(y * px.Height), Math.Max(2, (int)(Math.Abs(x2 - x) * px.Width))));
                }
        return samples.ToArray();
    }

    // 常规颜色分取距离最小的七成采样，亮色复核取五成。
    private static (double Full, double Trimmed) Distance(byte[][] a, byte[][] b, HashSet<(int Col, int Row)>? excluded, int[]? offset = null,
        double keep = .7)
    {
        int red = offset?[0] ?? 0, green = offset?[1] ?? 0, blue = offset?[2] ?? 0;
        var distances = a.Select((p, i) => (p, i))
            .Where(v => excluded?.Contains((v.i / 2 % 9 - 1, v.i / 18)) != true)
            .Select(v => { var (p, i) = v; return Math.Min(45, Math.Sqrt(
            Math.Pow(p[0] - b[i][0] - red, 2) + Math.Pow(p[1] - b[i][1] - green, 2) + Math.Pow(p[2] - b[i][2] - blue, 2))); }).ToArray();
        double full = distances.Average();
        Array.Sort(distances);
        return (full, distances.Take((int)(distances.Length * keep)).Average());
    }

    private static int[] MedianOffset(byte[][] samples, byte[][] reference)
        => Enumerable.Range(0, 3).Select(channel => samples
            .Select((sample, i) => sample[channel] - reference[i][channel])
            .Order().ElementAt(samples.Length / 2)).ToArray();

    // 从全部采样的中位偏色起步，只取残差最小的一半重新估计，减少干员和血条遮挡的影响。
    private static int[] RobustOffset(byte[][] samples, byte[][] reference, int[] offset)
    {
        for (int round = 0; round < 6; round++)
        {
            var current = offset;
            var kept = Enumerable.Range(0, samples.Length)
                .OrderBy(i => Enumerable.Range(0, 3).Sum(c => Math.Pow(samples[i][c] - reference[i][c] - current[c], 2)))
                .Take(samples.Length / 2).ToArray();
            var next = Enumerable.Range(0, 3).Select(c => kept
                .Select(i => samples[i][c] - reference[i][c]).Order().ElementAt(kept.Length / 2)).ToArray();
            if (next.SequenceEqual(offset)) break;
            offset = next;
        }
        return offset;
    }

    // 数据来自地图文件；行 -1..4、列 -1..7，位 0 表示可走，位 1 表示有预置物（含隐藏）。
    public static HashSet<(int Col, int Row)> ChangedCells(JsonElement terrain, string side)
    {
        var normal = terrain.GetProperty("normal");
        var boss = terrain.GetProperty(side);
        var changed = new HashSet<(int, int)>();
        for (int r = 0; r < 6; r++)
            for (int c = 0; c < 9; c++)
                if (normal[r][c].GetInt32() != boss[r][c].GetInt32()
                    || ((normal[r][c].GetInt32() | boss[r][c].GetInt32()) & 2) != 0)
                    changed.Add((c - 1, r - 1));
        return changed;
    }

    private sealed class Pixels
    {
        private readonly byte[] _bytes;
        private readonly int _stride;
        public int Width { get; }
        public int Height { get; }
        public Pixels(Bitmap bitmap)
        {
            Width = bitmap.Width; Height = bitmap.Height;
            var data = bitmap.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            _stride = data.Stride;
            _bytes = new byte[_stride * Height];
            Marshal.Copy(data.Scan0, _bytes, 0, _bytes.Length);
            bitmap.UnlockBits(data);
        }

        public string? DefenseGateSide()
        {
            // 在 400 像素宽的标准图上找蓝门上下两条横边。单条血条、侧栏和顶部图标不作判据。
            bool left = HasGate(70, 170), right = HasGate(218, 320);
            return left == right ? null : left ? "left" : "right";
        }

        private bool HasGate(int start, int end)
        {
            bool Cyan(int x, int y)
            {
                int i = y * _stride + x * 3;
                int b = _bytes[i], g = _bytes[i + 1], r = _bytes[i + 2];
                return b > 145 && g > 100 && b - r > 55 && g - r > 30;
            }
            var lines = new List<(int X, int Y, int Length)>();
            for (int y = Height / 3; y < Height * 3 / 4; y++)
            {
                int length = 0;
                for (int x = start; x <= end; x++)
                {
                    if (Cyan(x, y)) { length++; continue; }
                    if (length is >= 20 and <= 38)
                    {
                        int center = x - length / 2;
                        foreach (var line in lines)
                        {
                            int height = y - line.Y;
                            if (Math.Abs(line.X - center) > 5 || Math.Abs(line.Length - length) > 5
                                || height < length * .65 || height > length) continue;
                            // 两排干员的血条也可能上下平行，蓝门两侧还有连续的竖框。
                            int connected = 0;
                            for (int dy = 1; dy < height; dy++)
                            {
                                int left = line.X - line.Length / 2;
                                left += (x - length - left) * dy / height;
                                if (Cyan(left - 1, line.Y + dy) || Cyan(left, line.Y + dy) || Cyan(left + 1, line.Y + dy)) connected++;
                            }
                            if (connected > height * .6) return true;
                        }
                        lines.Add((center, y, length));
                    }
                    length = 0;
                }
            }
            return false;
        }
        public byte[] Mean(int x, int y, int radius)
        {
            int r = 0, g = 0, b = 0, n = 0;
            for (int yy = Math.Max(0, y - radius); yy <= Math.Min(Height - 1, y + radius); yy++)
                for (int xx = Math.Max(0, x - radius); xx <= Math.Min(Width - 1, x + radius); xx++)
                {
                    int i = yy * _stride + xx * 3;
                    b += _bytes[i]; g += _bytes[i + 1]; r += _bytes[i + 2]; n++;
                }
            return n == 0 ? [0, 0, 0] : [(byte)(r / n), (byte)(g / n), (byte)(b / n)];
        }
    }
}

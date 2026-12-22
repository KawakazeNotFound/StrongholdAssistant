using System.Text;
using System.Text.Json;

namespace ASPAssistant.Core.Services;

public sealed record AdaptChoice(string Id, string Name, string Desc, int? Tier, string? Enemy = null);
public sealed record AdaptReading(string Family, AdaptChoice?[] Cards, bool IsCoop = false, bool?[]? Availability = null);

public sealed class AdaptReader(IOcrEngine ocr, JsonElement catalog, AdaptChoice[] tactics)
{
    private readonly AdaptChoice[] _items = catalog.GetProperty("equipment").EnumerateArray()
        .Where(e => e.TryGetProperty("itemId", out _))
        .Select(e => new AdaptChoice(e.GetProperty("itemId").GetString()!, e.GetProperty("name").GetString()!,
            e.GetProperty("normal").GetString()!, e.GetProperty("tier").GetInt32())).ToArray();
    private readonly AdaptChoice[] _bounties = catalog.GetProperty("bounties").EnumerateArray()
        .Select(e => new AdaptChoice(e.GetProperty("id").GetString()!, e.GetProperty("name").GetString()!,
            e.GetProperty("text").GetString()!, e.GetProperty("grade").Deserialize<int?>() ?? Math.Clamp(e.GetProperty("coin").GetInt32(), 1, 3),
            e.GetProperty("enemyName").GetString())).ToArray();

    private const int MinTitleFallbackLength = 3;
    private const int MaxTitleFallbackExtraChars = 4;

    private static readonly (string Text, string Family)[] TitleFamilies =
        [("悬赏决策", "bounty"), ("道具补给", "supply"), ("机密商店", "shop"), ("战术决策", "tactic")];

    public static bool TitleVisible(System.Drawing.Bitmap frame)
    {
        double s = Math.Min(frame.Width / 1920d, frame.Height / 1080d);
        int total = 0, count = 0, dark = 0, cyanCols = 0;
        for (int x = 220; x < 560; x += 10)
        {
            bool colHasCyan = false;
            for (int y = 42; y < 118; y += 8)
            {
                total++;
                var p = frame.GetPixel((int)(x * s), (int)(y * s));
                // Closure 标题为亮青色 (RGB ~7,209,255)，Terminal 标题为亮薄荷青 (RGB ~27,255,191)。
                if (p.G > 125 && p.B > 80 && p.G - p.R > 40) { count++; colHasCyan = true; }
                if (p.G < 65 && p.R < 65 && p.B < 65) dark++;
            }
            if (colHasCyan) cyanCols++;
        }
        return count >= 18 && dark >= 100 && cyanCols >= 12 && count <= total * 2 / 3;
    }

    private static string Series(string name) => name.TrimEnd('I', '!', '1', '|');

    // 档位的细竖线常丢笔；通用悬赏按系列名匹配，再由正文敌名消歧。
    private static bool MatchesCardName(string family, string readName, string catalogName) =>
        family == "bounty" && readName.StartsWith("悬赏", StringComparison.Ordinal)
            ? Series(Normalize(catalogName)) == Series(readName)
            : Normalize(catalogName) == readName;

    private static string Normalize(string s) => string.Concat(s.Normalize(NormalizationForm.FormKC)
        .Where(c => !char.IsWhiteSpace(c))).Replace("“", "").Replace("”", "").Replace("\"", "")
        .Replace("·", "").Replace("•", "").Replace("・", "").Replace("異", "异");

    public async Task<AdaptReading?> ReadAsync(byte[] frame, int width, int height, bool solo)
    {
        double scale = Math.Min(width / 1920d, height / 1080d);
        List<OcrTextResult>? observations = solo ? null : [];
        async Task<string> Read(int x, int y, int w, int h)
        {
            var lines = await ocr.RecognizeRegionAsync(frame, (int)(x*scale), (int)(y*scale),
                (int)(w*scale), (int)(h*scale));
            observations?.AddRange(lines);
            return Normalize(string.Concat(lines.OrderBy(l => l.Box.Y / (int)Math.Max(1, 12*scale))
                .ThenBy(l => l.Box.X).Select(l => l.Text)));
        }
        var header = await ocr.RecognizeRegionAsync(frame, (int)(195*scale), (int)(20*scale),
            (int)(420*scale), (int)(108*scale));
        var ordered = header.OrderBy(l => l.Box.X).ToArray();
        OcrTextResult? title = null;
        string? family = null;
        foreach (var line in ordered)
        {
            string norm = Normalize(line.Text);
            var exact = TitleFamilies.FirstOrDefault(t => norm == t.Text);
            if (exact.Family is not null) { title = line; family = exact.Family; break; }
        }
        if (family is null)
        {
            foreach (var line in ordered)
            {
                string norm = Normalize(line.Text);
                if (norm.Length < MinTitleFallbackLength) continue;
                var contained = TitleFamilies.FirstOrDefault(t =>
                    norm.Length <= t.Text.Length + MaxTitleFallbackExtraChars
                    && norm.Contains(t.Text, StringComparison.Ordinal));
                if (contained.Family is not null) { title = line; family = contained.Family; break; }
            }
        }
        if (family is null) return null;
        var cards = new AdaptChoice?[solo ? 3 : 6];
        var pool = family switch { "bounty" => _bounties, "tactic" => tactics, _ => _items };
        // 三种主题的卡面围绕屏幕中心缩放；用标题左沿定位横向缩放。
        double titleX = title!.Box.X / scale;
        double span = titleX < 232 ? .94 : titleX > 256 ? 1.11 : 1;
        int X(int x) => (int)(960 + (x - 960) * span);
        int rowShift = 0;
        if (solo)
        {
            // 三选一没有实图可标定纵坐标。至少两个不同列的表内牌名共线才定位这一行。
            var anchors = new List<(int Column, int Y)>();
            for (int col = 0; col < 3; col++)
            {
                int x = X(476 + col*462), right = X(719 + col*462);
                var lines = await ocr.RecognizeRegionAsync(frame, (int)(x*scale), (int)(150*scale),
                    (int)((right-x)*scale), (int)(700*scale));
                foreach (var line in lines)
                {
                    string name = Normalize(line.Text);
                    // 效果正文会引用其他装备；牌名字号更大，忽略正文小字。
                    if (line.Box.H >= 27*scale && pool.Any(c => MatchesCardName(family, name, c.Name)))
                        anchors.Add((col, (int)((line.Box.Y + line.Box.H/2)/scale)));
                }
            }
            var rows = anchors.Where(a => anchors.Any(b => b.Column != a.Column && Math.Abs(a.Y-b.Y) <= 24))
                .Select(a => a.Y).ToArray();
            if (rows.Length == 0 || rows.Max()-rows.Min() > 48) return new(family, cards);
            rowShift = (int)rows.Average() - 259;
        }
        var samples = new CardSample?[cards.Length];
        using var stream = solo || frame.Length == 0 ? null : new MemoryStream(frame, writable: false);
        using var image = stream is null ? null : new System.Drawing.Bitmap(stream);
        for (int i = 0; i < cards.Length; i++)
        {
            observations?.Clear();
            int dx = i % 3 * 462, dy = i / 3 * 401 + rowShift;
            int nameX = X(476 + dx);
            int y = family == "bounty" ? 195 : 213;
            string name = await Read(nameX, y + dy, X(719 + dx) - nameX, 303 - y);
            var matches = pool.Where(c => MatchesCardName(family, name, c.Name)).ToArray();
            string body = !solo || (family == "bounty" && matches.Length > 0)
                ? await Read(X(338 + dx), 307 + dy, X(717 + dx) - X(338 + dx), 178)
                : string.Empty;
            if (image is not null && observations is { Count: > 0 })
                samples[i] = Sample(image, observations, name + body);
            if (family == "bounty" && matches.Length > 0)
            {
                // 同名、同档悬赏可以指向不同敌人，用效果文字核对具体目标。
                matches = matches.Where(c => c.Enemy is { Length: > 0 } e && body.Contains(Normalize(e))).ToArray();
            }
            if (matches.Length == 1) cards[i] = matches[0];
        }
        if (solo) return new(family, cards);
        var reference = samples.OfType<CardSample>().Where(sample => !sample.LightOverlay).ToArray();
        double peak = reference.Select(sample => sample.P90).DefaultIfEmpty().Max();
        double mean = reference.Select(sample => sample.Mean).DefaultIfEmpty().Max();
        return new(family, cards, true, samples.Select(sample => sample?.IsAvailable(peak, mean)).ToArray());
    }

    // coop_support.py:243–254, _sample_card_coop_visual_stats and lines 871–919.
    private static readonly string[] TakenMarkers =
        ["已被选择", "已被选", "已选择", "已选定", "不可选", "已占用", "已领取", "已售罄", "已被队友", "他人已选"];

    private sealed record CardSample(bool Taken, double P90, double Mean, double Saturated,
        double Median, double LightGray, double Avatar, double Bright)
    {
        public bool LightOverlay => LightGray >= .42 && Median >= 100
            || LightGray >= .35 && Median >= 95 && Avatar >= .045;

        public bool IsAvailable(double peak, double mean) => !Taken && !LightOverlay
            && !(P90 < 145 && Saturated < .01 && Bright < .005)
            && !(peak >= 145 && P90 <= peak * .62 && Mean <= mean * .72);
    }

    private static CardSample? Sample(System.Drawing.Bitmap image, List<OcrTextResult> lines, string text)
    {
        int left = lines.Min(line => line.Box.X);
        int right = lines.Max(line => line.Box.X + line.Box.W);
        int top = lines.Min(line => line.Box.Y);
        int bottom = lines.Max(line => line.Box.Y + line.Box.H);
        if (text.Length < 2 || left < 0 || top < 0 || right > image.Width || bottom > image.Height
            || left >= right || top >= bottom) return null;
        int padX = Math.Max(6, (int)Math.Round((right - left) * .08));
        int padY = Math.Max(6, (int)Math.Round((bottom - top) * .12));
        int avatarLeft = Math.Max(0, right - Math.Max(55, (int)Math.Round(image.Width * .065)));
        int avatarRight = Math.Min(image.Width, right + Math.Max(18, (int)Math.Round(image.Width * .022)));
        int avatarTop = Math.Max(0, top - Math.Max(55, (int)Math.Round(image.Height * .105)));
        int avatarBottom = Math.Max(avatarTop + 1, top - Math.Max(6, (int)Math.Round(image.Height * .012)));
        int[] histogram = new int[256];
        int total = 0, bright = 0, saturated = 0, gray = 0, avatar = 0;
        long sum = 0;
        void Scan(int x0, int y0, int x1, int y1, bool isAvatar)
        {
            var area = System.Drawing.Rectangle.FromLTRB(x0, y0, x1, y1);
            var data = image.LockBits(area, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            try
            {
                byte[] row = new byte[area.Width * 3];
                for (int y = 0; y < area.Height; y++)
                {
                    System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                    for (int x = 0; x < row.Length; x += 3)
                    {
                        int value = Math.Max(row[x], Math.Max(row[x + 1], row[x + 2]));
                        int min = Math.Min(row[x], Math.Min(row[x + 1], row[x + 2]));
                        float saturation = value > 1 ? (float)(value - min) / value * 255 : 0;
                        if (isAvatar)
                        {
                            if (saturation >= 65 && value >= 90) avatar++;
                            continue;
                        }
                        histogram[value]++;
                        sum += value;
                        total++;
                        if (value >= 170) bright++;
                        if (saturation >= 45 && value >= 80) saturated++;
                        if (value is >= 120 and <= 220 && saturation < 30) gray++;
                    }
                }
            }
            finally { image.UnlockBits(data); }
        }
        Scan(Math.Max(0, left - padX), Math.Max(0, top - padY),
            Math.Min(image.Width, right + padX), Math.Min(image.Height, bottom + padY), false);
        Scan(avatarLeft, avatarTop, avatarRight, avatarBottom, true);
        int ValueAt(int ordinal)
        {
            int value = 0;
            while (ordinal >= histogram[value]) ordinal -= histogram[value++];
            return value;
        }
        double Percentile(double fraction)
        {
            double index = (total - 1) * fraction;
            int low = ValueAt((int)index);
            return low + (ValueAt((int)Math.Ceiling(index)) - low) * (index - (int)index);
        }
        return new(TakenMarkers.Any(marker => text.Contains(marker, StringComparison.Ordinal)),
            Percentile(.9), (double)sum / total, (double)saturated / total, Percentile(.5), (double)gray / total,
            (double)avatar / ((avatarRight - avatarLeft) * (avatarBottom - avatarTop)), (double)bright / total);
    }
}

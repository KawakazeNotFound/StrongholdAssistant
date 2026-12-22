using System.Drawing;

namespace ASPAssistant.Core.Services;

internal static class ScanHudPixels
{
    // 模式选择页右侧的青色开始按钮、金色标准模拟和绿色入门协议图标。
    internal static bool ModeMenu(Bitmap image)
    {
        Color At(double x, double y) => image.GetPixel((int)(image.Width * x), (int)(image.Height * y));
        static bool Green(Color c) => c.G > 120 && c.G > c.R + 65 && c.B > c.R + 50;
        var gold = At(.75, .65);
        return Green(At(.85, .90)) && Green(At(.96, .94)) && Green(At(.75, .82))
            && gold.R > 160 && gold.G > 95 && gold.B < gold.G / 2;
    }

    // 顶栏金色敌人图标及左侧青底回合数同时可见时，取数字字形做签名。
    // 图标会浮动，比较颜色面积；回合数用固定在面板上的暗色笔画。
    internal static byte[]? CombatRound(Bitmap image, out bool hasRoundBadge, double zoom = 1)
    {
        double scale = Math.Min(image.Width / 1920d, image.Height / 1080d) * zoom;
        int X(int x) => (int)(image.Width / 2d + x * scale);
        int Y(int y) => (int)(y * scale);
        int gold = 0, cyan = 0;
        for (int y = 10; y < 65; y += 3)
        for (int x = -80; x < -15; x += 3)
        {
            var c = image.GetPixel(X(x), Y(y));
            if (c.R > 160 && c.G > 95 && c.B < c.G * .6 && c.R >= c.G) gold++;
        }

        var glyph = new byte[20 * 12];
        int i = 0, ink = 0;
        for (int y = 31; y < 55; y += 2)
        for (int x = -212; x < -172; x += 2)
        {
            var c = image.GetPixel(X(x), Y(y));
            if (c.G > 130 && c.B > 130 && c.R < c.G * .55 && c.R < c.B * .55) cyan++;
            if (c.G < 75) ink++;
            glyph[i++] = c.G;
        }
        hasRoundBadge = cyan > glyph.Length / 2 && ink >= 8;
        return hasRoundBadge && gold >= 35 ? glyph : null;
    }

    /// <summary>
    /// 战斗状态视觉判定（兼容 UI90/UI100）：同时检测右上角青绿色倒计时条（COUNTDOWN）与顶部居中金色敌人数图标。
    /// 休整期画面两项命中率均低于 0.7% / 0.0%，战斗期实测 11.4% / 3.8%，零额外 OCR。
    /// </summary>
    internal static bool HasCombatCountdown(Bitmap image)
    {
        if (image.Width < 320 || image.Height < 180) return false;
        int cyanHits = 0, cyanTotal = 0;
        int rx0 = (int)(image.Width * 0.84), rx1 = (int)(image.Width * 0.97);
        int ry0 = (int)(image.Height * 0.02), ry1 = (int)(image.Height * 0.16);
        int stepX = Math.Max(2, (rx1 - rx0) / 26);
        int stepY = Math.Max(2, (ry1 - ry0) / 26);
        for (int y = ry0; y <= ry1 && y < image.Height; y += stepY)
            for (int x = rx0; x <= rx1 && x < image.Width; x += stepX)
            {
                var c = image.GetPixel(x, y);
                cyanTotal++;
                if (c.G > 135 && c.B > 95 && c.G - c.R > 55) cyanHits++;
            }
        if (cyanTotal == 0 || cyanHits * 100 < cyanTotal * 4) return false;

        int goldHits = 0, goldTotal = 0;
        int gx0 = (int)(image.Width * 0.43), gx1 = (int)(image.Width * 0.52);
        int gy0 = 0, gy1 = (int)(image.Height * 0.09);
        int gStepX = Math.Max(2, (gx1 - gx0) / 18);
        int gStepY = Math.Max(2, (gy1 - gy0) / 18);
        for (int y = gy0; y <= gy1 && y < image.Height; y += gStepY)
            for (int x = gx0; x <= gx1 && x < image.Width; x += gStepX)
            {
                var c = image.GetPixel(x, y);
                goldTotal++;
                if (c.R > 150 && c.G > 90 && c.B < c.G * 0.65 && c.R >= c.G) goldHits++;
            }
        return goldTotal > 0 && goldHits * 200 >= goldTotal * 3;
    }

    internal static bool SameRound(byte[] current, byte[] previous)
    {
        int changes = 0;
        for (int i = 0; i < current.Length; i++)
            if (Math.Abs(current[i] - previous[i]) > 45 && ++changes > 2) return false;
        return true;
    }
}

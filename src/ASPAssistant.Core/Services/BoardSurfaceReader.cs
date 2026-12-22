using System.Drawing;

namespace ASPAssistant.Core.Services;

/// <summary>只有右上角就绪控件或「请选择奖励」横幅仍可见的主画面允许画路线与识别商店。</summary>
public sealed class BoardSurfaceReader(IOcrEngine ocr)
{
    public string RawText { get; private set; } = "";
    public bool PromoBannerVisible { get; private set; }

    public Task<bool> IsMainScreenAsync(byte[] frame, int width, int height)
        => IsMainScreenAsync(frame, null, width, height);

    public async Task<bool> IsMainScreenAsync(byte[] frame, Bitmap? bitmap, int width, int height)
    {
        PromoBannerVisible = false;
        double scale = Math.Min(width / 1920.0, height / 1080.0);
        var texts = await ocr.RecognizeRegionAsync(frame, (int)(width - 300 * scale),
            (int)(100 * scale), (int)(300 * scale), (int)(160 * scale));
        RawText = string.Join(" | ", texts.Select(t => t.Text));
        if (ContainsReady(texts)) return true;
        if (ContainsPromoPrompt(texts))
        {
            PromoBannerVisible = true;
            return true;
        }
        // 仅在缺少「就绪」且像素预筛命中青绿信息横幅时才补做一次 OCR，避免拖慢战斗/菜单帧。
        if (bitmap is not null && !HasPromoBannerPixels(bitmap, scale)) return false;
        int promoX = (int)(width - 620 * scale);
        int promoY = (int)(80 * scale);
        int promoW = (int)(600 * scale);
        int promoH = (int)(190 * scale);
        var promoTexts = await ocr.RecognizeRegionAsync(frame, promoX, promoY, promoW, promoH);
        if (!ContainsPromoPrompt(promoTexts)) return false;
        RawText = string.Join(" | ", promoTexts.Select(t => t.Text));
        PromoBannerVisible = true;
        return true;
    }

    private static bool ContainsReady(IReadOnlyList<OcrTextResult> texts)
        => texts.Any(t => t.Text.Replace(" ", "").Contains("就绪", StringComparison.Ordinal));

    private static bool ContainsPromoPrompt(IReadOnlyList<OcrTextResult> texts)
        => texts.Any(t =>
        {
            string s = t.Text.Replace(" ", "");
            return s.Contains("选择奖励", StringComparison.Ordinal) || s.Contains("择奖励", StringComparison.Ordinal);
        });

    private static bool HasPromoBannerPixels(Bitmap image, double scale)
    {
        double x0 = image.Width - 620 * scale;
        double x1 = image.Width - 40 * scale;
        double y0 = 80 * scale;
        double y1 = 270 * scale;
        const int cols = 54, rows = 23;
        int darkTeal = 0;
        for (int r = 0; r < rows; r++)
        {
            int y = Math.Clamp((int)(y0 + (y1 - y0) * (r + 0.5) / rows), 0, image.Height - 1);
            for (int c = 0; c < cols; c++)
            {
                int x = Math.Clamp((int)(x0 + (x1 - x0) * (c + 0.5) / cols), 0, image.Width - 1);
                var p = image.GetPixel(x, y);
                // 实测 [i] 信息横幅（Terminal 奖励提示与 Closure 决策提示）深青底像素均为 180+，普通界面 <= 68。
                if (p.G > 50 && p.B > 45 && p.G - p.R >= 12 && p.R < 95) darkTeal++;
            }
        }
        return darkTeal >= 90;
    }
}

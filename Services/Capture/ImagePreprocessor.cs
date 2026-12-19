using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace VisualNovelDetect.Services.Capture;

public class ImagePreprocessor : IImagePreprocessor
{
    public Bitmap Preprocess(Bitmap original, bool upscale2x, bool adaptiveBinarize, out double scaleFactor)
    {
        Bitmap source = original;
        scaleFactor = 1.0;

        // 1. Optional 2x Bicubic Upscale for crisp glyphs (preserves anti-aliasing for Windows ML OCR)
        if (upscale2x)
        {
            scaleFactor = 2.0;
            int targetWidth = original.Width * 2;
            int targetHeight = original.Height * 2;

            var upscaled = new Bitmap(targetWidth, targetHeight, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(upscaled))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.DrawImage(original, new Rectangle(0, 0, targetWidth, targetHeight));
            }
            source = upscaled;
        }

        // If no contrast enhancement requested, return clean upscaled color bitmap (best primary pass for Windows.Media.Ocr)
        if (!adaptiveBinarize)
        {
            return source == original ? (Bitmap)original.Clone() : source;
        }

        // 2. Smooth Anti-Aliased Contrast-Stretched Grayscale with automatic dark-box polarity inversion
        //    (Preserves soft glyph edges instead of harsh 1-bit global Otsu thresholding which breaks thin strokes on VN backgrounds)
        Bitmap processed = ApplySmoothContrastEnhancement(source);

        if (source != original)
        {
            source.Dispose();
        }

        return processed;
    }

    private static Bitmap ApplySmoothContrastEnhancement(Bitmap input)
    {
        int width = input.Width;
        int height = input.Height;

        var rect = new Rectangle(0, 0, width, height);
        var srcData = input.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        int stride = Math.Abs(srcData.Stride);
        int totalBytes = stride * height;
        byte[] pixelBuffer = new byte[totalBytes];
        Marshal.Copy(srcData.Scan0, pixelBuffer, 0, totalBytes);
        input.UnlockBits(srcData);

        byte[] gray = new byte[width * height];
        int[] histogram = new int[256];
        long totalLuminance = 0;

        for (int y = 0; y < height; y++)
        {
            int rowOffset = y * stride;
            int grayRow = y * width;
            for (int x = 0; x < width; x++)
            {
                int pixelOffset = rowOffset + (x * 4);
                byte b = pixelBuffer[pixelOffset];
                byte g = pixelBuffer[pixelOffset + 1];
                byte r = pixelBuffer[pixelOffset + 2];

                int lum = (int)(0.299 * r + 0.587 * g + 0.114 * b);
                if (lum < 0) lum = 0;
                if (lum > 255) lum = 255;

                gray[grayRow + x] = (byte)lum;
                histogram[lum]++;
                totalLuminance += lum;
            }
        }

        int totalPixels = width * height;
        double meanLuminance = totalLuminance / (double)Math.Max(1, totalPixels);

        // Compute 2nd and 98th percentile luminance for robust contrast stretching (immune to stray hot/dark pixels)
        int lowCut = Math.Max(1, (int)(totalPixels * 0.02));
        int highCut = Math.Max(1, (int)(totalPixels * 0.98));

        int pLow = 0, pHigh = 255;
        int acc = 0;
        for (int i = 0; i < 256; i++)
        {
            acc += histogram[i];
            if (acc >= lowCut) { pLow = i; break; }
        }
        acc = 0;
        for (int i = 0; i < 256; i++)
        {
            acc += histogram[i];
            if (acc >= highCut) { pHigh = i; break; }
        }
        if (pHigh <= pLow) { pLow = 0; pHigh = 255; }

        // If background is dark (typical semi-transparent VN text box), invert so bright text becomes dark text on light background
        bool invertForDarkBackground = meanLuminance < 120;
        double range = pHigh - pLow;

        var output = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        var dstData = output.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        byte[] outBuffer = new byte[totalBytes];

        for (int y = 0; y < height; y++)
        {
            int rowOffset = y * stride;
            int grayRow = y * width;
            for (int x = 0; x < width; x++)
            {
                int lum = gray[grayRow + x];
                double norm = Math.Clamp((lum - pLow) / range, 0.0, 1.0);

                // Gentle S-curve contrast boost while preserving smooth anti-aliasing around letter strokes
                double boosted = norm < 0.5
                    ? 2.0 * norm * norm
                    : 1.0 - 2.0 * (1.0 - norm) * (1.0 - norm);

                byte val = (byte)Math.Clamp((int)Math.Round((invertForDarkBackground ? (1.0 - boosted) : boosted) * 255.0), 0, 255);

                int outOffset = rowOffset + (x * 4);
                outBuffer[outOffset] = val;     // Blue
                outBuffer[outOffset + 1] = val; // Green
                outBuffer[outOffset + 2] = val; // Red
                outBuffer[outOffset + 3] = 255; // Alpha
            }
        }

        Marshal.Copy(outBuffer, 0, dstData.Scan0, totalBytes);
        output.UnlockBits(dstData);

        return output;
    }
}

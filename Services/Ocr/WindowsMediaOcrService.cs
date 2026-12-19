using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using VisualNovelDetect.Models;
using VisualNovelDetect.Native;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;

namespace VisualNovelDetect.Services.Ocr;

public class WindowsMediaOcrService : IOcrService
{
    public string EngineName => "Windows OCR (Native)";

    // Maximum physical pixel distance from cursor to consider a word valid (prevents capturing unrelated words across the screen)
    private const double MaxCursorDistancePhysical = 65.0;
    private const double DirectHitPaddingPhysical = 4.0;

    private readonly Dictionary<string, OcrEngine> _cachedEngines = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _engineLock = new();

    public async Task<DetectedWordInfo?> DetectWordAtCursorAsync(
        Bitmap capturedBmp,
        Rect capturePhysicalRect,
        Point cursorPhysical,
        string languageTag,
        double scaleFactor = 1.0,
        CancellationToken ct = default)
    {
        var allWords = await ExtractAllWordsAsync(capturedBmp, capturePhysicalRect, languageTag, scaleFactor, ct);
        if (allWords.Count == 0) return null;

        double dpiScale = DpiHelper.GetDpiScaleForPoint((int)cursorPhysical.X, (int)cursorPhysical.Y);
        Point cursorDip = new Point(cursorPhysical.X / dpiScale, cursorPhysical.Y / dpiScale);

        return SelectBestWordAtCursor(allWords, cursorPhysical, cursorDip);
    }

    /// <summary>
    /// Selects the most accurate valid word at or near the cursor, rejecting OCR noise/garbage tokens
    /// and unrelated distant text while favoring words on the same horizontal text line.
    /// </summary>
    public static DetectedWordInfo? SelectBestWordAtCursor(
        List<DetectedWordInfo> allWords,
        Point cursorPhysical,
        Point cursorDip)
    {
        if (allWords == null || allWords.Count == 0) return null;

        var validWords = new List<DetectedWordInfo>();
        foreach (var word in allWords)
        {
            word.PhysicalCursorPosition = cursorPhysical;
            word.DipCursorPosition = cursorDip;

            if (IsLikelyValidWord(word.CleanWord))
            {
                validWords.Add(word);
            }
        }

        if (validWords.Count == 0) return null;

        // 1. Check direct hits (cursor inside word box or within 4px pointer-tip padding)
        var directHits = new List<DetectedWordInfo>();
        foreach (var word in validWords)
        {
            var expanded = word.PhysicalBoundingBox;
            expanded.Inflate(DirectHitPaddingPhysical, DirectHitPaddingPhysical);

            if (word.PhysicalBoundingBox.Contains(cursorPhysical) || expanded.Contains(cursorPhysical))
            {
                word.DistanceToCursor = word.PhysicalBoundingBox.Contains(cursorPhysical)
                    ? 0
                    : DistanceToRect(cursorPhysical, word.PhysicalBoundingBox);
                directHits.Add(word);
            }
        }

        if (directHits.Count > 0)
        {
            // Prefer: exact hit -> real multi-char words over 1-char noise -> tighter box -> closest center to cursor
            return directHits
                .OrderByDescending(w => w.PhysicalBoundingBox.Contains(cursorPhysical))
                .ThenByDescending(w => ComputeWordQualityScore(w.CleanWord))
                .ThenBy(w => DistanceToCenter(cursorPhysical, w.PhysicalBoundingBox))
                .ThenBy(w => w.PhysicalBoundingBox.Width * w.PhysicalBoundingBox.Height)
                .First();
        }

        // 2. Otherwise pick nearest valid word within MaxCursorDistancePhysical,
        //    weighting vertical distance higher so hovering slightly beside a word prefers the SAME line.
        DetectedWordInfo? bestWord = null;
        double bestWeightedScore = double.MaxValue;

        foreach (var word in validWords)
        {
            double dx = Math.Max(0, Math.Max(word.PhysicalBoundingBox.Left - cursorPhysical.X, cursorPhysical.X - word.PhysicalBoundingBox.Right));
            double dy = Math.Max(0, Math.Max(word.PhysicalBoundingBox.Top - cursorPhysical.Y, cursorPhysical.Y - word.PhysicalBoundingBox.Bottom));
            double euclidean = Math.Sqrt(dx * dx + dy * dy);
            word.DistanceToCursor = euclidean;

            if (euclidean > MaxCursorDistancePhysical) continue;

            // Penalize jumping to a different line (dy * 2.5) and penalize 1-char stray artifacts
            double weightedDist = Math.Sqrt((dx * dx) + (dy * 2.5) * (dy * 2.5));
            double qualityPenalty = ComputeWordQualityScore(word.CleanWord) < 2 ? 18.0 : 0.0;
            double totalCost = weightedDist + qualityPenalty;

            if (totalCost < bestWeightedScore)
            {
                bestWeightedScore = totalCost;
                bestWord = word;
            }
        }

        return bestWord;
    }

    /// <summary>
    /// Filters out pure punctuation, numbers, UI border/icon noise, and stray OCR artifact characters.
    /// </summary>
    public static bool IsLikelyValidWord(string? cleanWord)
    {
        if (string.IsNullOrWhiteSpace(cleanWord)) return false;

        int letters = 0;
        int digits = 0;
        int allowedInnerPunct = 0;
        int otherSymbols = 0;

        foreach (char c in cleanWord)
        {
            if (char.IsLetter(c))
                letters++;
            else if (char.IsDigit(c))
                digits++;
            else if (c is '\'' or '’' or '-')
                allowedInnerPunct++;
            else
                otherSymbols++;
        }

        // Must contain at least one letter (reject pure numbers "123", symbols "•", "|", "==")
        if (letters == 0) return false;

        // Reject noise dominated by stray symbols or digits (e.g., "1|l0", "#@a", "a$%")
        if (otherSymbols > 0) return false;
        if (digits > 0 && letters <= digits) return false;

        // For single ASCII letter, only allow valid standalone English words ("I", "a")
        // Reject isolated OCR noise like "l", "r", "v", "c", "o", "x" that come from borders/avatars
        if (cleanWord.Length == 1 && cleanWord[0] < 128)
        {
            char ch = char.ToLowerInvariant(cleanWord[0]);
            if (ch != 'a' && ch != 'i') return false;
        }

        return true;
    }

    /// <summary>
    /// Scores how cleanly a detected token looks like a genuine natural word (used for tie-breaking and two-pass OCR comparison).
    /// </summary>
    public static int ComputeWordQualityScore(string? cleanWord)
    {
        if (!IsLikelyValidWord(cleanWord)) return 0;

        string w = cleanWord!;
        bool hasDigit = w.Any(char.IsDigit);

        if (w.Length >= 3 && !hasDigit) return 4;
        if (w.Length == 2 && !hasDigit) return 3;
        if (w.Length >= 3 && hasDigit) return 2; // possible OCR typo like "st1lted"
        return 1; // single letter "a" / "I"
    }

    public async Task<List<DetectedWordInfo>> ExtractAllWordsAsync(
        Bitmap capturedBmp,
        Rect capturePhysicalRect,
        string languageTag,
        double scaleFactor = 1.0,
        CancellationToken ct = default)
    {
        var resultList = new List<DetectedWordInfo>();
        if (capturedBmp.Width <= 0 || capturedBmp.Height <= 0) return resultList;

        var engine = GetOrCreateOcrEngine(languageTag);
        if (engine == null) return resultList;

        using var softwareBitmap = await ConvertBitmapToSoftwareBitmapAsync(capturedBmp);
        if (softwareBitmap == null) return resultList;

        ct.ThrowIfCancellationRequested();
        var ocrResult = await engine.RecognizeAsync(softwareBitmap);
        if (ocrResult == null || ocrResult.Lines == null) return resultList;

        double dpiScale = DpiHelper.GetDpiScaleForPoint((int)capturePhysicalRect.X, (int)capturePhysicalRect.Y);

        // Reconstruct full dialogue utterance across lines (preserving newlines so speaker header can be separated cleanly)
        var allLineTexts = ocrResult.Lines
            .Select(l => l.Text?.Trim())
            .Where(t => !string.IsNullOrEmpty(t))
            .ToList();
        string fullDialogueRaw = string.Join("\n", allLineTexts);

        foreach (var line in ocrResult.Lines)
        {
            string lineText = line.Text ?? string.Empty;

            foreach (var word in line.Words)
            {
                string rawText = word.Text ?? string.Empty;
                string cleanText = SanitizeWord(rawText);
                if (string.IsNullOrWhiteSpace(cleanText)) continue;

                // Map bounding rect from captured bitmap coordinates (accounting for 2x upscale if applied)
                double physX = capturePhysicalRect.X + (word.BoundingRect.X / scaleFactor);
                double physY = capturePhysicalRect.Y + (word.BoundingRect.Y / scaleFactor);
                double physW = word.BoundingRect.Width / scaleFactor;
                double physH = word.BoundingRect.Height / scaleFactor;

                var physRect = new Rect(physX, physY, physW, physH);
                var dipRect = DpiHelper.PhysicalToDipRect(physRect, dpiScale);

                string extractedSentence = Services.Dictionary.ContextualMeaningAnalyzer.ExtractContainingSentence(
                    fullDialogueRaw, cleanText, lineText);

                resultList.Add(new DetectedWordInfo
                {
                    RawWord = rawText,
                    CleanWord = cleanText,
                    PhysicalBoundingBox = physRect,
                    DipBoundingBox = dipRect,
                    SurroundingSentence = !string.IsNullOrWhiteSpace(extractedSentence) ? extractedSentence : lineText,
                    FullDialogueBoxText = fullDialogueRaw
                });
            }
        }

        return resultList;
    }

    private OcrEngine? GetOrCreateOcrEngine(string languageTag)
    {
        lock (_engineLock)
        {
            if (_cachedEngines.TryGetValue(languageTag, out var cached))
                return cached;

            OcrEngine? engine = null;
            try
            {
                var lang = new Language(languageTag);
                if (OcrEngine.IsLanguageSupported(lang))
                {
                    engine = OcrEngine.TryCreateFromLanguage(lang);
                }
            }
            catch
            {
                // Ignore and fallback
            }

            if (engine == null)
            {
                engine = OcrEngine.TryCreateFromUserProfileLanguages();
            }

            if (engine == null && OcrEngine.AvailableRecognizerLanguages.Count > 0)
            {
                engine = OcrEngine.TryCreateFromLanguage(OcrEngine.AvailableRecognizerLanguages[0]);
            }

            if (engine != null)
            {
                _cachedEngines[languageTag] = engine;
            }

            return engine;
        }
    }

    private static async Task<SoftwareBitmap?> ConvertBitmapToSoftwareBitmapAsync(Bitmap bmp)
    {
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        ms.Position = 0;

        var ras = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(ras.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(ms.ToArray());
            await writer.StoreAsync();
            await writer.FlushAsync();
        }

        var decoder = await BitmapDecoder.CreateAsync(ras);
        return await decoder.GetSoftwareBitmapAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied);
    }

    public static string SanitizeWord(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;

        // Custom characters commonly encountered in visual novel dialogues & UI borders
        char[] trimChars =
        {
            ' ', '\t', '\r', '\n',
            '"', '\'', '`', '‘', '’', '“', '”',
            '(', ')', '[', ']', '{', '}', '<', '>', '«', '»',
            '「', '」', '『', '』', '【', '】', '（', '）',
            ',', '.', ';', ':', '!', '?', '¿', '¡',
            '…', '~', '-', '–', '—', '_', '*', '^', '/', '\\', '|',
            '•', '·', '©', '®', '™', '►', '▼', '▶', '★', '☆', '♦', '◆', '●', '○', '■', '□',
            '=', '+', '#', '@', '$', '%', '&', '°', '¬', '¦', '§', '¶',
            '、', '。', '！', '？', '：', '；'
        };

        string trimmed = input.Trim(trimChars);

        // If ends with possessive 's (e.g. "player's"), remove 's
        if (trimmed.EndsWith("'s", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 2)
        {
            trimmed = trimmed[..^2];
        }

        // If ends with ’s
        if (trimmed.EndsWith("’s", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 2)
        {
            trimmed = trimmed[..^2];
        }

        return trimmed.Trim(trimChars);
    }

    private static double DistanceToRect(Point pt, Rect rect)
    {
        double dx = Math.Max(0, Math.Max(rect.Left - pt.X, pt.X - rect.Right));
        double dy = Math.Max(0, Math.Max(rect.Top - pt.Y, pt.Y - rect.Bottom));
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static double DistanceToCenter(Point pt, Rect rect)
    {
        double cx = rect.Left + (rect.Width / 2.0);
        double cy = rect.Top + (rect.Height / 2.0);
        double dx = pt.X - cx;
        double dy = pt.Y - cy;
        return Math.Sqrt(dx * dx + dy * dy);
    }
}

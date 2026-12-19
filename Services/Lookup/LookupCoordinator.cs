using System.Drawing;
using System.Windows;
using VisualNovelDetect.Models;
using VisualNovelDetect.Native;
using VisualNovelDetect.Services.Cache;
using VisualNovelDetect.Services.Capture;
using VisualNovelDetect.Services.Dictionary;
using VisualNovelDetect.Services.Ocr;
using VisualNovelDetect.Services.Settings;
using VisualNovelDetect.Services.Translation;
using Point = System.Windows.Point;

namespace VisualNovelDetect.Services.Lookup;

public class LookupCoordinator : ILookupCoordinator
{
    private readonly IScreenCaptureService _captureService;
    private readonly IImagePreprocessor _preprocessor;
    private readonly WindowsMediaOcrService _windowsOcrService;
    private readonly TesseractOcrService _tesseractOcrService;
    private readonly IDictionaryService _dictionaryService;
    private readonly ITranslationService _translationService;
    private readonly IWordCacheService _cacheService;
    private readonly ISettingsService _settingsService;

    private CancellationTokenSource? _activeCts;
    private readonly object _lock = new();

    public event Action<DetectedWordInfo>? LookupStarted;
    public event Action<DetectedWordInfo, DictionaryResult?, TranslationResult?>? LookupCompleted;
    public event Action<string>? LookupFailed;

    public LookupCoordinator(
        IScreenCaptureService captureService,
        IImagePreprocessor preprocessor,
        WindowsMediaOcrService windowsOcrService,
        TesseractOcrService tesseractOcrService,
        IDictionaryService dictionaryService,
        ITranslationService translationService,
        IWordCacheService cacheService,
        ISettingsService settingsService)
    {
        _captureService = captureService;
        _preprocessor = preprocessor;
        _windowsOcrService = windowsOcrService;
        _tesseractOcrService = tesseractOcrService;
        _dictionaryService = dictionaryService;
        _translationService = translationService;
        _cacheService = cacheService;
        _settingsService = settingsService;
    }

    private CancellationToken ResetCancellationToken()
    {
        lock (_lock)
        {
            _activeCts?.Cancel();
            _activeCts?.Dispose();
            _activeCts = new CancellationTokenSource();
            return _activeCts.Token;
        }
    }

    public async Task TriggerLookupAtCursorAsync()
    {
        CancellationToken ct = ResetCancellationToken();

        try
        {
            var settings = _settingsService.CurrentSettings;
            if (!settings.IsLookupEnabled) return;

            Point cursorPhysical = DpiHelper.GetCursorPhysicalPosition();

            // 1. Capture screen region
            Bitmap capturedBmp;
            Rect capturePhysicalRect;
            bool capturedFromDialogueBox = false;

            if (settings.UseDialogueBoxMode &&
                settings.DialogueRegion != null &&
                !settings.DialogueRegion.IsEmpty &&
                settings.DialogueRegion.Contains((int)cursorPhysical.X, (int)cursorPhysical.Y))
            {
                capturedBmp = _captureService.CaptureRegion(settings.DialogueRegion, out capturePhysicalRect);
                capturedFromDialogueBox = true;
            }
            else
            {
                capturedBmp = _captureService.CaptureCursorRegion(
                    cursorPhysical,
                    settings.CaptureRadiusX,
                    settings.CaptureRadiusY,
                    out capturePhysicalRect);
            }

            // 2. Smart Two-Pass OCR Word Detection:
            //    Pass 1: Clean 2x upscaled anti-aliased image (optimal for Windows ML OCR on crisp & outlined VN fonts)
            //    Pass 2 (fallback/verification): Smooth contrast-enhanced grayscale if Pass 1 missed or returned weak/distant token
            IOcrService ocrService = settings.OcrEngineType.Equals("Tesseract", StringComparison.OrdinalIgnoreCase)
                ? _tesseractOcrService
                : _windowsOcrService;

            DetectedWordInfo? detectedWord;
            using (capturedBmp)
            {
                ct.ThrowIfCancellationRequested();

                // Pass 1: Clean anti-aliased upscale
                DetectedWordInfo? pass1Word;
                using (var cleanBmp = _preprocessor.Preprocess(
                    capturedBmp,
                    settings.EnablePreprocessingUpscale,
                    adaptiveBinarize: false,
                    out double cleanScale))
                {
                    ct.ThrowIfCancellationRequested();
                    pass1Word = await ocrService.DetectWordAtCursorAsync(
                        cleanBmp,
                        capturePhysicalRect,
                        cursorPhysical,
                        settings.OcrLanguageTag,
                        cleanScale,
                        ct);
                }

                bool needSecondPass = settings.EnableAdaptiveBinarization &&
                                      (pass1Word == null ||
                                       pass1Word.DistanceToCursor > 6.0 ||
                                       WindowsMediaOcrService.ComputeWordQualityScore(pass1Word.CleanWord) < 4);

                if (needSecondPass)
                {
                    DetectedWordInfo? pass2Word;
                    using (var enhancedBmp = _preprocessor.Preprocess(
                        capturedBmp,
                        settings.EnablePreprocessingUpscale,
                        adaptiveBinarize: true,
                        out double enhancedScale))
                    {
                        ct.ThrowIfCancellationRequested();
                        pass2Word = await ocrService.DetectWordAtCursorAsync(
                            enhancedBmp,
                            capturePhysicalRect,
                            cursorPhysical,
                            settings.OcrLanguageTag,
                            enhancedScale,
                            ct);
                    }

                    detectedWord = SelectBetterOcrCandidate(pass1Word, pass2Word);
                }
                else
                {
                    detectedWord = pass1Word;
                }
            }

            if (detectedWord == null || string.IsNullOrWhiteSpace(detectedWord.CleanWord))
            {
                LookupFailed?.Invoke("Không nhận diện được từ tại vị trí chuột — bấm ✏️ để gõ từ cần dịch.");
                return;
            }

            detectedWord.IsFromDialogueBox = capturedFromDialogueBox;

            await ExecuteWordLookupAsync(detectedWord, ct);
        }
        catch (OperationCanceledException)
        {
            // Ignored on new lookup debounce
        }
        catch (Exception ex)
        {
            LookupFailed?.Invoke($"Lookup failed: {ex.Message}");
        }
    }

    public async Task LookupManualWordAsync(string manualWord, string? surroundingSentence = null, bool isFromDialogueBox = false)
    {
        if (string.IsNullOrWhiteSpace(manualWord)) return;

        CancellationToken ct = ResetCancellationToken();

        try
        {
            string trimmed = manualWord.Trim();
            // Allow both single words and multi-word phrases/idioms; only trim outer quotes/punctuation
            string cleaned = trimmed.Contains(' ')
                ? trimmed.Trim('"', '\'', '“', '”', '「', '」', '.', ',', '!', '?', ';', ':', ' ')
                : WindowsMediaOcrService.SanitizeWord(trimmed);

            if (string.IsNullOrWhiteSpace(cleaned))
                cleaned = trimmed;

            Point cursorPhysical = DpiHelper.GetCursorPhysicalPosition();
            double dpiScale = DpiHelper.GetDpiScaleForPoint((int)cursorPhysical.X, (int)cursorPhysical.Y);
            Point cursorDip = new Point(cursorPhysical.X / dpiScale, cursorPhysical.Y / dpiScale);

            var manualWordInfo = new DetectedWordInfo
            {
                RawWord = trimmed,
                CleanWord = cleaned,
                PhysicalCursorPosition = cursorPhysical,
                DipCursorPosition = cursorDip,
                SurroundingSentence = surroundingSentence?.Trim() ?? string.Empty,
                IsFromDialogueBox = isFromDialogueBox,
                DistanceToCursor = 0
            };

            await ExecuteWordLookupAsync(manualWordInfo, ct);
        }
        catch (OperationCanceledException)
        {
            // Ignored on new lookup debounce
        }
        catch (Exception ex)
        {
            LookupFailed?.Invoke($"Lookup failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Chooses the stronger OCR detection between clean anti-aliased Pass 1 and contrast-enhanced Pass 2.
    /// </summary>
    public static DetectedWordInfo? SelectBetterOcrCandidate(DetectedWordInfo? pass1, DetectedWordInfo? pass2)
    {
        if (pass1 == null) return pass2;
        if (pass2 == null) return pass1;

        int q1 = WindowsMediaOcrService.ComputeWordQualityScore(pass1.CleanWord);
        int q2 = WindowsMediaOcrService.ComputeWordQualityScore(pass2.CleanWord);

        // Prefer significantly higher word quality (e.g. pure alphabetic word over noisy digit-mixed token)
        if (q1 != q2 && Math.Abs(pass1.DistanceToCursor - pass2.DistanceToCursor) <= 15.0)
        {
            return q1 > q2 ? pass1 : pass2;
        }

        // Prefer direct hit (0 px) over non-direct hit
        if (pass1.DistanceToCursor <= 4.0 && pass2.DistanceToCursor > 8.0) return pass1;
        if (pass2.DistanceToCursor <= 4.0 && pass1.DistanceToCursor > 8.0) return pass2;

        // If Pass 2 is noticeably closer and equally good quality, take Pass 2
        if (pass2.DistanceToCursor + 5.0 < pass1.DistanceToCursor && q2 >= q1)
            return pass2;

        // Default tie-breaker: clean anti-aliased Pass 1
        return pass1;
    }

    private async Task ExecuteWordLookupAsync(DetectedWordInfo detectedWord, CancellationToken ct)
    {
        var settings = _settingsService.CurrentSettings;

        // Notify UI that a word lookup has commenced
        LookupStarted?.Invoke(detectedWord);

        // Check for Idiom / Phrasal Verb in surrounding sentence
        var detectedIdiom = IdiomDetector.DetectIdiom(
            detectedWord.SurroundingSentence,
            detectedWord.CleanWord,
            detectedWord.CleanWord);

        Task<string?>? idiomTransTask = null;
        if (detectedIdiom != null && !string.IsNullOrWhiteSpace(detectedIdiom.Phrase))
        {
            idiomTransTask = _translationService.TranslateTextAsync(
                detectedIdiom.Phrase,
                settings.TargetLanguage,
                settings.SourceLanguage,
                ct);
        }

        // 4. Cache Check (static word-level dictionary & word translation)
        var (cachedDict, cachedTrans) = await _cacheService.GetCachedAsync(detectedWord.CleanWord, settings.TargetLanguage);
        DictionaryResult? dictResult = CloneStaticDictionaryResult(cachedDict);
        TranslationResult? transResult = CloneStaticTranslationResult(cachedTrans);

        if (transResult != null && string.IsNullOrWhiteSpace(transResult.TranslatedWord))
        {
            transResult = null;
        }

        // 5. Parallel Lookup: fetch missing dictionary/word-translation AND always translate the LIVE sentence!
        var tasksToWait = new List<Task>();

        Task<DictionaryResult?>? dictTask = null;
        if (dictResult == null)
        {
            dictTask = _dictionaryService.GetDefinitionAsync(detectedWord.CleanWord, ct);
            tasksToWait.Add(dictTask);
        }

        Task<TranslationResult?>? fullTransTask = null;
        Task<string?>? liveSentenceTransTask = null;

        bool hasSentence = !string.IsNullOrWhiteSpace(detectedWord.SurroundingSentence) &&
                           !detectedWord.SurroundingSentence.Trim().Equals(detectedWord.CleanWord, StringComparison.OrdinalIgnoreCase);

        if (transResult == null)
        {
            fullTransTask = _translationService.TranslateWordAndContextAsync(
                detectedWord.CleanWord,
                hasSentence ? detectedWord.SurroundingSentence : null,
                settings.TargetLanguage,
                settings.SourceLanguage,
                ct);
            tasksToWait.Add(fullTransTask);
        }
        else if (hasSentence && (settings.TranslateContextSentence || settings.AnalyzeWordInContext))
        {
            liveSentenceTransTask = _translationService.TranslateTextAsync(
                detectedWord.SurroundingSentence,
                settings.TargetLanguage,
                settings.SourceLanguage,
                ct);
            tasksToWait.Add(liveSentenceTransTask);
        }

        if (idiomTransTask != null)
        {
            tasksToWait.Add(idiomTransTask);
        }

        if (tasksToWait.Count > 0)
        {
            await Task.WhenAll(tasksToWait);
            ct.ThrowIfCancellationRequested();
        }

        if (dictTask != null)
            dictResult = await dictTask;

        if (fullTransTask != null)
        {
            transResult = await fullTransTask;
        }
        else if (transResult != null && liveSentenceTransTask != null)
        {
            transResult.SentenceContextOriginal = detectedWord.SurroundingSentence;
            transResult.SentenceContextTranslated = await liveSentenceTransTask;
        }

        // 6. Save clean static word results to cache BEFORE attaching sentence-specific analysis
        if ((dictTask != null || fullTransTask != null) && (dictResult != null || transResult != null))
        {
            await _cacheService.SaveAsync(
                detectedWord.CleanWord,
                settings.TargetLanguage,
                CloneStaticDictionaryResult(dictResult),
                CloneStaticTranslationResult(transResult));
        }

        // 7. Attach detected idiom (live per-sentence)
        if (idiomTransTask != null && detectedIdiom != null)
        {
            try
            {
                string? liveTrans = await idiomTransTask;
                if (!string.IsNullOrWhiteSpace(liveTrans) &&
                    !liveTrans.Equals(detectedIdiom.Phrase, StringComparison.OrdinalIgnoreCase))
                {
                    detectedIdiom.Translation = liveTrans;
                }
            }
            catch { }
        }

        if (detectedIdiom != null)
        {
            dictResult ??= new DictionaryResult
            {
                Word = detectedWord.CleanWord,
                Headword = detectedIdiom.Phrase,
                PartOfSpeech = "idiom",
                Source = "Idiom / Phrase Detection"
            };

            if (!dictResult.HasDefinitions)
                dictResult.Definitions.Add(detectedIdiom.Meaning);

            dictResult.DetectedIdiom = detectedIdiom;
        }

        // 8. In-Context Word Meaning Analysis
        if (settings.AnalyzeWordInContext && hasSentence)
        {
            var contextAnalysis = ContextualMeaningAnalyzer.AnalyzeWordInSentence(
                detectedWord.CleanWord,
                detectedWord.SurroundingSentence,
                dictResult,
                transResult,
                detectedWord.IsFromDialogueBox);

            if (contextAnalysis != null)
            {
                if (transResult != null && contextAnalysis.HasContextualWordTranslation)
                {
                    transResult.ContextualWordTranslation = contextAnalysis.ContextualWordTranslation;

                    if (!transResult.TranslatedWord.Equals(contextAnalysis.ContextualWordTranslation, StringComparison.OrdinalIgnoreCase))
                    {
                        string oldPrimary = transResult.TranslatedWord;
                        transResult.TranslatedWord = contextAnalysis.ContextualWordTranslation;
                        transResult.AlternativeTranslations.RemoveAll(a => a.Equals(contextAnalysis.ContextualWordTranslation, StringComparison.OrdinalIgnoreCase));
                        if (!string.IsNullOrWhiteSpace(oldPrimary) &&
                            !transResult.AlternativeTranslations.Contains(oldPrimary, StringComparer.OrdinalIgnoreCase))
                        {
                            transResult.AlternativeTranslations.Insert(0, oldPrimary);
                        }
                    }
                }

                if (contextAnalysis.HasMatchedDefinition &&
                    !settings.TargetLanguage.Equals("en", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        string? defTrans = await _translationService.TranslateTextAsync(
                            contextAnalysis.MatchedDefinitionEn,
                            settings.TargetLanguage,
                            "en",
                            ct);
                        if (!string.IsNullOrWhiteSpace(defTrans))
                        {
                            contextAnalysis.MatchedDefinitionTranslated = defTrans;
                        }
                    }
                    catch { }
                }

                dictResult ??= new DictionaryResult
                {
                    Word = detectedWord.CleanWord,
                    Headword = detectedWord.CleanWord,
                    PartOfSpeech = contextAnalysis.ContextualPartOfSpeech
                };

                if (dictResult.Senses.Count > 1)
                {
                    dictResult.Senses = dictResult.Senses
                        .OrderByDescending(s => s.IsContextMatch)
                        .ToList();

                    if (!string.IsNullOrWhiteSpace(contextAnalysis.ContextualPartOfSpeech))
                        dictResult.PartOfSpeech = contextAnalysis.ContextualPartOfSpeech;
                }

                dictResult.ContextualAnalysis = contextAnalysis;
            }
        }

        ct.ThrowIfCancellationRequested();
        LookupCompleted?.Invoke(detectedWord, dictResult, transResult);
    }

    private static DictionaryResult? CloneStaticDictionaryResult(DictionaryResult? src)
    {
        if (src == null) return null;
        return new DictionaryResult
        {
            Word = src.Word,
            Headword = src.Headword,
            PartOfSpeech = src.PartOfSpeech,
            PhoneticIpa = src.PhoneticIpa,
            AudioUrl = src.AudioUrl,
            Source = src.Source,
            Definitions = new List<string>(src.Definitions),
            ExampleSentences = new List<string>(src.ExampleSentences),
            Senses = src.Senses.Select(s => new DictionarySense
            {
                SenseId = s.SenseId,
                PartOfSpeech = s.PartOfSpeech,
                Grammar = s.Grammar,
                RegisterLabel = s.RegisterLabel,
                CefrLevel = s.CefrLevel,
                Definition = s.Definition,
                Examples = new List<string>(s.Examples),
                Synonyms = new List<string>(s.Synonyms),
                IsContextMatch = false
            }).ToList()
        };
    }

    private static TranslationResult? CloneStaticTranslationResult(TranslationResult? src)
    {
        if (src == null) return null;
        var posCopy = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in src.TranslationsByPos)
        {
            posCopy[kv.Key] = new List<string>(kv.Value);
        }

        return new TranslationResult
        {
            OriginalWord = src.OriginalWord,
            TranslatedWord = src.TranslatedWord,
            AlternativeTranslations = new List<string>(src.AlternativeTranslations),
            TranslationsByPos = posCopy,
            SourceLanguage = src.SourceLanguage,
            TargetLanguage = src.TargetLanguage
        };
    }

    public void CancelCurrentLookup()
    {
        lock (_lock)
        {
            _activeCts?.Cancel();
            _activeCts?.Dispose();
            _activeCts = null;
        }
    }
}

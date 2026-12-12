using System.Net.Http;
using System.Text;
using System.Text.Json;
using VisualNovelDetect.Models;
using VisualNovelDetect.Services.Settings;

namespace VisualNovelDetect.Services.Translation;

public class GoogleTranslationService : ITranslationService
{
    private readonly HttpClient _httpClient;
    private readonly ISettingsService _settingsService;

    private const string ChromeUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";

    public GoogleTranslationService(HttpClient httpClient, ISettingsService settingsService)
    {
        _httpClient = httpClient;
        _settingsService = settingsService;
        ConfigureDefaultHeaders();
    }

    private void ConfigureDefaultHeaders()
    {
        if (_httpClient.DefaultRequestHeaders.Contains("User-Agent"))
        {
            _httpClient.DefaultRequestHeaders.Remove("User-Agent");
        }
        _httpClient.DefaultRequestHeaders.Add("User-Agent", ChromeUserAgent);

        if (!_httpClient.DefaultRequestHeaders.Contains("Accept"))
        {
            _httpClient.DefaultRequestHeaders.Add("Accept", "*/*");
        }
    }

    public async Task<TranslationResult?> TranslateWordAndContextAsync(
        string word,
        string? surroundingSentence,
        string targetLanguage,
        string sourceLanguage = "auto",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(word)) return null;

        var settings = _settingsService.CurrentSettings;
        string tl = string.IsNullOrWhiteSpace(targetLanguage) ? "vi" : targetLanguage.Trim().ToLowerInvariant();
        string sl = string.IsNullOrWhiteSpace(sourceLanguage) ? "auto" : sourceLanguage.Trim().ToLowerInvariant();

        // 1. Rich word translation (primary + dt=at alternatives + dt=bd bilingual dictionary)
        var richWordTask = TranslateWordRichAsync(word, tl, sl, ct);

        // 2. Translate context sentence in parallel if present
        Task<string?>? sentenceTask = null;
        bool shouldTranslateSentence = settings.TranslateContextSentence && !string.IsNullOrWhiteSpace(surroundingSentence);

        if (shouldTranslateSentence)
        {
            sentenceTask = TranslateTextAsync(surroundingSentence!, tl, sl, ct);
        }

        await Task.WhenAll(richWordTask, sentenceTask ?? Task.FromResult<string?>(null));

        var richWord = await richWordTask;
        string? translatedSentence = sentenceTask != null ? await sentenceTask : null;

        if (richWord == null && string.IsNullOrWhiteSpace(translatedSentence))
        {
            return null;
        }

        var result = richWord ?? new TranslationResult
        {
            OriginalWord = word,
            TranslatedWord = word,
            SourceLanguage = sl,
            TargetLanguage = tl
        };

        result.SentenceContextOriginal = surroundingSentence;
        result.SentenceContextTranslated = translatedSentence?.Normalize(NormalizationForm.FormC);

        return result;
    }

    private async Task<TranslationResult?> TranslateWordRichAsync(
        string word,
        string targetLanguage,
        string sourceLanguage,
        CancellationToken ct)
    {
        var settings = _settingsService.CurrentSettings;

        // Tier 1: Cloud API if configured
        if (!string.IsNullOrWhiteSpace(settings.GoogleTranslateApiKey))
        {
            var cloudTrans = await TranslateCloudApiAsync(word, targetLanguage, sourceLanguage, settings.GoogleTranslateApiKey, ct);
            if (!string.IsNullOrWhiteSpace(cloudTrans))
            {
                return new TranslationResult
                {
                    OriginalWord = word,
                    TranslatedWord = cloudTrans.Normalize(NormalizationForm.FormC),
                    SourceLanguage = sourceLanguage,
                    TargetLanguage = targetLanguage
                };
            }
        }

        // Tier 2: Google Translate Web rich endpoint (dict-chrome-ex with dt=t, dt=at, dt=bd)
        var richPrimary = await TranslateGoogleWebRichAsync(word, targetLanguage, sourceLanguage, "dict-chrome-ex", ct);
        if (richPrimary != null) return richPrimary;

        // Tier 3: Google Translate Web rich endpoint (gtx)
        var richSecondary = await TranslateGoogleWebRichAsync(word, targetLanguage, sourceLanguage, "gtx", ct);
        if (richSecondary != null) return richSecondary;

        // Tier 4: MyMemory fallback
        var myMem = await TranslateMyMemoryAsync(word, targetLanguage, sourceLanguage, ct);
        if (!string.IsNullOrWhiteSpace(myMem))
        {
            return new TranslationResult
            {
                OriginalWord = word,
                TranslatedWord = myMem.Normalize(NormalizationForm.FormC),
                SourceLanguage = sourceLanguage,
                TargetLanguage = targetLanguage
            };
        }

        return null;
    }

    public async Task<string?> TranslateTextAsync(
        string text,
        string targetLanguage,
        string sourceLanguage = "auto",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var settings = _settingsService.CurrentSettings;
        string tl = string.IsNullOrWhiteSpace(targetLanguage) ? "vi" : targetLanguage.Trim().ToLowerInvariant();
        string sl = string.IsNullOrWhiteSpace(sourceLanguage) ? "auto" : sourceLanguage.Trim().ToLowerInvariant();

        // Tier 1: Cloud API (if API Key provided)
        if (!string.IsNullOrWhiteSpace(settings.GoogleTranslateApiKey))
        {
            var cloudResult = await TranslateCloudApiAsync(text, tl, sl, settings.GoogleTranslateApiKey, ct);
            if (!string.IsNullOrWhiteSpace(cloudResult))
            {
                return cloudResult.Normalize(NormalizationForm.FormC);
            }
        }

        // Tier 2: Primary Google Translate Web (dict-chrome-ex)
        var primaryWebResult = await TranslateGoogleWebSimpleAsync(text, tl, sl, "dict-chrome-ex", ct);
        if (!string.IsNullOrWhiteSpace(primaryWebResult))
        {
            return primaryWebResult.Normalize(NormalizationForm.FormC);
        }

        // Tier 3: Secondary Google Translate Web (gtx)
        var secondaryWebResult = await TranslateGoogleWebSimpleAsync(text, tl, sl, "gtx", ct);
        if (!string.IsNullOrWhiteSpace(secondaryWebResult))
        {
            return secondaryWebResult.Normalize(NormalizationForm.FormC);
        }

        // Tier 4: MyMemory API Fallback
        var myMemoryResult = await TranslateMyMemoryAsync(text, tl, sl, ct);
        if (!string.IsNullOrWhiteSpace(myMemoryResult))
        {
            return myMemoryResult.Normalize(NormalizationForm.FormC);
        }

        return null;
    }

    private async Task<TranslationResult?> TranslateGoogleWebRichAsync(
        string word,
        string targetLanguage,
        string sourceLanguage,
        string clientType,
        CancellationToken ct)
    {
        try
        {
            string encodedText = Uri.EscapeDataString(word);
            string url = $"https://translate.googleapis.com/translate_a/single?client={clientType}&sl={sourceLanguage}&tl={targetLanguage}&dt=t&dt=at&dt=bd&q={encodedText}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(ChromeUserAgent);
            req.Headers.Referrer = new Uri("https://translate.google.com/");

            using var resp = await _httpClient.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(json) || !json.TrimStart().StartsWith("["))
                return null;

            return ParseRichTranslationJson(word, sourceLanguage, targetLanguage, json);
        }
        catch
        {
            return null;
        }
    }

    public static TranslationResult? ParseRichTranslationJson(
        string word,
        string sourceLanguage,
        string targetLanguage,
        string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
                return null;

            // 1. Primary translation from root[0]
            string primary = string.Empty;
            if (root[0].ValueKind == JsonValueKind.Array)
            {
                var sb = new StringBuilder();
                foreach (var seg in root[0].EnumerateArray())
                {
                    if (seg.ValueKind == JsonValueKind.Array && seg.GetArrayLength() > 0 && seg[0].ValueKind == JsonValueKind.String)
                    {
                        string? part = seg[0].GetString();
                        if (!string.IsNullOrEmpty(part)) sb.Append(part);
                    }
                }
                primary = sb.ToString().Trim().Normalize(NormalizationForm.FormC);
            }

            if (string.IsNullOrWhiteSpace(primary))
                return null;

            var result = new TranslationResult
            {
                OriginalWord = word,
                TranslatedWord = primary,
                SourceLanguage = sourceLanguage,
                TargetLanguage = targetLanguage
            };

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { primary };

            // 2. Alternate translations from root[5] (dt=at) — often contains modern contextual translations (e.g. "cứng nhắc", "tính phí")
            if (root.GetArrayLength() > 5 && root[5].ValueKind == JsonValueKind.Array)
            {
                foreach (var block in root[5].EnumerateArray())
                {
                    if (block.ValueKind != JsonValueKind.Array || block.GetArrayLength() < 3) continue;
                    var altList = block[2];
                    if (altList.ValueKind != JsonValueKind.Array) continue;

                    foreach (var altItem in altList.EnumerateArray())
                    {
                        if (altItem.ValueKind == JsonValueKind.Array && altItem.GetArrayLength() > 0 && altItem[0].ValueKind == JsonValueKind.String)
                        {
                            string alt = (altItem[0].GetString() ?? string.Empty).Trim().Normalize(NormalizationForm.FormC);
                            if (!string.IsNullOrWhiteSpace(alt) &&
                                !alt.Equals(word, StringComparison.OrdinalIgnoreCase) &&
                                seen.Add(alt))
                            {
                                result.AlternativeTranslations.Add(alt);
                            }
                        }
                    }
                }
            }

            // 3. Bilingual dictionary translations grouped by POS from root[1] (dt=bd)
            if (root.GetArrayLength() > 1 && root[1].ValueKind == JsonValueKind.Array)
            {
                foreach (var posBlock in root[1].EnumerateArray())
                {
                    if (posBlock.ValueKind != JsonValueKind.Array || posBlock.GetArrayLength() < 2) continue;
                    string pos = posBlock[0].ValueKind == JsonValueKind.String ? (posBlock[0].GetString() ?? string.Empty).Trim() : string.Empty;
                    var wordsArr = posBlock[1];
                    if (string.IsNullOrWhiteSpace(pos) || wordsArr.ValueKind != JsonValueKind.Array) continue;

                    if (!result.TranslationsByPos.TryGetValue(pos, out var posList))
                    {
                        posList = new List<string>();
                        result.TranslationsByPos[pos] = posList;
                    }

                    foreach (var w in wordsArr.EnumerateArray())
                    {
                        if (w.ValueKind != JsonValueKind.String) continue;
                        string t = (w.GetString() ?? string.Empty).Trim().Normalize(NormalizationForm.FormC);
                        if (string.IsNullOrWhiteSpace(t)) continue;

                        if (!posList.Contains(t, StringComparer.OrdinalIgnoreCase))
                            posList.Add(t);

                        if (!t.Equals(word, StringComparison.OrdinalIgnoreCase) && seen.Add(t))
                            result.AlternativeTranslations.Add(t);
                    }
                }
            }

            return result;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> TranslateGoogleWebSimpleAsync(
        string text,
        string targetLanguage,
        string sourceLanguage,
        string clientType,
        CancellationToken ct)
    {
        try
        {
            string encodedText = Uri.EscapeDataString(text);
            string url = $"https://translate.googleapis.com/translate_a/single?client={clientType}&sl={sourceLanguage}&tl={targetLanguage}&dt=t&q={encodedText}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(ChromeUserAgent);
            req.Headers.Referrer = new Uri("https://translate.google.com/");

            using var resp = await _httpClient.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(json) || !json.TrimStart().StartsWith("["))
                return null;

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
            {
                var segments = root[0];
                if (segments.ValueKind == JsonValueKind.Array)
                {
                    var sb = new StringBuilder();
                    foreach (var seg in segments.EnumerateArray())
                    {
                        if (seg.ValueKind == JsonValueKind.Array && seg.GetArrayLength() > 0 && seg[0].ValueKind == JsonValueKind.String)
                        {
                            string? part = seg[0].GetString();
                            if (!string.IsNullOrEmpty(part))
                            {
                                sb.Append(part);
                            }
                        }
                    }
                    string result = sb.ToString().Trim();
                    return !string.IsNullOrWhiteSpace(result) ? result : null;
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> TranslateMyMemoryAsync(
        string text,
        string targetLanguage,
        string sourceLanguage,
        CancellationToken ct)
    {
        try
        {
            string src = (sourceLanguage.Equals("auto", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(sourceLanguage))
                ? "en"
                : sourceLanguage;

            string encoded = Uri.EscapeDataString(text);
            string url = $"https://api.mymemory.translated.net/get?q={encoded}&langpair={src}|{targetLanguage}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(ChromeUserAgent);

            using var resp = await _httpClient.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("responseData", out var respData) &&
                respData.TryGetProperty("translatedText", out var textElem))
            {
                string? translated = textElem.GetString();
                if (!string.IsNullOrWhiteSpace(translated) &&
                    !translated.StartsWith("'", StringComparison.Ordinal))
                {
                    return System.Net.WebUtility.HtmlDecode(translated.Trim());
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private async Task<string?> TranslateCloudApiAsync(
        string text,
        string targetLanguage,
        string sourceLanguage,
        string apiKey,
        CancellationToken ct)
    {
        try
        {
            string url = $"https://translation.googleapis.com/language/translate/v2?key={apiKey}";

            var payload = new
            {
                q = new[] { text },
                target = targetLanguage,
                source = sourceLanguage == "auto" ? null : sourceLanguage,
                format = "text"
            };

            string jsonBody = JsonSerializer.Serialize(payload);
            using var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
            using var resp = await _httpClient.PostAsync(url, content, ct);

            if (!resp.IsSuccessStatusCode) return null;

            string respJson = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(respJson);
            var root = doc.RootElement;

            if (root.TryGetProperty("data", out var dataElem) &&
                dataElem.TryGetProperty("translations", out var transArray) &&
                transArray.ValueKind == JsonValueKind.Array &&
                transArray.GetArrayLength() > 0)
            {
                var first = transArray[0];
                if (first.TryGetProperty("translatedText", out var textElem))
                {
                    return System.Net.WebUtility.HtmlDecode(textElem.GetString() ?? string.Empty);
                }
            }

            return null;
        }
        catch
        {
            return null;
        }
    }
}

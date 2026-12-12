using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using VisualNovelDetect.Models;
using VisualNovelDetect.Services.Settings;

namespace VisualNovelDetect.Services.Dictionary;

public class CambridgeDictionaryService : IDictionaryService
{
    private readonly HttpClient _httpClient;
    private readonly ISettingsService _settingsService;

    private const string ChromeUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";

    public CambridgeDictionaryService(HttpClient httpClient, ISettingsService settingsService)
    {
        _httpClient = httpClient;
        _settingsService = settingsService;

        if (!_httpClient.DefaultRequestHeaders.Contains("User-Agent"))
        {
            _httpClient.DefaultRequestHeaders.Add("User-Agent", ChromeUserAgent);
        }
    }

    public async Task<DictionaryResult?> GetDefinitionAsync(string word, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(word)) return null;

        string cleanWord = word.Trim();

        // 1. Try exact word / phrase
        var result = await QueryDictionaryAsync(cleanWord, ct);
        if (result != null && result.HasDefinitions)
        {
            return result;
        }

        // 2. If single word and not found, try lemmatization candidates (e.g. running -> run, cats -> cat, loved -> love)
        if (!cleanWord.Contains(' '))
        {
            foreach (var candidate in WordLemmatizer.GetCandidates(cleanWord))
            {
                ct.ThrowIfCancellationRequested();
                var lemmaResult = await QueryDictionaryAsync(candidate, ct);
                if (lemmaResult != null && lemmaResult.HasDefinitions)
                {
                    lemmaResult.Word = cleanWord;
                    return lemmaResult;
                }
            }
        }

        return result;
    }

    private async Task<DictionaryResult?> QueryDictionaryAsync(string word, CancellationToken ct)
    {
        var settings = _settingsService.CurrentSettings;

        // Tier 1: Official Cambridge API (if user configured an access key)
        if (!string.IsNullOrWhiteSpace(settings.CambridgeApiKey))
        {
            var apiResult = await QueryOfficialCambridgeApiAsync(word, settings, ct);
            if (apiResult != null && apiResult.HasDefinitions)
            {
                return apiResult;
            }
        }

        // Tier 2: Oxford Languages (authoritative learner dictionary used by Google Search/Translate)
        // Run in parallel with FreeDictionaryApi purely to enrich MP3 pronunciation audio & IPA if needed
        var oxfordTask = QueryOxfordLanguagesAsync(word, ct);
        var freeDictTask = QueryFreeDictionaryApiAsync(word, ct);

        await Task.WhenAll(oxfordTask, freeDictTask);

        var oxfordResult = await oxfordTask;
        var freeResult = await freeDictTask;

        if (oxfordResult != null && oxfordResult.HasDefinitions)
        {
            // Enrich audio & IPA from FreeDictionaryApi so the speaker button always works
            if (freeResult != null)
            {
                if (string.IsNullOrWhiteSpace(oxfordResult.AudioUrl) && !string.IsNullOrWhiteSpace(freeResult.AudioUrl))
                    oxfordResult.AudioUrl = freeResult.AudioUrl;

                if (string.IsNullOrWhiteSpace(oxfordResult.PhoneticIpa) && !string.IsNullOrWhiteSpace(freeResult.PhoneticIpa))
                    oxfordResult.PhoneticIpa = freeResult.PhoneticIpa;
            }
            return oxfordResult;
        }

        // Tier 3: Free Dictionary API (Wiktionary fallback, with sensible POS ordering)
        if (freeResult != null && freeResult.HasDefinitions)
        {
            return freeResult;
        }

        // Tier 4: Direct Cambridge web HTML (only succeeds if not gated by Cloudflare)
        var webResult = await ScrapeCambridgeWebAsync(word, ct);
        if (webResult != null && webResult.HasDefinitions)
        {
            return webResult;
        }

        return null;
    }

    /// <summary>
    /// Queries Oxford Languages definitions, examples, synonyms, register labels, and IPA via Google's dictionary endpoint.
    /// Returns senses in true modern frequency order (matching Cambridge/Oxford web dictionaries).
    /// </summary>
    private async Task<DictionaryResult?> QueryOxfordLanguagesAsync(string word, CancellationToken ct)
    {
        try
        {
            string encoded = Uri.EscapeDataString(word.ToLowerInvariant());
            string url = $"https://translate.googleapis.com/translate_a/single?client=dict-chrome-ex&sl=en&tl=en&dt=md&dt=ss&dt=ex&dt=rm&q={encoded}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(ChromeUserAgent);

            using var resp = await _httpClient.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct);
            if (string.IsNullOrWhiteSpace(json) || !json.TrimStart().StartsWith("["))
                return null;

            return ParseOxfordLanguagesJson(word, json);
        }
        catch
        {
            return null;
        }
    }

    public static DictionaryResult? ParseOxfordLanguagesJson(string word, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() <= 12)
                return null;

            var defsRoot = root[12];
            if (defsRoot.ValueKind != JsonValueKind.Array || defsRoot.GetArrayLength() == 0)
                return null;

            var result = new DictionaryResult
            {
                Word = word,
                Headword = word,
                Source = "Oxford Languages"
            };

            // 1. IPA from root[0][0][3] or root[0][1][3]
            if (root[0].ValueKind == JsonValueKind.Array)
            {
                foreach (var item in root[0].EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Array && item.GetArrayLength() >= 4 && item[3].ValueKind == JsonValueKind.String)
                    {
                        string? ipa = item[3].GetString();
                        if (!string.IsNullOrWhiteSpace(ipa))
                        {
                            result.PhoneticIpa = ipa.StartsWith("/") ? ipa : $"/{ipa}/";
                            break;
                        }
                    }
                }
            }

            // 2. Synonyms map by senseId from root[11] (dt=ss)
            var synonymsBySenseId = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (root.GetArrayLength() > 11 && root[11].ValueKind == JsonValueKind.Array)
            {
                foreach (var posGroup in root[11].EnumerateArray())
                {
                    if (posGroup.ValueKind != JsonValueKind.Array || posGroup.GetArrayLength() < 2) continue;
                    var synGroups = posGroup[1];
                    if (synGroups.ValueKind != JsonValueKind.Array) continue;

                    foreach (var sg in synGroups.EnumerateArray())
                    {
                        if (sg.ValueKind != JsonValueKind.Array || sg.GetArrayLength() < 2) continue;
                        var synWords = sg[0];
                        string? senseId = sg[1].ValueKind == JsonValueKind.String ? sg[1].GetString() : null;
                        if (string.IsNullOrWhiteSpace(senseId) || synWords.ValueKind != JsonValueKind.Array) continue;

                        // Skip archaic-only synonym rows if we already have standard ones
                        bool isArchaicRow = false;
                        if (sg.GetArrayLength() > 2 && sg[2].ValueKind == JsonValueKind.Array)
                        {
                            string tagStr = sg[2].ToString();
                            if (tagStr.Contains("archaic", StringComparison.OrdinalIgnoreCase))
                                isArchaicRow = true;
                        }

                        if (!synonymsBySenseId.TryGetValue(senseId, out var list))
                        {
                            list = new List<string>();
                            synonymsBySenseId[senseId] = list;
                        }

                        if (isArchaicRow && list.Count > 0) continue;

                        foreach (var sw in synWords.EnumerateArray())
                        {
                            string? sVal = sw.GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(sVal) && !list.Contains(sVal, StringComparer.OrdinalIgnoreCase))
                            {
                                list.Add(sVal);
                            }
                        }
                    }
                }
            }

            // 3. Extra usage examples map by senseId from root[13] (dt=ex)
            var examplesBySenseId = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            if (root.GetArrayLength() > 13 && root[13].ValueKind == JsonValueKind.Array && root[13].GetArrayLength() > 0)
            {
                var exList = root[13][0];
                if (exList.ValueKind == JsonValueKind.Array)
                {
                    foreach (var exItem in exList.EnumerateArray())
                    {
                        if (exItem.ValueKind != JsonValueKind.Array || exItem.GetArrayLength() < 6) continue;
                        string rawEx = exItem[0].ValueKind == JsonValueKind.String ? (exItem[0].GetString() ?? string.Empty) : string.Empty;
                        string cleanEx = StripHtml(rawEx);
                        string? senseId = exItem[5].ValueKind == JsonValueKind.String ? exItem[5].GetString() : null;

                        if (!string.IsNullOrWhiteSpace(cleanEx) && !string.IsNullOrWhiteSpace(senseId))
                        {
                            if (!examplesBySenseId.TryGetValue(senseId, out var list))
                            {
                                list = new List<string>();
                                examplesBySenseId[senseId] = list;
                            }
                            if (!list.Contains(cleanEx, StringComparer.OrdinalIgnoreCase))
                            {
                                list.Add(cleanEx);
                            }
                        }
                    }
                }
            }

            // 4. Definitions grouped by POS from root[12] (dt=md)
            foreach (var posGroup in defsRoot.EnumerateArray())
            {
                if (posGroup.ValueKind != JsonValueKind.Array || posGroup.GetArrayLength() < 2) continue;

                string pos = posGroup[0].ValueKind == JsonValueKind.String ? (posGroup[0].GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(result.PartOfSpeech) && !string.IsNullOrWhiteSpace(pos))
                {
                    result.PartOfSpeech = pos;
                }

                if (posGroup.GetArrayLength() >= 3 && posGroup[2].ValueKind == JsonValueKind.String)
                {
                    string? hw = posGroup[2].GetString();
                    if (!string.IsNullOrWhiteSpace(hw)) result.Headword = hw;
                }

                var defItems = posGroup[1];
                if (defItems.ValueKind != JsonValueKind.Array) continue;

                foreach (var defItem in defItems.EnumerateArray())
                {
                    if (result.Senses.Count >= 10) break;
                    if (defItem.ValueKind != JsonValueKind.Array || defItem.GetArrayLength() == 0) continue;

                    string defText = defItem[0].ValueKind == JsonValueKind.String ? (defItem[0].GetString() ?? string.Empty).Trim() : string.Empty;
                    if (string.IsNullOrWhiteSpace(defText)) continue;

                    string senseId = (defItem.GetArrayLength() > 1 && defItem[1].ValueKind == JsonValueKind.String)
                        ? (defItem[1].GetString() ?? string.Empty)
                        : string.Empty;

                    string inlineExample = (defItem.GetArrayLength() > 2 && defItem[2].ValueKind == JsonValueKind.String)
                        ? (defItem[2].GetString() ?? string.Empty).Trim()
                        : string.Empty;

                    // Optional register/domain labels at index 3: [null, null, ["Heraldry"]] or [["informal"]]
                    string registerLabel = string.Empty;
                    if (defItem.GetArrayLength() > 3 && defItem[3].ValueKind == JsonValueKind.Array)
                    {
                        var labels = new List<string>();
                        ExtractNestedStrings(defItem[3], labels);
                        if (labels.Count > 0)
                        {
                            registerLabel = string.Join(", ", labels.Distinct(StringComparer.OrdinalIgnoreCase));
                        }
                    }

                    var sense = new DictionarySense
                    {
                        SenseId = senseId,
                        PartOfSpeech = pos,
                        RegisterLabel = registerLabel,
                        Definition = defText
                    };

                    if (!string.IsNullOrWhiteSpace(inlineExample))
                    {
                        sense.Examples.Add(inlineExample);
                    }

                    if (!string.IsNullOrWhiteSpace(senseId) && examplesBySenseId.TryGetValue(senseId, out var extraExamples))
                    {
                        foreach (var ex in extraExamples)
                        {
                            if (sense.Examples.Count >= 2) break;
                            if (!sense.Examples.Contains(ex, StringComparer.OrdinalIgnoreCase))
                            {
                                sense.Examples.Add(ex);
                            }
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(senseId) && synonymsBySenseId.TryGetValue(senseId, out var syns))
                    {
                        sense.Synonyms.AddRange(syns.Take(8));
                    }

                    result.Definitions.Add(defText);
                    result.Senses.Add(sense);

                    foreach (var ex in sense.Examples)
                    {
                        if (result.ExampleSentences.Count < 4 && !result.ExampleSentences.Contains(ex, StringComparer.OrdinalIgnoreCase))
                        {
                            result.ExampleSentences.Add(ex);
                        }
                    }
                }
            }

            return result.HasDefinitions ? result : null;
        }
        catch
        {
            return null;
        }
    }

    private static void ExtractNestedStrings(JsonElement element, List<string> target)
    {
        if (element.ValueKind == JsonValueKind.String)
        {
            string? s = element.GetString()?.Trim();
            if (!string.IsNullOrWhiteSpace(s)) target.Add(s);
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                ExtractNestedStrings(child, target);
            }
        }
    }

    private async Task<DictionaryResult?> QueryOfficialCambridgeApiAsync(string word, AppSettings settings, CancellationToken ct)
    {
        try
        {
            string slug = Uri.EscapeDataString(word.ToLowerInvariant().Replace(' ', '-'));
            string url = $"{settings.CambridgeBaseUrl.TrimEnd('/')}/dictionaries/{settings.CambridgeDictionaryId}/entries/{slug}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add("accessKey", settings.CambridgeApiKey);

            using var resp = await _httpClient.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var result = new DictionaryResult
            {
                Word = word,
                Headword = word,
                Source = "Cambridge Dictionary API"
            };

            if (root.TryGetProperty("entry", out var entryElem))
            {
                if (entryElem.TryGetProperty("pos", out var posElem))
                    result.PartOfSpeech = posElem.GetString() ?? string.Empty;

                if (entryElem.TryGetProperty("pronunciations", out var pronArray) && pronArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var pron in pronArray.EnumerateArray())
                    {
                        if (pron.TryGetProperty("ipa", out var ipaElem))
                            result.PhoneticIpa = $"/{ipaElem.GetString()}/";
                        if (pron.TryGetProperty("audio", out var audioElem))
                            result.AudioUrl = audioElem.GetString();
                        if (!string.IsNullOrEmpty(result.PhoneticIpa)) break;
                    }
                }

                if (entryElem.TryGetProperty("definitions", out var defArray) && defArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var def in defArray.EnumerateArray())
                    {
                        if (result.Definitions.Count >= 8) break;
                        if (def.TryGetProperty("definition", out var textElem))
                        {
                            string d = textElem.GetString() ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(d))
                            {
                                result.Definitions.Add(d);
                                result.Senses.Add(new DictionarySense
                                {
                                    PartOfSpeech = result.PartOfSpeech,
                                    Definition = d
                                });
                            }
                        }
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

    private async Task<DictionaryResult?> QueryFreeDictionaryApiAsync(string word, CancellationToken ct)
    {
        try
        {
            string url = $"https://api.dictionaryapi.dev/api/v2/entries/en/{Uri.EscapeDataString(word.ToLowerInvariant())}";
            using var resp = await _httpClient.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0)
                return null;

            var entry = root[0];
            var result = new DictionaryResult
            {
                Word = word,
                Headword = entry.TryGetProperty("word", out var wElem) ? (wElem.GetString() ?? word) : word,
                Source = "Wiktionary / Lexicon"
            };

            // Extract Phonetics & Audio
            if (entry.TryGetProperty("phonetics", out var phonetics) && phonetics.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in phonetics.EnumerateArray())
                {
                    if (string.IsNullOrEmpty(result.PhoneticIpa) && p.TryGetProperty("text", out var tElem))
                    {
                        result.PhoneticIpa = tElem.GetString() ?? string.Empty;
                    }
                    if (string.IsNullOrEmpty(result.AudioUrl) && p.TryGetProperty("audio", out var aElem))
                    {
                        string? audio = aElem.GetString();
                        if (!string.IsNullOrWhiteSpace(audio) && audio.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
                        {
                            result.AudioUrl = audio;
                        }
                    }
                }
            }

            // Extract Meanings, prioritizing meanings that have rich definitions/examples
            if (entry.TryGetProperty("meanings", out var meanings) && meanings.ValueKind == JsonValueKind.Array)
            {
                var parsedMeanings = new List<(string Pos, List<DictionarySense> Senses, bool HasExamples)>();

                foreach (var m in meanings.EnumerateArray())
                {
                    string pos = m.TryGetProperty("partOfSpeech", out var posElem) ? (posElem.GetString() ?? string.Empty) : string.Empty;
                    var senseList = new List<DictionarySense>();
                    bool hasExamples = false;

                    var meaningSynonyms = new List<string>();
                    if (m.TryGetProperty("synonyms", out var mSyns) && mSyns.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var syn in mSyns.EnumerateArray())
                        {
                            string? sv = syn.GetString()?.Trim();
                            if (!string.IsNullOrWhiteSpace(sv)) meaningSynonyms.Add(sv);
                        }
                    }

                    if (m.TryGetProperty("definitions", out var defs) && defs.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var d in defs.EnumerateArray())
                        {
                            if (d.TryGetProperty("definition", out var defText))
                            {
                                string defStr = defText.GetString() ?? string.Empty;
                                if (!string.IsNullOrWhiteSpace(defStr))
                                {
                                    var sense = new DictionarySense
                                    {
                                        PartOfSpeech = pos,
                                        Definition = defStr
                                    };

                                    if (d.TryGetProperty("example", out var exText))
                                    {
                                        string exStr = exText.GetString() ?? string.Empty;
                                        if (!string.IsNullOrWhiteSpace(exStr))
                                        {
                                            sense.Examples.Add(exStr);
                                            hasExamples = true;
                                        }
                                    }

                                    if (meaningSynonyms.Count > 0)
                                        sense.Synonyms.AddRange(meaningSynonyms.Take(6));

                                    senseList.Add(sense);
                                }
                            }
                        }
                    }

                    if (senseList.Count > 0)
                        parsedMeanings.Add((pos, senseList, hasExamples));
                }

                // Prefer meanings with examples & multiple definitions over rare single-line stubs
                var orderedMeanings = parsedMeanings
                    .OrderByDescending(pm => pm.HasExamples)
                    .ThenByDescending(pm => pm.Senses.Count)
                    .ToList();

                foreach (var pm in orderedMeanings)
                {
                    if (string.IsNullOrEmpty(result.PartOfSpeech))
                        result.PartOfSpeech = pm.Pos;

                    foreach (var sense in pm.Senses)
                    {
                        if (result.Senses.Count >= 8) break;
                        result.Senses.Add(sense);
                        result.Definitions.Add(sense.Definition);
                        foreach (var ex in sense.Examples)
                        {
                            if (result.ExampleSentences.Count < 4)
                                result.ExampleSentences.Add(ex);
                        }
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

    private async Task<DictionaryResult?> ScrapeCambridgeWebAsync(string word, CancellationToken ct)
    {
        try
        {
            string slug = Uri.EscapeDataString(word.Trim().ToLowerInvariant().Replace(' ', '-'));
            string url = $"https://dictionary.cambridge.org/dictionary/english/{slug}";
            using var resp = await _httpClient.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;

            string html = await resp.Content.ReadAsStringAsync(ct);

            // Respect Cloudflare / anti-bot gates: abort immediately if challenged
            if (html.Contains("Just a moment", StringComparison.OrdinalIgnoreCase) ||
                html.Contains("__cf_chl", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var result = new DictionaryResult
            {
                Word = word,
                Headword = word,
                Source = "Cambridge Dictionary"
            };

            var posMatch = Regex.Match(html, @"<span class=""pos dpos""[^>]*>(.*?)</span>", RegexOptions.IgnoreCase);
            if (posMatch.Success)
                result.PartOfSpeech = StripHtml(posMatch.Groups[1].Value);

            var ipaMatch = Regex.Match(html, @"<span class=""ipa dipa[^""]*""[^>]*>(.*?)</span>", RegexOptions.IgnoreCase);
            if (ipaMatch.Success)
                result.PhoneticIpa = $"/{StripHtml(ipaMatch.Groups[1].Value)}/";

            var audioMatch = Regex.Match(html, @"<source type=""audio/mpeg""\s+src=""([^""]+)""", RegexOptions.IgnoreCase);
            if (audioMatch.Success)
            {
                string audioPath = audioMatch.Groups[1].Value;
                if (!audioPath.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    audioPath = "https://dictionary.cambridge.org" + audioPath;
                result.AudioUrl = audioPath;
            }

            var defMatches = Regex.Matches(html, @"<div class=""def ddef_d db""[^>]*>(.*?)</div>", RegexOptions.IgnoreCase);
            foreach (Match m in defMatches)
            {
                if (result.Definitions.Count >= 8) break;
                string defText = StripHtml(m.Groups[1].Value).TrimEnd(':', ' ');
                if (!string.IsNullOrWhiteSpace(defText))
                {
                    result.Definitions.Add(defText);
                    result.Senses.Add(new DictionarySense
                    {
                        PartOfSpeech = result.PartOfSpeech,
                        Definition = defText
                    });
                }
            }

            return result.HasDefinitions ? result : null;
        }
        catch
        {
            return null;
        }
    }

    private static string StripHtml(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        string noTags = Regex.Replace(input, "<.*?>", string.Empty);
        return System.Net.WebUtility.HtmlDecode(noTags).Replace("\u00A0", " ").Trim();
    }
}

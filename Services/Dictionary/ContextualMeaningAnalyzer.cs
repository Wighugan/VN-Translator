using System.Text;
using System.Text.RegularExpressions;
using VisualNovelDetect.Models;

namespace VisualNovelDetect.Services.Dictionary;

/// <summary>
/// Extracts the exact containing sentence from Visual Novel dialogue boxes and analyzes
/// which dictionary sense & target-language translation best fits the target word in that sentence.
/// </summary>
public static class ContextualMeaningAnalyzer
{
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an", "and", "or", "but", "in", "on", "at", "to", "for", "of", "with", "by",
        "from", "as", "is", "was", "are", "were", "be", "been", "being", "have", "has", "had",
        "do", "does", "did", "will", "would", "shall", "should", "can", "could", "may", "might",
        "must", "that", "this", "these", "those", "it", "its", "he", "him", "his", "she", "her",
        "they", "them", "their", "we", "us", "our", "i", "me", "my", "you", "your", "not", "no",
        "so", "if", "then", "than", "when", "while", "where", "which", "who", "whom", "what",
        "very", "just", "only", "also", "too", "about", "into", "out", "up", "down", "over",
        "some", "any", "all", "one", "two", "more", "most", "much", "many", "such", "someone",
        "something", "person", "thing", "way", "used", "especially", "often", "usually"
    };

    private static readonly HashSet<string> VerbLeadWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "to", "will", "would", "shall", "should", "can", "could", "may", "might", "must",
        "do", "does", "did", "don't", "doesn't", "didn't", "won't", "wouldn't", "can't", "couldn't",
        "let", "please", "never", "always", "help", "began", "started", "tried", "want", "need", "going"
    };

    private static readonly HashSet<string> AdjectiveLeadWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "very", "quite", "rather", "somewhat", "too", "so", "really", "extremely", "fairly",
        "sounded", "sounds", "seemed", "seems", "looked", "looks", "felt", "feels", "became",
        "becomes", "appear", "appeared", "appears", "remained", "is", "was", "were", "are", "been", "being"
    };

    private static readonly HashSet<string> Determiners = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "my", "your", "his", "her", "its", "our", "their", "this", "that",
        "these", "those", "every", "each", "some", "any", "no", "another"
    };

    private static readonly HashSet<string> Prepositions = new(StringComparer.OrdinalIgnoreCase)
    {
        "in", "on", "at", "of", "for", "with", "from", "into", "onto", "toward", "towards",
        "against", "between", "through", "under", "over", "after", "before", "about", "by", "without"
    };

    // Semantic topic clusters to improve sense disambiguation when exact words differ slightly
    private static readonly List<HashSet<string>> SemanticClusters = new()
    {
        new(StringComparer.OrdinalIgnoreCase) { "dialogue", "speech", "speak", "speaking", "talk", "talking", "conversation", "voice", "tone", "write", "writing", "writes", "style", "word", "words", "letter", "prose", "sentence", "formal", "unnatural", "awkward", "stiff", "manner", "behaviour", "behavior" },
        new(StringComparer.OrdinalIgnoreCase) { "knight", "sword", "battle", "war", "castle", "enemy", "soldier", "soldiers", "army", "weapon", "fight", "attack", "rush", "forward", "blade", "shield", "monster", "dragon" },
        new(StringComparer.OrdinalIgnoreCase) { "money", "dollar", "dollars", "yen", "coin", "coins", "gold", "pay", "payment", "price", "cost", "fee", "bill", "buy", "sell", "shop", "merchant", "entry", "ticket", "goods", "service" },
        new(StringComparer.OrdinalIgnoreCase) { "police", "court", "crime", "guilty", "trial", "prisoner", "arrest", "murder", "law", "offense", "offence", "accuse", "accusation", "suspect", "detective" },
        new(StringComparer.OrdinalIgnoreCase) { "battery", "phone", "electric", "electrical", "power", "energy", "device", "voltage", "current", "wire", "lightning", "magic", "mana" },
        new(StringComparer.OrdinalIgnoreCase) { "water", "river", "lake", "ocean", "sea", "shore", "stream", "swim", "boat", "bridge", "fish", "flow" },
        new(StringComparer.OrdinalIgnoreCase) { "house", "houses", "building", "village", "villages", "roof", "wooden", "stilt", "stilts", "architecture", "wall", "floor" },
        new(StringComparer.OrdinalIgnoreCase) { "duty", "task", "mission", "responsibility", "care", "protect", "guard", "entrust", "order", "command" }
    };

    /// <summary>
    /// Cleans multi-line Visual Novel OCR text and extracts the complete sentence containing the target word.
    /// </summary>
    public static string ExtractContainingSentence(string? fullBoxText, string targetWord, string? fallbackLine = null)
    {
        string raw = !string.IsNullOrWhiteSpace(fullBoxText) ? fullBoxText : (fallbackLine ?? string.Empty);
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        // 1. Clean line breaks and optional speaker-name header line (e.g. "Sakura\nThe dialogue sounded...")
        var lines = raw
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();

        if (lines.Count > 1)
        {
            // If first line looks like a short VN speaker name (1-2 words, no sentence punctuation, doesn't contain target word)
            string firstLine = lines[0];
            bool firstContainsTarget = !string.IsNullOrWhiteSpace(targetWord) &&
                                       Regex.IsMatch(firstLine, $@"\b{Regex.Escape(targetWord)}\b", RegexOptions.IgnoreCase);
            bool looksLikeSpeaker = !firstContainsTarget &&
                                    firstLine.Length <= 24 &&
                                    firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 2 &&
                                    !Regex.IsMatch(firstLine, @"[.!?,""“”]$");
            if (looksLikeSpeaker)
            {
                lines.RemoveAt(0);
            }
        }

        // Join wrapped lines cleanly (fix hyphenated line breaks like "un-\nnatural" -> "unnatural")
        var sb = new StringBuilder();
        foreach (var line in lines)
        {
            if (sb.Length > 0)
            {
                if (sb[sb.Length - 1] == '-' && sb.Length >= 2 && char.IsLetter(sb[sb.Length - 2]))
                {
                    sb.Length -= 1; // join hyphenated word wrap
                }
                else
                {
                    sb.Append(' ');
                }
            }
            sb.Append(line);
        }

        string cleaned = Regex.Replace(sb.ToString(), @"\s+", " ").Trim();

        // Strip leading speaker prefix like "Alice: " if targetWord is after it
        var speakerColon = Regex.Match(cleaned, @"^[A-Z][A-Za-z0-9_'\- ]{0,20}:\s+(.+)$");
        if (speakerColon.Success)
        {
            string afterColon = speakerColon.Groups[1].Value.Trim();
            if (string.IsNullOrWhiteSpace(targetWord) ||
                Regex.IsMatch(afterColon, $@"\b{Regex.Escape(targetWord)}\b", RegexOptions.IgnoreCase))
            {
                cleaned = afterColon;
            }
        }

        if (string.IsNullOrWhiteSpace(targetWord))
            return cleaned;

        // 2. Split into sentences (preserving ellipses "..." and common abbreviations like Mr., Dr., Mrs., Ms.)
        string protectedText = Regex.Replace(cleaned, @"\b(Mr|Mrs|Ms|Dr|Prof|Sr|Jr|St)\.", "$1<DOT>", RegexOptions.IgnoreCase);
        protectedText = protectedText.Replace("...", "<ELLIPSIS>");

        var sentences = Regex.Split(protectedText, @"(?<=[.!?。！？])\s+")
            .Select(s => s.Replace("<DOT>", ".").Replace("<ELLIPSIS>", "...").Trim())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();

        if (sentences.Count <= 1)
            return cleaned;

        // Find the exact sentence containing targetWord
        var exactRegex = new Regex($@"\b{Regex.Escape(targetWord)}\b", RegexOptions.IgnoreCase);
        var match = sentences.FirstOrDefault(s => exactRegex.IsMatch(s));
        if (!string.IsNullOrWhiteSpace(match))
            return match;

        var containsMatch = sentences.FirstOrDefault(s => s.Contains(targetWord, StringComparison.OrdinalIgnoreCase));
        return !string.IsNullOrWhiteSpace(containsMatch) ? containsMatch : cleaned;
    }

    /// <summary>
    /// Infers the most likely part of speech of targetWord inside the English sentence using syntactic context.
    /// </summary>
    public static string InferPartOfSpeechInSentence(string sentence, string targetWord)
    {
        if (string.IsNullOrWhiteSpace(sentence) || string.IsNullOrWhiteSpace(targetWord))
            return string.Empty;

        var tokens = Regex.Matches(sentence, @"[A-Za-z']+|[.,!?;:]")
            .Select(m => m.Value)
            .ToList();

        int idx = tokens.FindIndex(t => t.Equals(targetWord, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
            idx = tokens.FindIndex(t => t.StartsWith(targetWord, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
            return string.Empty;

        string prev = idx > 0 ? tokens[idx - 1].ToLowerInvariant() : string.Empty;
        string prev2 = idx > 1 ? tokens[idx - 2].ToLowerInvariant() : string.Empty;
        string next = idx + 1 < tokens.Count ? tokens[idx + 1].ToLowerInvariant() : string.Empty;
        bool nextIsPunct = string.IsNullOrEmpty(next) || Regex.IsMatch(next, @"^[.,!?;:]$");

        // Strong adverb cue
        if (targetWord.EndsWith("ly", StringComparison.OrdinalIgnoreCase) && targetWord.Length > 4)
            return "adverb";

        // Strong verb cues: "will charge", "to charge", "began to charge", "didn't charge", "they charge you"
        if (prev == "to" && !nextIsPunct && !Determiners.Contains(next) && next != "the")
            return "verb";
        if (VerbLeadWords.Contains(prev) && prev != "to")
            return "verb";
        if (prev == "to" && (Prepositions.Contains(next) || next is "you" or "him" or "her" or "them" or "me" or "us" or "it" or "up" or "out" or "down"))
            return "verb";

        // Strong adjective cues: "sounded stilted", "very stilted", "somewhat stilted", "stilted and unnatural", "a stilted style"
        if (AdjectiveLeadWords.Contains(prev))
            return "adjective";
        if (prev == "and" && AdjectiveLeadWords.Contains(prev2))
            return "adjective";
        if (Determiners.Contains(prev) && !nextIsPunct && !Prepositions.Contains(next) &&
            !VerbLeadWords.Contains(next) && next != "and" && next != "or" && next != "is" && next != "was" && next != "are" && next != "were")
        {
            // e.g. "a stilted style", "his stilted voice" -> adjective modifying the following noun
            return "adjective";
        }
        if (prev == "and" && idx >= 2 && tokens[idx - 2].EndsWith("al", StringComparison.OrdinalIgnoreCase))
            return "adjective";

        // Strong noun cues: "the charge is", "a charge of", "in charge", "free of charge"
        if (Determiners.Contains(prev) && (nextIsPunct || Prepositions.Contains(next) || next is "is" or "was" or "are" or "were" or "will" or "has" or "had" or "of"))
            return "noun";
        if (Prepositions.Contains(prev) && (nextIsPunct || Prepositions.Contains(next)))
            return "noun";

        return string.Empty;
    }

    /// <summary>
    /// Analyzes what the target word specifically means in the given sentence by combining:
    /// 1) Sentence-level translation matching against all Google Translate alternatives (dt=at, dt=bd)
    /// 2) Syntactic POS inference + semantic sense disambiguation over Oxford/Cambridge senses
    /// </summary>
    public static ContextualWordAnalysis? AnalyzeWordInSentence(
        string targetWord,
        string? sentence,
        DictionaryResult? dictResult,
        TranslationResult? transResult,
        bool isFromDialogueBox)
    {
        if (string.IsNullOrWhiteSpace(targetWord) || string.IsNullOrWhiteSpace(sentence))
            return null;

        string cleanSentence = sentence.Trim();
        string translatedSentence = (transResult?.SentenceContextTranslated ?? string.Empty).Normalize(NormalizationForm.FormC).Trim();

        // 1. Infer grammatical POS from sentence structure
        string inferredPos = InferPartOfSpeechInSentence(cleanSentence, targetWord);

        // 2. Match exact in-context translation inside the translated sentence
        string contextualTrans = FindInContextTranslation(transResult, translatedSentence, inferredPos);

        // 3. Score and pick the best matching dictionary sense
        DictionarySense? bestSense = PickBestSense(cleanSentence, targetWord, inferredPos, dictResult?.Senses);

        if (dictResult?.Senses != null)
        {
            foreach (var s in dictResult.Senses)
                s.IsContextMatch = false;

            if (bestSense != null)
                bestSense.IsContextMatch = true;
        }

        string effectivePos = !string.IsNullOrWhiteSpace(bestSense?.PartOfSpeech)
            ? bestSense.PartOfSpeech
            : inferredPos;

        // If we didn't find a literal match inside translatedSentence, check if POS-specific bilingual dict has a better match
        if (string.IsNullOrWhiteSpace(contextualTrans) &&
            !string.IsNullOrWhiteSpace(effectivePos) &&
            transResult?.TranslationsByPos != null &&
            transResult.TranslationsByPos.TryGetValue(effectivePos, out var posTransList) &&
            posTransList.Count > 0)
        {
            // Keep default TranslatedWord unless it disagrees, or pick the first POS match when translatedWord is empty
            if (string.IsNullOrWhiteSpace(transResult.TranslatedWord))
            {
                contextualTrans = posTransList[0];
            }
        }

        var analysis = new ContextualWordAnalysis
        {
            TargetWord = targetWord,
            FullSentenceOriginal = cleanSentence,
            FullSentenceTranslated = translatedSentence,
            ContextualWordTranslation = contextualTrans,
            ContextualPartOfSpeech = effectivePos,
            MatchedDefinitionEn = bestSense?.Definition ?? string.Empty,
            MatchedSynonyms = bestSense?.Synonyms.Take(5).ToList() ?? new List<string>(),
            IsFromDialogueBox = isFromDialogueBox
        };

        return analysis.HasAnyContent ? analysis : null;
    }

    /// <summary>
    /// Searches all Google Translate candidate translations (primary, dt=at alternatives, dt=bd bilingual dictionary)
    /// to find the exact translation phrase that actually appears inside the full translated sentence!
    /// Example: "stilted" has alternatives ["đi cà kheo", "cứng nhắc"].
    /// In "Cuộc đối thoại nghe có vẻ cứng nhắc và thiếu tự nhiên.", "cứng nhắc" matches directly!
    /// </summary>
    public static string FindInContextTranslation(TranslationResult? transResult, string translatedSentence, string inferredPos)
    {
        if (transResult == null || string.IsNullOrWhiteSpace(translatedSentence))
            return string.Empty;

        string normSentence = translatedSentence.Normalize(NormalizationForm.FormC).ToLowerInvariant();

        // Collect all candidate translations with priority
        var candidates = new List<(string Text, int Priority)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string? text, int priority)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            string norm = text.Trim().Normalize(NormalizationForm.FormC);
            if (norm.Length < 2) return;
            if (seen.Add(norm))
                candidates.Add((norm, priority));
        }

        // Priority 1: POS-matched bilingual dictionary candidates
        if (!string.IsNullOrWhiteSpace(inferredPos) &&
            transResult.TranslationsByPos.TryGetValue(inferredPos, out var posMatches))
        {
            foreach (var p in posMatches) AddCandidate(p, 3);
        }

        // Priority 2: Alternate translations (dt=at — often the most natural modern translations!)
        foreach (var alt in transResult.AlternativeTranslations) AddCandidate(alt, 2);

        // Priority 3: Primary isolated translation
        AddCandidate(transResult.TranslatedWord, 1);

        // Priority 4: Any other POS translations
        foreach (var kv in transResult.TranslationsByPos)
        {
            foreach (var item in kv.Value) AddCandidate(item, 1);
        }

        // Find candidates that actually appear in the translated sentence (prefer longer phrases & higher priority)
        string bestMatch = string.Empty;
        int bestScore = -1;

        foreach (var (cand, priority) in candidates)
        {
            string candLower = cand.ToLowerInvariant();
            if (ContainsWholePhrase(normSentence, candLower))
            {
                int score = (candLower.Length * 10) + (priority * 5);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestMatch = cand;
                }
            }
        }

        return bestMatch;
    }

    private static bool ContainsWholePhrase(string haystack, string needle)
    {
        int start = 0;
        while ((start = haystack.IndexOf(needle, start, StringComparison.Ordinal)) >= 0)
        {
            bool leftOk = start == 0 || !char.IsLetterOrDigit(haystack[start - 1]);
            int end = start + needle.Length;
            bool rightOk = end == haystack.Length || !char.IsLetterOrDigit(haystack[end]);
            if (leftOk && rightOk) return true;
            start += needle.Length;
        }
        return false;
    }

    private static DictionarySense? PickBestSense(
        string sentence,
        string targetWord,
        string inferredPos,
        List<DictionarySense>? senses)
    {
        if (senses == null || senses.Count == 0) return null;
        if (senses.Count == 1) return senses[0];

        var sentenceWords = ExtractContentWords(sentence, targetWord);
        var sentenceClusters = GetMatchingClusterIndices(sentenceWords);

        DictionarySense? best = null;
        double bestScore = double.NegativeInfinity;

        for (int i = 0; i < senses.Count; i++)
        {
            var sense = senses[i];
            double score = 0;

            // 1. Frequency prior (earlier Oxford senses are more common)
            score += Math.Max(0, 2.5 - (i * 0.4));

            // 2. POS match bonus
            if (!string.IsNullOrWhiteSpace(inferredPos) &&
                !string.IsNullOrWhiteSpace(sense.PartOfSpeech))
            {
                if (sense.PartOfSpeech.Equals(inferredPos, StringComparison.OrdinalIgnoreCase))
                    score += 5.5;
                else
                    score -= 1.5;
            }

            // 3. Penalize archaic / obscure domain senses unless explicitly triggered
            if (sense.HasRegister &&
                (sense.RegisterLabel.Contains("archaic", StringComparison.OrdinalIgnoreCase) ||
                 sense.RegisterLabel.Contains("Heraldry", StringComparison.OrdinalIgnoreCase) ||
                 sense.RegisterLabel.Contains("dated", StringComparison.OrdinalIgnoreCase)))
            {
                score -= 3.5;
            }

            // 4. Direct content-word overlap between sentence and (definition + examples + synonyms)
            var senseBag = new StringBuilder();
            senseBag.Append(sense.Definition).Append(' ');
            foreach (var ex in sense.Examples) senseBag.Append(ex).Append(' ');
            foreach (var syn in sense.Synonyms) senseBag.Append(syn).Append(' ');

            var senseWords = ExtractContentWords(senseBag.ToString(), targetWord);
            foreach (var sw in sentenceWords)
            {
                if (senseWords.Contains(sw) || senseWords.Any(w => SharesStem(w, sw)))
                {
                    score += 3.0;
                }
            }

            // 5. Semantic cluster overlap (e.g., dialogue/writes/style <-> talking/writing/stiff)
            var senseClusters = GetMatchingClusterIndices(senseWords);
            foreach (int c in sentenceClusters)
            {
                if (senseClusters.Contains(c))
                    score += 3.5;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = sense;
            }
        }

        return best;
    }

    private static HashSet<string> ExtractContentWords(string text, string excludeWord)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in Regex.Matches(text, @"[A-Za-z]{3,}"))
        {
            string w = m.Value.ToLowerInvariant();
            if (w.Equals(excludeWord, StringComparison.OrdinalIgnoreCase)) continue;
            if (StopWords.Contains(w)) continue;
            set.Add(w);
        }
        return set;
    }

    private static HashSet<int> GetMatchingClusterIndices(HashSet<string> words)
    {
        var result = new HashSet<int>();
        for (int i = 0; i < SemanticClusters.Count; i++)
        {
            foreach (var w in words)
            {
                if (SemanticClusters[i].Contains(w))
                {
                    result.Add(i);
                    break;
                }
            }
        }
        return result;
    }

    private static bool SharesStem(string a, string b)
    {
        if (a.Length < 4 || b.Length < 4) return false;
        int prefixLen = Math.Min(5, Math.Min(a.Length, b.Length));
        return a.AsSpan(0, prefixLen).Equals(b.AsSpan(0, prefixLen), StringComparison.OrdinalIgnoreCase);
    }
}

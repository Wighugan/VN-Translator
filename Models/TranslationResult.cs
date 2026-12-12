namespace VisualNovelDetect.Models;

/// <summary>
/// Represents the result of a translation lookup.
/// </summary>
public class TranslationResult
{
    public string OriginalWord { get; set; } = string.Empty;
    public string TranslatedWord { get; set; } = string.Empty;
    public string? ContextualWordTranslation { get; set; }
    public List<string> AlternativeTranslations { get; set; } = new();
    public Dictionary<string, List<string>> TranslationsByPos { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? SentenceContextOriginal { get; set; }
    public string? SentenceContextTranslated { get; set; }
    public string SourceLanguage { get; set; } = "en";
    public string TargetLanguage { get; set; } = "vi";

    public bool HasSentenceTranslation => !string.IsNullOrWhiteSpace(SentenceContextTranslated);
    public bool HasAlternatives => AlternativeTranslations.Count > 0;
    public string AlternativesDisplay => AlternativeTranslations.Count > 0
        ? string.Join(" · ", AlternativeTranslations.Take(6))
        : string.Empty;
}

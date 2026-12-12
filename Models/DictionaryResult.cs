namespace VisualNovelDetect.Models;

/// <summary>
/// Represents the result of a dictionary lookup.
/// </summary>
public class DictionaryResult
{
    public string Word { get; set; } = string.Empty;
    public string Headword { get; set; } = string.Empty;
    public string PartOfSpeech { get; set; } = string.Empty;
    public string PhoneticIpa { get; set; } = string.Empty;
    public string? AudioUrl { get; set; }
    public List<string> Definitions { get; set; } = new();
    public List<string> ExampleSentences { get; set; } = new();
    public List<DictionarySense> Senses { get; set; } = new();
    public string Source { get; set; } = "Oxford Languages";

    // Idiom / Phrasal verb detection
    public DetectedIdiomInfo? DetectedIdiom { get; set; }

    // Contextual meaning analysis within the captured sentence
    public ContextualWordAnalysis? ContextualAnalysis { get; set; }

    public bool HasDefinitions => Definitions.Count > 0 || Senses.Count > 0;
    public bool HasAudio => !string.IsNullOrWhiteSpace(AudioUrl);
    public bool HasExamples => ExampleSentences.Count > 0;
    public bool HasIdiom => DetectedIdiom != null && !string.IsNullOrWhiteSpace(DetectedIdiom.Phrase);
    public bool HasSenses => Senses.Count > 0;
    public bool HasContextualAnalysis => ContextualAnalysis != null && ContextualAnalysis.HasAnyContent;
}

public class DictionarySense
{
    public string SenseId { get; set; } = string.Empty;
    public string PartOfSpeech { get; set; } = string.Empty;
    public string Grammar { get; set; } = string.Empty; // e.g. [ C ], [ U ], [ T ], [ I ]
    public string RegisterLabel { get; set; } = string.Empty; // e.g. disapproving, literary, informal, archaic
    public string CefrLevel { get; set; } = string.Empty; // e.g. B1, B2, C1, C2
    public string Definition { get; set; } = string.Empty;
    public List<string> Examples { get; set; } = new();
    public List<string> Synonyms { get; set; } = new();
    public bool IsContextMatch { get; set; }

    public bool HasPartOfSpeech => !string.IsNullOrWhiteSpace(PartOfSpeech);
    public bool HasGrammar => !string.IsNullOrWhiteSpace(Grammar);
    public bool HasRegister => !string.IsNullOrWhiteSpace(RegisterLabel);
    public bool HasCefr => !string.IsNullOrWhiteSpace(CefrLevel);
    public bool HasExamples => Examples.Count > 0;
    public bool HasSynonyms => Synonyms.Count > 0;
    public string SynonymsDisplay => Synonyms.Count > 0 ? string.Join(", ", Synonyms.Take(6)) : string.Empty;
}

public class DetectedIdiomInfo
{
    public string Phrase { get; set; } = string.Empty;
    public string Meaning { get; set; } = string.Empty;
    public string Translation { get; set; } = string.Empty;
    public string? Example { get; set; }

    public bool HasTranslation => !string.IsNullOrWhiteSpace(Translation);
    public bool HasMeaning => !string.IsNullOrWhiteSpace(Meaning);
}

public class ContextualWordAnalysis
{
    public string TargetWord { get; set; } = string.Empty;
    public string FullSentenceOriginal { get; set; } = string.Empty;
    public string FullSentenceTranslated { get; set; } = string.Empty;
    public string ContextualWordTranslation { get; set; } = string.Empty;
    public string ContextualPartOfSpeech { get; set; } = string.Empty;
    public string MatchedDefinitionEn { get; set; } = string.Empty;
    public string MatchedDefinitionTranslated { get; set; } = string.Empty;
    public List<string> MatchedSynonyms { get; set; } = new();
    public bool IsFromDialogueBox { get; set; }

    public bool HasContextualWordTranslation => !string.IsNullOrWhiteSpace(ContextualWordTranslation);
    public bool HasContextualPos => !string.IsNullOrWhiteSpace(ContextualPartOfSpeech);
    public bool HasMatchedDefinition => !string.IsNullOrWhiteSpace(MatchedDefinitionEn);
    public bool HasMatchedDefinitionTranslated => !string.IsNullOrWhiteSpace(MatchedDefinitionTranslated);
    public bool HasSynonyms => MatchedSynonyms.Count > 0;
    public string SynonymsDisplay => MatchedSynonyms.Count > 0 ? string.Join(", ", MatchedSynonyms.Take(5)) : string.Empty;
    public bool HasAnyContent => HasContextualWordTranslation || HasMatchedDefinition || !string.IsNullOrWhiteSpace(FullSentenceTranslated);
}

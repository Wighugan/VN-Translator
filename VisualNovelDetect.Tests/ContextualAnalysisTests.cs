using System.Net.Http;
using VisualNovelDetect.Models;
using VisualNovelDetect.Services.Dictionary;
using VisualNovelDetect.Services.Translation;
using VisualNovelDetect.ViewModels;
using Xunit;

namespace VisualNovelDetect.Tests;

public class ContextualAnalysisTests
{
    [Fact]
    public void ExtractContainingSentence_StripsVnSpeakerAndPicksExactSentence()
    {
        string vnBoxText = "Sakura\nI tried to talk to him earlier. The dialogue sounded stilted\nand unnatural, perhaps because he was nervous.";

        string extracted = ContextualMeaningAnalyzer.ExtractContainingSentence(vnBoxText, "stilted");

        Assert.Equal("The dialogue sounded stilted and unnatural, perhaps because he was nervous.", extracted);
    }

    [Fact]
    public void ExtractContainingSentence_StripsSpeakerColonPrefix()
    {
        string vnBoxText = "Narrator: He writes in a formal and somewhat stilted style.";

        string extracted = ContextualMeaningAnalyzer.ExtractContainingSentence(vnBoxText, "stilted");

        Assert.Equal("He writes in a formal and somewhat stilted style.", extracted);
    }

    [Theory]
    [InlineData("The dialogue sounded stilted and unnatural.", "stilted", "adjective")]
    [InlineData("He writes in a formal and somewhat stilted style.", "stilted", "adjective")]
    [InlineData("The knight began to charge toward the castle.", "charge", "verb")]
    [InlineData("They will charge you ten dollars for entry.", "charge", "verb")]
    [InlineData("There is a charge for admission.", "charge", "noun")]
    public void InferPartOfSpeechInSentence_DetectsCorrectGrammarRole(string sentence, string word, string expectedPos)
    {
        string pos = ContextualMeaningAnalyzer.InferPartOfSpeechInSentence(sentence, word);
        Assert.Equal(expectedPos, pos);
    }

    [Fact]
    public void AnalyzeWordInSentence_Stilted_MatchesCungNhacAndUnnaturalSense()
    {
        var dict = new DictionaryResult
        {
            Word = "stilted",
            PartOfSpeech = "adjective",
            Senses = new List<DictionarySense>
            {
                new()
                {
                    PartOfSpeech = "adjective",
                    Definition = "(of a manner of talking or writing) stiff and self-conscious or unnatural.",
                    Synonyms = new List<string> { "strained", "forced", "stiff", "unnatural" },
                    Examples = new List<string> { "we made stilted conversation" }
                },
                new()
                {
                    PartOfSpeech = "adjective",
                    Definition = "standing on stilts.",
                    Examples = new List<string> { "villages of stilted houses" }
                }
            }
        };

        var trans = new TranslationResult
        {
            OriginalWord = "stilted",
            TranslatedWord = "đi cà kheo",
            AlternativeTranslations = new List<string> { "cứng nhắc", "đi cà khêu" },
            SentenceContextOriginal = "The dialogue sounded stilted and unnatural.",
            SentenceContextTranslated = "Cuộc đối thoại nghe có vẻ cứng nhắc và thiếu tự nhiên."
        };

        var analysis = ContextualMeaningAnalyzer.AnalyzeWordInSentence(
            "stilted",
            "The dialogue sounded stilted and unnatural.",
            dict,
            trans,
            isFromDialogueBox: true);

        Assert.NotNull(analysis);
        Assert.True(analysis.IsFromDialogueBox);
        Assert.Equal("cứng nhắc", analysis.ContextualWordTranslation);
        Assert.Equal("adjective", analysis.ContextualPartOfSpeech);
        Assert.Contains("stiff and self-conscious or unnatural", analysis.MatchedDefinitionEn);
        Assert.True(dict.Senses[0].IsContextMatch);
        Assert.False(dict.Senses[1].IsContextMatch);
    }

    [Fact]
    public void AnalyzeWordInSentence_Charge_DisambiguatesFeeVsAttack()
    {
        var senses = new List<DictionarySense>
        {
            new()
            {
                PartOfSpeech = "verb",
                Definition = "demand (an amount) as a price from someone for a service rendered or goods supplied.",
                Synonyms = new List<string> { "ask in payment", "bill", "price" }
            },
            new()
            {
                PartOfSpeech = "verb",
                Definition = "rush forward in attack.",
                Synonyms = new List<string> { "rush", "storm", "attack", "lunge" }
            }
        };

        var dictFee = new DictionaryResult { Word = "charge", Senses = senses.Select(s => new DictionarySense { PartOfSpeech = s.PartOfSpeech, Definition = s.Definition, Synonyms = new List<string>(s.Synonyms) }).ToList() };
        var transFee = new TranslationResult
        {
            OriginalWord = "charge",
            TranslatedWord = "thù lao",
            AlternativeTranslations = new List<string> { "sạc pin", "tính phí" },
            SentenceContextTranslated = "Họ sẽ tính phí cho bạn mười đô la để vào."
        };

        var feeAnalysis = ContextualMeaningAnalyzer.AnalyzeWordInSentence("charge", "They will charge you ten dollars for entry.", dictFee, transFee, true);
        Assert.NotNull(feeAnalysis);
        Assert.Equal("tính phí", feeAnalysis.ContextualWordTranslation);
        Assert.Contains("price", feeAnalysis.MatchedDefinitionEn);

        var dictAttack = new DictionaryResult { Word = "charge", Senses = senses.Select(s => new DictionarySense { PartOfSpeech = s.PartOfSpeech, Definition = s.Definition, Synonyms = new List<string>(s.Synonyms) }).ToList() };
        var attackAnalysis = ContextualMeaningAnalyzer.AnalyzeWordInSentence("charge", "The knight began to charge toward the castle.", dictAttack, null, true);
        Assert.NotNull(attackAnalysis);
        Assert.Contains("rush forward in attack", attackAnalysis.MatchedDefinitionEn);
    }

    [Fact]
    public async Task LiveDictionary_Stilted_ReturnsAdjectiveFromOxfordLanguagesNotVerb()
    {
        var settingsService = new FakeSettingsService { CurrentSettings = new AppSettings() };
        using var httpClient = new HttpClient();
        var service = new CambridgeDictionaryService(httpClient, settingsService);

        var result = await service.GetDefinitionAsync("stilted");

        Assert.NotNull(result);
        Assert.Equal("adjective", result.PartOfSpeech, ignoreCase: true);
        Assert.Equal("Oxford Languages", result.Source);
        Assert.Contains(result.Definitions, d => d.Contains("unnatural", StringComparison.OrdinalIgnoreCase));
        Assert.True(result.Senses.Count >= 1);
    }

    [Fact]
    public async Task LiveTranslation_Stilted_IncludesCungNhacAlternative()
    {
        var settingsService = new FakeSettingsService
        {
            CurrentSettings = new AppSettings
            {
                TargetLanguage = "vi",
                SourceLanguage = "en",
                TranslateContextSentence = true
            }
        };
        using var httpClient = new HttpClient();
        var service = new GoogleTranslationService(httpClient, settingsService);

        var trans = await service.TranslateWordAndContextAsync(
            "stilted",
            "The dialogue sounded stilted and unnatural.",
            "vi",
            "en");

        Assert.NotNull(trans);
        Assert.True(trans.HasAlternatives);
        Assert.Contains(trans.AlternativeTranslations, a => a.Contains("cứng nhắc", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("cứng nhắc", trans.SentenceContextTranslated ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PopupViewModel_DialogueBoxMode_IsOptionalAndTogglesCleanly()
    {
        var fakeAudio = new FakeAudioPlayer();
        var fakeSettings = new FakeSettingsService
        {
            CurrentSettings = new AppSettings
            {
                UseDialogueBoxMode = false,
                DialogueRegion = new ScreenRegion(100, 700, 1200, 220)
            }
        };

        var vm = new PopupViewModel(fakeAudio, fakeSettings);
        Assert.False(vm.UseDialogueBoxMode);
        Assert.Equal("📐 Box", vm.BoxButtonText);

        vm.ToggleDialogueBoxModeCommand.Execute(null);
        Assert.True(vm.UseDialogueBoxMode);
        Assert.Equal("📐 Box: ON", vm.BoxButtonText);
        Assert.True(fakeSettings.CurrentSettings.UseDialogueBoxMode);

        vm.ToggleDialogueBoxModeCommand.Execute(null);
        Assert.False(vm.UseDialogueBoxMode);
        Assert.False(fakeSettings.CurrentSettings.UseDialogueBoxMode);
    }
}

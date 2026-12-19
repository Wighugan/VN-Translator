using System.Windows;
using VisualNovelDetect.Models;
using VisualNovelDetect.Services.Lookup;
using VisualNovelDetect.Services.Ocr;
using VisualNovelDetect.ViewModels;
using Xunit;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;

namespace VisualNovelDetect.Tests;

public class OcrFilterAndRewriteTests
{
    [Theory]
    [InlineData("stilted", true)]
    [InlineData("don't", true)]
    [InlineData("sister-in-law", true)]
    [InlineData("I", true)]
    [InlineData("a", true)]
    [InlineData("こんにちは", true)]
    [InlineData("|", false)]
    [InlineData("•", false)]
    [InlineData("==", false)]
    [InlineData("1234", false)]
    [InlineData("1|l0", false)]
    [InlineData("l", false)]
    [InlineData("r", false)]
    [InlineData("v", false)]
    [InlineData("", false)]
    public void IsLikelyValidWord_FiltersOcrNoiseAndAcceptsRealWords(string input, bool expectedValid)
    {
        Assert.Equal(expectedValid, WindowsMediaOcrService.IsLikelyValidWord(input));
    }

    [Fact]
    public void SelectBestWordAtCursor_RejectsDistantUnrelatedWord()
    {
        var words = new List<DetectedWordInfo>
        {
            new()
            {
                CleanWord = "distant",
                PhysicalBoundingBox = new Rect(500, 500, 80, 24)
            }
        };

        var result = WindowsMediaOcrService.SelectBestWordAtCursor(words, new Point(100, 100), new Point(100, 100));
        Assert.Null(result);
    }

    [Fact]
    public void SelectBestWordAtCursor_PrefersRealWordOverNoiseArtifactAtCursor()
    {
        var words = new List<DetectedWordInfo>
        {
            new()
            {
                CleanWord = "l",
                PhysicalBoundingBox = new Rect(100, 100, 10, 20)
            },
            new()
            {
                CleanWord = "stilted",
                PhysicalBoundingBox = new Rect(98, 98, 70, 24)
            }
        };

        var result = WindowsMediaOcrService.SelectBestWordAtCursor(words, new Point(105, 110), new Point(105, 110));
        Assert.NotNull(result);
        Assert.Equal("stilted", result.CleanWord);
    }

    [Fact]
    public void SelectBestWordAtCursor_PrefersSameLineOverVerticalNeighbor()
    {
        var words = new List<DetectedWordInfo>
        {
            new()
            {
                CleanWord = "above",
                PhysicalBoundingBox = new Rect(100, 72, 60, 20) // 18px vertically above cursor
            },
            new()
            {
                CleanWord = "target",
                PhysicalBoundingBox = new Rect(130, 100, 60, 20) // 25px horizontally on the exact same line
            }
        };

        // Cursor at (105, 110) — vertically aligned with "target" (y=100..120), 18px below "above" (y=72..92)
        var result = WindowsMediaOcrService.SelectBestWordAtCursor(words, new Point(105, 110), new Point(105, 110));
        Assert.NotNull(result);
        Assert.Equal("target", result.CleanWord);
    }

    [Fact]
    public void SelectBetterOcrCandidate_PrefersCleanAlphabeticWordOverTypoArtifact()
    {
        var pass1 = new DetectedWordInfo { CleanWord = "st1lted", DistanceToCursor = 0 };
        var pass2 = new DetectedWordInfo { CleanWord = "stilted", DistanceToCursor = 2 };

        var chosen = LookupCoordinator.SelectBetterOcrCandidate(pass1, pass2);
        Assert.NotNull(chosen);
        Assert.Equal("stilted", chosen.CleanWord);
    }

    [Fact]
    public void PopupViewModel_RewriteWord_PatchesSentenceAndTriggersManualLookup()
    {
        var fakeAudio = new FakeAudioPlayer();
        var fakeSettings = new FakeSettingsService { CurrentSettings = new AppSettings() };
        var vm = new PopupViewModel(fakeAudio, fakeSettings);

        bool focused = false;
        bool restoredNoActivate = false;
        string? lookedUpWord = null;
        string? lookedUpSentence = null;
        bool lookedUpFromBox = false;

        vm.RequestFocusEditBox += () => focused = true;
        vm.RequestRestoreNoActivate += () => restoredNoActivate = true;
        vm.RequestManualLookup += (w, s, fromBox) =>
        {
            lookedUpWord = w;
            lookedUpSentence = s;
            lookedUpFromBox = fromBox;
        };

        vm.PrepareForLookup(new DetectedWordInfo
        {
            CleanWord = "st1lted",
            SurroundingSentence = "The dialogue sounded st1lted and unnatural.",
            IsFromDialogueBox = true
        });

        // Begin edit
        vm.BeginEditWordCommand.Execute(null);
        Assert.True(vm.IsEditingWord);
        Assert.True(focused);
        Assert.Equal("st1lted", vm.EditableWord);

        // User rewrites misread word
        vm.EditableWord = "stilted";
        vm.SubmitEditedWordCommand.Execute(null);

        Assert.False(vm.IsEditingWord);
        Assert.True(restoredNoActivate);
        Assert.Equal("stilted", lookedUpWord);
        Assert.Equal("The dialogue sounded stilted and unnatural.", lookedUpSentence);
        Assert.True(lookedUpFromBox);
    }

    [Fact]
    public void PopupViewModel_CancelEditWord_RestoresNoActivate()
    {
        var fakeAudio = new FakeAudioPlayer();
        var fakeSettings = new FakeSettingsService { CurrentSettings = new AppSettings() };
        var vm = new PopupViewModel(fakeAudio, fakeSettings);

        bool restored = false;
        vm.RequestRestoreNoActivate += () => restored = true;

        vm.PrepareForLookup(new DetectedWordInfo { CleanWord = "adventure" });
        vm.BeginEditWordCommand.Execute(null);
        vm.EditableWord = "typo";

        vm.CancelEditWordCommand.Execute(null);

        Assert.False(vm.IsEditingWord);
        Assert.Equal("adventure", vm.EditableWord);
        Assert.True(restored);
    }
}

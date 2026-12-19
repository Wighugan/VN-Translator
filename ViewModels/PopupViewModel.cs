using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using VisualNovelDetect.Models;
using VisualNovelDetect.Native;
using VisualNovelDetect.Services.Audio;
using VisualNovelDetect.Services.Settings;

namespace VisualNovelDetect.ViewModels;

public partial class PopupViewModel : ObservableObject
{
    private readonly IAudioPlayerService _audioPlayer;
    private readonly ISettingsService _settingsService;
    private System.Windows.Threading.DispatcherTimer? _autoCloseTimer;

    [ObservableProperty]
    private string _word = string.Empty;

    [ObservableProperty]
    private bool _isEditingWord;

    [ObservableProperty]
    private string _editableWord = string.Empty;

    [ObservableProperty]
    private string _headword = string.Empty;

    [ObservableProperty]
    private string _partOfSpeech = string.Empty;

    [ObservableProperty]
    private string _phoneticIpa = string.Empty;

    [ObservableProperty]
    private string? _audioUrl;

    [ObservableProperty]
    private string _dictionarySourceDisplay = "OXFORD LANGUAGES";

    [ObservableProperty]
    private string _translatedWord = string.Empty;

    [ObservableProperty]
    private string _alternativeTranslationsDisplay = string.Empty;

    [ObservableProperty]
    private string? _sentenceContextOriginal;

    [ObservableProperty]
    private string? _sentenceContextTranslated;

    [ObservableProperty]
    private bool _isFromDialogueBox;

    [ObservableProperty]
    private bool _useDialogueBoxMode;

    // In-Context Word Meaning Analysis
    [ObservableProperty]
    private bool _hasContextualAnalysis;

    [ObservableProperty]
    private string _contextualWordMeaning = string.Empty;

    [ObservableProperty]
    private string _contextualPartOfSpeech = string.Empty;

    [ObservableProperty]
    private string _contextualDefinitionTranslated = string.Empty;

    [ObservableProperty]
    private string _contextualDefinitionEn = string.Empty;

    [ObservableProperty]
    private string _contextualSynonymsDisplay = string.Empty;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private string _errorMessage = string.Empty;

    [ObservableProperty]
    private bool _isPinned;

    // Idiom / Phrasal Verb Detection
    [ObservableProperty]
    private bool _hasDetectedIdiom;

    [ObservableProperty]
    private string _detectedIdiomPhrase = string.Empty;

    [ObservableProperty]
    private string _detectedIdiomMeaning = string.Empty;

    [ObservableProperty]
    private string _detectedIdiomTranslation = string.Empty;

    [ObservableProperty]
    private bool _isVisible;

    [ObservableProperty]
    private double _windowLeft;

    [ObservableProperty]
    private double _windowTop;

    [ObservableProperty]
    private double _popupWidth = 420;

    [ObservableProperty]
    private double _popupHeight = 460;

    [ObservableProperty]
    private double _popupOpacity = 0.96;

    [ObservableProperty]
    private string _targetLanguageDisplay = "VI";

    [ObservableProperty]
    private bool _isMoving;

    public ObservableCollection<string> Definitions { get; } = new();
    public ObservableCollection<string> ExampleSentences { get; } = new();
    public ObservableCollection<DictionarySense> Senses { get; } = new();

    public bool HasDefinitions => Definitions.Count > 0 || Senses.Count > 0;
    public bool HasSenses => Senses.Count > 0;
    public bool HasAudio => !string.IsNullOrWhiteSpace(AudioUrl);
    public bool HasTranslation => !string.IsNullOrWhiteSpace(TranslatedWord);
    public bool HasAlternatives => !string.IsNullOrWhiteSpace(AlternativeTranslationsDisplay);
    public bool HasSentenceOriginal => !string.IsNullOrWhiteSpace(SentenceContextOriginal);
    public bool HasSentenceTranslation => !string.IsNullOrWhiteSpace(SentenceContextTranslated);
    public bool HasPartOfSpeech => !string.IsNullOrWhiteSpace(PartOfSpeech);
    public bool HasPhoneticIpa => !string.IsNullOrWhiteSpace(PhoneticIpa);
    public bool HasContextualWordMeaning => !string.IsNullOrWhiteSpace(ContextualWordMeaning);
    public bool HasContextualPos => !string.IsNullOrWhiteSpace(ContextualPartOfSpeech);
    public bool HasContextualDefinitionTranslated => !string.IsNullOrWhiteSpace(ContextualDefinitionTranslated);
    public bool HasContextualDefinitionEn => !string.IsNullOrWhiteSpace(ContextualDefinitionEn);
    public bool HasContextualSynonyms => !string.IsNullOrWhiteSpace(ContextualSynonymsDisplay);

    // Visual helper properties for Pin button
    public string PinButtonText => IsPinned ? "📌 Pinned" : "📌 Pin";
    public string PinButtonBackground => IsPinned ? "#0284C7" : "#1E293B";
    public string PinButtonBorder => IsPinned ? "#38BDF8" : "#334155";
    public string PinButtonForeground => IsPinned ? "#FFFFFF" : "#94A3B8";

    // Visual helper properties for optional VN Text Box button
    public string BoxButtonText => UseDialogueBoxMode ? "📐 Box: ON" : "📐 Box";
    public string BoxButtonBackground => UseDialogueBoxMode ? "#065F46" : "#1E293B";
    public string BoxButtonBorder => UseDialogueBoxMode ? "#10B981" : "#334155";
    public string BoxButtonForeground => UseDialogueBoxMode ? "#D1FAE5" : "#94A3B8";

    public bool IsNotEditingWord => !IsEditingWord;

    public event Action? RequestPositionUpdate;
    public event Action? RequestSelectRegion;
    public event Action<string, string?, bool>? RequestManualLookup;
    public event Action? RequestFocusEditBox;
    public event Action? RequestRestoreNoActivate;

    public PopupViewModel(IAudioPlayerService audioPlayer, ISettingsService settingsService)
    {
        _audioPlayer = audioPlayer;
        _settingsService = settingsService;
        var s = _settingsService.CurrentSettings;
        _popupOpacity = s.PopupOpacity;
        _isPinned = s.IsDefaultPinned;
        _useDialogueBoxMode = s.UseDialogueBoxMode;
        _popupWidth = s.PopupWidth > 0 ? s.PopupWidth : 420;
        _popupHeight = s.PopupHeight > 0 ? s.PopupHeight : 460;

        _settingsService.SettingsChanged += OnSettingsChanged;

        InitAutoCloseTimer();
    }

    private void OnSettingsChanged(AppSettings s)
    {
        System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            IsPinned = s.IsDefaultPinned;
            UseDialogueBoxMode = s.UseDialogueBoxMode;
            PopupOpacity = s.PopupOpacity;
            if (IsPinned)
            {
                _autoCloseTimer?.Stop();
            }
        });
    }

    partial void OnIsPinnedChanged(bool value)
    {
        OnPropertyChanged(nameof(PinButtonText));
        OnPropertyChanged(nameof(PinButtonBackground));
        OnPropertyChanged(nameof(PinButtonBorder));
        OnPropertyChanged(nameof(PinButtonForeground));
    }

    partial void OnUseDialogueBoxModeChanged(bool value)
    {
        OnPropertyChanged(nameof(BoxButtonText));
        OnPropertyChanged(nameof(BoxButtonBackground));
        OnPropertyChanged(nameof(BoxButtonBorder));
        OnPropertyChanged(nameof(BoxButtonForeground));
    }

    partial void OnIsEditingWordChanged(bool value)
    {
        OnPropertyChanged(nameof(IsNotEditingWord));
    }

    private void InitAutoCloseTimer()
    {
        _autoCloseTimer = new System.Windows.Threading.DispatcherTimer();
        _autoCloseTimer.Tick += (s, e) =>
        {
            if (!IsPinned && IsVisible && !IsMoving && !IsEditingWord)
            {
                Hide();
            }
        };
    }

    public void PrepareForLookup(DetectedWordInfo wordInfo)
    {
        var s = _settingsService.CurrentSettings;

        if (s.IsDefaultPinned)
        {
            IsPinned = true;
        }

        UseDialogueBoxMode = s.UseDialogueBoxMode;

        ResetAutoCloseTimer();

        Word = wordInfo.CleanWord;
        EditableWord = wordInfo.CleanWord;
        IsEditingWord = false;
        Headword = wordInfo.CleanWord;
        PartOfSpeech = string.Empty;
        PhoneticIpa = string.Empty;
        AudioUrl = null;
        DictionarySourceDisplay = "DICTIONARY EXPLANATIONS";
        TranslatedWord = string.Empty;
        AlternativeTranslationsDisplay = string.Empty;
        SentenceContextOriginal = wordInfo.SurroundingSentence;
        SentenceContextTranslated = null;
        IsFromDialogueBox = wordInfo.IsFromDialogueBox;
        ErrorMessage = string.Empty;
        HasError = false;
        IsLoading = true;

        HasContextualAnalysis = false;
        ContextualWordMeaning = string.Empty;
        ContextualPartOfSpeech = string.Empty;
        ContextualDefinitionTranslated = string.Empty;
        ContextualDefinitionEn = string.Empty;
        ContextualSynonymsDisplay = string.Empty;

        HasDetectedIdiom = false;
        DetectedIdiomPhrase = string.Empty;
        DetectedIdiomMeaning = string.Empty;
        DetectedIdiomTranslation = string.Empty;

        Definitions.Clear();
        ExampleSentences.Clear();
        Senses.Clear();

        TargetLanguageDisplay = s.TargetLanguage.ToUpperInvariant();
        PopupOpacity = s.PopupOpacity;
        if (s.PopupWidth > 0) PopupWidth = s.PopupWidth;
        if (s.PopupHeight > 0) PopupHeight = s.PopupHeight;

        CalculateAndSetPosition(wordInfo);

        IsVisible = true;
        RaiseComputedProperties();
    }

    public void PopulateResults(DetectedWordInfo wordInfo, DictionaryResult? dict, TranslationResult? trans)
    {
        IsLoading = false;
        IsFromDialogueBox = wordInfo.IsFromDialogueBox;

        if (dict != null)
        {
            if (!string.IsNullOrWhiteSpace(dict.Headword))
                Headword = dict.Headword;
            PartOfSpeech = dict.PartOfSpeech;
            PhoneticIpa = dict.PhoneticIpa;
            AudioUrl = dict.AudioUrl;
            DictionarySourceDisplay = !string.IsNullOrWhiteSpace(dict.Source)
                ? dict.Source.ToUpperInvariant()
                : "DICTIONARY EXPLANATIONS";

            Definitions.Clear();
            foreach (var d in dict.Definitions)
                Definitions.Add(d);

            ExampleSentences.Clear();
            foreach (var ex in dict.ExampleSentences)
                ExampleSentences.Add(ex);

            Senses.Clear();
            foreach (var sense in dict.Senses)
                Senses.Add(sense);

            if (dict.DetectedIdiom != null && !string.IsNullOrWhiteSpace(dict.DetectedIdiom.Phrase))
            {
                HasDetectedIdiom = true;
                DetectedIdiomPhrase = dict.DetectedIdiom.Phrase;
                DetectedIdiomMeaning = dict.DetectedIdiom.Meaning;
                DetectedIdiomTranslation = dict.DetectedIdiom.Translation;
            }

            if (dict.ContextualAnalysis != null && dict.ContextualAnalysis.HasAnyContent)
            {
                var ctx = dict.ContextualAnalysis;
                HasContextualAnalysis = true;
                ContextualWordMeaning = ctx.ContextualWordTranslation;
                ContextualPartOfSpeech = ctx.ContextualPartOfSpeech;
                ContextualDefinitionTranslated = ctx.MatchedDefinitionTranslated;
                ContextualDefinitionEn = ctx.MatchedDefinitionEn;
                ContextualSynonymsDisplay = ctx.SynonymsDisplay;
                if (!string.IsNullOrWhiteSpace(ctx.FullSentenceOriginal))
                    SentenceContextOriginal = ctx.FullSentenceOriginal;
            }
        }

        if (trans != null)
        {
            TranslatedWord = trans.TranslatedWord;
            AlternativeTranslationsDisplay = trans.AlternativesDisplay;
            SentenceContextTranslated = trans.SentenceContextTranslated;
        }

        if (!HasDefinitions && !HasTranslation && !HasDetectedIdiom)
        {
            HasError = true;
            ErrorMessage = $"No dictionary entry or translation found for \"{Word}\".";
        }

        RaiseComputedProperties();
        ResetAutoCloseTimer();
    }

    private void RaiseComputedProperties()
    {
        OnPropertyChanged(nameof(HasDefinitions));
        OnPropertyChanged(nameof(HasSenses));
        OnPropertyChanged(nameof(HasAudio));
        OnPropertyChanged(nameof(HasTranslation));
        OnPropertyChanged(nameof(HasAlternatives));
        OnPropertyChanged(nameof(HasSentenceOriginal));
        OnPropertyChanged(nameof(HasSentenceTranslation));
        OnPropertyChanged(nameof(HasPartOfSpeech));
        OnPropertyChanged(nameof(HasPhoneticIpa));
        OnPropertyChanged(nameof(HasContextualWordMeaning));
        OnPropertyChanged(nameof(HasContextualPos));
        OnPropertyChanged(nameof(HasContextualDefinitionTranslated));
        OnPropertyChanged(nameof(HasContextualDefinitionEn));
        OnPropertyChanged(nameof(HasContextualSynonyms));
    }

    public void ShowError(string message)
    {
        IsLoading = false;
        HasError = true;
        ErrorMessage = message;
        if (!IsVisible)
        {
            // Ensure user can see the message and click ✏️ to type a word manually
            var cursor = DpiHelper.GetCursorPhysicalPosition();
            var s = _settingsService.CurrentSettings;
            var workArea = DpiHelper.GetMonitorWorkAreaDip((int)cursor.X, (int)cursor.Y, out _);
            var pos = DpiHelper.CalculateFixedPopupDipPosition(s.FixedPositionLeft, s.FixedPositionTop, PopupWidth, PopupHeight, workArea);
            WindowLeft = pos.X;
            WindowTop = pos.Y;
            RequestPositionUpdate?.Invoke();
            IsVisible = true;
        }
        ResetAutoCloseTimer();
    }

    private void CalculateAndSetPosition(DetectedWordInfo wordInfo)
    {
        var settings = _settingsService.CurrentSettings;
        var workArea = DpiHelper.GetMonitorWorkAreaDip(
            (int)wordInfo.PhysicalCursorPosition.X,
            (int)wordInfo.PhysicalCursorPosition.Y,
            out _);

        Point pos;
        if (settings.UseFixedPosition)
        {
            pos = DpiHelper.CalculateFixedPopupDipPosition(
                settings.FixedPositionLeft,
                settings.FixedPositionTop,
                PopupWidth,
                PopupHeight,
                workArea);
        }
        else
        {
            pos = DpiHelper.CalculatePopupDipPosition(
                wordInfo.DipBoundingBox,
                wordInfo.DipCursorPosition,
                PopupWidth,
                PopupHeight,
                workArea);
        }

        WindowLeft = pos.X;
        WindowTop = pos.Y;

        RequestPositionUpdate?.Invoke();
    }

    public void UpdatePosition(double newLeft, double newTop)
    {
        WindowLeft = newLeft;
        WindowTop = newTop;

        var s = _settingsService.CurrentSettings;
        s.FixedPositionLeft = newLeft;
        s.FixedPositionTop = newTop;
        s.UseFixedPosition = true;
        _ = _settingsService.SaveSettingsAsync(s);
    }

    public void UpdateSize(double newWidth, double newHeight)
    {
        PopupWidth = newWidth;
        PopupHeight = newHeight;

        var s = _settingsService.CurrentSettings;
        s.PopupWidth = newWidth;
        s.PopupHeight = newHeight;
        _ = _settingsService.SaveSettingsAsync(s);
    }

    public void ResetAutoCloseTimer()
    {
        if (_autoCloseTimer == null) return;
        _autoCloseTimer.Stop();

        if (IsPinned || IsEditingWord || _settingsService.CurrentSettings.AutoCloseDelaySeconds <= 0)
        {
            return;
        }

        _autoCloseTimer.Interval = TimeSpan.FromSeconds(_settingsService.CurrentSettings.AutoCloseDelaySeconds);
        _autoCloseTimer.Start();
    }

    public void PauseAutoCloseTimer()
    {
        _autoCloseTimer?.Stop();
    }

    [RelayCommand]
    private async Task PlayAudioAsync()
    {
        if (!string.IsNullOrWhiteSpace(AudioUrl))
        {
            await _audioPlayer.PlayAudioAsync(AudioUrl);
        }
    }

    [RelayCommand]
    private void OpenCambridgeWeb()
    {
        if (string.IsNullOrWhiteSpace(Word)) return;
        try
        {
            string slug = Uri.EscapeDataString((!string.IsNullOrWhiteSpace(Headword) ? Headword : Word).Trim().ToLowerInvariant().Replace(' ', '-'));
            string url = $"https://dictionary.cambridge.org/dictionary/english/{slug}";
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    [RelayCommand]
    private async Task ToggleDialogueBoxModeAsync()
    {
        var s = _settingsService.CurrentSettings;
        bool nextState = !s.UseDialogueBoxMode;

        if (nextState && (s.DialogueRegion == null || s.DialogueRegion.IsEmpty))
        {
            RequestSelectRegion?.Invoke();
            return;
        }

        s.UseDialogueBoxMode = nextState;
        UseDialogueBoxMode = nextState;
        await _settingsService.SaveSettingsAsync(s);
    }

    [RelayCommand]
    private void SelectDialogueBoxRegion()
    {
        RequestSelectRegion?.Invoke();
    }

    [RelayCommand]
    private void CopyWord()
    {
        try
        {
            Clipboard.SetText(Word);
        }
        catch { }
    }

    [RelayCommand]
    private void CopyDefinition()
    {
        try
        {
            var text = $"{Word} [{PartOfSpeech}] {PhoneticIpa}\n" +
                       $"Translation: {TranslatedWord}\n";

            if (HasContextualAnalysis)
            {
                text += $"\nIn-Context ({SentenceContextOriginal}):\n";
                if (HasContextualWordMeaning) text += $"Meaning: {ContextualWordMeaning}\n";
                if (HasContextualDefinitionTranslated) text += $"Explanation: {ContextualDefinitionTranslated}\n";
            }

            if (HasDetectedIdiom)
            {
                text += $"\nIdiom: {DetectedIdiomPhrase}\nMeaning: {DetectedIdiomMeaning}\nTranslation: {DetectedIdiomTranslation}\n";
            }

            text += "\n" + string.Join("\n• ", Definitions);
            Clipboard.SetText(text);
        }
        catch { }
    }

    [RelayCommand]
    private void TogglePin()
    {
        IsPinned = !IsPinned;
        if (IsPinned)
        {
            _autoCloseTimer?.Stop();
        }
        else
        {
            ResetAutoCloseTimer();
        }

        var s = _settingsService.CurrentSettings;
        s.IsDefaultPinned = IsPinned;
        _ = _settingsService.SaveSettingsAsync(s);
    }

    [RelayCommand]
    public void BeginEditWord()
    {
        EditableWord = Word;
        IsEditingWord = true;
        PauseAutoCloseTimer();
        RequestFocusEditBox?.Invoke();
    }

    [RelayCommand]
    public void SubmitEditedWord()
    {
        string newWord = (EditableWord ?? string.Empty).Trim();
        IsEditingWord = false;
        RequestRestoreNoActivate?.Invoke();

        if (string.IsNullOrWhiteSpace(newWord))
        {
            ResetAutoCloseTimer();
            return;
        }

        // Preserve captured sentence context and patch the misread OCR token if it appeared inside the sentence
        string? updatedSentence = SentenceContextOriginal;
        if (!string.IsNullOrWhiteSpace(updatedSentence) &&
            !string.IsNullOrWhiteSpace(Word) &&
            !Word.Equals(newWord, StringComparison.OrdinalIgnoreCase))
        {
            updatedSentence = System.Text.RegularExpressions.Regex.Replace(
                updatedSentence,
                $@"\b{System.Text.RegularExpressions.Regex.Escape(Word)}\b",
                newWord,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        RequestManualLookup?.Invoke(newWord, updatedSentence, IsFromDialogueBox);
    }

    [RelayCommand]
    public void CancelEditWord()
    {
        if (!IsEditingWord) return;
        IsEditingWord = false;
        EditableWord = Word;
        RequestRestoreNoActivate?.Invoke();
        ResetAutoCloseTimer();
    }

    [RelayCommand]
    public void Hide()
    {
        if (IsEditingWord)
        {
            IsEditingWord = false;
            RequestRestoreNoActivate?.Invoke();
        }
        _autoCloseTimer?.Stop();
        IsVisible = false;
    }
}

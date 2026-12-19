using VisualNovelDetect.Models;

namespace VisualNovelDetect.Services.Lookup;

public interface ILookupCoordinator
{
    event Action<DetectedWordInfo>? LookupStarted;
    event Action<DetectedWordInfo, DictionaryResult?, TranslationResult?>? LookupCompleted;
    event Action<string>? LookupFailed;

    Task TriggerLookupAtCursorAsync();

    /// <summary>
    /// Manually re-looks up a user-rewritten word or phrase while optionally preserving the captured sentence context.
    /// </summary>
    Task LookupManualWordAsync(string manualWord, string? surroundingSentence = null, bool isFromDialogueBox = false);

    void CancelCurrentLookup();
}

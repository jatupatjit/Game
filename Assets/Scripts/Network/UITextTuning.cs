using UnityEngine;

/// <summary>
/// One place to tune every UI label in the game (George 2026-11-30: text running past the edge or letters packed too
/// tight, "let us adjust it, all of them"). Every UI.Text is drawn by a TextMeshPro copy
/// (<see cref="ThaiTextMeshProBridge"/>); these values are applied to all of those copies, also while playing: edit the
/// asset Resources/UITextTuning in the Inspector and the screen updates at once.
/// Per-label exceptions: add <see cref="UITextTuningOverride"/> to a Text in a scene or prefab.
/// </summary>
[CreateAssetMenu(menuName = "Don't Drop It/UI Text Tuning", fileName = "UITextTuning")]
public sealed class UITextTuning : ScriptableObject
{
    [Header("Size")]
    [Tooltip("Every label's font size is multiplied by this (1 = as designed).")]
    [Range(.6f, 1.6f)] public float SizeScale = 1f;

    [Header("Spacing (TextMeshPro units, 0 = font default)")]
    [Tooltip("Extra space between letters. Positive = looser; Thai with tone marks reads better a little loose.")]
    [Range(-10f, 20f)] public float CharacterSpacing = 1.5f;
    [Tooltip("Extra space between words.")]
    [Range(-20f, 40f)] public float WordSpacing = 0f;
    [Tooltip("Extra space between lines of wrapped text (added to the label's own line spacing).")]
    [Range(-30f, 60f)] public float LineSpacing = 6f;

    [Header("Keep text inside its box")]
    [Tooltip("Gap (px) kept between the text and the left/right edges of its box.")]
    [Range(0f, 40f)] public float MarginX = 4f;
    [Tooltip("Gap (px) kept between the text and the top/bottom edges of its box.")]
    [Range(0f, 30f)] public float MarginY = 0f;
    [Tooltip("A label whose text is wider than its box shrinks until it fits (never below Min Shrink of its size).")]
    public bool ShrinkToFit = true;
    [Tooltip("Smallest size a label may shrink to, as a share of its own size.")]
    [Range(.4f, 1f)] public float MinShrink = .7f;
    [Tooltip("Only boxes at least this wide (px) shrink their text: tiny or zero-width boxes are usually meant to let the text run over.")]
    [Min(0f)] public float ShrinkMinBoxWidth = 40f;

    /// <summary>Bumped whenever the asset changes (Inspector edit), so every label re-applies the values.</summary>
    public static int Version { get; private set; }

    private static UITextTuning _current;

    /// <summary>The asset in Resources/UITextTuning, or defaults when there is none.</summary>
    public static UITextTuning Current
    {
        get
        {
            if (_current != null) return _current;
            _current = Resources.Load<UITextTuning>("UITextTuning");
            if (_current == null) { _current = CreateInstance<UITextTuning>(); _current.hideFlags = HideFlags.DontSave; }
            return _current;
        }
    }

    private void OnValidate() => Version++;
}

using UnityEngine;

/// <summary>Per-label exception to <see cref="UITextTuning"/>: put it on a UI.Text to give that label its own values.</summary>
[DisallowMultipleComponent]
public sealed class UITextTuningOverride : MonoBehaviour
{
    [Range(.6f, 1.6f)] public float SizeScale = 1f;
    [Range(-10f, 20f)] public float CharacterSpacing = 1.5f;
    [Range(-20f, 40f)] public float WordSpacing = 0f;
    [Range(-30f, 60f)] public float LineSpacing = 6f;
    [Range(0f, 40f)] public float MarginX = 4f;
    [Range(0f, 30f)] public float MarginY = 0f;
    public bool ShrinkToFit = true;
    [Range(.4f, 1f)] public float MinShrink = .7f;

    private void OnValidate() => UITextTuningOverrideVersion.Bump();
}

internal static class UITextTuningOverrideVersion
{
    public static int Value { get; private set; }
    public static void Bump() => Value++;
}

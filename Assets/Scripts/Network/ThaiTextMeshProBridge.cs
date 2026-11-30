using System.Collections;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

/// <summary>
/// Keeps legacy UI.Text as the data/input contract, while TextMeshPro renders it.
/// This fixes Thai vowel and tone-mark positioning without breaking serialized Text references.
/// </summary>
[DisallowMultipleComponent]
[DefaultExecutionOrder(10000)]
public sealed class ThaiTextMeshProBridge : MonoBehaviour
{
    private const string MirrorName = "__TMP Thai Renderer";

    private Text _source;
    private TextMeshProUGUI _mirror;
    private string _text;
    private Font _font;
    private int _fontSize;
    private FontStyle _fontStyle;
    private Color _color;
    private TextAnchor _alignment;
    private float _lineSpacing;
    private bool _richText;
    private bool _bestFit;
    private int _bestFitMin;
    private int _bestFitMax;
    private HorizontalWrapMode _horizontalOverflow;
    private VerticalWrapMode _verticalOverflow;
    private bool _sourceEnabled;
    // UITextTuning (global look of every label) and what it was last applied for.
    private int _tuningVersion = -1, _overrideVersion = -1;
    private float _tunedWidth = -1f, _tunedHeight = -1f;
    private string _tunedText;
    private int _tunedSize = -1;
    private bool _tunedWrap;
    private UITextTuningOverride _override;
    private bool _overrideLooked;

    public static void Attach(Text text)
    {
        if (text == null || text.GetComponent<ThaiTextMeshProBridge>() != null) return;
        text.gameObject.AddComponent<ThaiTextMeshProBridge>();
    }

    private void Awake()
    {
        _source = GetComponent<Text>();
        EnsureMirror();
        Sync(true);
    }

    private void OnEnable()
    {
        EnsureMirror();
        Sync(true);
    }

    private void LateUpdate()
    {
        Sync(false);
    }

    private void EnsureMirror()
    {
        if (_source == null) _source = GetComponent<Text>();
        if (_mirror != null || _source == null) return;

        Transform existing = transform.Find(MirrorName);
        GameObject mirrorObject;
        if (existing != null)
        {
            mirrorObject = existing.gameObject;
            _mirror = mirrorObject.GetComponent<TextMeshProUGUI>();
        }
        else
        {
            mirrorObject = new GameObject(MirrorName, typeof(RectTransform), typeof(TextMeshProUGUI));
            mirrorObject.transform.SetParent(transform, false);
            _mirror = mirrorObject.GetComponent<TextMeshProUGUI>();
        }

        RectTransform rect = _mirror.rectTransform;
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.offsetMin = Vector2.zero;
        rect.offsetMax = Vector2.zero;
        rect.pivot = _source.rectTransform.pivot;
        _mirror.raycastTarget = false;
    }

    private void Sync(bool force)
    {
        if (_source == null || _mirror == null) return;

        // Keep the legacy component alive for existing script and InputField references.
        // Only its renderer is hidden; CanvasGroup fading still applies to the TMP child.
        _source.canvasRenderer.SetAlpha(0f);

        if (force || _text != _source.text)
        {
            _text = _source.text;
            _mirror.text = UITheme.ReplaceEmoji(_text);
        }
        if (force || _font != _source.font)
        {
            _font = _source.font;
            _mirror.font = UITheme.GetTmpFont(_font);
            _mirror.fontStyle = ToTmpStyle(_fontStyle, _font);
        }
        if (force || _fontSize != _source.fontSize)
        {
            _fontSize = _source.fontSize;
        }
        if (force || _fontStyle != _source.fontStyle)
        {
            _fontStyle = _source.fontStyle;
            _mirror.fontStyle = ToTmpStyle(_fontStyle, _font);
        }
        if (force || _color != _source.color)
        {
            _color = _source.color;
            _mirror.color = _color;
        }
        if (force || _alignment != _source.alignment)
        {
            _alignment = _source.alignment;
            _mirror.alignment = ToTmpAlignment(_alignment);
        }
        if (force || !Mathf.Approximately(_lineSpacing, _source.lineSpacing))
        {
            _lineSpacing = _source.lineSpacing;
            _tuningVersion = -1; // line spacing is applied with the tuning below
        }
        if (force || _richText != _source.supportRichText)
        {
            _richText = _source.supportRichText;
            _mirror.richText = _richText;
        }
        if (force || _bestFit != _source.resizeTextForBestFit ||
            _bestFitMin != _source.resizeTextMinSize || _bestFitMax != _source.resizeTextMaxSize)
        {
            _bestFit = _source.resizeTextForBestFit;
            _bestFitMin = _source.resizeTextMinSize;
            _bestFitMax = _source.resizeTextMaxSize;
            _tuningVersion = -1; // best fit sizes are applied with the tuning below
        }
        if (force || _horizontalOverflow != _source.horizontalOverflow ||
            _verticalOverflow != _source.verticalOverflow)
        {
            _horizontalOverflow = _source.horizontalOverflow;
            _verticalOverflow = _source.verticalOverflow;
            _mirror.textWrappingMode = _horizontalOverflow == HorizontalWrapMode.Wrap
                ? TextWrappingModes.Normal
                : TextWrappingModes.NoWrap;
            _mirror.overflowMode = _verticalOverflow == VerticalWrapMode.Truncate
                ? TextOverflowModes.Truncate
                : TextOverflowModes.Overflow;
        }
        if (force || _sourceEnabled != _source.enabled)
        {
            _sourceEnabled = _source.enabled;
            _mirror.enabled = _sourceEnabled;
        }
        ApplyTuning(force);
    }

    /// <summary>
    /// Size, letter/word/line spacing, inner margin and shrink-to-fit from <see cref="UITextTuning"/> (or this label's
    /// <see cref="UITextTuningOverride"/>). Re-applied when the asset changes, or the label's text, size or box width does.
    /// </summary>
    private void ApplyTuning(bool force)
    {
        if (!_overrideLooked) { _override = GetComponent<UITextTuningOverride>(); _overrideLooked = true; }
        var t = UITextTuning.Current;
        float width = _mirror.rectTransform.rect.width, boxHeight = _mirror.rectTransform.rect.height;
        bool wrap = _horizontalOverflow == HorizontalWrapMode.Wrap;
        bool changed = force || _tuningVersion != UITextTuning.Version || _overrideVersion != UITextTuningOverrideVersion.Value ||
                       _tunedText != _text || _tunedSize != _fontSize || _tunedWrap != wrap || Mathf.Abs(_tunedWidth - width) > .5f ||
                       (wrap && Mathf.Abs(_tunedHeight - boxHeight) > .5f);
        if (!changed) return;
        _tuningVersion = UITextTuning.Version;
        _overrideVersion = UITextTuningOverrideVersion.Value;
        _tunedText = _text; _tunedSize = _fontSize; _tunedWrap = wrap; _tunedWidth = width; _tunedHeight = boxHeight;

        float scale = _override != null ? _override.SizeScale : t.SizeScale;
        float size = Mathf.Max(1f, _fontSize * scale);
        _mirror.characterSpacing = _override != null ? _override.CharacterSpacing : t.CharacterSpacing;
        _mirror.wordSpacing = _override != null ? _override.WordSpacing : t.WordSpacing;
        _mirror.lineSpacing = (_lineSpacing - 1f) * 100f + (_override != null ? _override.LineSpacing : t.LineSpacing);
        float mx = _override != null ? _override.MarginX : t.MarginX, my = _override != null ? _override.MarginY : t.MarginY;
        // A narrow box keeps no margin (it would squeeze its text into nothing).
        if (width < mx * 4f) mx = 0f;
        _mirror.margin = new Vector4(mx, my, mx, my);

        if (_bestFit)
        {
            _mirror.enableAutoSizing = true;
            _mirror.fontSizeMin = Mathf.Max(1, _bestFitMin * scale);
            _mirror.fontSizeMax = Mathf.Max(_mirror.fontSizeMin, _bestFitMax * scale);
            return;
        }

        // Shrink to fit: a single-line label wider than its box (minus margins) is drawn smaller, down to MinShrink.
        bool shrink = _override != null ? _override.ShrinkToFit : t.ShrinkToFit;
        float minShrink = _override != null ? _override.MinShrink : t.MinShrink;
        float fitted = size;
        if (shrink && !wrap && width >= t.ShrinkMinBoxWidth && !LayoutSized() && !string.IsNullOrEmpty(_mirror.text))
        {
            _mirror.enableAutoSizing = false;
            _mirror.fontSize = size;
            float room = width - mx * 2f;
            float need = _mirror.GetPreferredValues(_mirror.text, float.PositiveInfinity, float.PositiveInfinity).x;
            if (need > room && room > 1f) fitted = Mathf.Max(size * minShrink, size * room / need);
        }
        // Wrapped text taller than its box (an extra line spilling over the next item): shrink in 4% steps until it fits.
        float height = _mirror.rectTransform.rect.height;
        if (shrink && wrap && width >= t.ShrinkMinBoxWidth && height >= 16f && !LayoutSized() && !string.IsNullOrEmpty(_mirror.text))
        {
            float room = Mathf.Max(1f, width - mx * 2f), roomY = height - my * 2f;
            _mirror.fontSize = size;
            float oneLine = _mirror.GetPreferredValues(_mirror.text, float.PositiveInfinity, float.PositiveInfinity).y;
            float wrapped = _mirror.GetPreferredValues(_mirror.text, room, float.PositiveInfinity).y;
            // Only when wrapping added lines that do not fit (a one-line label in a short box is left alone).
            if (wrapped > oneLine * 1.3f && wrapped > roomY + 1f)
                for (float f = 1f; f >= minShrink - 1e-3f; f -= .04f)
                {
                    _mirror.fontSize = size * f;
                    fitted = size * f;
                    if (_mirror.GetPreferredValues(_mirror.text, room, float.PositiveInfinity).y <= Mathf.Max(roomY, oneLine * f) + 1f) break;
                }
        }
        _mirror.enableAutoSizing = false;
        _mirror.fontSize = fitted;
        LastShrink = fitted / size;
        if (!wrap && LayoutSized()) GrowLayoutBox(mx);
    }

    private bool _addedLayout;

    /// <summary>
    /// A box sized by its layout is measured from the hidden UI.Text, but the TMP copy draws ~20% wider (more with
    /// letter spacing): the text ran past the box. Give the layout the drawn width instead.
    /// </summary>
    private void GrowLayoutBox(float margin)
    {
        if (string.IsNullOrEmpty(_mirror.text)) return;
        float need = Mathf.Ceil(_mirror.GetPreferredValues(_mirror.text, float.PositiveInfinity, float.PositiveInfinity).x + 2f);
        if (!TryGetComponent(out LayoutElement layout)) { layout = gameObject.AddComponent<LayoutElement>(); _addedLayout = true; }
        // Our own element follows the text both ways; one set by game code is only ever raised.
        if (_addedLayout ? !Mathf.Approximately(layout.preferredWidth, need) : layout.preferredWidth < need)
            layout.preferredWidth = need;
    }

    private int _layoutSized = -1;

    /// <summary>The label's box width follows its text (layout group parent, LayoutElement or ContentSizeFitter):
    /// the box grows instead, so shrinking would only fight it.</summary>
    private bool LayoutSized()
    {
        if (_layoutSized < 0)
        {
            Transform parent = transform.parent;
            bool byParent = parent != null && parent.GetComponent<HorizontalOrVerticalLayoutGroup>() is HorizontalOrVerticalLayoutGroup group &&
                            group.childControlWidth;
            _layoutSized = byParent || GetComponent<LayoutElement>() != null || GetComponent<ContentSizeFitter>() != null ? 1 : 0;
        }
        return _layoutSized == 1;
    }

    /// <summary>How much this label was shrunk to fit its box (1 = not at all). For tests.</summary>
    public float LastShrink { get; private set; } = 1f;

    private static FontStyles ToTmpStyle(FontStyle style, Font sourceFont)
    {
        FontStyles result;
        switch (style)
        {
            case FontStyle.Bold: result = FontStyles.Bold; break;
            case FontStyle.Italic: result = FontStyles.Italic; break;
            case FontStyle.BoldAndItalic: result = FontStyles.Bold | FontStyles.Italic; break;
            default: result = FontStyles.Normal; break;
        }

        // The corrected Thai TMP asset uses Mitr Regular. Preserve heavy UI hierarchy through
        // SDF synthetic bold instead of switching to uncorrected SemiBold/Bold font assets.
        string fontName = sourceFont != null ? sourceFont.name : string.Empty;
        if (fontName.IndexOf("SemiBold", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
            fontName.IndexOf("Bold", System.StringComparison.OrdinalIgnoreCase) >= 0)
            result |= FontStyles.Bold;
        return result;
    }

    private static TextAlignmentOptions ToTmpAlignment(TextAnchor anchor)
    {
        switch (anchor)
        {
            case TextAnchor.UpperLeft: return TextAlignmentOptions.TopLeft;
            case TextAnchor.UpperCenter: return TextAlignmentOptions.Top;
            case TextAnchor.UpperRight: return TextAlignmentOptions.TopRight;
            case TextAnchor.MiddleLeft: return TextAlignmentOptions.Left;
            case TextAnchor.MiddleCenter: return TextAlignmentOptions.Center;
            case TextAnchor.MiddleRight: return TextAlignmentOptions.Right;
            case TextAnchor.LowerLeft: return TextAlignmentOptions.BottomLeft;
            case TextAnchor.LowerCenter: return TextAlignmentOptions.Bottom;
            case TextAnchor.LowerRight: return TextAlignmentOptions.BottomRight;
            default: return TextAlignmentOptions.Left;
        }
    }
}

/// <summary>Adds the bridge to every scene UI.Text, including objects created after scene load.</summary>
internal sealed class ThaiTextMeshProBootstrap : MonoBehaviour
{
    private const float ScanInterval = 0.5f;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Install()
    {
        if (FindAnyObjectByType<ThaiTextMeshProBootstrap>() != null) return;
        var root = new GameObject("Thai Text Renderer");
        DontDestroyOnLoad(root);
        root.hideFlags = HideFlags.HideInHierarchy;
        root.AddComponent<ThaiTextMeshProBootstrap>();
    }

    private void OnEnable()
    {
        SceneManager.sceneLoaded += OnSceneLoaded;
        Scan();
        StartCoroutine(ScanLoop());
    }

    private void OnDisable()
    {
        SceneManager.sceneLoaded -= OnSceneLoaded;
        StopAllCoroutines();
    }

    private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
    {
        Scan();
    }

    private IEnumerator ScanLoop()
    {
        var wait = new WaitForSecondsRealtime(ScanInterval);
        while (true)
        {
            yield return wait;
            Scan();
        }
    }

    private static void Scan()
    {
        Text[] texts = Resources.FindObjectsOfTypeAll<Text>();
        for (int i = 0; i < texts.Length; i++)
        {
            Text text = texts[i];
            if (text == null || !text.gameObject.scene.IsValid()) continue;
            ThaiTextMeshProBridge.Attach(text);
        }
    }
}

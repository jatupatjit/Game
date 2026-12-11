using System.Collections.Generic;
using CoopGame.CarrySystem;
using CoopGame.Player;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.UI;

namespace CoopGame.Network
{
    /// <summary>
    /// Where your friends are (George 2026-12-11: name over the head like Minecraft, a head icon at the screen edge
    /// like Terraria's boss cursor). For every other player, on this screen only:
    ///  - near and on screen: their name floats above their head (white, bold, outlined; George 2026-12-11);
    ///  - far but on screen: a small round head in their colour above them instead;
    ///  - off screen or behind you: that head sits on the screen edge with a white arrow pointing toward them.
    /// The mission crates get the same marker (a crate icon) when far away or off screen, so you can find them.
    /// Drawn on a screen overlay (under the menus), so it is never hidden behind islands and always faces you.
    /// Hidden in photo mode and on the title screen.
    /// </summary>
    public sealed class PlayerNameTags : MonoBehaviour
    {
        /// <summary>Show names within this distance (m); beyond <see cref="FarDistance"/> only the head icon.</summary>
        public const float NearDistance = 16f, FarDistance = 18f;
        private const float EdgeMargin = 46f, HeadLift = .55f, NameLift = 1.05f, IconSize = 40f, ArrowSize = 22f;
        /// <summary>The crate marker sits this far (m) above the crate's centre; hidden within <see cref="CrateNear"/> m on screen.</summary>
        private const float CrateLift = .9f, CrateNear = 12f, CrateRescan = 1f;
        private static readonly Color CrateColor = new(1f, .72f, .28f);

        private static PlayerNameTags _instance;
        private readonly Dictionary<PlayerExpeditionState, Tag> _tags = new();
        private readonly List<PlayerExpeditionState> _gone = new();
        private readonly Dictionary<FragileCargo, CrateTag> _crates = new();
        private readonly List<FragileCargo> _goneCrates = new();
        private float _nextCrateScan;
        private RectTransform _overlay;
        private CanvasGroup _group;

        /// <summary>For tests: tags shown now (name, head icon on screen, head icon on the edge, crate markers).</summary>
        public static int ShownNames, ShownIcons, ShownEdge, ShownCrates, ShownCratesEdge;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        private static void Create()
        {
            if (_instance != null) return;
            var go = new GameObject("PlayerNameTags") { hideFlags = HideFlags.HideAndDontSave };
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<PlayerNameTags>();
        }

        private void LateUpdate()
        {
            ShownNames = ShownIcons = ShownEdge = ShownCrates = ShownCratesEdge = 0;
            var manager = NetworkManager.Singleton;
            bool live = manager != null && manager.IsListening && manager.LocalClient != null;
            bool hidden = !live || PhotoMode.IsOn || TitleScreen.IsVisible || MissionFailUI.IsVisible || UIPanels.AnyOpen || PauseMenu.IsPaused;
            var view = Camera.main;
            if (_overlay == null) BuildOverlay();
            _group.alpha = hidden || view == null ? 0f : 1f;

            // Drop tags of players who left.
            _gone.Clear();
            foreach (var pair in _tags) if (pair.Key == null || !pair.Key.IsSpawned) _gone.Add(pair.Key);
            foreach (var key in _gone) { if (_tags[key].Root != null) Destroy(_tags[key].Root); _tags.Remove(key); }
            UpdateCrateList(live);
            if (hidden || view == null) return;

            // Crates first so the players' heads draw on top of them.
            foreach (var pair in _crates) pair.Value.Place(pair.Key, view, _overlay);

            foreach (var state in PlayerExpeditionState.Everyone)
            {
                if (state == null || !state.IsSpawned || state.IsOwner) continue;
                if (!_tags.TryGetValue(state, out var tag))
                {
                    tag = new Tag(state, _overlay);
                    _tags.Add(state, tag);
                }
                tag.Place(view, _overlay);
            }
        }

        /// <summary>Mission crates of this level: new ones get a marker (rescanned once a second), gone ones lose it.</summary>
        private void UpdateCrateList(bool live)
        {
            _goneCrates.Clear();
            foreach (var pair in _crates)
                if (!live || pair.Key == null || pair.Key.IsDestroyed || pair.Key.IsSecured) _goneCrates.Add(pair.Key);
            foreach (var key in _goneCrates) { if (_crates[key].Root != null) Destroy(_crates[key].Root); _crates.Remove(key); }
            if (!live || Time.unscaledTime < _nextCrateScan) return;
            _nextCrateScan = Time.unscaledTime + CrateRescan;
            foreach (var cargo in FindObjectsByType<FragileCargo>())
                if (cargo != null && !cargo.IsDestroyed && !cargo.IsSecured && !_crates.ContainsKey(cargo))
                    _crates.Add(cargo, new CrateTag(_overlay));
        }

        /// <summary>
        /// Screen spot (canvas-local) for a world point. Off screen or behind the camera it is pushed to the screen
        /// edge, and <paramref name="arrow"/> is turned to point toward the target.
        /// </summary>
        private static Vector2 ToCanvas(Camera view, RectTransform canvas, Vector3 world, RectTransform arrow, out bool off)
        {
            Vector3 screen = view.WorldToScreenPoint(world);
            bool behind = screen.z < 0f;
            if (behind) { screen.x = Screen.width - screen.x; screen.y = Screen.height - screen.y; }
            RectTransformUtility.ScreenPointToLocalPointInRectangle(canvas, screen, null, out Vector2 local);
            Vector2 half = canvas.rect.size * .5f - new Vector2(EdgeMargin, EdgeMargin);
            off = behind || Mathf.Abs(local.x) > half.x || Mathf.Abs(local.y) > half.y;
            if (!off) return local;
            // Push the point out along its direction from the screen centre, then clamp it to the edge box.
            Vector2 dir = local.sqrMagnitude > 1f ? local.normalized : Vector2.down;
            if (behind && dir.y > 0f) dir.y = -dir.y; // behind you: along the bottom/sides, not the top
            float scale = Mathf.Min(half.x / Mathf.Max(Mathf.Abs(dir.x), 1e-4f), half.y / Mathf.Max(Mathf.Abs(dir.y), 1e-4f));
            arrow.anchoredPosition = dir * (IconSize * .5f + ArrowSize * .5f + 2f);
            arrow.localRotation = Quaternion.Euler(0f, 0f, Mathf.Atan2(dir.y, dir.x) * Mathf.Rad2Deg - 90f);
            return dir * scale;
        }

        /// <summary>White edge arrow with a dark outline (the icon next to it keeps its own colour).</summary>
        private static RectTransform MakeArrow(Transform parent)
        {
            var arrow = new GameObject("Arrow", typeof(RectTransform), typeof(Image));
            arrow.transform.SetParent(parent, false);
            var rect = (RectTransform)arrow.transform;
            rect.sizeDelta = new Vector2(ArrowSize, ArrowSize);
            var image = arrow.GetComponent<Image>();
            image.sprite = ArrowSprite();
            image.color = Color.white;
            image.raycastTarget = false;
            arrow.AddComponent<Outline>().effectColor = new Color(0f, 0f, 0f, .85f);
            return rect;
        }

        private static Image MakeIcon(Transform parent, string name, Sprite sprite, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            ((RectTransform)go.transform).sizeDelta = new Vector2(IconSize, IconSize);
            var image = go.GetComponent<Image>();
            image.sprite = sprite;
            image.color = color;
            image.raycastTarget = false;
            return image;
        }

        private static void SetActive(GameObject go, bool on)
        {
            if (go.activeSelf != on) go.SetActive(on);
        }

        /// <summary>Marker for one mission crate: crate icon above it when far, on the screen edge with an arrow when off screen.</summary>
        private sealed class CrateTag
        {
            public readonly GameObject Root;
            private readonly RectTransform _rect, _arrow;
            private readonly Image _icon;

            public CrateTag(RectTransform overlay)
            {
                Root = new GameObject("Crate Tag", typeof(RectTransform));
                Root.transform.SetParent(overlay, false);
                Root.transform.SetAsFirstSibling();
                _rect = (RectTransform)Root.transform;
                _rect.sizeDelta = new Vector2(IconSize, IconSize);
                _icon = MakeIcon(Root.transform, "Crate", CrateSprite(), CrateColor);
                _arrow = MakeArrow(Root.transform);
            }

            public void Place(FragileCargo cargo, Camera view, RectTransform canvas)
            {
                Vector3 world = cargo.transform.position + Vector3.up * CrateLift;
                Vector2 local = ToCanvas(view, canvas, world, _arrow, out bool off);
                bool near = Vector3.Distance(view.transform.position, world) <= CrateNear;
                bool show = off || !near;
                SetActive(_icon.gameObject, show);
                SetActive(_arrow.gameObject, off);
                _rect.anchoredPosition = local;
                if (off) ShownCratesEdge++;
                else if (show) ShownCrates++;
            }
        }

        private void BuildOverlay()
        {
            var go = new GameObject("NameTagOverlay", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(CanvasGroup));
            DontDestroyOnLoad(go);
            var canvas = go.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 35; // under pings (40) and the menus
            var scaler = go.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = .5f;
            _group = go.GetComponent<CanvasGroup>();
            _group.blocksRaycasts = false;
            _group.interactable = false;
            _overlay = (RectTransform)go.transform;
        }

        private sealed class Tag
        {
            public readonly GameObject Root;
            private readonly PlayerExpeditionState _state;
            private readonly RagdollCharacter _body;
            private readonly PlayerAppearance _look;
            private readonly RectTransform _rect, _arrow;
            private readonly Text _name;
            private readonly Image _head;
            private bool _near;
            private string _shownName;
            private Color _shownColor = new(0f, 0f, 0f, 0f);

            public Tag(PlayerExpeditionState state, RectTransform overlay)
            {
                _state = state;
                _body = state.GetComponent<RagdollCharacter>();
                _look = state.GetComponent<PlayerAppearance>();
                Root = new GameObject("Tag " + state.OwnerClientId, typeof(RectTransform));
                Root.transform.SetParent(overlay, false);
                _rect = (RectTransform)Root.transform;
                _rect.sizeDelta = new Vector2(IconSize, IconSize);

                _name = UITheme.MakeText(Root.transform, "Name", "", 28, UITextRole.Primary, TextAnchor.MiddleCenter);
                _name.fontStyle = FontStyle.Bold;
                _name.color = Color.white;
                UITheme.AddOutline(_name, 1f);
                // A soft drop shadow on top of the 1 px outline (thicker outlines blur Thai letters).
                var shadow = _name.gameObject.AddComponent<Shadow>();
                shadow.effectColor = new Color(0f, 0f, 0f, .75f);
                shadow.effectDistance = new Vector2(2f, -2f);
                var nameRect = (RectTransform)_name.transform;
                nameRect.sizeDelta = new Vector2(320f, 40f);
                nameRect.anchoredPosition = Vector2.zero;

                _head = MakeIcon(Root.transform, "Head", HeadSprite(), Color.white);
                _arrow = MakeArrow(Root.transform);
            }

            private Vector3 HeadWorld(float lift)
            {
                Vector3 head = _body != null ? _body.HeadPosition : _state.transform.position + Vector3.up * 1.6f;
                return head + Vector3.up * lift;
            }

            public void Place(Camera view, RectTransform canvas)
            {
                Vector3 world = HeadWorld(HeadLift);
                float metres = Vector3.Distance(view.transform.position, world);
                _near = _near ? metres <= FarDistance : metres <= NearDistance;

                string label = LevelResults.NameOf(_state);
                if (label != _shownName) { _shownName = label; _name.text = label; }
                Color color = _look != null ? _look.CurrentBodyColor : Color.white;
                if (color != _shownColor)
                {
                    _shownColor = color;
                    _head.color = color; // the head keeps the player colour; name and arrow stay white
                }

                Vector2 local = ToCanvas(view, canvas, world, _arrow, out bool off);
                // A downed friend you can help up gets the "help up" prompt in this spot instead of the name.
                bool helpPrompt = _body != null && _body.DownState != 0 && _body == RagdollCharacter.LocalHelpTarget;
                bool showName = !off && _near && !helpPrompt;
                SetActive(_name.gameObject, showName);
                SetActive(_head.gameObject, !showName && !(helpPrompt && !off));
                SetActive(_arrow.gameObject, off);
                // The name floats higher over the head than the icon (George: "เอาขึ้นบนอีก").
                if (showName) local = ToCanvas(view, canvas, HeadWorld(NameLift), _arrow, out _);
                _rect.anchoredPosition = local;
                if (showName) ShownNames++;
                else if (off) ShownEdge++;
                else if (!helpPrompt) ShownIcons++;
            }

        }

        private static Sprite _headSprite, _arrowSprite, _crateSprite;

        /// <summary>A round head with two eyes: white face (tinted by the player colour), dark rim and eyes.</summary>
        private static Sprite HeadSprite()
        {
            if (_headSprite != null) return _headSprite;
            const int size = 64;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave, wrapMode = TextureWrapMode.Clamp };
            var pixels = new Color32[size * size];
            Vector2 c = new Vector2((size - 1) * .5f, (size - 1) * .5f);
            Vector2 eyeL = c + new Vector2(-9f, 3f), eyeR = c + new Vector2(9f, 3f);
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                var p = new Vector2(x, y);
                float d = Vector2.Distance(p, c);
                float alpha = Mathf.Clamp01(31f - d);                       // disc
                float rim = Mathf.Clamp01(d - 26.5f);                       // dark outline ring
                float eye = Mathf.Max(Mathf.Clamp01(4.5f - Vector2.Distance(p, eyeL)), Mathf.Clamp01(4.5f - Vector2.Distance(p, eyeR)));
                float dark = Mathf.Max(rim, eye);
                byte v = (byte)Mathf.RoundToInt(Mathf.Lerp(255f, 40f, dark));
                pixels[y * size + x] = new Color32(v, v, v, (byte)(alpha * 255f));
            }
            tex.SetPixels32(pixels);
            tex.Apply();
            _headSprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(.5f, .5f), 100f);
            return _headSprite;
        }

        /// <summary>A small crate: light square (tinted by the crate colour) with a dark rim, plank lines and a cross brace.</summary>
        private static Sprite CrateSprite()
        {
            if (_crateSprite != null) return _crateSprite;
            const int size = 64;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave, wrapMode = TextureWrapMode.Clamp };
            var pixels = new Color32[size * size];
            const float lo = 6f, hi = size - 7f;
            for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                float edge = Mathf.Min(Mathf.Min(x - lo, hi - x), Mathf.Min(y - lo, hi - y));
                float alpha = Mathf.Clamp01(edge + 1f);
                float dark = Mathf.Clamp01(5f - edge);                                   // dark frame
                dark = Mathf.Max(dark, Mathf.Clamp01(1.6f - Mathf.Abs(y - size * .5f)));  // middle plank line
                dark = Mathf.Max(dark, Mathf.Clamp01(2.2f - Mathf.Abs(x - y)) * .8f);    // cross brace
                byte v = (byte)Mathf.RoundToInt(Mathf.Lerp(255f, 45f, dark));
                pixels[y * size + x] = new Color32(v, v, v, (byte)(alpha * 255f));
            }
            tex.SetPixels32(pixels);
            tex.Apply();
            _crateSprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(.5f, .5f), 100f);
            return _crateSprite;
        }

        /// <summary>A small filled triangle pointing up (+Y).</summary>
        private static Sprite ArrowSprite()
        {
            if (_arrowSprite != null) return _arrowSprite;
            const int size = 64;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { hideFlags = HideFlags.DontSave, wrapMode = TextureWrapMode.Clamp };
            var pixels = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                float half = (1f - y / (float)(size - 1)) * (size * .5f - 2f);
                for (int x = 0; x < size; x++)
                {
                    float d = Mathf.Abs(x - (size - 1) * .5f);
                    float a = Mathf.Clamp01(half - d + .5f);
                    pixels[y * size + x] = new Color32(255, 255, 255, (byte)(a * 255f));
                }
            }
            tex.SetPixels32(pixels);
            tex.Apply();
            _arrowSprite = Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(.5f, .5f), 100f);
            return _arrowSprite;
        }
    }
}

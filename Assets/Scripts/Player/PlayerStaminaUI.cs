using UnityEngine;
using UnityEngine.UI;
using Unity.Netcode;
using CoopGame.CarrySystem;

namespace CoopGame.Player
{
    /// <summary>
    /// PlayerStaminaUI generates and manages the local player's Stamina bar.
    /// Visuals come from <see cref="UITheme"/> (low-poly block): chamfered track, stamina green that
    /// blends to the danger red-orange below <see cref="UITheme.LowRatio"/>, pulsing danger when exhausted.
    /// The fill glides smoothly and a ghost trail shows recent loss. A throw uses this same bar (George
    /// 2026-12-11, like Peak): while Q is held a pulsing piece at the end of the fill shows what the throw will
    /// take (3-40% of max by charge), and on release the fill drops by it at once.
    /// </summary>
    [RequireComponent(typeof(PlayerStamina))]
    [DisallowMultipleComponent]
    public class PlayerStaminaUI : NetworkBehaviour
    {
        [Header("Smooth Drain Animation Settings")]
        [Tooltip("Speed of the smooth stamina bar decreasing glide")]
        [SerializeField] private float _smoothDrainSpeed = 8.0f;

        [Tooltip("Speed of the ghost trail bar catching up")]
        [SerializeField] private float _ghostDrainSpeed = 1.8f;

        [Header("Fade Settings")]
        [Tooltip("Fade out speed when returning to full stamina")]
        [SerializeField] private float _fadeSpeed = 3.0f;

        [Tooltip("Delay in seconds after reaching full stamina before fading out")]
        [SerializeField] private float _fadeDelay = 1.2f;

        // Cached references
        private PlayerStamina _stamina;
        private PlayerCarry _playerCarry;
        private RagdollCharacter _ragdoll;
        private PlayerMovement _movement;
        private Wallclimb _wallClimb;
        private PlayerInputReader _inputReader;

        // Runtime UI elements
        private Canvas _canvas;
        private CanvasGroup _hudCanvasGroup;
        private RectTransform _staminaFillRect;
        private Image _staminaFillImage;
        private RectTransform _staminaGhostRect;
        private Image _staminaGhostImage;
        private Image _throwCostImage;

        // Animation state
        private float _displayedStamina = 1.0f;
        private float _ghostStamina = 1.0f;
        private float _fullStaminaTimer = -2.5f; // Show for ~3.7s on spawn so player sees stamina bar
        private float _targetAlpha = 1.0f;
        private bool _isHudCreated = false;

        // Kit stamina bar size at 1080p reference (art drawn at 1.25x its imported size).
        private const float BarScale = 1.25f, BarWidth = 460f, BarHeight = 34f * BarScale;
        private static readonly Color ThrowCost = new Color(1f, .3f, .22f, .95f);

        private void Awake()
        {
            _stamina = GetComponent<PlayerStamina>();
            _playerCarry = GetComponent<PlayerCarry>();
            _ragdoll = GetComponent<RagdollCharacter>();
            _movement = GetComponent<PlayerMovement>();
            _wallClimb = GetComponent<Wallclimb>();
            _inputReader = GetComponent<PlayerInputReader>();
        }

        public override void OnNetworkSpawn()
        {
            base.OnNetworkSpawn();

            if (!IsOwner)
            {
                if (_hudCanvasGroup != null && _hudCanvasGroup.gameObject != null)
                {
                    Destroy(_hudCanvasGroup.gameObject);
                }
                enabled = false;
                return;
            }

            EnsureHUDCreated();
        }

        private void Start()
        {
            // If offline / singleplayer (not using Netcode or not spawned as network object), create HUD for local player
            if (NetworkManager.Singleton == null || !NetworkManager.Singleton.IsListening)
            {
                EnsureHUDCreated();
            }
        }

        private void EnsureHUDCreated()
        {
            if (_isHudCreated && _canvas != null && _hudCanvasGroup != null) return;
            _isHudCreated = true;

            CreateProceduralHUD();
        }

        public override void OnNetworkDespawn()
        {
            base.OnNetworkDespawn();
            _isHudCreated = false;
            if (_hudCanvasGroup != null && _hudCanvasGroup.gameObject != null)
            {
                Destroy(_hudCanvasGroup.gameObject);
            }
        }

        public override void OnDestroy()
        {
            if (_hudCanvasGroup != null && _hudCanvasGroup.gameObject != null)
            {
                Destroy(_hudCanvasGroup.gameObject);
            }
            base.OnDestroy();
        }

        private void Update()
        {
            // A scene transition destroys the scene-owned canvas while the network player survives.
            if (IsSpawned && IsOwner && _isHudCreated && (_canvas == null || _hudCanvasGroup == null))
                EnsureHUDCreated();

            if (_stamina == null) return;

            float targetNormStamina = _stamina.NormalizedStamina;
            bool isExhausted = _stamina.IsExhausted;
            // The full-ragdoll player aims with Q (RagdollCharacter); the old PlayerCarry is off then.
            bool ragdollThrow = _ragdoll != null && _ragdoll.FullRagdoll;
            bool isChargingThrow = ragdollThrow ? _ragdoll.AimingThrow : (_playerCarry != null && _playerCarry.IsChargingThrow);
            // Stamina the throw takes (units): the preview while aiming, the cost not yet paid just after release.
            float throwCost = ragdollThrow ? _ragdoll.ThrowStaminaPreview
                : (_playerCarry != null ? _playerCarry.ThrowStaminaCostNow : 0f);
            float maxStamina = Mathf.Max(1f, _stamina.MaxStamina);
            float throwShare = Mathf.Clamp01(throwCost / maxStamina);
            // Released: take the cost off now (a joined player pays when the server lets go, a moment later).
            if (!isChargingThrow && throwShare > 0f) targetNormStamina = Mathf.Max(0f, targetNormStamina - throwShare);

            // 1. Smoothly glide displayed stamina down/up continuously (a released throw drops it at once)
            _displayedStamina = Mathf.MoveTowards(_displayedStamina, targetNormStamina, Time.deltaTime * _smoothDrainSpeed);
            if (!isChargingThrow && throwShare > 0f) _displayedStamina = Mathf.Min(_displayedStamina, targetNormStamina);
            _displayedStamina = Mathf.Clamp01(_displayedStamina);

            // 2. Ghost trail bar lags behind to visually emphasize continuous stamina consumption
            if (_ghostStamina < _displayedStamina)
            {
                _ghostStamina = _displayedStamina;
            }
            else
            {
                _ghostStamina = Mathf.MoveTowards(_ghostStamina, _displayedStamina, Time.deltaTime * _ghostDrainSpeed);
            }

            // 3. Update Stamina Fill Width and Percentage
            if (_staminaFillImage != null)
            {
                UITheme.SetBarFill(_staminaFillImage, _displayedStamina);

                if (isExhausted)
                {
                    // Rapid danger pulse during exhaustion
                    float pulse = 0.5f + 0.5f * Mathf.Sin(Time.time * 14.0f);
                    Color pulseColor = UITheme.Danger;
                    pulseColor.a = pulse;
                    _staminaFillImage.color = pulseColor;
                }
                else
                {
                    _staminaFillImage.color = UITheme.Meter(_displayedStamina, UITheme.Stamina);
                }
            }

            // 4. Update Ghost Trail Width
            if (_staminaGhostImage != null)
            {
                UITheme.SetBarFill(_staminaGhostImage, _ghostStamina);
            }

            // 5. Throw cost preview: the end of the fill the throw will take, pulsing while Q is held.
            if (_throwCostImage != null)
            {
                bool show = isChargingThrow && throwShare > 0f && _displayedStamina > 0.001f;
                if (show)
                {
                    float hi = _displayedStamina;
                    float lo = Mathf.Max(0f, hi - throwShare);
                    RectTransform rect = _throwCostImage.rectTransform;
                    rect.anchorMin = new Vector2(lo, rect.anchorMin.y);
                    rect.anchorMax = new Vector2(hi, rect.anchorMax.y);
                    // Brighter and faster when the throw would take more than is left.
                    bool tooLittle = throwShare > _displayedStamina + 0.001f;
                    float pulse = Mathf.PingPong(Time.time * (tooLittle ? 6f : 3f), 1f);
                    _throwCostImage.color = Color.Lerp(ThrowCost, Color.white, (tooLittle ? .6f : .4f) * pulse);
                }
                if (_throwCostImage.enabled != show) _throwCostImage.enabled = show;
            }

            // 6. Smart Auto-Fade: Visible when active/straining, hidden when idle at 100%
            bool isSprinting = (_movement != null && _movement.CurrentSpeed > 0.1f && (_inputReader != null && _inputReader.SprintHeld));
            bool isClimbing = (_wallClimb != null && _wallClimb.IsClimbing);
            bool isCarrying = (_playerCarry != null && _playerCarry.IsCarrying);

            if (targetNormStamina < 0.999f || isExhausted || isChargingThrow || throwShare > 0f || _ghostStamina < 0.999f || isSprinting || isClimbing || isCarrying)
            {
                _targetAlpha = 1.0f;
                _fullStaminaTimer = 0f;
            }
            else
            {
                _fullStaminaTimer += Time.deltaTime;
                if (_fullStaminaTimer >= _fadeDelay)
                {
                    _targetAlpha = 0.0f;
                }
            }

            if (_hudCanvasGroup != null)
            {
                if (CoopGame.Network.ExpeditionHUD.OverlayOpen) _hudCanvasGroup.alpha = 0f;
                else _hudCanvasGroup.alpha = Mathf.MoveTowards(_hudCanvasGroup.alpha, _targetAlpha, Time.deltaTime * _fadeSpeed);
            }
        }

        private void CreateProceduralHUD()
        {
            // 1. Locate or create dedicated Player HUD Canvas
            GameObject canvasObj = GameObject.Find("PlayerHUD_Canvas");
            if (canvasObj == null)
            {
                canvasObj = new GameObject("PlayerHUD_Canvas");
                _canvas = canvasObj.AddComponent<Canvas>();
                _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                _canvas.sortingOrder = 50;

                CanvasScaler scaler = canvasObj.AddComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1920, 1080);
                scaler.matchWidthOrHeight = 0.5f;

                canvasObj.AddComponent<GraphicRaycaster>();
            }
            else
            {
                _canvas = canvasObj.GetComponent<Canvas>();
            }

            // 2. Main HUD Container anchored at Bottom Center
            GameObject hudRoot = new GameObject("PlayerStaminaHUD");
            hudRoot.transform.SetParent(_canvas.transform, false);

            RectTransform hudRect = hudRoot.AddComponent<RectTransform>();
            hudRect.anchorMin = new Vector2(0.5f, 0.0f);
            hudRect.anchorMax = new Vector2(0.5f, 0.0f);
            hudRect.pivot = new Vector2(0.5f, 0.0f);
            hudRect.anchoredPosition = new Vector2(0f, 36f);
            hudRect.sizeDelta = new Vector2(BarWidth, 90f);

            _hudCanvasGroup = hudRoot.AddComponent<CanvasGroup>();
            _hudCanvasGroup.alpha = 0.0f; // Start hidden, fades in on exertion
            _hudCanvasGroup.blocksRaycasts = false;

            // 3. Kit stamina bar (mockup 3): dark inner, fill window, frame on top, carrier icon on the left cap.
            //    Sprites are drawn at 1.25x (pixelsPerUnitMultiplier 0.8) so the caps scale with the height.
            GameObject stamBgObj = new GameObject("StaminaBar_BG");
            stamBgObj.transform.SetParent(hudRoot.transform, false);
            RectTransform stamBgRect = stamBgObj.AddComponent<RectTransform>();
            stamBgRect.anchorMin = new Vector2(0.5f, 0.0f);
            stamBgRect.anchorMax = new Vector2(0.5f, 0.0f);
            stamBgRect.pivot = new Vector2(0.5f, 0.0f);
            stamBgRect.anchoredPosition = Vector2.zero;
            stamBgRect.sizeDelta = new Vector2(BarWidth, BarHeight);
            Image stamBgImg = stamBgObj.AddComponent<Image>();
            UITheme.StyleShape(stamBgImg, UITheme.StaminaInnerSprite, Color.white);
            stamBgImg.pixelsPerUnitMultiplier = 1f / BarScale;
            stamBgImg.raycastTarget = false;

            // Fill window = the frame's transparent opening (UITheme.StaminaWindow, scaled).
            GameObject window = new GameObject("StaminaBar_Window", typeof(RectTransform));
            window.transform.SetParent(stamBgObj.transform, false);
            var windowRect = (RectTransform)window.transform;
            windowRect.anchorMin = Vector2.zero;
            windowRect.anchorMax = Vector2.one;
            RectOffset w = UITheme.StaminaWindow;
            windowRect.offsetMin = new Vector2(w.left * BarScale, w.bottom * BarScale);
            windowRect.offsetMax = new Vector2(-w.right * BarScale, -w.top * BarScale);

            // 4. Ghost Trail Image (Lags behind to show recent stamina loss)
            GameObject stamGhostObj = new GameObject("StaminaBar_Ghost");
            stamGhostObj.transform.SetParent(window.transform, false);
            _staminaGhostRect = stamGhostObj.AddComponent<RectTransform>();
            _staminaGhostRect.anchorMin = Vector2.zero;
            _staminaGhostRect.anchorMax = Vector2.one;
            _staminaGhostRect.offsetMin = Vector2.zero;
            _staminaGhostRect.offsetMax = Vector2.zero;
            _staminaGhostImage = stamGhostObj.AddComponent<Image>();
            UITheme.StyleFill(_staminaGhostImage, UITheme.Ghost);
            _staminaGhostImage.raycastTarget = false;

            // 5. Stamina Fill Image (yellow)
            GameObject stamFillObj = new GameObject("StaminaBar_Fill");
            stamFillObj.transform.SetParent(window.transform, false);
            _staminaFillRect = stamFillObj.AddComponent<RectTransform>();
            _staminaFillRect.anchorMin = Vector2.zero;
            _staminaFillRect.anchorMax = Vector2.one;
            _staminaFillRect.offsetMin = Vector2.zero;
            _staminaFillRect.offsetMax = Vector2.zero;
            _staminaFillImage = stamFillObj.AddComponent<Image>();
            UITheme.StyleFill(_staminaFillImage, UITheme.Stamina);
            _staminaFillImage.raycastTarget = false;

            // Throw cost piece over the end of the fill (hold Q); its anchors are set each frame.
            GameObject throwCostObj = new GameObject("StaminaBar_ThrowCost");
            throwCostObj.transform.SetParent(window.transform, false);
            RectTransform throwCostRect = throwCostObj.AddComponent<RectTransform>();
            throwCostRect.anchorMin = Vector2.zero;
            throwCostRect.anchorMax = new Vector2(0f, 1f);
            throwCostRect.offsetMin = throwCostRect.offsetMax = Vector2.zero;
            _throwCostImage = throwCostObj.AddComponent<Image>();
            UITheme.StyleFill(_throwCostImage, ThrowCost);
            _throwCostImage.raycastTarget = false;
            _throwCostImage.enabled = false;

            // Frame drawn over the fill, then the carrier icon over the left cap.
            GameObject frameObj = new GameObject("StaminaBar_Frame", typeof(RectTransform), typeof(Image));
            frameObj.transform.SetParent(stamBgObj.transform, false);
            var frameRect = (RectTransform)frameObj.transform;
            frameRect.anchorMin = Vector2.zero;
            frameRect.anchorMax = Vector2.one;
            frameRect.offsetMin = frameRect.offsetMax = Vector2.zero;
            Image frameImg = frameObj.GetComponent<Image>();
            UITheme.StyleShape(frameImg, UITheme.StaminaFrameSprite, Color.white);
            frameImg.pixelsPerUnitMultiplier = 1f / BarScale;
            frameImg.raycastTarget = false;

            GameObject iconObj = new GameObject("CarrierIcon", typeof(RectTransform), typeof(Image));
            iconObj.transform.SetParent(stamBgObj.transform, false);
            var iconRect = (RectTransform)iconObj.transform;
            iconRect.anchorMin = iconRect.anchorMax = new Vector2(0f, 0.5f);
            iconRect.anchoredPosition = new Vector2(w.left * BarScale * 0.5f, 6f);
            iconRect.sizeDelta = new Vector2(76f, 72f);
            UITheme.StyleIcon(iconObj.GetComponent<Image>(), UITheme.IconCarrier);
        }
    }
}

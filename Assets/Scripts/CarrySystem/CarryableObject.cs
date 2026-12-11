using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using CoopGame.Player;

namespace CoopGame.CarrySystem
{
    /// <summary>
    /// CarryableObject is the core physical object (e.g. egg, fragile crate) that players
    /// cooperatively transport.
    /// 
    /// Carry Physics Architecture:
    /// - Solo Carry (1 Player): The object floats in front of the player at waist height (_carryHeightOffset).
    ///   The player moves with their feet on the ground and turns with the mouse. The object stays in front of them.
    /// - Co-op Carry (2+ Players): Persistent surface grips share a spring-damper support force.
    /// - Server Authoritative: The Host applies contact-point forces while retaining world collisions.
    /// - Clients receive smooth interpolated positions via NetworkTransform.
    /// </summary>
    [RequireComponent(typeof(Rigidbody))]
    [RequireComponent(typeof(NetworkObject))]
    [DisallowMultipleComponent]
    public partial class CarryableObject : NetworkBehaviour, ICarryable
    {
        [Header("Carry Sockets (Multi-player attachment)")]
        [Tooltip("Transform locations where players attach in co-op (Front, Back, Left, Right).")]
        [SerializeField] private Transform[] _sockets;

        [Header("Hold Positioning (1 Player)")]
        [Tooltip("Distance in front of the player when held by 1 person")]
        [SerializeField] private float _carryForwardDistance = 0.65f;

        [Tooltip("Height above the player's ground position (waist/chest level)")]
        [SerializeField] private float _carryHeightOffset = 1.05f;

        [Header("Cargo Size Rule")]
        [Tooltip("Big cargo: with a single carrier the far end sinks to the ground and drags; 2+ carriers carry it normally.")]
        [SerializeField] private bool _requiresTwoCarriers;
        public bool RequiresTwoCarriers { get => _requiresTwoCarriers; set => _requiresTwoCarriers = value; }

        [Header("Co-op Movement Settings")]
        [Tooltip("Speed multiplier applied to player when carrying alone (heavy feel)")]
        [SerializeField] private float _soloSpeedMultiplier = 0.6f;

        [Tooltip("Speed multiplier applied to players when carrying together (synergy)")]
        [SerializeField] private float _coopSpeedMultiplier = 0.9f;

        [Tooltip("Maximum horizontal acceleration from the carriers' shared walking intent. World collisions still stop the cargo.")]
        [SerializeField, Min(0f)] private float _carryTractionAcceleration = 8f;

        [Tooltip("Rotation alignment speed in degrees per second")]
        [SerializeField] private float _rotationSpeed = 360.0f;

        // Cached components
        protected Rigidbody _rigidbody;
        protected Collider[] _ownColliders;
        internal IReadOnlyList<Collider> CollisionColliders => _ownColliders;

        /// <summary>Collider-bounds center, not the transform origin (pivots can be off-center).</summary>
        public Vector3 ApproximateBoundsCenter
        {
            get
            {
                if (_ownColliders == null || _ownColliders.Length == 0) return transform.position;
                bool found = false;
                Bounds bounds = default;
                foreach (var col in _ownColliders)
                {
                    if (col == null || !col.enabled || col.isTrigger) continue;
                    if (!found) { bounds = col.bounds; found = true; }
                    else bounds.Encapsulate(col.bounds);
                }
                return found ? bounds.center : transform.position;
            }
        }
        protected CarryableOutline _outline;

        public CarryableOutline Outline => _outline;

        // Server-side Carrier Registry
        private class CarrierInfo
        {
            public ulong ClientId;
            public int SocketIndex;
            public Transform PlayerTransform;
            public PlayerMovement Movement;
            public PlayerCarry Carry;
            public Collider[] PlayerColliders;
            public CoopGame.Network.PlayerExpeditionState State;
            public Vector3 PreviousPlayerPosition;
            public Vector3 PlayerVelocity;
            public float AttachedAtFixedTime;
            public Vector3 InitialSupportOffsetLeft;
            public Vector3 InitialSupportOffsetRight;
            public Vector3 InputDirection;
            public float InputReceivedAt;
            public Vector3 FacingHeading;
            public float HoldHeight = 0.8f;
            public float CurrentHoldDistance = 1.2f;

            // A remote carrier's transform reaches the server one network delay late; their client
            // reports where it really has them alongside the streamed input.
            public Vector3 ReportedPosition;
            public Vector3 ReportedVelocity;
            public float ReportedOneWayDelay;
            public bool ReportedDecelerating;
            public float ReportedPeakSpeed;
            public bool HasReportedPosition;
            public float LeadWeight;
            public float ObservedSpeed;
            public Unity.Netcode.Components.NetworkTransform ReplicatedTransform;

            // Physical contact points in object local space
            public Vector3 LocalContactLeft = new Vector3(-0.25f, 0f, -0.4f);
            public Vector3 LocalContactRight = new Vector3(0.25f, 0f, -0.4f);
            public bool LeftHandActive = true;
            public bool RightHandActive = true;

            // Hold-pose scratch (CarryableObject.HoldPose.cs): this step's grip anchor and cargo-local grip middle.
            public Vector3 HoldAnchor;
            public Vector3 HoldGrip;
        }

        private readonly Dictionary<ulong, CarrierInfo> _activeCarriers = new Dictionary<ulong, CarrierInfo>();
        private readonly HashSet<int> _occupiedSockets = new HashSet<int>();

        private struct CollisionChange
        {
            public Collider[] PlayerColliders;
            public bool Ignore;
        }

        private readonly List<CollisionChange> _pendingCollisionChanges = new(8);

        // Synchronized carrier count
        public NetworkVariable<int> SyncedCarrierCount { get; } = new NetworkVariable<int>(
            0,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Server
        );

        // ICarryable implementation
        private readonly NetworkVariable<bool> _secured = new(false);
        private readonly List<ulong> _staleCarriers = new(4);
        private bool _physicsSetupPending;
        private bool _throwPending;
        private Vector3 _throwVelocity;
        private Vector3 _throwAngularVelocity;
        private bool _deliveryPlacementPending;
        private Vector3 _deliveryPlacementPosition;
        private Quaternion _deliveryPlacementRotation = Quaternion.identity;
        public bool IsSecured => _secured.Value;
        public virtual bool CanBeCarried => !IsSecured && !IsPlacing && CurrentCarrierCount < MaxCarriers;
        public bool IsCarried => (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening)
            ? (SyncedCarrierCount.Value > 0)
            : (_activeCarriers.Count > 0);
        public int CurrentCarrierCount => (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening)
            ? SyncedCarrierCount.Value
            : _activeCarriers.Count;
        public int MaxCarriers => (_sockets != null && _sockets.Length > 0) ? _sockets.Length : 4;
        public float TotalMass => ((_rigidbody != null) ? _rigidbody.mass : 10.0f) + CoopGame.Network.DevCheats.ExtraMass;
        // A big crate held by one person drags its far end: slow, and needs extra pull (see FixedUpdate).
        private const float DragTractionScale = 4f;
        private const float DragSpeedMultiplier = .4f;
        public bool IsSoloDragging => _requiresTwoCarriers && CurrentCarrierCount == 1;
        // Walking while carrying felt slow in playtests: a little faster for every crate (solo and co-op).
        private const float CarrySpeedBoost = 1.2f;

        public float GetSpeedMultiplier() => IsSoloDragging ? DragSpeedMultiplier :
            CarrySpeedBoost * (CoopGame.Network.DevCheats.EffectiveCarriers(CurrentCarrierCount) >= 2 ? _coopSpeedMultiplier : SoloAssistActive ? .85f : _soloSpeedMultiplier);

        protected virtual void Awake()
        {
            _rigidbody = GetComponent<Rigidbody>();
            _baseMass = _rigidbody.mass;
            _physicsSetupPending = true;
            _ownColliders = GetComponentsInChildren<Collider>(true);

            _outline = GetComponent<CarryableOutline>();
            if (_outline == null)
            {
                _outline = gameObject.AddComponent<CarryableOutline>();
            }

            if (_sockets == null || _sockets.Length == 0)
            {
                CreateFallbackSockets();
            }
        }

        /// <summary>
        /// Controls the visual outline highlight around this carryable object.
        /// </summary>
        /// <param name="active">Whether the outline is visible</param>
        /// <param name="color">Optional custom outline color</param>
        /// <param name="width">Optional custom outline thickness</param>
        /// <param name="enablePulse">Optional pulse animation toggle</param>
        public void SetOutline(bool active, Color? color = null, float? width = null, bool? enablePulse = null)
        {
            if (_outline == null)
            {
                _outline = GetComponent<CarryableOutline>();
                if (_outline == null)
                {
                    _outline = gameObject.AddComponent<CarryableOutline>();
                }
            }

            if (_outline != null)
            {
                _outline.SetHighlighted(active, color, width, enablePulse);
            }
        }

        public override void OnNetworkSpawn()
        {
            base.OnNetworkSpawn();

            _physicsSetupPending = true;
            if (IsServer) NetworkManager.OnClientDisconnectCallback += OnCarrierDisconnected;
        }

        public override void OnNetworkDespawn()
        {
            if (NetworkManager != null) NetworkManager.OnClientDisconnectCallback -= OnCarrierDisconnected;
            if (IsServer && NetworkManager != null && NetworkManager.IsListening)
                DetachAllCarriers();
            _activeCarriers.Clear();
            _occupiedSockets.Clear();
            _staleCarriers.Clear();
            _throwPending = false;
            if (IsServer) _placing.Value = false;
            _placementFloorCount = 0;
            base.OnNetworkDespawn();
        }

        private void OnCarrierDisconnected(ulong clientId)
        {
            // The callback records intent; FixedUpdate performs physics changes.
            if (_activeCarriers.ContainsKey(clientId) && !_staleCarriers.Contains(clientId))
                _staleCarriers.Add(clientId);
        }

        public void SecureForDelivery()
        {
            if (IsSpawned && !IsServer) return;
            ClearSnapLock();
            DetachAllCarriers();
            _secured.Value = true;
            _throwPending = false;
            SetInFlight(false);
        }

        /// <summary>
        /// Queues the final delivery placement for the next physics tick. The
        /// server applies the Rigidbody move in FixedUpdate so delivery never
        /// teleports a live physics body from a trigger callback.
        /// </summary>
        public void QueueDeliveryPlacement(Vector3 worldPosition, Quaternion worldRotation)
        {
            if (IsSpawned && !IsServer) return;

            _deliveryPlacementPosition = worldPosition;
            _deliveryPlacementRotation = worldRotation;
            _deliveryPlacementPending = true;
        }

        public bool HasCarrier(ulong clientId) => _activeCarriers.ContainsKey(clientId);

        [Header("Cards")]
        [Tooltip("LAST MILE: carriers holding the card feel this cargo lighter while it is within this distance (m) of an undelivered DeliveryZone.")]
        [SerializeField, Min(0f)] private float _lastMileRadius = CoopGame.Network.CardCatalog.LastMileRadius;

        [Tooltip("STEADY HANDS: extra pitch/roll damping (1/s) when every carrier holds the card, scaled by the share of carriers who do. 17.5 halves the peak tilt after a standard kick (measured 0.49x, 5 kg cargo, solo hold; RMS tilt 0.64x).")]
        [SerializeField, Min(0f)] private float _steadyHandsExtraDamping = 17.5f;

        /// <summary>Mean weight-load scale over the supporting carriers on the last physics step (1 = no card effect).</summary>
        public float LastLoadScale { get; private set; } = 1f;
        /// <summary>Hand load (share of cargo weight the hands bear) used on the last physics step.</summary>
        public float LastHandLoad { get; private set; }
        /// <summary>Fraction of carriers holding STEADY HANDS on the last physics step.</summary>
        public float LastSteadyFraction { get; private set; }

        /// <summary>True when this cargo is within the LAST MILE radius of an undelivered delivery zone.</summary>
        public bool IsNearDelivery()
        {
            Vector3 p = transform.position;
            float r2 = _lastMileRadius * _lastMileRadius;
            foreach (var zone in DeliveryZone.Active)
                if (zone != null && !zone.IsDelivered && (zone.transform.position - p).sqrMagnitude <= r2) return true;
            return false;
        }

        /// <summary>This carrier's multiplier on its share of the weight load (STRONG ARMS, TEAMWORK with 2+ carriers,
        /// LAST MILE near the delivery), multiplied together.</summary>
        private float CarrierLoadScale(CarrierInfo carrier, int supportingCount, bool nearDelivery)
        {
            if (carrier.State == null) return 1f;
            float scale = carrier.State.CardMagnitude(CoopGame.Network.CardEffect.StrongArms);
            if (supportingCount >= 2) scale *= carrier.State.CardMagnitude(CoopGame.Network.CardEffect.Teamwork);
            if (nearDelivery) scale *= carrier.State.CardMagnitude(CoopGame.Network.CardEffect.LastMile);
            return scale;
        }

        protected virtual void FixedUpdate()
        {
            ApplyPendingCollisionChanges();
            bool isNetworked = (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening);
            if (_physicsSetupPending)
            {
                _physicsSetupPending = false;
                _rigidbody.interpolation = RigidbodyInterpolation.Interpolate;
                _rigidbody.isKinematic = isNetworked && !IsServer;
                _rigidbody.useGravity = !isNetworked || IsServer;
            }
            UpdateSessionProfile(isNetworked);
            if (isNetworked && !IsServer) return;

            foreach (var pair in _activeCarriers)
                if ((pair.Value.PlayerTransform == null ||
                    (pair.Value.PlayerTransform.position - transform.position).sqrMagnitude > 36f) &&
                    !_staleCarriers.Contains(pair.Key))
                    _staleCarriers.Add(pair.Key);
            for (int i = 0; i < _staleCarriers.Count; i++)
            {
                ulong id = _staleCarriers[i];
                if (_activeCarriers.TryGetValue(id, out var carrier) && carrier.PlayerTransform != null &&
                    carrier.PlayerTransform.TryGetComponent<PlayerCarry>(out var carry)) carry.ForcedDropFromCargo(this);
                DetachCarrier(id);
            }
            _staleCarriers.Clear();

            if (_deliveryPlacementPending)
            {
                _deliveryPlacementPending = false;
                if (!_rigidbody.isKinematic)
                {
                    _rigidbody.linearVelocity = Vector3.zero;
                    _rigidbody.angularVelocity = Vector3.zero;
                }
                _rigidbody.isKinematic = true;
                _rigidbody.useGravity = false;
                _rigidbody.position = _deliveryPlacementPosition;
                _rigidbody.rotation = _deliveryPlacementRotation;
                if (isNetworked && IsServer && TryGetComponent<Unity.Netcode.Components.NetworkTransform>(out var netTransform))
                    netTransform.Teleport(_deliveryPlacementPosition, _deliveryPlacementRotation, transform.localScale);
                _rigidbody.Sleep();
            }

            if (IsSecured)
            {
                if (!_rigidbody.isKinematic)
                {
                    _rigidbody.linearVelocity = Vector3.zero;
                    _rigidbody.angularVelocity = Vector3.zero;
                    _rigidbody.isKinematic = true;
                }
                return;
            }
            TickFlight();
            if (_throwPending)
            {
                _throwPending = false;
                BeginFlight();
                _rigidbody.isKinematic = false;
                _rigidbody.useGravity = true;
                _rigidbody.constraints = RigidbodyConstraints.None;
                _rigidbody.linearVelocity = _throwVelocity;
                _rigidbody.angularVelocity = _throwAngularVelocity;
                _rigidbody.WakeUp();
            }

            if (TickGentlePlacement()) return;
            if (TickSnapLock()) return;

            // When no one is carrying: allow full PhysX gravity and free tumbling
            if (_activeCarriers.Count == 0)
            {
                _rigidbody.useGravity = true;
                _rigidbody.constraints = RigidbodyConstraints.None;
                return;
            }

            // =========================================================================
            // REALISTIC GRAVITY & TOUCH-POINT LIFTING (Human Fall Flat style)
            // =========================================================================
            _rigidbody.useGravity = true;
            _rigidbody.constraints = RigidbodyConstraints.None;

            int supportingCarrierCount = 0;
            Vector3 sharedIntent = Vector3.zero;
            foreach (var carrier in _activeCarriers.Values)
                if (carrier.PlayerTransform != null && (carrier.LeftHandActive || carrier.RightHandActive))
                {
                    supportingCarrierCount++;
                    // A silent/disconnected input stream must not keep driving the crate.
                    if (Time.fixedTime - carrier.InputReceivedAt <= InputStaleSeconds)
                        sharedIntent += carrier.InputDirection;
                }

            if (supportingCarrierCount == 0) { _heavySoloHeld = 0f; return; }
            if (TickHeavySoloSlip(supportingCarrierCount)) return;

            // Support weight at the centre of mass. Applying gravity compensation
            // at a side grip creates a pitching torque even when the crate is at
            // its target, lifting the contact out of arm reach and into the body.
            // Contact springs still control motion/rotation and world collisions.
            // Relieve only part of the weight: the hand springs bear the rest, so the cargo hangs,
            // sags and lags with its mass instead of floating weightless. Kept small so the sag
            // stays inside arm reach (a few cm); extra carriers share the load.
            float massLoad = Mathf.Clamp01(_rigidbody.mass / 15f);
            float handLoad = supportingCarrierCount > 1
                ? Mathf.Lerp(.06f, .12f, massLoad) / Mathf.Sqrt(supportingCarrierCount * .5f)
                : Mathf.Lerp(.08f, .22f, massLoad);
            handLoad = Mathf.Min(handLoad * CarryWeightPreset.HandLoadScale(supportingCarrierCount > 1), .5f);

            // Cards. Each supporting carrier bears an equal share of handLoad; that share is scaled by the carrier's
            // load scale (STRONG ARMS x0.6, TEAMWORK x0.8 with 2+, LAST MILE x0.7 near delivery, multiplied), so the
            // cargo hangs higher/lighter. The preset scale and the 0.5 cap above are applied first and the card scale
            // multiplies the result. Spring/damping strengths (supportedMass) are untouched: position following is intact.
            bool nearDelivery = IsNearDelivery();
            float loadScaleSum = 0f, steadyCount = 0f;
            foreach (var carrier in _activeCarriers.Values)
                if (carrier.PlayerTransform != null && (carrier.LeftHandActive || carrier.RightHandActive))
                {
                    loadScaleSum += CarrierLoadScale(carrier, supportingCarrierCount, nearDelivery);
                    if (carrier.State != null && carrier.State.HasCard(CoopGame.Network.CardEffect.SteadyHands)) steadyCount++;
                }
            LastLoadScale = loadScaleSum / supportingCarrierCount;
            LastSteadyFraction = steadyCount / supportingCarrierCount;
            handLoad *= LastLoadScale;
            LastHandLoad = handLoad;

            // Big cargo held by one person: no weightless support and no levelling, so the far end
            // swings down and rests on the ground (drags) until a second carrier helps.
            bool soloDrag = _requiresTwoCarriers && supportingCarrierCount == 1;

            // Held cargo follows the carriers' hold pose (CarryableObject.HoldPose.cs). Only a big crate dragged
            // by one person keeps the spring support below, so its far end can rest on the ground.
            if (!soloDrag)
            {
                // Rule A1: carriers pulling opposite ways yank the crate free (CarryableObject.Tug.cs).
                if (UpdateTugOfWar()) return;
                DriveHeldPose(isNetworked);
                ShakeForTug();
                return;
            }

            if (!soloDrag)
                _rigidbody.AddForce(-Physics.gravity * (1f - handLoad), ForceMode.Acceleration);

            // Tight hand-reach constraints can stop the players before a support
            // spring builds enough lateral error to start the crate. Use the
            // already validated, server-held walking intent to initiate motion.
            // Averaging keeps added helpers from multiplying force, and opposite
            // directions cancel. Never write a position or override collision velocity.
            sharedIntent /= supportingCarrierCount;
            sharedIntent.y = 0f;
            if (sharedIntent.sqrMagnitude > .0025f && _carryTractionAcceleration > 0f)
            {
                float speed = 5f * GetSpeedMultiplier();
                Vector3 horizontalVelocity = Vector3.ProjectOnPlane(_rigidbody.linearVelocity, Vector3.up);
                float coopBoost = supportingCarrierCount >= 2 ? 1.25f : 1f;
                // Dragging a far end along the ground needs a much stronger pull to overcome friction.
                Vector3 acceleration = Vector3.ClampMagnitude((sharedIntent * speed - horizontalVelocity) * (soloDrag ? 6f * DragTractionScale : 6f * coopBoost),
                    _carryTractionAcceleration * (SoloAssistActive ? 1.5f : coopBoost) * (soloDrag ? DragTractionScale : 1f));
                _rigidbody.AddForce(acceleration, ForceMode.Acceleration);
                LogTractionDiagnostics(sharedIntent, speed, horizontalVelocity, acceleration, supportingCarrierCount);
            }

            Vector3 objectScale = transform.lossyScale;

            foreach (var carrier in _activeCarriers.Values)
            {
                if (carrier.PlayerTransform == null) continue;

                Transform pTransform = carrier.PlayerTransform;
                Vector3 sampledVelocity = (pTransform.position - carrier.PreviousPlayerPosition) / Time.fixedDeltaTime;
                carrier.PreviousPlayerPosition = pTransform.position;
                carrier.PlayerVelocity = Vector3.ClampMagnitude(sampledVelocity, 12f);
                float height = (carrier.HoldHeight > 0.05f) ? carrier.HoldHeight : _carryHeightOffset;

                // Smoothly ease hold distance so there is no sudden snap
                carrier.CurrentHoldDistance = Mathf.MoveTowards(carrier.CurrentHoldDistance, _carryForwardDistance, 2.5f * Time.fixedDeltaTime);

                Vector3 heading = (carrier.FacingHeading.sqrMagnitude > 0.01f) 
                    ? carrier.FacingHeading 
                    : pTransform.forward;
                heading.y = 0f;
                if (heading.sqrMagnitude > 0.001f) heading.Normalize();
                else heading = pTransform.forward;

                Vector3 camRight = Vector3.Cross(Vector3.up, heading);
                float handSpread = 0.22f;

                // Target positions in world space where the player's hands are lifting the contact points
                Vector3 centerTarget = pTransform.position + (heading * carrier.CurrentHoldDistance) + (Vector3.up * height);
                Vector3 targetHandL = centerTarget - (camRight * handSpread);
                Vector3 targetHandR = centerTarget + (camRight * handSpread);

                // The player supplies targets inside the actual shoulder-to-wrist
                // reach envelope. These are support goals, not new surface grips.
                if (carrier.Carry != null && carrier.Carry.TryGetCarrySupportTargets(
                    height, heading, out Vector3 reachableLeft, out Vector3 reachableRight))
                {
                    targetHandL = reachableLeft;
                    targetHandR = reachableRight;
                }

                // Start at the captured contacts and ease into the support pose;
                // the first grab must not jerk a resting crate into the carrier.
                float settle = Mathf.SmoothStep(0f, 1f,
                    Mathf.Clamp01((Time.fixedTime - carrier.AttachedAtFixedTime) / .35f));
                targetHandL = Vector3.Lerp(pTransform.position + carrier.InitialSupportOffsetLeft, targetHandL, settle);
                targetHandR = Vector3.Lerp(pTransform.position + carrier.InitialSupportOffsetRight, targetHandR, settle);

                // A remote carrier (solo or co-op) is seen where they were one network delay ago. Without this their
                // grip targets (and the velocity the grips damp toward) trail them, the springs drag that
                // end back and the team stalls; on stopping the stale velocity would push the cargo on.
                Vector3 supportVelocity = carrier.PlayerVelocity;
                if (TryGetRemoteCarrierMotion(carrier, isNetworked, out Vector3 lead, out Vector3 reportedVelocity))
                {
                    targetHandL += lead;
                    targetHandR += lead;
                    supportVelocity = new Vector3(reportedVelocity.x, carrier.PlayerVelocity.y, reportedVelocity.z);
                }

                // Physics reads the authoritative Rigidbody pose; rendered,
                // interpolated transforms are reserved for the visual hand lock.
                Vector3 currentWorldL = _rigidbody.position + _rigidbody.rotation * Vector3.Scale(carrier.LocalContactLeft, objectScale);
                Vector3 currentWorldR = _rigidbody.position + _rigidbody.rotation * Vector3.Scale(carrier.LocalContactRight, objectScale);

                bool hasLeft = carrier.LeftHandActive;
                bool hasRight = carrier.RightHandActive;

                if (!hasLeft && !hasRight) continue;

                int activeHands = (hasLeft ? 1 : 0) + (hasRight ? 1 : 0);
                float supportShare = 1f / (activeHands * supportingCarrierCount);
                float supportedMass = _rigidbody.mass * supportShare;
                // Stronger support follows the hands with less lag. Damping is
                // raised alongside stiffness to avoid adding bounce at pickup.
                // Contributions remain mass-normalized across hands/carriers.
                float springStrength = supportedMass * (SoloAssistActive ? 48f : 40f);
                float dampingStrength = supportedMass * (SoloAssistActive ? 14f : 12f);
                float maximumForce = supportedMass * (SoloAssistActive ? 75f : 60f);

                if (hasLeft) ApplyHandSupport(targetHandL, currentWorldL, supportVelocity, springStrength, dampingStrength, maximumForce, soloDrag);
                if (hasRight) ApplyHandSupport(targetHandR, currentWorldR, supportVelocity, springStrength, dampingStrength, maximumForce, soloDrag);
            }

            // Solo only: with carriers at both ends, the front carrier's back meets the advancing
            // cargo while their hands are at full reach, and pushing it out stalls the whole team.
            if (supportingCarrierCount == 1)
            {
                PushOutOfCarriers();
                TurnWithSoloCarrier(objectScale);
            }

            // Carriers hold the load level; without this, near-face grips on deep cargo pitch it like a seesaw.
            // Dragged big cargo is deliberately allowed to pitch (damped only) so its far end can drop.
            Vector3 up = _rigidbody.rotation * Vector3.up;
            Vector3 tiltAngularVelocity = Vector3.ProjectOnPlane(_rigidbody.angularVelocity, Vector3.up);
            _rigidbody.AddTorque((soloDrag ? Vector3.zero : Vector3.Cross(up, Vector3.up) * LevelingStiffness) -
                tiltAngularVelocity * LevelingDamping, ForceMode.Acceleration);

            // Apply damping once, so adding helpers does not multiply resistance.
            float dampFactor = Mathf.Max(2.5f, _rotationSpeed * 0.01f);
            _rigidbody.AddTorque(-_rigidbody.angularVelocity * dampFactor, ForceMode.Acceleration);
            // STEADY HANDS: extra pitch/roll damping in proportion to the carriers holding the card; yaw (turning with
            // the carrier) and all hand-spring terms are unchanged.
            if (LastSteadyFraction > 0f && !soloDrag)
                _rigidbody.AddTorque(-tiltAngularVelocity * (_steadyHandsExtraDamping * LastSteadyFraction), ForceMode.Acceleration);

            _rigidbody.linearVelocity = Vector3.ClampMagnitude(_rigidbody.linearVelocity, 12.0f);
        }

        private float _heavySoloHeld;

        /// <summary>
        /// Heavy for one pair of hands: marked two-carrier (iron crate, long crates) or at least
        /// <see cref="CoopGame.Network.MischiefSettings.HeavyMass"/> kg (cargo + dev extra mass).
        /// </summary>
        public bool IsHeavyForSolo
        {
            get
            {
                float heavyMass = CoopGame.Network.MischiefSettings.Current.HeavyMass;
                return _requiresTwoCarriers || (heavyMass > 0f && TotalMass >= heavyMass);
            }
        }

        /// <summary>Seconds a lone carrier has held this heavy crate (server). For tests.</summary>
        public float HeavySoloHeld => _heavySoloHeld;

        /// <summary>
        /// Server, every physics step while carried (George 2026-11-30: "heavy: held alone it falls; light: as now"):
        /// a heavy crate held by ONE carrier slips out of their hands after
        /// <see cref="CoopGame.Network.MischiefSettings.HeavySoloHoldSeconds"/> and falls (the usual landing damage
        /// applies). Meanwhile it already sags and drags like before. Light crates and two carriers are unchanged.
        /// </summary>
        private bool TickHeavySoloSlip(int supportingCarrierCount)
        {
            var settings = CoopGame.Network.MischiefSettings.Current;
            bool alone = settings.HeavySoloDrops && supportingCarrierCount == 1 && !IsSecured && IsHeavyForSolo;
            if (!alone) { _heavySoloHeld = 0f; return false; }
            _heavySoloHeld += Time.fixedDeltaTime;
            if (_heavySoloHeld < settings.HeavySoloHoldSeconds) return false;
            _heavySoloHeld = 0f;
            DetachAllCarriers();
            CoopGame.Network.GameRoom.ServerFeed("ลังหนักเกินไป ถือคนเดียวไม่ไหว ต้องช่วยกัน 2 คน!", new Color(1f, .7f, .25f));
            return true;
        }

        // Arms hold a load firmly up/down (a hop must not bounce it) but give horizontally.
        private const float VerticalStiffnessScale = 3f;
        private const float VerticalDampingScale = 1.8f;
        private const float LevelingStiffness = 30f;
        private const float LevelingDamping = 6f;

        private const float SoloYawStiffness = 40f;
        private const float SoloYawDamping = 12f;

        /// <summary>A lone carrier turning should swing the cargo round with them: keep the gripped
        /// face pointed back at the carrier. Grip springs alone cannot turn a long crate.</summary>
        private void TurnWithSoloCarrier(Vector3 objectScale)
        {
            foreach (var carrier in _activeCarriers.Values)
            {
                if (carrier.PlayerTransform == null || (!carrier.LeftHandActive && !carrier.RightHandActive)) continue;
                Vector3 heading = carrier.FacingHeading;
                heading.y = 0f;
                if (heading.sqrMagnitude < .01f) return;
                Vector3 localGrip = carrier.LeftHandActive && carrier.RightHandActive
                    ? (carrier.LocalContactLeft + carrier.LocalContactRight) * .5f
                    : carrier.LeftHandActive ? carrier.LocalContactLeft : carrier.RightHandActive ? carrier.LocalContactRight : Vector3.zero;
                Vector3 gripDirection = _rigidbody.position + _rigidbody.rotation * Vector3.Scale(localGrip, objectScale) -
                    _rigidbody.worldCenterOfMass;
                gripDirection.y = 0f;
                // A grip near the centre (e.g. top face) has no meaningful "front" to align.
                if (gripDirection.sqrMagnitude < .01f) return;
                float angle = Vector3.SignedAngle(gripDirection, -heading.normalized, Vector3.up) * Mathf.Deg2Rad;
                float yawAcceleration = angle * SoloYawStiffness - _rigidbody.angularVelocity.y * SoloYawDamping;
                _rigidbody.AddTorque(Vector3.up * yawAcceleration, ForceMode.Acceleration);
                return;
            }
        }

        /// <summary>Where a remote co-op carrier really is relative to their (late, interpolated) transform,
        /// and how fast they move, from what their client reports with the streamed input. False for the
        /// local (host) carrier, solo carry, offline play and stale reports: behaviour is then unchanged.</summary>
        private bool TryGetRemoteCarrierMotion(CarrierInfo carrier, bool applies, out Vector3 lead, out Vector3 velocity)
        {
            lead = velocity = Vector3.zero;
            // The server's own view of how fast this carrier moves. Peak-held because a replicated
            // transform can skip a physics step; this bounds what a client may report.
            carrier.ObservedSpeed = Mathf.Max(Vector3.ProjectOnPlane(carrier.PlayerVelocity, Vector3.up).magnitude,
                carrier.ObservedSpeed - ObservedSpeedDecay * Time.fixedDeltaTime);
            if (carrier.HasReportedPosition && Time.fixedTime - carrier.InputReceivedAt > InputStaleSeconds)
                carrier.HasReportedPosition = false;
            if (!applies || NetworkManager == null || carrier.ClientId == NetworkManager.LocalClientId || !carrier.HasReportedPosition)
            {
                carrier.LeadWeight = 0f;
                return false;
            }

            // Measured, not modelled: the report is one transit old, the transform much older (interpolation).
            float transit = NetworkMotionDelay.CompensatedTransit(carrier.ReportedOneWayDelay > 0f
                ? carrier.ReportedOneWayDelay
                : NetworkMotionDelay.HalfRoundTrip(NetworkManager, carrier.ClientId));
            // How old the server's copy of this carrier is (with headroom for model error), and from that how far
            // the real carrier can plausibly be from it: what it covers at the observed speed plus what it can gain
            // by accelerating/braking that the late copy does not show yet. Reports beyond that are clamped.
            float age = Mathf.Min(NetworkMotionDelay.Estimate(NetworkManager, carrier.ReplicatedTransform, transit) * AgeHeadroom +
                AgeMargin, NetworkMotionDelay.MaxDelay);
            float plausibleSpeed = Mathf.Min(carrier.ObservedSpeed + MaxCarrierAcceleration * age, MaxReportedCarrierSpeed);
            velocity = Vector3.ClampMagnitude(carrier.ReportedVelocity, plausibleSpeed + ReportedSpeedMargin);
            Vector3 gap = carrier.ReportedPosition + velocity * transit - carrier.PlayerTransform.position;
            gap.y = 0f;
            float plausibleGap = carrier.ObservedSpeed * age + .5f * MaxCarrierAcceleration * age * age + ReportedPositionMargin;
            gap = Vector3.ClampMagnitude(gap, Mathf.Min(MaxRemoteCarrierLead, plausibleGap));

            // Stopping: input reaches the server before the late transform does. Fade the lead out
            // instead of carrying the cargo on past where the carrier stopped.
            bool walking = carrier.InputDirection.sqrMagnitude > .0025f && !carrier.ReportedDecelerating;
            carrier.LeadWeight = Mathf.MoveTowards(carrier.LeadWeight, walking ? 1f : 0f, Time.fixedDeltaTime / LeadFadeSeconds);
            lead = gap * carrier.LeadWeight;
            return true;
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        private float _nextTractionLogAt;

        /// <summary>Server, once a second while a carrier's input drives the cargo: target speed, the cargo's
        /// real speed and the pull applied, to tell a weak pull from a blocked carrier.</summary>
        private void LogTractionDiagnostics(Vector3 intent, float targetSpeed, Vector3 horizontalVelocity, Vector3 acceleration, int carriers)
        {
            if (Time.unscaledTime < _nextTractionLogAt) return;
            _nextTractionLogAt = Time.unscaledTime + 1f;
            Debug.Log($"[CarryDiagS] carriers={carriers} intent={intent.magnitude:F2} targetSpeed={targetSpeed:F2} cargoSpeed={horizontalVelocity.magnitude:F2} " +
                      $"pull={acceleration.magnitude:F2} cap={_carryTractionAcceleration * (SoloAssistActive ? 1.5f : 1f):F2} mass={_rigidbody.mass:F1} soloAssist={SoloAssistActive}");
        }
#else
        private void LogTractionDiagnostics(Vector3 intent, float targetSpeed, Vector3 horizontalVelocity, Vector3 acceleration, int carriers) { }
#endif

        private const float InputStaleSeconds = .3f;
        // Carry sprint is 8 m/s x 0.9 co-op x 1.15 Fast Carrier card = 8.3 m/s; reports above this are not plausible.
        private const float MaxReportedCarrierSpeed = 9f;
        private const float ReportedSpeedMargin = 1f;
        // PlayerMovement accelerates at 12 and decelerates at 16 m/s^2.
        private const float MaxCarrierAcceleration = 16f;
        private const float AgeHeadroom = 1.5f;
        private const float AgeMargin = .05f;
        private const float ReportedPositionMargin = .1f;
        private const float ObservedSpeedDecay = 8f;
        private const float PeakSpeedDecay = 2f;
        private const float StoppingMinPeakSpeed = .5f;
        private const float StoppingSpeedFraction = .7f;
        private const float LeadFadeSeconds = .25f;
        // Hard cap: fastest plausible carrier over the largest delay NetworkMotionDelay accepts (9 x 0.35 = 3.15 m).
        // The per-step plausibility bound above is normally far tighter.
        private const float MaxRemoteCarrierLead = MaxReportedCarrierSpeed * NetworkMotionDelay.MaxDelay;

        /// <summary>Horizontal pull acts at the grip's footprint (steers and turns the cargo); vertical support acts
        /// through the centre of mass so it lifts without pitching deep cargo held by one face.</summary>
        private void ApplyHandSupport(Vector3 target, Vector3 contact, Vector3 carrierVelocity,
            float springStrength, float dampingStrength, float maximumForce, bool liftAtGrip = false)
        {
            Vector3 delta = target - contact;
            Vector3 relativeVelocity = carrierVelocity - _rigidbody.GetPointVelocity(contact);
            Vector3 horizontal = new Vector3(delta.x, 0f, delta.z) * springStrength +
                new Vector3(relativeVelocity.x, 0f, relativeVelocity.z) * dampingStrength;
            float vertical = delta.y * springStrength * VerticalStiffnessScale +
                relativeVelocity.y * dampingStrength * VerticalDampingScale;
            // Pull at the grip's horizontal position but at centre-of-mass height: it still steers/yaws the cargo,
            // but carriers whose grips sit at different heights can no longer pitch it with opposing pulls.
            Vector3 pullPoint = contact;
            if (!liftAtGrip) pullPoint.y = _rigidbody.worldCenterOfMass.y;
            _rigidbody.AddForceAtPosition(Vector3.ClampMagnitude(horizontal, maximumForce), pullPoint, ForceMode.Force);
            Vector3 lift = Vector3.up * Mathf.Clamp(vertical, -maximumForce, maximumForce);
            // Dragged cargo is lifted at the grip only, so just the carried end rises.
            if (liftAtGrip) _rigidbody.AddForceAtPosition(lift, contact, ForceMode.Force);
            else _rigidbody.AddForce(lift, ForceMode.Force);
        }

        /// <summary>Carrier/cargo collision is ignored while carrying (so grip springs cannot shove the
        /// controller), which lets swinging, jumping or landing cargo sink into the carrier's body.
        /// Overlap is measured directly and resolved on the cargo only.</summary>
        private void PushOutOfCarriers()
        {
            if (_ownColliders == null || _ownColliders.Length == 0) return;
            Quaternion poseCorrection = _rigidbody.rotation * Quaternion.Inverse(transform.rotation);
            foreach (var carrier in _activeCarriers.Values)
            {
                if (carrier.PlayerColliders == null || carrier.PlayerTransform == null) continue;
                foreach (var playerCollider in carrier.PlayerColliders)
                {
                    if (!IsSolidCollider(playerCollider)) continue;
                    Transform playerTransform = playerCollider.transform;
                    foreach (var cargoCollider in _ownColliders)
                    {
                        if (!IsSolidCollider(cargoCollider)) continue;
                        Vector3 cargoPosition = _rigidbody.position + poseCorrection * (cargoCollider.transform.position - transform.position);
                        Quaternion cargoRotation = poseCorrection * cargoCollider.transform.rotation;
                        if (!Physics.ComputePenetration(cargoCollider, cargoPosition, cargoRotation,
                            playerCollider, playerTransform.position, playerTransform.rotation,
                            out Vector3 direction, out float depth)) continue;
                        float closing = Vector3.Dot(_rigidbody.linearVelocity - carrier.PlayerVelocity, direction);
                        Vector3 push = direction * (depth * 400f - Mathf.Min(0f, closing) * 20f);
                        _rigidbody.AddForce(Vector3.ClampMagnitude(push, 80f), ForceMode.Acceleration);
                    }
                }
            }
        }

        private static bool IsSolidCollider(Collider collider) =>
            collider != null && collider.enabled && !collider.isTrigger && collider.gameObject.activeInHierarchy &&
            !(collider is MeshCollider mesh && !mesh.convex);

        public void UpdateCarrierHandState(ulong clientId, Vector3 localContactLeft, Vector3 localContactRight, bool leftActive, bool rightActive)
        {
            bool isNetworked = (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening);
            if (isNetworked && !IsServer) return;

            if (_activeCarriers.TryGetValue(clientId, out CarrierInfo data))
            {
                // A held contact is immutable until that hand releases. Updating
                // the other hand must never move an existing grip across the crate.
                if (leftActive && !data.LeftHandActive) data.LocalContactLeft = localContactLeft;
                if (rightActive && !data.RightHandActive) data.LocalContactRight = localContactRight;
                data.LeftHandActive = leftActive;
                data.RightHandActive = rightActive;
            }
        }

        #region ICarryable Server Methods

        public bool TryAttachCarrier(ulong clientId, Vector3 playerWorldPos, out int socketIndex)
        {
            Transform playerTransform = null;
            PlayerMovement playerMovement = null;
            if (NetworkManager.Singleton != null && NetworkManager.Singleton.ConnectedClients.TryGetValue(clientId, out var netClient))
            {
                if (netClient.PlayerObject != null)
                {
                    playerTransform = netClient.PlayerObject.transform;
                    playerMovement = netClient.PlayerObject.GetComponent<PlayerMovement>();
                }
            }
            Vector3 defaultL = new Vector3(-0.25f, 0f, -0.4f);
            Vector3 defaultR = new Vector3(0.25f, 0f, -0.4f);
            return TryAttachCarrier(clientId, playerTransform, playerMovement, defaultL, defaultR, out socketIndex);
        }

        public bool TryAttachCarrier(ulong clientId, Transform playerTransform, PlayerMovement playerMovement, out int socketIndex)
        {
            Vector3 defaultL = new Vector3(-0.25f, 0f, -0.4f);
            Vector3 defaultR = new Vector3(0.25f, 0f, -0.4f);
            return TryAttachCarrier(clientId, playerTransform, playerMovement, defaultL, defaultR, out socketIndex);
        }

        public bool TryAttachCarrier(
            ulong clientId, 
            Transform playerTransform, 
            PlayerMovement playerMovement, 
            Vector3 localContactLeft, 
            Vector3 localContactRight, 
            out int socketIndex)
        {
            return TryAttachCarrier(clientId, playerTransform, playerMovement, localContactLeft, localContactRight, true, true, out socketIndex);
        }

        public bool TryAttachCarrier(
            ulong clientId, 
            Transform playerTransform, 
            PlayerMovement playerMovement, 
            Vector3 localContactLeft, 
            Vector3 localContactRight, 
            bool leftHandActive, 
            bool rightHandActive, 
            out int socketIndex)
        {
            socketIndex = -1;
            bool isNetworked = (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening);
            if (isNetworked && !IsServer) return false;
            if (_activeCarriers.ContainsKey(clientId)) return false;
            if (!CanBeCarried || playerTransform == null || (!leftHandActive && !rightHandActive)) return false;

            if (_sockets == null || _sockets.Length == 0)
            {
                CreateFallbackSockets();
            }

            Vector3 playerWorldPos = (playerTransform != null) ? playerTransform.position : transform.position;

            // Find closest available socket
            float closestDistSqr = float.MaxValue;
            for (int i = 0; i < _sockets.Length; i++)
            {
                if (_sockets[i] == null) continue;
                if (_occupiedSockets.Contains(i)) continue;

                float distSqr = (_sockets[i].position - playerWorldPos).sqrMagnitude;
                if (distSqr < closestDistSqr)
                {
                    closestDistSqr = distSqr;
                    socketIndex = i;
                }
            }

            if (socketIndex < 0) return false;

            // Calculate initial distance to avoid sudden snapping
            float initialDist = _carryForwardDistance;
            if (playerTransform != null)
            {
                Vector3 toObj = _rigidbody.position - playerTransform.position;
                toObj.y = 0f;
                initialDist = Mathf.Clamp(toObj.magnitude, 0.15f, Mathf.Max(0.15f, _carryForwardDistance));
            }

            _occupiedSockets.Add(socketIndex);
            _activeCarriers[clientId] = new CarrierInfo
            {
                ClientId = clientId,
                SocketIndex = socketIndex,
                PlayerTransform = playerTransform,
                Movement = playerMovement,
                Carry = playerTransform.GetComponent<PlayerCarry>(),
                State = playerTransform.GetComponent<CoopGame.Network.PlayerExpeditionState>(),
                PlayerColliders = playerTransform.GetComponentsInChildren<Collider>(true),
                PreviousPlayerPosition = playerTransform.position,
                ReplicatedTransform = playerTransform.GetComponent<Unity.Netcode.Components.NetworkTransform>(),
                PlayerVelocity = Vector3.zero,
                AttachedAtFixedTime = Time.fixedTime,
                InitialSupportOffsetLeft = _rigidbody.position + _rigidbody.rotation *
                    Vector3.Scale(localContactLeft, transform.lossyScale) - playerTransform.position,
                InitialSupportOffsetRight = _rigidbody.position + _rigidbody.rotation *
                    Vector3.Scale(localContactRight, transform.lossyScale) - playerTransform.position,
                InputDirection = Vector3.zero,
                FacingHeading = (playerTransform != null) ? playerTransform.forward : Vector3.forward,
                HoldHeight = _carryHeightOffset,
                CurrentHoldDistance = initialDist,
                LocalContactLeft = localContactLeft,
                LocalContactRight = localContactRight,
                LeftHandActive = leftHandActive,
                RightHandActive = rightHandActive
            };

            if (isNetworked)
            {
                SyncedCarrierCount.Value = _activeCarriers.Count;
            }

            // Update player movement speeds based on carrier count
            UpdateAllCarriersSpeedMultiplier();

            // A carrier's body must not collide with their held cargo. Otherwise
            // gravity and grip springs can push the controller and rotate the rig.
            SetCarrierCollisionIgnore(_activeCarriers[clientId].PlayerColliders, true);

            // Wake up Rigidbody with gravity active
            _physicsSetupPending = true;
            OnCarrierAttached(_activeCarriers.Count == 1);

            Debug.Log($"[CarryableObject] Client {clientId} attached to '{name}' at Left: {localContactLeft} | Right: {localContactRight} | PhysX Gravity: ON");
            return true;
        }

        /// <summary>Attachment lifecycle hook; called before the next support physics step.</summary>
        protected virtual void OnCarrierAttached(bool firstCarrier) { _supportProtectionEnd = -1f; _placementFloorCount = 0; ClearSnapLock(); }

        /// <summary>Detachment lifecycle hook; called when a carrier releases the object.</summary>
        protected virtual void OnCarrierDetached(int remainingCarriers) { }

        // Shared by authority and owner prediction so collision policy cannot differ.
        internal static bool ShouldIgnoreCarryCollision(Collider playerCollider)
        {
            return playerCollider != null && !playerCollider.isTrigger;
        }

        // Re-enabling a pair while the crate overlaps the former carrier would
        // cause an immediate depenetration shove. Restore after they separate.
        internal static bool CanRestoreCarryCollision(Collider player, Collider cargo)
        {
            if (player == null || cargo == null || !player.enabled || !cargo.enabled ||
                !player.gameObject.activeInHierarchy || !cargo.gameObject.activeInHierarchy ||
                !player.bounds.Intersects(cargo.bounds)) return true;
            // Axis-aligned bounds of a rotated crate overlap the body long before the shapes do. Deferring on
            // bounds alone leaves the pair ignored while the player stands or pushes against the placed crate,
            // so they walk through it. Only defer while the shapes really overlap.
            return !BodyOverlapsCargo(player, cargo);
        }

        private static readonly Collider[] _overlapBuffer = new Collider[64];

        private static bool BodyOverlapsCargo(Collider player, Collider cargo)
        {
            if (player is CharacterController controller)
            {
                Transform t = controller.transform;
                Vector3 scale = t.lossyScale;
                float radius = Mathf.Max(.01f, controller.radius * Mathf.Max(scale.x, scale.z) - .02f);
                float halfSegment = Mathf.Max(0f, controller.height * .5f * scale.y - radius);
                Vector3 centre = t.TransformPoint(controller.center);
                int hits = Physics.OverlapCapsuleNonAlloc(centre + Vector3.up * halfSegment, centre - Vector3.up * halfSegment,
                    radius, _overlapBuffer, ~0, QueryTriggerInteraction.Ignore);
                if (hits >= _overlapBuffer.Length) return true; // crowded: stay on the safe side
                for (int i = 0; i < hits; i++) if (_overlapBuffer[i] == cargo) return true;
                return false;
            }
            bool convexShape = player is BoxCollider || player is SphereCollider || player is CapsuleCollider ||
                               (player is MeshCollider playerMesh && playerMesh.convex);
            bool cargoShape = cargo is BoxCollider || cargo is SphereCollider || cargo is CapsuleCollider ||
                              (cargo is MeshCollider cargoMesh && cargoMesh.convex);
            if (!convexShape || !cargoShape) return true; // cannot test the shapes, keep the old safe behaviour
            return Physics.ComputePenetration(player, player.transform.position, player.transform.rotation,
                cargo, cargo.transform.position, cargo.transform.rotation, out _, out _);
        }

        /// <summary>
        /// Retrieves the current world-space contact points where this carrier is holding the object.
        /// </summary>
        public bool GetCarrierContactPoints(ulong clientId, out Vector3 worldLeft, out Vector3 worldRight)
        {
            worldLeft = Vector3.zero;
            worldRight = Vector3.zero;
            if (_activeCarriers.TryGetValue(clientId, out CarrierInfo carrier))
            {
                worldLeft = transform.TransformPoint(carrier.LocalContactLeft);
                worldRight = transform.TransformPoint(carrier.LocalContactRight);
                return true;
            }
            return false;
        }

        public virtual void DetachCarrier(ulong clientId)
        {
            bool isNetworked = (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening);
            if (isNetworked && !IsServer) return;

            if (_activeCarriers.TryGetValue(clientId, out CarrierInfo data))
            {
                // Restore player movement speed to normal
                if (data.Movement != null)
                {
                    data.Movement.SpeedMultiplier = 1.0f;
                }

                SetCarrierCollisionIgnore(data.PlayerColliders, false);
                if (data.PlayerTransform != null) LastDetachedCarrierPosition = data.PlayerTransform.position;
                LastDetachedCarrierId = clientId;
                LastDetachedTime = Time.time;

                _occupiedSockets.Remove(data.SocketIndex);
                _activeCarriers.Remove(clientId);

                if (isNetworked)
                {
                    SyncedCarrierCount.Value = _activeCarriers.Count;
                }

                UpdateAllCarriersSpeedMultiplier();
                OnCarrierDetached(_activeCarriers.Count);

                Debug.Log($"[CarryableObject] Client {clientId} detached. Remaining: {_activeCarriers.Count}");
            }
        }

        /// <summary>
        /// Detaches all carriers currently holding this object.
        /// </summary>
        public virtual void DetachAllCarriers()
        {
            ClearSnapLock();
            var carrierIds = new List<ulong>(_activeCarriers.Keys);
            DetachingAll = true;
            try
            {
                foreach (var id in carrierIds)
                {
                    PlayerCarry carry = _activeCarriers.TryGetValue(id, out CarrierInfo carrier) ? carrier.Carry : null;
                    DetachCarrier(id);
                    // Cached attachment references work offline and during disconnect teardown.
                    if (carry != null) carry.ForcedDropFromCargo(this);
                }
            }
            finally { DetachingAll = false; }
        }

        /// <summary>True while <see cref="DetachAllCarriers"/> lets everyone go (not one carrier letting go).</summary>
        protected bool DetachingAll { get; private set; }
        /// <summary>Where the carrier that last let go stood (server, set just before <see cref="OnCarrierDetached"/>).</summary>
        protected Vector3 LastDetachedCarrierPosition { get; private set; }
        /// <summary>Client id of the carrier that last let go (server).</summary>
        protected ulong LastDetachedCarrierId { get; private set; }
        /// <summary>Time.time when that carrier let go (server).</summary>
        protected float LastDetachedTime { get; private set; } = -100f;

        /// <summary>
        /// Detaches the carrier and applies launch velocity and angular tumbling impulse.
        /// Server-authoritative physics execution.
        /// </summary>
        public const float BaseThrowLimit = 20f, LongThrowLimit = 25f;

        /// <summary>Fastest launch this player may ask for: 20 m/s, raised by the LONG THROW card (to 25) or the
        /// โยนไกล skill (x1.04 per level), never above 25 m/s.</summary>
        public static float ThrowLimitFor(CoopGame.Network.PlayerExpeditionState state)
        {
            if (state == null) return BaseThrowLimit;
            if (state.HasCard(CoopGame.Network.CardEffect.LongThrow)) return LongThrowLimit;
            float skill = CoopGame.Network.SkillCatalog.ThrowSpeedMultiplier(state.SkillLevel(CoopGame.Network.SkillId.LongThrow));
            return Mathf.Min(LongThrowLimit, BaseThrowLimit * skill);
        }

        public virtual void ThrowObject(ulong clientId, Vector3 linearVelocity, Vector3 angularVelocity)
        {
            bool isNetworked = (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening);
            if (isNetworked && !IsServer) return;

            // 20 m/s as before; LONG THROW or the โยนไกล skill raise it up to 25 m/s (ThrowLimitFor).
            CoopGame.Network.PlayerExpeditionState state = null;
            if (_activeCarriers.TryGetValue(clientId, out CarrierInfo thrower)) state = thrower.State;
            if (state == null)
                foreach (var player in CoopGame.Network.PlayerExpeditionState.Everyone)
                    if (player != null && player.IsSpawned && player.OwnerClientId == clientId) { state = player; break; }
            float limit = ThrowLimitFor(state);
            DetachCarrier(clientId);
            ClearSnapLock();

            if (IsSecured) return;
            _throwPending = true;
            _throwVelocity = Vector3.ClampMagnitude(linearVelocity, limit);
            _throwAngularVelocity = Vector3.ClampMagnitude(angularVelocity, 12f);
        }

        public void UpdateCarrierInput(ulong clientId, Vector3 worldMoveDirection, Vector3 forwardHeading, float holdHeight)
        {
            UpdateCarrierInput(clientId, worldMoveDirection, forwardHeading, holdHeight, true, true);
        }

        public void UpdateCarrierInput(ulong clientId, Vector3 worldMoveDirection, Vector3 forwardHeading, float holdHeight, bool leftHandActive, bool rightHandActive)
        {
            // Input without a position report must never keep applying an older report's lead.
            if (StoreCarrierInput(clientId, worldMoveDirection, forwardHeading, holdHeight, out CarrierInfo data))
                data.HasReportedPosition = false;
        }

        /// <summary>As above, plus where the carrier's own simulation has them this step and how old that is on
        /// arrival (one-way transit). The server uses it to place a remote carrier's support targets at their real,
        /// not interpolated, position. Reported values are bounded here and again against the server's view on use.</summary>
        public void UpdateCarrierInput(ulong clientId, Vector3 worldMoveDirection, Vector3 forwardHeading, float holdHeight,
            bool leftHandActive, bool rightHandActive, Vector3 carrierPosition, Vector3 carrierVelocity, float oneWayDelay)
        {
            if (!StoreCarrierInput(clientId, worldMoveDirection, forwardHeading, holdHeight, out CarrierInfo data)) return;
            Vector3 velocity = Vector3.ClampMagnitude(Vector3.ProjectOnPlane(carrierVelocity, Vector3.up), MaxReportedCarrierSpeed);
            float speed = velocity.magnitude;
            // Compare with a slowly decaying recent peak: step-to-step jitter of a reach-limited walk must
            // not read as stopping, a real stop (a large drop within a fraction of a second) must.
            data.ReportedPeakSpeed = Mathf.Max(speed, data.ReportedPeakSpeed - PeakSpeedDecay * Time.fixedDeltaTime);
            data.ReportedPosition = carrierPosition;
            data.ReportedVelocity = velocity;
            data.ReportedDecelerating = data.ReportedPeakSpeed > StoppingMinPeakSpeed && speed < data.ReportedPeakSpeed * StoppingSpeedFraction;
            data.ReportedOneWayDelay = Mathf.Clamp(oneWayDelay, 0f, NetworkMotionDelay.MaxDelay);
            data.HasReportedPosition = true;
        }

        private bool StoreCarrierInput(ulong clientId, Vector3 worldMoveDirection, Vector3 forwardHeading, float holdHeight, out CarrierInfo data)
        {
            data = null;
            bool isNetworked = (NetworkManager.Singleton != null && NetworkManager.Singleton.IsListening);
            if (isNetworked && !IsServer) return false;
            if (!_activeCarriers.TryGetValue(clientId, out data)) return false;
            data.InputDirection = worldMoveDirection;
            data.InputReceivedAt = Time.fixedTime;
            data.FacingHeading = forwardHeading;
            data.HoldHeight = holdHeight;
            // Input streaming is unreliable. Only the reliable hand-state
            // transition may enable or release physical surface attachments.
            return true;
        }

        public Transform GetSocketTransform(int socketIndex)
        {
            if (_sockets != null && socketIndex >= 0 && socketIndex < _sockets.Length)
            {
                return _sockets[socketIndex];
            }
            return transform;
        }

        #endregion

        private void UpdateAllCarriersSpeedMultiplier()
        {
            float mult = GetSpeedMultiplier();
            foreach (var carrier in _activeCarriers.Values)
            {
                if (carrier.Movement != null)
                {
                    carrier.Movement.SpeedMultiplier = mult;
                }
            }
        }

        private void SetCarrierCollisionIgnore(Collider[] playerColliders, bool ignore)
        {
            if (playerColliders == null) return;

            _pendingCollisionChanges.Add(new CollisionChange
            {
                PlayerColliders = playerColliders,
                Ignore = ignore
            });
        }

        private void ApplyPendingCollisionChanges()
        {
            if (_pendingCollisionChanges.Count == 0) return;
            if (_ownColliders == null || _ownColliders.Length == 0)
            {
                _ownColliders = GetComponentsInChildren<Collider>(true);
            }

            for (int changeIndex = _pendingCollisionChanges.Count - 1; changeIndex >= 0; changeIndex--)
            {
                CollisionChange change = _pendingCollisionChanges[changeIndex];
                bool deferred = false;
                foreach (var pCol in change.PlayerColliders)
                {
                    bool currentlyAttached = false;
                    foreach (var carrier in _activeCarriers.Values)
                        if (pCol != null && carrier.PlayerTransform != null &&
                            (pCol.transform == carrier.PlayerTransform || pCol.transform.IsChildOf(carrier.PlayerTransform)))
                        { currentlyAttached = true; break; }
                    foreach (var oCol in _ownColliders)
                    {
                        if (pCol != null && oCol != null && !pCol.isTrigger && !oCol.isTrigger)
                        {
                            bool ignore = change.Ignore || currentlyAttached;
                            if (!ignore && !CanRestoreCarryCollision(pCol, oCol)) { deferred = true; continue; }
                            Physics.IgnoreCollision(pCol, oCol, ignore);
                        }
                    }
                }
                if (!deferred) _pendingCollisionChanges.RemoveAt(changeIndex);
            }
        }

        private void CreateFallbackSockets()
        {
            _sockets = new Transform[4];
            Vector3[] localOffsets = new Vector3[]
            {
                new Vector3(0f, 0f, 1.2f),  // Front
                new Vector3(0f, 0f, -1.2f), // Back
                new Vector3(-1.2f, 0f, 0f), // Left
                new Vector3(1.2f, 0f, 0f)   // Right
            };

            string[] names = new string[] { "Socket_Front", "Socket_Back", "Socket_Left", "Socket_Right" };

            for (int i = 0; i < 4; i++)
            {
                GameObject socketObj = new GameObject(names[i]);
                socketObj.transform.SetParent(transform);
                socketObj.transform.localPosition = localOffsets[i];
                socketObj.transform.localRotation = Quaternion.Euler(0f, i * 90f, 0f);
                _sockets[i] = socketObj.transform;
            }
        }

        private void OnDrawGizmosSelected()
        {
            if (_sockets == null) return;
            Gizmos.color = Color.cyan;
            foreach (var socket in _sockets)
            {
                if (socket != null)
                {
                    Gizmos.DrawWireSphere(socket.position, 0.25f);
                    Gizmos.DrawRay(socket.position, socket.forward * 0.4f);
                }
            }
        }
    }
}

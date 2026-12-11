using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

namespace CoopGame.Traps
{
    /// <summary>
    /// A climbable rock that cannot be held for long (George 2026-12-11: "หิน 2-3.5 วิ มีสั่นๆ เกิดใหม่ใน 4.5 วิ").
    /// While anyone grips it (<see cref="Wallclimb"/>), its hold time runs down: a random 2–3.5 s per rock. It shakes
    /// harder and darkens as the time runs out, then breaks off: the colliders switch off, the hands holding it let
    /// go, and the stone falls away in pieces (visual only, no colliders). It grows back and is solid again
    /// <see cref="_respawnSeconds"/> after breaking. Letting go pauses the countdown; it is not refilled until the
    /// rock grows back.
    /// Server-authoritative: each client reports "my player holds it" a few times a second; the server runs the
    /// timer and every machine follows the networked phase.
    /// </summary>
    [RequireComponent(typeof(NetworkObject))]
    [DisallowMultipleComponent]
    public sealed class CrumblingClimbRock : NetworkBehaviour
    {
        [Tooltip("The stone mesh: shaken, hidden and copied as falling pieces. Its colliders are the climbable part.")]
        [SerializeField] private Transform _visual;
        [SerializeField, Min(.1f)] private float _minHoldSeconds = 2f;
        [SerializeField, Min(.1f)] private float _maxHoldSeconds = 3.5f;
        [Tooltip("Seconds from breaking until it is solid again (it grows back during the last half second).")]
        [SerializeField, Min(.6f)] private float _respawnSeconds = 4.5f;
        [Tooltip("Shake size at the moment it breaks (m). It starts at a fifth of this.")]
        [SerializeField, Min(0f)] private float _shakeAmplitude = .06f;
        [SerializeField] private Color _crackedTint = new(.45f, .3f, .25f);

        private const float ReportInterval = .15f, HeldTimeout = .35f, GrowSeconds = .5f, PieceSeconds = 1.6f;
        private static readonly int BaseColor = Shader.PropertyToID("_BaseColor");
        private static readonly int ColorId = Shader.PropertyToID("_Color");

        private enum Phase : byte { Solid, Shaking, Broken }

        private readonly NetworkVariable<byte> _phase = new((byte)Phase.Solid);
        // 0..1 of the hold time used up; drives the shake and tint everywhere.
        private readonly NetworkVariable<float> _wear = new(0f);

        private Collider[] _colliders;
        private Renderer[] _renderers;
        private MaterialPropertyBlock _block;
        private Color[] _baseColors;
        private Vector3 _visualRest;
        private Vector3 _visualScale;

        // Server
        private float _holdSeconds;
        private float _held;
        // Server: last grip report per client; a client that lets go is dropped at once.
        private readonly Dictionary<ulong, float> _heldBy = new();
        private readonly List<ulong> _staleHolders = new();
        private bool _reportedGrip;
        private float _brokenAt;
        // Client
        private float _nextReport;
        private float _brokenLocalAt = -10f;
        private Wallclimb _localClimb;

        /// <summary>True while the rock is gone (every machine).</summary>
        public bool IsBroken => IsSpawned && _phase.Value == (byte)Phase.Broken;
        /// <summary>Share of the hold time used up, 0..1 (every machine).</summary>
        public float Wear => _wear.Value;

        private void Awake()
        {
            if (_visual == null) _visual = transform;
            _colliders = GetComponentsInChildren<Collider>(true);
            _renderers = _visual.GetComponentsInChildren<Renderer>(true);
            _block = new MaterialPropertyBlock();
            _baseColors = new Color[_renderers.Length];
            for (int i = 0; i < _renderers.Length; i++)
            {
                Material m = _renderers[i].sharedMaterial;
                _baseColors[i] = m == null ? Color.white
                    : m.HasProperty(BaseColor) ? m.GetColor(BaseColor)
                    : m.HasProperty(ColorId) ? m.GetColor(ColorId) : Color.white;
            }
            _visualRest = _visual.localPosition;
            _visualScale = _visual.localScale;
            if (_maxHoldSeconds < _minHoldSeconds) _maxHoldSeconds = _minHoldSeconds;
        }

        public override void OnNetworkSpawn()
        {
            if (IsServer) NewHoldTime();
            _phase.OnValueChanged += OnPhaseChanged;
            Apply((Phase)_phase.Value, false);
        }

        public override void OnNetworkDespawn() => _phase.OnValueChanged -= OnPhaseChanged;

        private void NewHoldTime()
        {
            _holdSeconds = Random.Range(_minHoldSeconds, _maxHoldSeconds);
            _held = 0f;
            _wear.Value = 0f;
        }

        private void Update()
        {
            if (!IsSpawned) return;
            if (IsClient) ReportLocalGrip();
            if (IsServer) ServerTick();
            Animate();
        }

        // Client: tell the server while this machine's player holds the rock.
        private void ReportLocalGrip()
        {
            if (_phase.Value == (byte)Phase.Broken) return;
            if (_localClimb == null || !_localClimb.IsSpawned)
            {
                var player = NetworkManager.LocalClient?.PlayerObject;
                _localClimb = player != null ? player.GetComponent<Wallclimb>() : null;
                if (_localClimb == null) return;
            }
            bool gripping = _localClimb.IsGripping(transform);
            if (!gripping)
            {
                // Let go: tell the server now so the timer stops with the hand, not up to a timeout later.
                if (_reportedGrip) { _reportedGrip = false; _nextReport = 0f; if (IsServer) MarkReleased(NetworkManager.LocalClientId); else ReleasedRpc(); }
                return;
            }
            if (Time.time < _nextReport) return;
            _nextReport = Time.time + ReportInterval;
            _reportedGrip = true;
            if (IsServer) MarkHeld(NetworkManager.LocalClientId);
            else HeldRpc();
        }

        [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
        private void HeldRpc(RpcParams rpcParams = default) => MarkHeld(rpcParams.Receive.SenderClientId);

        [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
        private void ReleasedRpc(RpcParams rpcParams = default) => MarkReleased(rpcParams.Receive.SenderClientId);

        private void MarkHeld(ulong clientId)
        {
            if (_phase.Value != (byte)Phase.Broken) _heldBy[clientId] = Time.time;
        }

        private void MarkReleased(ulong clientId) => _heldBy.Remove(clientId);

        // Server: someone still holds it (a lost report still runs out after HeldTimeout).
        private bool AnyoneHolding()
        {
            _staleHolders.Clear();
            foreach (var pair in _heldBy) if (Time.time - pair.Value > HeldTimeout) _staleHolders.Add(pair.Key);
            foreach (ulong id in _staleHolders) _heldBy.Remove(id);
            return _heldBy.Count > 0;
        }

        private void ServerTick()
        {
            var phase = (Phase)_phase.Value;
            if (phase == Phase.Broken)
            {
                if (Time.time - _brokenAt < _respawnSeconds) return;
                NewHoldTime();
                _phase.Value = (byte)Phase.Solid;
                return;
            }
            bool held = AnyoneHolding();
            if (held)
            {
                _held += Time.deltaTime;
                float wear = Mathf.Clamp01(_held / _holdSeconds);
                if (wear >= 1f)
                {
                    _wear.Value = 1f;
                    _brokenAt = Time.time;
                    _phase.Value = (byte)Phase.Broken;
                    return;
                }
                if (wear - _wear.Value > .04f) _wear.Value = wear;
            }
            var next = held ? Phase.Shaking : Phase.Solid;
            if (next != phase) _phase.Value = (byte)next;
        }

        /// <summary>Server, tests: break the rock now.</summary>
        public void ServerBreak()
        {
            if (!IsServer || _phase.Value == (byte)Phase.Broken) return;
            _wear.Value = 1f;
            _brokenAt = Time.time;
            _phase.Value = (byte)Phase.Broken;
        }

        private void OnPhaseChanged(byte previous, byte current) =>
            Apply((Phase)current, previous != (byte)Phase.Broken && current == (byte)Phase.Broken);

        private void Apply(Phase phase, bool justBroke)
        {
            bool broken = phase == Phase.Broken;
            foreach (var c in _colliders) if (c != null) c.enabled = !broken;
            if (broken)
            {
                _brokenLocalAt = Time.time;
                _reportedGrip = false; // the hand let go with the rock: no stray release report after it respawns
                if (_localClimb != null) _localClimb.LoseGripOn(transform);
                if (justBroke) SpawnPieces();
                SetVisible(false);
            }
            else
            {
                SetVisible(true);
                _visual.localPosition = _visualRest;
            }
        }

        private void SetVisible(bool on)
        {
            foreach (var r in _renderers) if (r != null) r.enabled = on;
        }

        // Every machine: shake while held (stronger as it wears), grow back before it turns solid again.
        private void Animate()
        {
            var phase = (Phase)_phase.Value;
            if (phase == Phase.Broken)
            {
                // Grows back over the last GrowSeconds before the server makes it solid.
                float since = Time.time - _brokenLocalAt;
                float grow = Mathf.InverseLerp(_respawnSeconds - GrowSeconds, _respawnSeconds, since);
                if (grow > 0f)
                {
                    SetVisible(true);
                    _visual.localScale = _visualScale * Mathf.SmoothStep(.2f, 1f, grow);
                    _visual.localPosition = _visualRest;
                }
                Tint(0f);
                return;
            }
            _visual.localScale = _visualScale;
            float wear = _wear.Value;
            Tint(wear);
            if (phase != Phase.Shaking) { _visual.localPosition = _visualRest; return; }
            float amp = _shakeAmplitude * Mathf.Lerp(.2f, 1f, wear * wear);
            float t = Time.time * 38f;
            Vector3 offset = new Vector3(Mathf.PerlinNoise(t, 0f) - .5f, Mathf.PerlinNoise(0f, t) - .5f, Mathf.PerlinNoise(t, t) - .5f) * (2f * amp);
            _visual.localPosition = _visualRest + (_visual.parent != null ? _visual.parent.InverseTransformVector(offset) : offset);
        }

        private void Tint(float wear)
        {
            for (int i = 0; i < _renderers.Length; i++)
            {
                if (_renderers[i] == null) continue;
                Color c = Color.Lerp(_baseColors[i], _crackedTint, wear * .8f);
                _renderers[i].GetPropertyBlock(_block);
                _block.SetColor(BaseColor, c);
                _block.SetColor(ColorId, c);
                _renderers[i].SetPropertyBlock(_block);
            }
        }

        // Falling stone: copies of the meshes split into a few chunks that tumble down and shrink away (no
        // colliders, so nothing local can push cargo or players differently on each machine).
        private void SpawnPieces()
        {
            foreach (var r in _renderers)
            {
                if (r == null || !r.enabled || !(r is MeshRenderer)) continue;
                var filter = r.GetComponent<MeshFilter>();
                if (filter == null || filter.sharedMesh == null) continue;
                Bounds b = r.bounds;
                for (int i = 0; i < 4; i++)
                {
                    var piece = new GameObject("RockPiece");
                    piece.transform.SetPositionAndRotation(
                        b.center + Vector3.Scale(b.extents, new Vector3(Random.Range(-.5f, .5f), Random.Range(-.5f, .5f), Random.Range(-.5f, .5f))),
                        r.transform.rotation * Quaternion.Euler(Random.Range(-25f, 25f), Random.Range(-25f, 25f), Random.Range(-25f, 25f)));
                    piece.transform.localScale = r.transform.lossyScale * .5f;
                    piece.AddComponent<MeshFilter>().sharedMesh = filter.sharedMesh;
                    var mr = piece.AddComponent<MeshRenderer>();
                    mr.sharedMaterials = r.sharedMaterials;
                    mr.SetPropertyBlock(_block);
                    piece.AddComponent<RockPiece>().Launch(
                        new Vector3(Random.Range(-1f, 1f), Random.Range(0f, 1.2f), Random.Range(-1f, 1f)),
                        Random.insideUnitSphere * 360f, PieceSeconds);
                }
            }
        }

        private void OnValidate()
        {
            if (_maxHoldSeconds < _minHoldSeconds) _maxHoldSeconds = _minHoldSeconds;
        }
    }
}

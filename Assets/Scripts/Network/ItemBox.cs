using System.Collections.Generic;
using CoopGame.CarrySystem;
using Unity.Netcode;
using UnityEngine;

namespace CoopGame.Network
{
    /// <summary>
    /// Item box placed in a level (prefab Assets/Prefabs/Items/ItemBox.prefab, Level Designer places it). A player next
    /// to it presses Interact (E): the host draws one item (<see cref="ItemCatalog.RollFor"/>) into that player's first
    /// empty hotbar slot (keys 1-3 use it, then it is gone). One item per box; an opened box stays open with its lid up.
    /// No sign in the level: the HUD shows the prompt (<see cref="LocalTarget"/>). A box only opens for a player with a
    /// free slot, so nothing is lost.
    /// </summary>
    [RequireComponent(typeof(NetworkObject))]
    [DisallowMultipleComponent]
    public sealed class ItemBox : NetworkBehaviour
    {
        [Tooltip("Lid pivot (hinge at the back edge); turned open when the box is opened")]
        [SerializeField] private Transform _lid;
        [SerializeField] private Vector3 _lidOpenEuler = new(-110f, 0f, 0f);
        [Tooltip("Glow parts shown only while the box is closed (sparkle, band)")]
        [SerializeField] private GameObject _closedGlow;
        [Tooltip("Reach from the player's root to the box centre (m)")]
        [SerializeField, Min(.5f)] private float _reach = 2.2f;

        private const float MaxReportedOffset = 3f;
        private static readonly List<ItemBox> All = new();
        private static ItemBox _localTarget;
        private static int _localTargetFrame = -1;

        private readonly NetworkVariable<bool> _opened = new(false);
        private Quaternion _lidRest;
        private float _lidT;
        private System.Random _rng;

        public bool IsOpened => IsSpawned && _opened.Value;

        /// <summary>The closed box this machine's player can open now (nearest in reach), or null.</summary>
        public static ItemBox LocalTarget
        {
            get
            {
                if (_localTargetFrame == Time.frameCount) return _localTarget;
                _localTargetFrame = Time.frameCount;
                _localTarget = null;
                var manager = NetworkManager.Singleton;
                var player = manager != null && manager.IsListening ? manager.LocalClient?.PlayerObject : null;
                if (player == null || !player.IsSpawned) return null;
                Vector3 at = player.transform.position;
                float best = float.MaxValue;
                for (int i = 0; i < All.Count; i++)
                {
                    var box = All[i];
                    if (box == null || !box.IsSpawned || box._opened.Value) continue;
                    float sq = (box.Centre - at).sqrMagnitude;
                    if (sq > box._reach * box._reach || sq >= best) continue;
                    best = sq;
                    _localTarget = box;
                }
                return _localTarget;
            }
        }

        private Vector3 Centre => transform.position + Vector3.up * .3f;

        private void Awake()
        {
            if (_lid != null) _lidRest = _lid.localRotation;
        }

        private void OnEnable() { if (!All.Contains(this)) All.Add(this); }
        private void OnDisable() => All.Remove(this);

        public override void OnNetworkSpawn()
        {
            if (IsServer) _rng = new System.Random(unchecked(System.Environment.TickCount ^ (int)NetworkObjectId * 7919));
            _lidT = _opened.Value ? 1f : 0f; // late join: an opened box is already open
            ApplyLid();
        }

        private void Update()
        {
            if (!IsSpawned || !IsClient || _opened.Value || LocalTarget != this) return;
            if (PauseMenu.IsPaused || MissionFailUI.IsVisible || ExpeditionHUD.BlocksGameplayInput || UIPanels.AnyOpen) return;
            if (!GameSettings.Pressed(BindRole.Interact)) return;
            var player = NetworkManager.LocalClient.PlayerObject;
            var state = player.GetComponent<PlayerExpeditionState>();
            if (state == null || !state.HasFreeSlot) return; // the HUD says the slots are full
            OpenRpc(player.transform.position);
        }

        [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
        private void OpenRpc(Vector3 openerPosition, RpcParams rpc = default)
        {
            if (_opened.Value || !NetworkManager.ConnectedClients.TryGetValue(rpc.Receive.SenderClientId, out var client) ||
                client.PlayerObject == null) return;
            // The host sees a remote player one network delay late: accept the reported spot near its copy.
            Vector3 seen = client.PlayerObject.transform.position;
            Vector3 p = openerPosition;
            bool plausible = float.IsFinite(p.x) && float.IsFinite(p.y) && float.IsFinite(p.z) &&
                             (p - seen).sqrMagnitude <= MaxReportedOffset * MaxReportedOffset;
            Vector3 from = plausible ? p : seen;
            float reach = _reach + .5f;
            if ((Centre - from).sqrMagnitude > reach * reach) return;
            var state = client.PlayerObject.GetComponent<PlayerExpeditionState>();
            if (state == null) return;
            ServerOpenFor(state);
        }

        /// <summary>Host (also test probes): open this box for a player. False when already open or the player's
        /// slots are full.</summary>
        public bool ServerOpenFor(PlayerExpeditionState player)
        {
            if (!IsServer || _opened.Value || player == null || !player.HasFreeSlot) return false;
            byte item = ItemCatalog.RollFor(player, _rng);
            if (!player.ServerGiveItem(item)) return false;
            _opened.Value = true;
            GameRoom.ServerFeed($"{LevelResults.NameOf(player)} ได้ {ItemCatalog.Name(item)} จากกล่องไอเทม", new Color(1f, .85f, .4f));
            GameRoom.ServerEffect(GameRoom.EffectItemBox, Centre + Vector3.up * .3f);
            return true;
        }

        private void LateUpdate()
        {
            bool open = IsOpened;
            if (_closedGlow != null && _closedGlow.activeSelf == open) _closedGlow.SetActive(!open);
            float target = open ? 1f : 0f;
            if (Mathf.Approximately(_lidT, target)) return;
            _lidT = Mathf.MoveTowards(_lidT, target, Time.deltaTime * 3f);
            ApplyLid();
        }

        private void ApplyLid()
        {
            if (_lid == null) return;
            // Springy pop: overshoots a little, then settles.
            float t = _lidT;
            float eased = t >= 1f ? 1f : 1f - Mathf.Pow(1f - t, 3f) + Mathf.Sin(t * Mathf.PI) * .12f;
            _lid.localRotation = _lidRest * Quaternion.Euler(_lidOpenEuler * eased);
        }

#if UNITY_EDITOR
        private void OnDrawGizmosSelected()
        {
            Gizmos.color = new Color(1f, .85f, .3f, .6f);
            Gizmos.DrawWireSphere(transform.position + Vector3.up * .3f, _reach);
        }
#endif
    }
}

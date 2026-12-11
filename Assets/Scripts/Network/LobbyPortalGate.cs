using System.Collections;
using CoopGame.Player;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoopGame.Network
{
    /// <summary>
    /// Opens a shared portal when a nearby player presses Interact (or picks a level on the level map), then loads
    /// the destination for the whole NGO session when a player walks into the portal entry zone. Picking a level
    /// never warps straight away: it only sets the destination and opens the portal (George 2026-12-11).
    /// </summary>
    [DisallowMultipleComponent]
    [RequireComponent(typeof(NetworkObject))]
    public sealed class LobbyPortalGate : NetworkBehaviour
    {
        [Header("Interaction")]
        [SerializeField, Min(0.5f)] private float _interactionDistance = 2.5f;
        [SerializeField] private Transform _interactionPoint;
        [SerializeField] private GameObject _interactionPrompt;

        [Header("Portal")]
        [SerializeField] private GameObject _portalVisualRoot;
        [SerializeField] private Collider _portalEntryZone;
        [SerializeField, Min(0f)] private float _entryLoadDelay = 0.25f;

        [Header("Level select")]
        [Tooltip("Pressing the switch opens the level map (M) on every screen instead of opening the portal straight away.")]
        [SerializeField] private bool _openLevelMap = true;

        [Header("Destination")]
        [SerializeField] private string _destinationSceneName = "Level01";

        private readonly NetworkVariable<bool> _portalActivated = new(
            false,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Server);

        /// <summary>Build index picked on the level map; -1 uses <see cref="_destinationSceneName"/>.</summary>
        private readonly NetworkVariable<int> _chosenBuildIndex = new(
            -1,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Server);

        private PlayerInputReader _localInputReader;
        private Transform _localPlayerTransform;
        private bool _sceneLoadRequested;
        // Server: players standing in the entry zone on the last check. Only a player who steps in from outside
        // loads the level, so someone already standing there when the portal opens is not warped at once.
        private readonly System.Collections.Generic.HashSet<ulong> _insideEntry = new();
        private bool _seedEntry = true;

        /// <summary>The Lobby portal in the loaded scene (spawned), or null.</summary>
        public static LobbyPortalGate Active { get; private set; }

        /// <summary>Build index the portal leads to, or -1 when it is closed.</summary>
        public int OpenDestination => _portalActivated.Value ? DestinationBuildIndex() : -1;

        private void Awake()
        {
            if (_interactionPoint == null)
                _interactionPoint = transform;

            if (_interactionPrompt == null && _interactionPoint.parent != null)
            {
                Transform prompt = _interactionPoint.parent.Find("Interaction Prompt");
                if (prompt != null)
                    _interactionPrompt = prompt.gameObject;
            }

            if (_portalEntryZone == null)
                _portalEntryZone = GetComponentInChildren<Collider>(true);
        }

        public override void OnNetworkSpawn()
        {
            base.OnNetworkSpawn();
            Active = this;
            _portalActivated.OnValueChanged += OnPortalActivatedChanged;
            ApplyPortalState(_portalActivated.Value);
            SetInteractionPromptVisible(false);
            StartCoroutine(BindLocalPlayerInput());
        }

        private void Update()
        {
            // With the level map the switch stays usable after the portal opens, so the team can change the level.
            bool canInteract = IsSpawned && (_openLevelMap || !_portalActivated.Value) && !LevelMap.IsOpen &&
                               _localPlayerTransform != null && _interactionPoint != null;
            bool isNearby = canInteract &&
                            (_localPlayerTransform.position - _interactionPoint.position).sqrMagnitude <=
                            _interactionDistance * _interactionDistance;
            SetInteractionPromptVisible(isNearby);
        }

        public override void OnNetworkDespawn()
        {
            if (Active == this) Active = null;
            _portalActivated.OnValueChanged -= OnPortalActivatedChanged;
            SetInteractionPromptVisible(false);
            UnbindLocalPlayerInput();
            base.OnNetworkDespawn();
        }

        private void FixedUpdate()
        {
            if (!IsServer || !_portalActivated.Value || _sceneLoadRequested)
                return;

            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.IsListening || _portalEntryZone == null)
                return;

            Bounds entryBounds = _portalEntryZone.bounds;
            bool seeding = _seedEntry;
            _seedEntry = false;
            foreach (NetworkClient client in manager.ConnectedClientsList)
            {
                NetworkObject playerObject = client.PlayerObject;
                bool inside = playerObject != null && entryBounds.Contains(playerObject.transform.position);
                if (!inside) { _insideEntry.Remove(client.ClientId); continue; }
                if (!_insideEntry.Add(client.ClientId) || seeding)
                    continue;

                _sceneLoadRequested = true;
                StartCoroutine(LoadDestinationAfterEntry(manager));
                return;
            }
        }

        /// <summary>
        /// Server: the level map picked <paramref name="buildIndex"/>. Sets the destination and opens the portal;
        /// the level loads only when a player walks in. Returns false when the scene cannot be loaded.
        /// </summary>
        public bool ServerOpenFor(int buildIndex)
        {
            if (!IsServer || _sceneLoadRequested || buildIndex < 0 || buildIndex >= SceneManager.sceneCountInBuildSettings ||
                !Application.CanStreamedLevelBeLoaded(buildIndex))
                return false;

            NetworkManager manager = NetworkManager.Singleton;
            if (manager == null || !manager.NetworkConfig.EnableSceneManagement || manager.SceneManager == null)
            {
                Debug.LogError("[LobbyPortalGate] NGO scene management must be enabled on NetworkManager.", this);
                return false;
            }

            _chosenBuildIndex.Value = buildIndex;
            if (!_portalActivated.Value)
            {
                _insideEntry.Clear();
                _seedEntry = true;
                _portalActivated.Value = true;
            }
            return true;
        }

        private IEnumerator BindLocalPlayerInput()
        {
            var wait = new WaitForSeconds(0.25f);
            while (IsSpawned && _localInputReader == null)
            {
                NetworkManager manager = NetworkManager.Singleton;
                NetworkObject localPlayer = manager != null && manager.IsListening
                    ? manager.LocalClient?.PlayerObject
                    : null;

                if (localPlayer != null)
                {
                    _localPlayerTransform = localPlayer.transform;
                    _localInputReader = localPlayer.GetComponent<PlayerInputReader>();
                    if (_localInputReader != null)
                    {
                        _localInputReader.OnInteractPerformed += TryRequestActivate;
                        yield break;
                    }
                }

                yield return wait;
            }
        }

        private void UnbindLocalPlayerInput()
        {
            if (_localInputReader != null)
                _localInputReader.OnInteractPerformed -= TryRequestActivate;

            _localInputReader = null;
            _localPlayerTransform = null;
        }

        private void TryRequestActivate()
        {
            if (_localPlayerTransform == null || (_portalActivated.Value && !_openLevelMap) || _interactionPoint == null)
                return;

            if (Vector3.Distance(_localPlayerTransform.position, _interactionPoint.position) > _interactionDistance)
                return;

            RequestActivatePortalRpc();
        }

        [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]
        private void RequestActivatePortalRpc(RpcParams rpcParams = default)
        {
            if (!IsServer || (_portalActivated.Value && !_openLevelMap))
                return;

            NetworkManager manager = NetworkManager.Singleton;
            ulong senderClientId = rpcParams.Receive.SenderClientId;
            if (manager == null ||
                !manager.ConnectedClients.TryGetValue(senderClientId, out NetworkClient sender) ||
                sender.PlayerObject == null)
                return;

            if (_interactionPoint == null ||
                Vector3.Distance(sender.PlayerObject.transform.position, _interactionPoint.position) > _interactionDistance)
                return;

            // The level map lets the host pick any level, so it does not need this gate's own destination scene.
            if (_openLevelMap)
            {
                OpenLevelMapRpc();
                return;
            }

            if (!TryGetDestinationScenePath(out _))
            {
                Debug.LogError($"[LobbyPortalGate] Destination scene '{_destinationSceneName}' is missing or not included in Build Settings.", this);
                return;
            }

            if (!manager.NetworkConfig.EnableSceneManagement || manager.SceneManager == null)
            {
                Debug.LogError("[LobbyPortalGate] NGO scene management must be enabled on NetworkManager.", this);
                return;
            }

            _insideEntry.Clear();
            _seedEntry = true;
            _portalActivated.Value = true;
        }

        /// <summary>Everyone: show the level map; a pick there opens the portal to that level (M opens it again).</summary>
        [Rpc(SendTo.Everyone)]
        private void OpenLevelMapRpc() => LevelMap.SetOpen(true);

        private IEnumerator LoadDestinationAfterEntry(NetworkManager manager)
        {
            if (_entryLoadDelay > 0f)
                yield return new WaitForSecondsRealtime(_entryLoadDelay);

            if (manager == null || !manager.IsListening || !manager.IsServer || manager.SceneManager == null)
            {
                _sceneLoadRequested = false;
                yield break;
            }

            int buildIndex = DestinationBuildIndex();
            string scenePath = buildIndex >= 0 ? SceneUtility.GetScenePathByBuildIndex(buildIndex) : null;
            if (string.IsNullOrEmpty(scenePath))
            {
                Debug.LogError($"[LobbyPortalGate] Destination scene '{_destinationSceneName}' is no longer available in Build Settings.", this);
                _sceneLoadRequested = false;
                yield break;
            }

            SceneEventProgressStatus status = manager.SceneManager.LoadScene(scenePath, LoadSceneMode.Single);
            if (status != SceneEventProgressStatus.Started)
            {
                Debug.LogError($"[LobbyPortalGate] NGO failed to start scene load for '{scenePath}': {status}.", this);
                _sceneLoadRequested = false;
            }
        }

        /// <summary>The level map's pick, else the serialized destination scene; -1 when neither is in the build.</summary>
        private int DestinationBuildIndex()
        {
            int chosen = _chosenBuildIndex.Value;
            if (chosen >= 0 && chosen < SceneManager.sceneCountInBuildSettings)
                return chosen;
            return TryGetDestinationScenePath(out string path) ? SceneUtility.GetBuildIndexByScenePath(path) : -1;
        }

        private void OnPortalActivatedChanged(bool previousValue, bool newValue)
        {
            ApplyPortalState(newValue);
            if (newValue)
                SetInteractionPromptVisible(false);
        }

        private void SetInteractionPromptVisible(bool visible)
        {
            if (_interactionPrompt != null && _interactionPrompt.activeSelf != visible)
                _interactionPrompt.SetActive(visible);
        }

        private void ApplyPortalState(bool active)
        {
            if (_portalVisualRoot != null)
                _portalVisualRoot.SetActive(active);
        }

        private bool TryGetDestinationScenePath(out string destinationPath)
        {
            destinationPath = null;
            if (string.IsNullOrWhiteSpace(_destinationSceneName))
                return false;

            for (int index = 0; index < SceneManager.sceneCountInBuildSettings; index++)
            {
                string scenePath = SceneUtility.GetScenePathByBuildIndex(index);
                string sceneName = System.IO.Path.GetFileNameWithoutExtension(scenePath);
                if (string.Equals(sceneName, _destinationSceneName, System.StringComparison.Ordinal) &&
                    Application.CanStreamedLevelBeLoaded(index))
                {
                    destinationPath = scenePath;
                    return true;
                }
            }

            return false;
        }

        private void OnValidate()
        {
            _interactionDistance = Mathf.Max(0.5f, _interactionDistance);
            _entryLoadDelay = Mathf.Max(0f, _entryLoadDelay);
        }
    }
}

using CoopGame.CarrySystem;
using CoopGame.Player;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoopGame.Network
{
    /// <summary>Server-owned wallet, three inventory slots and one carry card per stage.</summary>
    [DisallowMultipleComponent]
    public sealed class PlayerExpeditionState : NetworkBehaviour
    {
        public readonly NetworkVariable<int> Coins = new(0);
        /// <summary>This level's numbers for the results screen (host-written by LevelResults).</summary>
        public readonly NetworkVariable<RunStats> Stats = new();
        /// <summary>Worn hat (0 = none) and its colour (Cosmetics); written by the owner.</summary>
        public readonly NetworkVariable<byte> Hat = new(0, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
        public readonly NetworkVariable<byte> HatColor = new(0, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
        public readonly NetworkVariable<byte> Card = new(0);
        /// <summary>Owner's stamina 0..100 for the team list (owner-simulated stamina, shown to everyone).</summary>
        public readonly NetworkVariable<byte> StaminaPercent = new(100, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
        /// <summary>Room difficulty (GameRoom), copied by the server into every player so every machine can read it.</summary>
        public readonly NetworkVariable<byte> RoomDifficulty = new(0);
        /// <summary>Saved player level (PlayerProgress), written by the owner; shown on the scoreboard.</summary>
        public readonly NetworkVariable<byte> PlayerLevel = new(1, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
        /// <summary>Saved skill levels (SkillCatalog, Lobby skill shop), written by the owner from its save so the host
        /// can apply crate damage and throw limits. Packed 4 bits each: StaminaRegen | ImpactGuard &lt;&lt; 4 | LongThrow &lt;&lt; 8.</summary>
        public readonly NetworkVariable<ushort> Skills = new(0, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
        /// <summary>Saved item box unlocks (ItemCatalog.Unlock* bits), written by the owner from its save so the host
        /// can roll box items from this player's pool.</summary>
        public readonly NetworkVariable<byte> BoxUnlocks = new(0, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
        /// <summary>The three card ids the server offered this player (CardCatalog packing). Only the owner (and the
        /// server) can read it; SelectCardRpc accepts nothing else.</summary>
        public readonly NetworkVariable<uint> Offer = new(0, NetworkVariableReadPermission.Owner, NetworkVariableWritePermission.Server);
        public readonly NetworkVariable<byte> Slot1 = new(0);
        public readonly NetworkVariable<byte> Slot2 = new(0);
        public readonly NetworkVariable<byte> Slot3 = new(0);
        /// <summary>Display name for HUD player lists (owner-written: the Steam name, or "Player N").
        /// Presentation only; no gameplay reads it.</summary>
        public readonly NetworkVariable<Unity.Collections.FixedString64Bytes> DisplayName =
            new(default, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Owner);
        public const string NicknameKey = "Player.Nickname.v1";
        public const int NicknameMaxChars = 16;
        /// <summary>Nickname typed in the customize screen (empty = use the Steam name / "Player N").</summary>
        public static string SavedNickname => CleanNickname(PlayerPrefs.GetString(NicknameKey, ""));

        /// <summary>Trimmed, single-line, no rich-text tags, at most NicknameMaxChars and 64 UTF-8 bytes.</summary>
        public static string CleanNickname(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var sb = new System.Text.StringBuilder(value.Length);
            foreach (char ch in value)
                if (!char.IsControl(ch) && ch != '<' && ch != '>') sb.Append(ch);
            string name = sb.ToString().Trim();
            if (name.Length > NicknameMaxChars) name = name.Substring(0, NicknameMaxChars).Trim();
            while (name.Length > 0 && System.Text.Encoding.UTF8.GetByteCount(name) > FixedString64Bytes.UTF8MaxLengthInBytes)
                name = name.Substring(0, name.Length - 1);
            return name;
        }

        /// <summary>Saves the nickname locally and, when in a session, shows it to everyone right away.</summary>
        public static void SaveNickname(string value)
        {
            string name = CleanNickname(value);
            PlayerPrefs.SetString(NicknameKey, name);
            PlayerPrefs.Save();
            for (int i = 0; i < All.Count; i++)
                if (All[i] != null && All[i].IsSpawned && All[i].IsOwner) All[i].PublishName();
        }

        /// <summary>The name this machine's own player shows (nickname, else Steam name / "Player N").</summary>
        public static string LocalDisplayName
        {
            get
            {
                for (int i = 0; i < All.Count; i++)
                    if (All[i] != null && All[i].IsSpawned && All[i].IsOwner) return All[i].DisplayName.Value.ToString();
                return SavedNickname;
            }
        }

        private void PublishName()
        {
            string name = SavedNickname;
            if (name.Length == 0)
            {
                var lobby = SteamLobbyManager.Instance;
                name = lobby != null && !lobby.IsLocalSession && lobby.IsSteamMultiplayerAvailable
                    ? lobby.SteamPlayerName : $"Player {OwnerClientId + 1}";
                name = CleanNickname(name);
            }
            DisplayName.Value = new FixedString64Bytes(name);
        }

        private int _stageStartCoins;
        /// <summary>Server: coins gained (or spent, negative) since this stage started.</summary>
        public int StageCoinsDelta => Coins.Value - _stageStartCoins;
        private byte _start1, _start2, _start3;
        private string _stageScene;
        private bool _rewarded;
        private PlayerStamina _stamina;
        private PlayerCarry _carry;
        private RagdollCharacter _ragdoll;

        /// <summary>The cargo this player carries, from whichever player is active (full ragdoll or the old one).</summary>
        private CarryableObject CarriedCargo => _ragdoll != null && _ragdoll.FullRagdoll ? _ragdoll.CarriedCargo
            : _carry != null && _carry.IsCarrying ? _carry.CurrentCarryable : null;
        private bool _restoreStamina;
        private float _noDrainSeconds;
        private float _nextRequestAt;
        private System.Random _drawRng;
        private uint _stageOffer;
        [Tooltip("CLOSE SUPPORT: a holder within this distance (m) of a carrying player slows that player's stamina drain.")]
        [SerializeField, Min(0f)] private float _closeSupportRadius = CardCatalog.CloseSupportRadius;

        private static readonly System.Collections.Generic.List<PlayerExpeditionState> All = new();
        /// <summary>Every spawned player's state on this machine (read-only).</summary>
        public static System.Collections.Generic.IReadOnlyList<PlayerExpeditionState> Everyone => All;

        /// <summary>Effect magnitude of this player's card for <paramref name="effect"/>, or 1 (neutral) without it.</summary>
        public float CardMagnitude(CardEffect effect)
        {
            CardDef def = CardCatalog.Get(Card.Value);
            return def.Effect == effect ? def.Magnitude : 1f;
        }
        public bool HasCard(CardEffect effect) => CardCatalog.Get(Card.Value).Effect == effect;

        /// <summary>True when another player holding CLOSE SUPPORT is within the radius of this player.</summary>
        public bool IsCloseSupportNear()
        {
            for (int i = 0; i < All.Count; i++)
            {
                var other = All[i];
                if (other == null || other == this || !other.IsSpawned || !other.HasCard(CardEffect.CloseSupport)) continue;
                if ((other.transform.position - transform.position).sqrMagnitude <= _closeSupportRadius * _closeSupportRadius) return true;
            }
            return false;
        }
        public static string ItemName(byte id) => id == 0 ? "Empty" : ItemCatalog.Name(id);

        /// <summary>This player's level of a skill, 0..SkillCatalog.MaxLevel (every machine; the host may know a
        /// just-bought level before the owner's update arrives).</summary>
        public int SkillLevel(SkillId skill)
        {
            int shift = (int)skill * 4;
            int level = (Skills.Value >> shift) & 0xF;
            if (_boughtSkill != null && (int)skill < _boughtSkill.Length) level = Mathf.Max(level, _boughtSkill[(int)skill]);
            return Mathf.Clamp(level, 0, SkillCatalog.MaxLevel);
        }

        private int[] _boughtSkill;

        private void PublishSkills()
        {
            int packed = 0;
            for (int i = 0; i < SkillCatalog.Count; i++) packed |= SaveSystem.SkillLevel((SkillId)i) << (i * 4);
            if (Skills.Value != packed) Skills.Value = (ushort)packed;
            byte unlocks = (byte)(SaveSystem.Current.unlockedBoxItems & ((1 << ItemCatalog.UnlockCount) - 1));
            if (BoxUnlocks.Value != unlocks) BoxUnlocks.Value = unlocks;
        }

        /// <summary>This player's item box unlock bits (every machine; the host may know a just-bought unlock first).</summary>
        public int BoxUnlockMask => BoxUnlocks.Value | _boughtUnlocks;
        public bool HasBoxUnlock(int bit) => ItemCatalog.HasUnlock(BoxUnlockMask, bit);
        private int _boughtUnlocks;

        /// <summary>กันลมกันลื่น: true while the item works on this machine's own player (owner-simulated push and grip).</summary>
        public bool WindGuardActive => Time.time < _windGuardUntil;
        public float WindGuardSecondsLeft => Mathf.Max(0f, _windGuardUntil - Time.time);
        private float _windGuardUntil = -1f;
        public static int ItemPrice(byte id) => id == 1 ? 40 : id == 2 ? 60 : int.MaxValue;
        public byte GetSlot(int index) => index == 0 ? Slot1.Value : index == 1 ? Slot2.Value : Slot3.Value;
        private NetworkVariable<byte> Slot(int index) => index == 0 ? Slot1 : index == 1 ? Slot2 : Slot3;

        public override void OnNetworkSpawn()
        {
            _stamina = GetComponent<PlayerStamina>();
            _carry = GetComponent<PlayerCarry>();
            _ragdoll = GetComponent<RagdollCharacter>();
            SceneManager.sceneLoaded += OnSceneLoaded;
            if (!All.Contains(this)) All.Add(this);
            if (IsOwner) PublishName(); // nickname, else Steam name / "Player N" (UTF-8 byte-safe: Thai is 3 bytes/char)
            if (IsOwner)
            {
                // Local save: the wallet lives on the host, so send the saved coins once; save every later change.
                PlayerLevel.Value = (byte)PlayerProgress.Level;
                PublishSkills();
                RestoreCoinsRpc(SaveSystem.Current.coins);
                Coins.OnValueChanged += OnCoinsChanged;
            }
            if (IsServer)
            {
                DeliveryPoint.OnDeliverySuccessGlobal += AwardDelivery;
                BeginStage(SceneManager.GetActiveScene().name);
                GameRoom.ServerInitPlayer(this);
            }
        }

        private bool _coinsRestored;
        private float _nextRoomRequestAt, _nextLevelRequestAt;

        private void OnCoinsChanged(int previous, int current)
        {
            if (_coinsRestored) SaveSystem.SetCoins(current);
        }

        /// <summary>Owner to host, once on spawn: the coins saved on the owner's machine.</summary>
        [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Owner)]
        private void RestoreCoinsRpc(int saved)
        {
            if (_coinsRestored) return;
            _coinsRestored = true;
            saved = Mathf.Clamp(saved, 0, 1000000);
            int delta = saved - Coins.Value;
            Coins.Value = saved;
            _stageStartCoins += delta; // a retry of this stage restores to the restored wallet
            CoinsRestoredRpc();
        }

        [Rpc(SendTo.Owner)]
        private void CoinsRestoredRpc()
        {
            _coinsRestored = true;
            SaveSystem.SetCoins(Coins.Value);
        }

        /// <summary>Host to everyone: a line in the event feed (GameRoom.ServerFeed).</summary>
        [Rpc(SendTo.Everyone)]
        public void FeedRpc(FixedString128Bytes line, Color color) => EventFeed.Post(line.ToString(), color);

        /// <summary>Host to everyone: a one-shot effect (GameRoom.ServerEffect).</summary>
        [Rpc(SendTo.Everyone)]
        public void EffectRpc(byte kind, Vector3 at) => GameRoom.PlayEffect(kind, at);

        /// <summary>Host to everyone: a player was blamed for crate damage (BlamePopup banner + head mark).</summary>
        [Rpc(SendTo.Everyone)]
        public void BlameRpc(ulong client, int damage) => BlamePopup.Show(client, damage);

        /// <summary>Any player to host: choose the room difficulty (no vote: the pick stands).</summary>
        [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Owner)]
        public void ChooseDifficultyRpc(byte difficulty)
        {
            if (Time.unscaledTime < _nextRoomRequestAt) return;
            _nextRoomRequestAt = Time.unscaledTime + .3f;
            GameRoom.ServerSetDifficulty(difficulty, LevelResults.NameOf(this));
        }

        /// <summary>Any player to host: start this level for everyone (Lobby level map; whoever picks decides).</summary>
        [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Owner)]
        public void ChooseLevelRpc(int buildIndex)
        {
            if (Time.unscaledTime < _nextLevelRequestAt) return;
            _nextLevelRequestAt = Time.unscaledTime + 1f;
            LevelMap.ServerStartLevel(buildIndex, LevelResults.NameOf(this));
        }

        /// <summary>Owner to host: buy gear with coins (GearShop).</summary>
        [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Owner)]
        public void BuyGearRpc(byte index)
        {
            if (index >= GearShop.Items.Length || Time.unscaledTime < _nextRequestAt) return;
            _nextRequestAt = Time.unscaledTime + .2f;
            int price = GearShop.Items[index].Price;
            if (Coins.Value < price) return;
            Coins.Value -= price;
            GearBoughtRpc(index);
        }

        [Rpc(SendTo.Owner)]
        private void GearBoughtRpc(byte index) => GearShop.OnBought(index);

        /// <summary>Owner to host: buy the next level of a skill (Lobby skill shop, SkillCatalog prices).</summary>
        [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Owner)]
        public void BuySkillRpc(byte skill)
        {
            if (skill >= SkillCatalog.Count || Time.unscaledTime < _nextRequestAt) return;
            _nextRequestAt = Time.unscaledTime + .2f;
            var id = (SkillId)skill;
            int level = SkillLevel(id);
            int price = SkillCatalog.PriceOfNext(id, level);
            if (price < 0 || Coins.Value < price) return;
            Coins.Value -= price;
            _boughtSkill ??= new int[SkillCatalog.Count];
            _boughtSkill[skill] = level + 1; // a fast second click pays for the level after, not the same one again
            SkillBoughtRpc(skill, (byte)(level + 1));
        }

        [Rpc(SendTo.Owner)]
        private void SkillBoughtRpc(byte skill, byte level)
        {
            var id = (SkillId)skill;
            if (level > SaveSystem.SkillLevel(id)) SaveSystem.SetSkillLevel(id, level);
            PublishSkills();
        }

        /// <summary>Owner to host: buy an item box unlock (Lobby shop, ItemCatalog.UnlockPrice).</summary>
        [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Owner)]
        public void BuyBoxUnlockRpc(byte bit)
        {
            if (bit >= ItemCatalog.UnlockCount || Time.unscaledTime < _nextRequestAt || HasBoxUnlock(bit)) return;
            _nextRequestAt = Time.unscaledTime + .2f;
            int price = ItemCatalog.UnlockPrice(bit);
            if (price < 0 || Coins.Value < price) return;
            Coins.Value -= price;
            _boughtUnlocks |= 1 << bit; // a fast second click cannot pay twice
            BoxUnlockBoughtRpc(bit);
        }

        [Rpc(SendTo.Owner)]
        private void BoxUnlockBoughtRpc(byte bit)
        {
            SaveSystem.MarkBoxUnlock(bit);
            PublishSkills();
        }

        public override void OnNetworkDespawn()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            Coins.OnValueChanged -= OnCoinsChanged;
            All.Remove(this);
            DeliveryPoint.OnDeliverySuccessGlobal -= AwardDelivery;
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (IsServer && mode == LoadSceneMode.Single) BeginStage(scene.name);
        }

        private void BeginStage(string sceneName)
        {
            if (_stageScene == sceneName)
            {
                // A retry restores the stage-entry wallet and inventory; rewards cannot be farmed.
                Coins.Value = _stageStartCoins;
                Slot1.Value = _start1; Slot2.Value = _start2; Slot3.Value = _start3;
                Offer.Value = _stageOffer; // retry of the same stage keeps the same three cards
            }
            else
            {
                _stageScene = sceneName;
                _stageStartCoins = Coins.Value;
                _start1 = Slot1.Value; _start2 = Slot2.Value; _start3 = Slot3.Value;
                RerollOffer(); // only a new stage draws new cards
                _stageOffer = Offer.Value;
            }
            Card.Value = 0;
            _rewarded = false;
        }

        /// <summary>Server only: draws a fresh set of three distinct cards for this player. Called for a new stage only (a retry reuses the stored offer).</summary>
        public void RerollOffer()
        {
            if (!IsServer) return;
            _drawRng ??= new System.Random(unchecked(System.Environment.TickCount * 31 + (int)OwnerClientId * 7919));
            Offer.Value = CardCatalog.Draw(_drawRng);
        }

        private void AwardDelivery(DeliveryPoint.DeliveryResult result)
        {
            if (!IsServer || _rewarded || !result.IsSuccess) return;
            _rewarded = true;
            // Difficulty pays more (GameRoom: easy x1 .. extreme x2).
            Coins.Value = Mathf.Min(1000000, Coins.Value + Mathf.RoundToInt(result.CoinsEarned * GameRoom.RewardMultiplier));
        }

        [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Owner)]
        public void SelectCardRpc(byte id)
        {
            if (Card.Value != 0 || !CardCatalog.IsOffered(Offer.Value, id) || _rewarded || MissionFailUI.IsVisible) return;
            Card.Value = id;
        }

        /// <summary>The post-delivery item shop was removed (George, Skill &amp; Item spec): items now come from item
        /// boxes in the level. Kept as a no-op so old callers (dev probe) still build.</summary>
        [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Owner)]
        public void BuyItemRpc(byte id) { }

        /// <summary>Host: puts an item in this player's first empty hotbar slot. False when all three are full.</summary>
        public bool ServerGiveItem(byte id)
        {
            if (!IsServer || id == 0) return false;
            for (int i = 0; i < 3; i++)
            {
                if (GetSlot(i) != 0) continue;
                Slot(i).Value = id;
                return true;
            }
            return false;
        }

        public bool HasFreeSlot => Slot1.Value == 0 || Slot2.Value == 0 || Slot3.Value == 0;

        [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Owner)]
        public void UseItemRpc(int index)
        {
            if (index < 0 || index > 2 || Time.unscaledTime < _nextRequestAt || MissionFailUI.IsVisible) return;
            byte item = GetSlot(index);
            if (item == 0) return;
            ItemDef def = ItemCatalog.Get(item);
            switch (def.Effect)
            {
                case ItemEffect.Padding:
                    // Padding targets only the owner's currently carried cargo, checked by the host.
                    if (!(CarriedCargo is FragileCargo padded) ||
                        padded.IsDestroyed || padded.IsSecured || !padded.HasCarrier(OwnerClientId) ||
                        padded.HasPadding || (padded.transform.position - transform.position).sqrMagnitude > 16f) { ItemRefusedRpc(3); return; }
                    padded.AddPadding();
                    break;
                case ItemEffect.RestoreStamina:
                    RestoreStaminaRpc(def.Magnitude);
                    break;
                case ItemEffect.SpringJump:
                    if (_ragdoll == null || !_ragdoll.FullRagdoll) return;
                    SpringJumpRpc(def.Magnitude);
                    GameRoom.ServerFeed(LevelResults.NameOf(this) + " ใช้ " + def.Name, new Color(.6f, 1f, .7f));
                    break;
                case ItemEffect.PushBlast:
                    // Knocks down every other player within the radius; a carrier drops the crate and its next hit
                    // is blamed on the user. Kept when nobody is near.
                    int pushed = _ragdoll != null ? _ragdoll.ServerPushBlast(def.Magnitude) : 0;
                    if (pushed <= 0) { ItemRefusedRpc(4); return; }
                    GameRoom.ServerEffect(GameRoom.EffectBlast, _ragdoll.HipsPosition);
                    GameRoom.ServerFeed($"{LevelResults.NameOf(this)} ใช้ {def.Name} ล้ม {pushed} คน!", new Color(1f, .6f, .3f));
                    break;
                case ItemEffect.WindGuard:
                    WindGuardRpc(def.Magnitude);
                    GameRoom.ServerFeed(LevelResults.NameOf(this) + " ใช้ " + def.Name, new Color(.6f, .9f, 1f));
                    break;
                case ItemEffect.QuickRepair:
                    // The crate this player holds, else the nearest crate within reach; not used up when none is near
                    // or the crate is already full.
                    FragileCargo target = ServerRepairTarget();
                    if (target == null) { ItemRefusedRpc(1); return; }
                    int healed = target.HealServer(Mathf.RoundToInt(def.Magnitude));
                    if (healed <= 0) { ItemRefusedRpc(2); return; }
                    GameRoom.ServerFeed($"{LevelResults.NameOf(this)} ซ่อมลัง +{healed} HP", new Color(.55f, 1f, .6f));
                    GameRoom.ServerEffect(GameRoom.EffectRepair, target.transform.position);
                    break;
                default: return;
            }
            Slot(index).Value = 0;
            _nextRequestAt = Time.unscaledTime + .3f;
        }

        private FragileCargo ServerRepairTarget()
        {
            if (CarriedCargo is FragileCargo held && !held.IsDestroyed && !held.IsSecured) return held;
            FragileCargo best = null;
            float bestSq = ItemCatalog.RepairReach * ItemCatalog.RepairReach;
            foreach (var cargo in FindObjectsByType<FragileCargo>())
            {
                if (cargo == null || cargo.IsDestroyed || cargo.IsSecured) continue;
                float sq = (cargo.transform.position - transform.position).sqrMagnitude;
                if (sq > bestSq) continue;
                bestSq = sq;
                best = cargo;
            }
            return best;
        }

        [Rpc(SendTo.Owner)]
        private void RestoreStaminaRpc(float noDrainSeconds)
        {
            _restoreStamina = true;
            _noDrainSeconds = Mathf.Clamp(noDrainSeconds, 0f, 10f);
        }

        [Rpc(SendTo.Owner)]
        private void SpringJumpRpc(float multiplier) => _ragdoll?.ArmSpringJump(multiplier);

        [Rpc(SendTo.Owner)]
        private void WindGuardRpc(float seconds) => _windGuardUntil = Time.time + Mathf.Clamp(seconds, 0f, 30f);

        /// <summary>Host to owner: the item was not used (1 no crate near, 2 crate full, 3 no crate held, 4 nobody
        /// near); a short line in the feed.</summary>
        [Rpc(SendTo.Owner)]
        private void ItemRefusedRpc(byte why) =>
            EventFeed.Post(why == 1 ? "ซ่อมลัง: ต้องถือลังหรือยืนใกล้ลัง" : why == 2 ? "ซ่อมลัง: ลังเต็มแล้ว" : why == 3 ? "โล่กันลังแตก: ต้องถือลังก่อน" : "ระเบิดผลัก: ไม่มีเพื่อนใกล้ๆ", new Color(1f, .8f, .5f));

        /// <summary>Owner to host: this player fell off the map or was knocked down (LevelResults).</summary>
        [Rpc(SendTo.Server)]
        public void ReportEventRpc(byte kind, RpcParams rpc = default)
        {
            if (rpc.Receive.SenderClientId != OwnerClientId) return;
            LevelResults.ServerReport(this, kind);
            if (kind == LevelResults.EventFall) GameRoom.ServerFeed(LevelResults.NameOf(this) + " ตกแมพ!", new Color(.6f, .8f, 1f));
            else if (kind == LevelResults.EventKnockdown) GameRoom.ServerFeed(LevelResults.NameOf(this) + " ล้มกลิ้ง", new Color(1f, .85f, .5f));
        }

        /// <summary>Owner to host: buy a hat with coins (Cosmetics shop).</summary>
        [Rpc(SendTo.Server)]
        public void BuyHatRpc(byte hat, RpcParams rpc = default)
        {
            if (rpc.Receive.SenderClientId != OwnerClientId || hat == 0 || hat >= Cosmetics.HatPrices.Length) return;
            int price = Cosmetics.HatPrices[hat];
            if (Coins.Value < price) return;
            Coins.Value -= price;
            HatBoughtRpc(hat);
        }

        [Rpc(SendTo.Owner)]
        private void HatBoughtRpc(byte hat) => Cosmetics.MarkOwned(hat);

        /// <summary>Owner to everyone: a ping pin (PlayerPings).</summary>
        [Rpc(SendTo.Everyone)]
        public void PingRpc(byte kind, Vector3 point) => PlayerPings.Show(kind, point, LevelResults.NameOf(this));

        /// <summary>Dev cheat request (DevCheatMenu); ignored outside Editor/Development builds.</summary>
        [Rpc(SendTo.Server)]
        public void DevCheatRpc(DevCheat cheat, int value)
        {
            if (DevCheats.Allowed) DevCheats.ExecuteOnServer(cheat, value, this);
        }

        /// <summary>Host to everyone: cheat state after a request, plus who did what.</summary>
        [Rpc(SendTo.Everyone)]
        public void DevStateRpc(byte flags, int weightPreset, float extraMass, int simCarriers, FixedString128Bytes line)
        {
            if (DevCheats.Allowed) DevCheats.ApplyState(flags, weightPreset, extraMass, simCarriers, line.ToString());
        }

        private void FixedUpdate()
        {
            if (!IsOwner) return;
            if (_stamina != null)
            {
                byte pct = (byte)Mathf.RoundToInt(_stamina.NormalizedStamina * 100f);
                if (Mathf.Abs(pct - StaminaPercent.Value) >= 2 || (pct == 100 && StaminaPercent.Value != 100) || (pct == 0 && StaminaPercent.Value != 0))
                    StaminaPercent.Value = pct;
            }
            if (_restoreStamina)
            {
                _restoreStamina = false;
                _stamina?.ResetStamina();
                if (_stamina != null && _noDrainSeconds > 0f) _stamina.NoDrainUntil = Time.time + _noDrainSeconds;
                _noDrainSeconds = 0f;
            }
            if (_stamina != null)
            {
                // Card effects on stamina (owner-simulated, like the stamina itself); PlayerStamina clamps the drain to 0.1..1.
                float drain = CardMagnitude(CardEffect.StrongArms) * CardMagnitude(CardEffect.Endurance);
                if (CarriedCargo != null && IsCloseSupportNear()) drain *= CardCatalog.CloseSupportDrain;
                // Worn gear (GearShop) adds small bonuses on top of the card.
                GearShop.Bonuses(out float gearDrain, out float gearAction, out float gearRegen);
                _stamina.CarryDrainMultiplier = drain * gearDrain;
                // ฟื้นแรงไว skill on top of card and gear; all three together at most x2.2.
                float skillRegen = SkillCatalog.RegenMultiplier(SkillLevel(SkillId.StaminaRegen));
                _stamina.RestRegenMultiplier = Mathf.Min(SkillCatalog.RegenTotalCap, CardMagnitude(CardEffect.QuickRecovery) * gearRegen * skillRegen);
                _stamina.ActionCostMultiplier = CardMagnitude(CardEffect.LightStep) * gearAction;
            }
        }
    }
}


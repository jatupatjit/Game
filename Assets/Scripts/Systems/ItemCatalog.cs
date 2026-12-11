using UnityEngine;

namespace CoopGame.Network
{
    public enum ItemEffect : byte { None, RestoreStamina, Padding, WindGuard, QuickRepair, SpringJump, PushBlast }

    /// <summary>One-use item for the three hotbar slots (keys 1-3, <see cref="PlayerExpeditionState"/> Slot1..3).</summary>
    public readonly struct ItemDef
    {
        public readonly byte Id;
        public readonly string Name, Detail;
        public readonly ItemEffect Effect;
        /// <summary>Seconds (WindGuard; no-drain time for RestoreStamina), HP (QuickRepair), damage multiplier
        /// (Padding), jump multiplier (SpringJump) or radius in m (PushBlast).</summary>
        public readonly float Magnitude;
        public ItemDef(byte id, string name, string detail, ItemEffect effect, float magnitude = 0f)
        { Id = id; Name = name; Detail = detail; Effect = effect; Magnitude = magnitude; }
    }

    /// <summary>A Lobby unlock for the in-level item box (bit in SaveSystem.Data.unlockedBoxItems).</summary>
    public readonly struct BoxUnlockDef
    {
        public readonly string Name, Detail;
        public readonly int Price;
        /// <summary>False while its item has no in-level effect yet: the shop must not sell it.</summary>
        public readonly bool Available;
        public BoxUnlockDef(string name, string detail, int price, bool available)
        { Name = name; Detail = detail; Price = price; Available = available; }
    }

    /// <summary>
    /// Every hotbar item and the Lobby box unlocks (Game Designer spec "ปลดล็อกของในกล่องสุ่ม").
    /// Without unlocks the box gives the weak base items (50/50). Unlock bit 0/1 swaps a base item for its strong
    /// version; bits 2-5 add new items to the pool with their weight.
    /// </summary>
    public static class ItemCatalog
    {
        // Item ids (1-2 were the old post-delivery shop items; same effects, now box items).
        public const byte FullStamina = 1, CrateShield = 2, WindGuard = 3, QuickRepair = 4, WindGuardPlus = 5, QuickRepairPlus = 6,
            SpringJump = 7, PushBlast = 8;

        // Unlock bits (SaveSystem.Data.unlockedBoxItems).
        public const int UnlockWindGuardPlus = 0, UnlockQuickRepairPlus = 1, UnlockFullStamina = 2, UnlockCrateShield = 3,
            UnlockSpringJump = 4, UnlockPushBlast = 5, UnlockCount = 6;

        /// <summary>A crate this close (m) to the user counts as "nearby" for ซ่อมลัง.</summary>
        public const float RepairReach = 4f;

        private static readonly ItemDef[] Items =
        {
            new(0, "ว่าง", "", ItemEffect.None),
            new(FullStamina, "ยาแรงเต็ม", "ฟื้นแรงเต็ม และแรงไม่ลด 3 วิ", ItemEffect.RestoreStamina, 3f),
            new(CrateShield, "โล่กันลังแตก", "ใช้ตอนถือลัง: กระแทกครั้งถัดไปเบาลง 60% และลังไม่แตก", ItemEffect.Padding, .4f),
            new(WindGuard, "กันลมกันลื่น", "3 วิ ลมไม่ผลัก และไม่ลื่นบนน้ำแข็ง/ฝน", ItemEffect.WindGuard, 3f),
            new(QuickRepair, "เทปแปะลัง", "+8 HP ให้ลังที่ถือหรืออยู่ใกล้", ItemEffect.QuickRepair, 8f),
            new(WindGuardPlus, "กันลมกันลื่น+", "7 วิ ลมไม่ผลัก และไม่ลื่นบนน้ำแข็ง/ฝน", ItemEffect.WindGuard, 7f),
            new(QuickRepairPlus, "ซ่อมลังด่วน+", "+20 HP ให้ลังที่ถือหรืออยู่ใกล้", ItemEffect.QuickRepair, 20f),
            new(SpringJump, "สปริงกระโดด", "กระโดดครั้งถัดไปสูงและไกลขึ้น 1.6 เท่า ถือลังอยู่ก็ใช้ได้", ItemEffect.SpringJump, 1.6f),
            new(PushBlast, "ระเบิดผลักเพื่อน", "ผลักเพื่อนรอบตัว 3.5 ม. ให้ล้ม ลังหลุดมือนับเป็นความผิดคนใช้", ItemEffect.PushBlast, 3.5f),
        };

        private static readonly BoxUnlockDef[] Unlocks =
        {
            new("กันลมกันลื่น+", "กันลมกันลื่นในกล่องนานขึ้น 3 → 7 วิ", 180, true),
            new("ซ่อมลังด่วน+", "เทปแปะลัง +8 HP กลายเป็นซ่อมลังด่วน+ +20 HP", 220, true),
            new("ยาแรงเต็ม", "เพิ่มยาแรงเต็มลงกล่อง: ฟื้นแรงเต็มและไม่ลด 3 วิ", 200, true),
            new("โล่กันลังแตก", "เพิ่มโล่กันลังแตกลงกล่อง: กระแทกครั้งถัดไปเบาลง 60%", 260, true),
            new("สปริงกระโดด", "เพิ่มสปริงกระโดดลงกล่อง: กระโดดครั้งถัดไปสูงและไกล 1.6 เท่า", 280, true),
            new("ระเบิดผลักเพื่อน", "เพิ่มระเบิดผลักเพื่อนลงกล่อง: ผลักเพื่อนรอบตัว 3.5 ม.", 300, true),
        };

        /// <summary>Box weights: base items 20 each; new items by unlock bit (Game Designer table).</summary>
        private const int BaseWeight = 20;
        private static readonly (int bit, byte item, int weight)[] NewItems =
        {
            (UnlockFullStamina, FullStamina, 25),
            (UnlockCrateShield, CrateShield, 20),
            (UnlockSpringJump, SpringJump, 20),
            (UnlockPushBlast, PushBlast, 15),
        };

        public static ItemDef Get(byte id) => id < Items.Length ? Items[id] : Items[0];
        public static string Name(byte id) => Get(id).Name;
        public static string Detail(byte id) => Get(id).Detail;

        public static BoxUnlockDef Unlock(int bit) => bit >= 0 && bit < UnlockCount ? Unlocks[bit] : default;
        /// <summary>Coins for an unlock, or -1 when it cannot be bought (unknown bit or not built yet).</summary>
        public static int UnlockPrice(int bit) => bit >= 0 && bit < UnlockCount && Unlocks[bit].Available ? Unlocks[bit].Price : -1;
        public static bool HasUnlock(int mask, int bit) => (mask & (1 << bit)) != 0;

        /// <summary>Host: the item a box gives this player, from the box unlocks of that player.</summary>
        public static byte RollFor(PlayerExpeditionState player, System.Random rng)
        {
            int mask = player != null ? player.BoxUnlockMask : 0;
            byte wind = HasUnlock(mask, UnlockWindGuardPlus) ? WindGuardPlus : WindGuard;
            byte repair = HasUnlock(mask, UnlockQuickRepairPlus) ? QuickRepairPlus : QuickRepair;
            int total = BaseWeight * 2;
            foreach (var entry in NewItems) if (HasUnlock(mask, entry.bit)) total += entry.weight;
            int roll = rng != null ? rng.Next(total) : Random.Range(0, total);
            if (roll < BaseWeight) return wind;
            roll -= BaseWeight;
            if (roll < BaseWeight) return repair;
            roll -= BaseWeight;
            foreach (var entry in NewItems)
            {
                if (!HasUnlock(mask, entry.bit)) continue;
                if (roll < entry.weight) return entry.item;
                roll -= entry.weight;
            }
            return wind;
        }
    }
}

using UnityEngine;

namespace CoopGame.Network
{
    public enum SkillId : byte { StaminaRegen, ImpactGuard, LongThrow }

    /// <summary>
    /// Permanent skills bought with coins in the Lobby skill shop (George 2026-12, 10 levels, Game Designer's table).
    /// The level is saved on the player's own machine (<see cref="SaveSystem"/>) and shown to everyone through
    /// <see cref="PlayerExpeditionState.SkillLevel"/>; the host takes the coins (<see cref="PlayerExpeditionState.BuySkillRpc"/>).
    /// <list type="bullet">
    /// <item>ฟื้นแรงไว: stamina regen x(1 + 0.06 per level); with gear and the QUICK RECOVERY card at most x2.2.</item>
    /// <item>กันกระแทก: crate damage x(1 - 0.04 per level) while this player carries it or just threw it (average over
    /// several carriers); all damage cuts together at most 50%, and a hit still costs at least 1 HP.</item>
    /// <item>โยนไกล: throw speed x(1 + 0.04 per level), stacks with LONG THROW, never above 25 m/s; the safe (green)
    /// throw angle goes up 1 degree per level (35 to 45 degrees).</item>
    /// </list>
    /// </summary>
    public static class SkillCatalog
    {
        public const int MaxLevel = 10;
        public const int Count = 3;

        public const float RegenPerLevel = .06f;
        /// <summary>Regen multiplier cap for skill x gear x card together.</summary>
        public const float RegenTotalCap = 2.2f;
        public const float GuardPerLevel = .04f;
        /// <summary>Damage multiplier floor for all cuts together (50% at most).</summary>
        public const float GuardTotalFloor = .5f;
        /// <summary>A thrower keeps its guard on the crate this long after letting go (the flight and the landing).</summary>
        public const float GuardAfterThrowSeconds = 3f;
        public const float ThrowSpeedPerLevel = .04f;
        public const float SafeAnglePerLevel = 1f;

        private static readonly int[] RegenPrices = { 50, 80, 120, 160, 210, 270, 340, 420, 510, 600 };
        private static readonly int[] GuardPrices = { 60, 95, 140, 190, 250, 320, 400, 490, 590, 700 };
        private static readonly int[] ThrowPrices = { 60, 95, 140, 190, 250, 320, 400, 490, 590, 700 };

        public static string Name(SkillId skill) => skill switch
        {
            SkillId.StaminaRegen => "ฟื้นแรงไว",
            SkillId.ImpactGuard => "กันกระแทก",
            SkillId.LongThrow => "โยนไกล",
            _ => ""
        };

        /// <summary>Effect at this level in one short Thai line (shop rows).</summary>
        public static string Describe(SkillId skill, int level)
        {
            level = Mathf.Clamp(level, 0, MaxLevel);
            return skill switch
            {
                SkillId.StaminaRegen => $"สตามิน่าฟื้นเร็วขึ้น {Mathf.RoundToInt(level * RegenPerLevel * 100f)}%",
                SkillId.ImpactGuard => $"ลังที่ถือหรือเพิ่งโยนเสียหายน้อยลง {Mathf.RoundToInt(level * GuardPerLevel * 100f)}%",
                SkillId.LongThrow => $"โยนแรงขึ้น {Mathf.RoundToInt(level * ThrowSpeedPerLevel * 100f)}% • มุมโยนปลอดภัยถึง {35 + level * SafeAnglePerLevel:0}°",
                _ => ""
            };
        }

        /// <summary>Coins for the next level, or -1 at max level.</summary>
        public static int PriceOfNext(SkillId skill, int currentLevel)
        {
            if (currentLevel < 0 || currentLevel >= MaxLevel) return -1;
            int[] prices = skill switch
            {
                SkillId.StaminaRegen => RegenPrices,
                SkillId.ImpactGuard => GuardPrices,
                SkillId.LongThrow => ThrowPrices,
                _ => null
            };
            return prices != null ? prices[currentLevel] : -1;
        }

        public static float RegenMultiplier(int level) => 1f + Mathf.Clamp(level, 0, MaxLevel) * RegenPerLevel;
        public static float DamageMultiplier(int level) => 1f - Mathf.Clamp(level, 0, MaxLevel) * GuardPerLevel;
        public static float ThrowSpeedMultiplier(int level) => 1f + Mathf.Clamp(level, 0, MaxLevel) * ThrowSpeedPerLevel;
        public static float SafeAngleBonus(int level) => Mathf.Clamp(level, 0, MaxLevel) * SafeAnglePerLevel;

        /// <summary>
        /// Host: crate damage after the ImpactGuard skill of whoever is responsible: the players carrying it, else the
        /// one who let go of it within <see cref="GuardAfterThrowSeconds"/> (a throw). Several carriers: their average.
        /// <paramref name="otherMultiplier"/> (an item such as โล่กันลังแตก) multiplies after the 50% skill floor. Never below 1 HP.
        /// </summary>
        public static int GuardDamage(int damage, CoopGame.CarrySystem.CarryableObject cargo, ulong lastReleaser,
            float lastReleaseTime, float otherMultiplier = 1f)
        {
            if (damage <= 0) return damage;
            float sum = 0f;
            int count = 0;
            var everyone = PlayerExpeditionState.Everyone;
            for (int i = 0; i < everyone.Count; i++)
            {
                var player = everyone[i];
                if (player == null || !player.IsSpawned || cargo == null || !cargo.HasCarrier(player.OwnerClientId)) continue;
                sum += DamageMultiplier(player.SkillLevel(SkillId.ImpactGuard));
                count++;
            }
            if (count == 0 && Time.time - lastReleaseTime <= GuardAfterThrowSeconds)
                for (int i = 0; i < everyone.Count; i++)
                {
                    var player = everyone[i];
                    if (player == null || !player.IsSpawned || player.OwnerClientId != lastReleaser) continue;
                    sum += DamageMultiplier(player.SkillLevel(SkillId.ImpactGuard));
                    count++;
                    break;
                }
            float skill = count > 0 ? sum / count : 1f;
            // The skill cut is capped at 50%; an item (โล่กันลังแตก) multiplies on top of that.
            float total = Mathf.Max(GuardTotalFloor, skill) * Mathf.Clamp01(otherMultiplier);
            return Mathf.Max(1, Mathf.RoundToInt(damage * total));
        }
    }
}

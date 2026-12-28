using System.Text.Json;
using System.Text.Json.Serialization;
using MHServerEmu.Core.Helpers;

namespace MHServerEmu.Games.MythicRifts
{
    public sealed class MythicRiftRewardTuning
    {
        public const string RelativeConfigPath = "Game/MythicRift/CosmicRiftRewards.json";

        public static readonly JsonSerializerOptions JsonOptions = new()
        {
            AllowTrailingCommas = true,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            WriteIndented = true
        };

        public string ProfileName { get; set; } = "default";
        public bool Enabled { get; set; } = true;
        public bool UseCuratedMilestoneRewards { get; set; }
        public bool GrantBossLootOnSuccess { get; set; } = true;
        public bool GrantBossLootOnFailure { get; set; } = false;
        public bool GrantBossLootInThirtyWaveMode { get; set; } = true;
        public bool SuppressNativeRiftBossLoot { get; set; } = true;
        public float TimedSuccessBonusRarityPct { get; set; } = 0.10f;
        public float TimedSuccessBonusSpecialPct { get; set; } = 0.15f;
        public float CheckpointSuccessBonusRarityPct { get; set; } = 0.05f;
        public float CheckpointSuccessBonusSpecialPct { get; set; } = 0.10f;
        public float FailureBonusRarityPct { get; set; } = 0f;
        public float FailureBonusSpecialPct { get; set; } = 0f;
        public float EndlessCycleBonusRarityPctPerCycle { get; set; } = 0f;
        public float EndlessCycleBonusRarityPctCap { get; set; } = 0f;
        public float EndlessCycleBonusSpecialPctPerCycle { get; set; } = 0f;
        public float EndlessCycleBonusSpecialPctCap { get; set; } = 0f;
        public string DefaultDelivery { get; set; } = "ground";
        public int CompletionCrafterUniqueRecipeCost { get; set; } = 100;
        public Dictionary<string, string> LootTableAliases { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public List<MythicRiftPrimaryLootTableTuning> PrimaryLootTableOverrides { get; set; } = new();
        public List<MythicRiftExtraLootTableTuning> ExtraLootTables { get; set; } = new();
        public List<MythicRiftRewardRecipeTuning> RewardRecipes { get; set; } = new();
        public List<MythicRiftRandomItemPoolTuning> RandomItemPools { get; set; } = new();
        public List<MythicRiftGuaranteedItemTuning> GuaranteedItems { get; set; } = new();
        public List<MythicRiftRewardShopOfferTuning> RewardShopOffers { get; set; } = new();

        [JsonIgnore] private Dictionary<string, IReadOnlyList<MythicRiftRewardShopOfferTuning>> RewardShopOffersByVendor { get; } = new(StringComparer.OrdinalIgnoreCase);
        [JsonIgnore] private Dictionary<string, MythicRiftRewardShopOfferTuning> RewardShopOffersByKey { get; } = new(StringComparer.OrdinalIgnoreCase);
        [JsonIgnore] private Dictionary<string, MythicRiftRandomItemPoolTuning> RandomItemPoolsById { get; } = new(StringComparer.OrdinalIgnoreCase);

        public static string ConfigPath => Path.Combine(FileHelper.DataDirectory, RelativeConfigPath);

        private static readonly Lazy<MythicRiftRewardTuning> CachedTuning = new(() =>
        {
            MythicRiftRewardTuning tuning = FileHelper.DeserializeJson<MythicRiftRewardTuning>(ConfigPath, JsonOptions)
                ?? CreateDefault();
            tuning.Normalize();
            return tuning.Enabled ? tuning : CreateDefault();
        });

        public static MythicRiftRewardTuning Load() => CachedTuning.Value;

        public static MythicRiftRewardTuning CreateDefault()
        {
            MythicRiftRewardTuning tuning = new();
            tuning.Normalize();
            return tuning;
        }

        public void Normalize()
        {
            if (string.IsNullOrWhiteSpace(ProfileName))
                ProfileName = "default";

            TimedSuccessBonusRarityPct = Math.Max(TimedSuccessBonusRarityPct, 0f);
            TimedSuccessBonusSpecialPct = Math.Max(TimedSuccessBonusSpecialPct, 0f);
            CheckpointSuccessBonusRarityPct = Math.Max(CheckpointSuccessBonusRarityPct, 0f);
            CheckpointSuccessBonusSpecialPct = Math.Max(CheckpointSuccessBonusSpecialPct, 0f);
            FailureBonusRarityPct = Math.Max(FailureBonusRarityPct, 0f);
            FailureBonusSpecialPct = Math.Max(FailureBonusSpecialPct, 0f);
            EndlessCycleBonusRarityPctPerCycle = Math.Max(EndlessCycleBonusRarityPctPerCycle, 0f);
            EndlessCycleBonusRarityPctCap = Math.Max(EndlessCycleBonusRarityPctCap, 0f);
            EndlessCycleBonusSpecialPctPerCycle = Math.Max(EndlessCycleBonusSpecialPctPerCycle, 0f);
            EndlessCycleBonusSpecialPctCap = Math.Max(EndlessCycleBonusSpecialPctCap, 0f);
            DefaultDelivery = NormalizeDelivery(DefaultDelivery);
            CompletionCrafterUniqueRecipeCost = Math.Max(CompletionCrafterUniqueRecipeCost, 0);
            LootTableAliases = LootTableAliases == null
                ? new(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(LootTableAliases, StringComparer.OrdinalIgnoreCase);
            PrimaryLootTableOverrides ??= new();
            ExtraLootTables ??= new();
            RewardRecipes ??= new();
            RandomItemPools ??= new();
            GuaranteedItems ??= new();
            RewardShopOffers ??= new();

            foreach (MythicRiftPrimaryLootTableTuning entry in PrimaryLootTableOverrides)
                entry?.Normalize(DefaultDelivery);

            foreach (MythicRiftExtraLootTableTuning entry in ExtraLootTables)
                entry?.Normalize(DefaultDelivery);

            foreach (MythicRiftRewardRecipeTuning recipe in RewardRecipes)
                recipe?.Normalize(DefaultDelivery);

            foreach (MythicRiftRandomItemPoolTuning itemPool in RandomItemPools)
                itemPool?.Normalize(DefaultDelivery);

            foreach (MythicRiftGuaranteedItemTuning item in GuaranteedItems)
                item?.Normalize(DefaultDelivery);

            foreach (MythicRiftRewardShopOfferTuning offer in RewardShopOffers)
                offer?.Normalize(DefaultDelivery);

            BuildIndexes();
        }

        private void BuildIndexes()
        {
            RewardShopOffersByVendor.Clear();
            RewardShopOffersByKey.Clear();
            RandomItemPoolsById.Clear();

            foreach (MythicRiftRandomItemPoolTuning itemPool in RandomItemPools)
            {
                if (itemPool == null || string.IsNullOrWhiteSpace(itemPool.Id))
                    continue;

                RandomItemPoolsById.TryAdd(itemPool.Id, itemPool);
            }

            foreach (IGrouping<string, MythicRiftRewardShopOfferTuning> vendorOffers in RewardShopOffers
                         .Where(offer => offer?.Enabled == true && string.IsNullOrWhiteSpace(offer.Vendor) == false)
                         .GroupBy(offer => offer.Vendor, StringComparer.OrdinalIgnoreCase))
            {
                MythicRiftRewardShopOfferTuning[] offers = vendorOffers.ToArray();
                RewardShopOffersByVendor[vendorOffers.Key] = offers;
                foreach (MythicRiftRewardShopOfferTuning offer in offers)
                    RewardShopOffersByKey.TryAdd(GetRewardShopOfferKey(vendorOffers.Key, offer.Id), offer);
            }
        }

        public IReadOnlyList<MythicRiftRewardShopOfferTuning> GetRewardShopOffers(string vendor)
        {
            return string.IsNullOrWhiteSpace(vendor) == false && RewardShopOffersByVendor.TryGetValue(vendor, out IReadOnlyList<MythicRiftRewardShopOfferTuning> offers)
                ? offers
                : Array.Empty<MythicRiftRewardShopOfferTuning>();
        }

        public MythicRiftRewardShopOfferTuning GetRewardShopOffer(string vendor, string offerId)
        {
            if (string.IsNullOrWhiteSpace(vendor) || string.IsNullOrWhiteSpace(offerId))
                return null;

            RewardShopOffersByKey.TryGetValue(GetRewardShopOfferKey(vendor, offerId), out MythicRiftRewardShopOfferTuning offer);
            return offer;
        }

        public MythicRiftRandomItemPoolTuning GetRandomItemPool(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return null;

            RandomItemPoolsById.TryGetValue(id, out MythicRiftRandomItemPoolTuning itemPool);
            return itemPool;
        }

        private static string GetRewardShopOfferKey(string vendor, string offerId) => $"{vendor}\n{offerId}";

        public string ResolveLootTableReference(string lootTableReference)
        {
            if (string.IsNullOrWhiteSpace(lootTableReference))
                return string.Empty;

            string normalizedReference = lootTableReference.Trim();
            return LootTableAliases.TryGetValue(normalizedReference, out string prototypePath) &&
                   string.IsNullOrWhiteSpace(prototypePath) == false
                ? prototypePath.Trim()
                : normalizedReference;
        }

        public static string NormalizeDelivery(string delivery)
        {
            if (string.Equals(delivery, "ground", StringComparison.OrdinalIgnoreCase))
                return "ground";

            if (string.Equals(delivery, "chest", StringComparison.OrdinalIgnoreCase))
                return "chest";

            return "inventory";
        }

        public static bool IsGroundDelivery(string delivery)
        {
            return string.Equals(NormalizeDelivery(delivery), "ground", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsChestDelivery(string delivery)
        {
            return string.Equals(NormalizeDelivery(delivery), "chest", StringComparison.OrdinalIgnoreCase);
        }

        public static bool MatchesBossSourceIds(MythicRiftRunState runState, IReadOnlyCollection<string> bossSourceIds)
        {
            if (bossSourceIds == null || bossSourceIds.Count == 0)
                return true;

            if (runState?.Config == null)
                return false;

            IEnumerable<MythicRiftContentEntry> bossWaveContent = runState.Config.BossWaveContent.Count > 0
                ? runState.Config.BossWaveContent
                : new[] { runState.Config.BossContent };

            return bossWaveContent
                .Where(content => content != null)
                .Any(content => bossSourceIds.Any(id => string.Equals(id, content.Id, StringComparison.OrdinalIgnoreCase)));
        }

        public static bool MatchesModes(MythicRiftRunState runState, IReadOnlyCollection<string> modes)
        {
            if (modes == null || modes.Count == 0)
                return true;

            if (runState?.Config == null)
                return false;

            return modes.Any(mode => MatchesMode(runState.Config.Mode, mode));
        }

        public static int GetRewardRiftLevel(MythicRiftRunState runState)
        {
            if (runState?.Config == null)
                return 1;

            if (runState.Config.UseBossGauntletMode)
                return Math.Max(runState.BossGauntletCompletedWaves, 1);

            return Math.Max(runState.Config.RiftLevel, 1);
        }

        public static int GetRewardWaveNumber(MythicRiftRunState runState)
        {
            if (runState?.Config == null)
                return 1;

            if (runState.Config.UseBossGauntletMode)
                return Math.Max(runState.BossGauntletCompletedWaves, 1);

            return Math.Max(runState.Config.WaveNumber, 1);
        }

        private static bool MatchesMode(MythicRiftMode currentMode, string configuredMode)
        {
            if (string.IsNullOrWhiteSpace(configuredMode))
                return false;

            string normalizedMode = configuredMode.Trim().Replace("-", string.Empty).Replace("_", string.Empty);
            return currentMode switch
            {
                MythicRiftMode.Endless => string.Equals(normalizedMode, "endless", StringComparison.OrdinalIgnoreCase) ||
                                          string.Equals(normalizedMode, "thirtywave", StringComparison.OrdinalIgnoreCase) ||
                                          string.Equals(normalizedMode, "30wave", StringComparison.OrdinalIgnoreCase) ||
                                          string.Equals(normalizedMode, "riftgauntlet", StringComparison.OrdinalIgnoreCase) ||
                                          string.Equals(normalizedMode, "gauntlet", StringComparison.OrdinalIgnoreCase),
                MythicRiftMode.BossGauntlet => string.Equals(normalizedMode, "bossgauntlet", StringComparison.OrdinalIgnoreCase) ||
                                                string.Equals(normalizedMode, "bossrush", StringComparison.OrdinalIgnoreCase),
                _ => string.Equals(normalizedMode, "standard", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(normalizedMode, "mythic", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(normalizedMode, "cosmic", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(normalizedMode, "classic", StringComparison.OrdinalIgnoreCase)
            };
        }
    }

    public abstract class MythicRiftLootTableTuningBase
    {
        public string Id { get; set; }
        public bool Enabled { get; set; } = true;
        public string LootTablePrototype { get; set; }
        public int MinRiftLevel { get; set; } = 1;
        public int MaxRiftLevel { get; set; } = 0;
        public bool CheckpointOnly { get; set; } = false;
        public bool ClassicOnly { get; set; } = false;
        public int MinWave { get; set; } = 1;
        public int MaxWave { get; set; }
        public List<string> Modes { get; set; } = new();
        public List<string> ContentIds { get; set; } = new();
        public List<string> BossSourceIds { get; set; } = new();
        public string Delivery { get; set; }
        public string ClaimPeriod { get; set; }
        public string ClaimScope { get; set; }

        public virtual void Normalize(string defaultDelivery)
        {
            if (string.IsNullOrWhiteSpace(Id))
                Id = string.IsNullOrWhiteSpace(LootTablePrototype) ? "unnamed-loot-table" : LootTablePrototype;

            MinRiftLevel = Math.Max(MinRiftLevel, 1);
            MaxRiftLevel = Math.Max(MaxRiftLevel, 0);
            MinWave = Math.Max(MinWave, 1);
            MaxWave = Math.Max(MaxWave, 0);
            Modes ??= new();
            ContentIds ??= new();
            BossSourceIds ??= new();
            Delivery = string.IsNullOrWhiteSpace(Delivery)
                ? MythicRiftRewardTuning.NormalizeDelivery(defaultDelivery)
                : MythicRiftRewardTuning.NormalizeDelivery(Delivery);
            ClaimPeriod = NormalizeClaimPeriod(ClaimPeriod);
            ClaimScope = NormalizeClaimScope(ClaimScope);
        }

        internal static string NormalizeClaimPeriod(string value)
        {
            return value?.Trim().ToLowerInvariant() switch
            {
                "daily" => "daily",
                "weekly" => "weekly",
                _ => string.Empty
            };
        }

        internal static string NormalizeClaimScope(string value)
        {
            return string.Equals(value?.Trim(), "account", StringComparison.OrdinalIgnoreCase)
                ? "account"
                : "hero";
        }

        public bool AppliesTo(MythicRiftRunState runState, bool checkpointSuccess)
        {
            if (Enabled == false || runState?.Config == null)
                return false;

            if (CheckpointOnly && checkpointSuccess == false)
                return false;

            if (ClassicOnly && runState.Config.Content.BossOnlyCheckpointEligible)
                return false;

            if (MythicRiftRewardTuning.MatchesModes(runState, Modes) == false)
                return false;

            int riftLevel = MythicRiftRewardTuning.GetRewardRiftLevel(runState);
            if (riftLevel < MinRiftLevel)
                return false;

            if (MaxRiftLevel > 0 && riftLevel > MaxRiftLevel)
                return false;

            int wave = MythicRiftRewardTuning.GetRewardWaveNumber(runState);
            if (wave < MinWave || (MaxWave > 0 && wave > MaxWave))
                return false;

            if (ContentIds.Count > 0 && ContentIds.Any(id => string.Equals(id, runState.Config.Content.Id, StringComparison.OrdinalIgnoreCase)) == false)
                return false;

            if (MythicRiftRewardTuning.MatchesBossSourceIds(runState, BossSourceIds) == false)
                return false;

            return true;
        }
    }

    public sealed class MythicRiftPrimaryLootTableTuning : MythicRiftLootTableTuningBase
    {
    }

    public sealed class MythicRiftExtraLootTableTuning : MythicRiftLootTableTuningBase
    {
        public float ChancePercent { get; set; } = 100f;
        public int Rolls { get; set; } = 1;
        public bool RollChanceOnce { get; set; }
        public int ItemLevel { get; set; }
        public bool SuccessOnly { get; set; } = true;
        public List<int> Waves { get; set; } = new();
        public int RiftLevelInterval { get; set; }

        /// <summary>
        /// A fixed reward: the table's rarity and level are used as is, the item can be for another hero, and the vaporizer does not apply.
        /// </summary>
        public bool Guaranteed { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public bool HasLevelInId => Id?.Contains(LevelPlaceholder, StringComparison.Ordinal) == true;

        private const string LevelPlaceholder = "{level}";

        /// <summary>
        /// "{level}" in the id stands for the rift level, which gives every level its own claim.
        /// </summary>
        public string GetClaimId(int riftLevel)
        {
            return Id?.Replace(LevelPlaceholder, riftLevel.ToString(), StringComparison.Ordinal);
        }

        public override void Normalize(string defaultDelivery)
        {
            base.Normalize(defaultDelivery);
            Waves = Waves == null
                ? new()
                : Waves.Where(wave => wave > 0).Distinct().OrderBy(wave => wave).ToList();
            RiftLevelInterval = Math.Max(RiftLevelInterval, 0);
            ChancePercent = Math.Clamp(ChancePercent, 0f, 100f);
            Rolls = Math.Max(Rolls, 1);
            ItemLevel = Math.Max(ItemLevel, 0);
        }

        public bool AppliesTo(MythicRiftRunState runState, bool timedSuccess, bool checkpointSuccess)
        {
            if (SuccessOnly && timedSuccess == false)
                return false;

            if (base.AppliesTo(runState, checkpointSuccess) == false)
                return false;

            if (RiftLevelInterval > 0 && (MythicRiftRewardTuning.GetRewardRiftLevel(runState) - MinRiftLevel) % RiftLevelInterval != 0)
                return false;

            return Waves.Count == 0 || Waves.Contains(MythicRiftRewardTuning.GetRewardWaveNumber(runState));
        }
    }

    public sealed class MythicRiftRewardRecipeTuning
    {
        public string Id { get; set; }
        public bool Enabled { get; set; } = true;
        public int MinRiftLevel { get; set; } = 1;
        public int MaxRiftLevel { get; set; } = 0;
        public bool SuccessOnly { get; set; } = true;
        public bool CheckpointOnly { get; set; }
        public bool ClassicOnly { get; set; }
        public int MinWave { get; set; } = 1;
        public int MaxWave { get; set; }
        public List<string> Modes { get; set; } = new();
        public List<string> ContentIds { get; set; } = new();
        public List<string> BossSourceIds { get; set; } = new();
        public List<MythicRiftRewardRecipeTableTuning> Tables { get; set; } = new();

        public void Normalize(string defaultDelivery)
        {
            if (string.IsNullOrWhiteSpace(Id))
                Id = "unnamed-reward-recipe";

            MinRiftLevel = Math.Max(MinRiftLevel, 1);
            MaxRiftLevel = Math.Max(MaxRiftLevel, 0);
            MinWave = Math.Max(MinWave, 1);
            MaxWave = Math.Max(MaxWave, 0);
            Modes ??= new();
            ContentIds ??= new();
            BossSourceIds ??= new();
            Tables ??= new();

            foreach (MythicRiftRewardRecipeTableTuning table in Tables)
                table?.Normalize(defaultDelivery);
        }

        public bool AppliesTo(MythicRiftRunState runState, bool timedSuccess, bool checkpointSuccess)
        {
            if (Enabled == false || runState?.Config == null)
                return false;

            if (SuccessOnly && timedSuccess == false)
                return false;

            if (CheckpointOnly && checkpointSuccess == false)
                return false;

            if (ClassicOnly && runState.Config.Content.BossOnlyCheckpointEligible)
                return false;

            if (MythicRiftRewardTuning.MatchesModes(runState, Modes) == false)
                return false;

            int riftLevel = MythicRiftRewardTuning.GetRewardRiftLevel(runState);
            if (riftLevel < MinRiftLevel || (MaxRiftLevel > 0 && riftLevel > MaxRiftLevel))
                return false;

            int wave = MythicRiftRewardTuning.GetRewardWaveNumber(runState);
            if (wave < MinWave || (MaxWave > 0 && wave > MaxWave))
                return false;

            if (ContentIds.Count > 0 &&
                ContentIds.Any(id => string.Equals(id, runState.Config.Content.Id, StringComparison.OrdinalIgnoreCase)) == false)
            {
                return false;
            }

            if (MythicRiftRewardTuning.MatchesBossSourceIds(runState, BossSourceIds) == false)
            {
                return false;
            }

            return true;
        }
    }

    public sealed class MythicRiftRewardRecipeTableTuning
    {
        public string Id { get; set; }
        public string LootTable { get; set; }
        public float ChancePercent { get; set; } = 100f;
        public int Rolls { get; set; } = 1;
        public int ItemLevel { get; set; }
        public string Delivery { get; set; }

        public void Normalize(string defaultDelivery)
        {
            if (string.IsNullOrWhiteSpace(Id))
                Id = string.IsNullOrWhiteSpace(LootTable) ? "unnamed-recipe-table" : LootTable;

            ChancePercent = Math.Clamp(ChancePercent, 0f, 100f);
            Rolls = Math.Max(Rolls, 1);
            ItemLevel = Math.Max(ItemLevel, 0);
            Delivery = string.IsNullOrWhiteSpace(Delivery)
                ? MythicRiftRewardTuning.NormalizeDelivery(defaultDelivery)
                : MythicRiftRewardTuning.NormalizeDelivery(Delivery);
        }
    }

    public sealed class MythicRiftGuaranteedItemTuning
    {
        public string Id { get; set; }
        public bool Enabled { get; set; } = true;
        public ulong ItemPrototypeRuntimeId { get; set; }
        public string ItemPrototypeName { get; set; }
        public string ItemRarityPrototype { get; set; }
        public int Quantity { get; set; } = 1;
        public bool CombineStacks { get; set; }
        public bool QuantityMatchesRewardWave { get; set; }
        public bool CumulativeWaveQuantity { get; set; }
        public int QuantityCap { get; set; }
        public int ItemLevel { get; set; }
        public int MinRiftLevel { get; set; } = 1;
        public int MaxRiftLevel { get; set; }
        public int RiftLevelInterval { get; set; }
        public int MinWave { get; set; } = 1;
        public int MaxWave { get; set; }
        public List<int> Waves { get; set; } = new();
        public bool SuccessOnly { get; set; } = true;
        public bool CheckpointOnly { get; set; }
        public bool ClassicOnly { get; set; }
        public List<string> Modes { get; set; } = new();
        public List<string> ContentIds { get; set; } = new();
        public List<string> BossSourceIds { get; set; } = new();
        public string Delivery { get; set; }
        public string ClaimPeriod { get; set; }
        public string ClaimScope { get; set; }
        public bool ClaimPerRiftLevel { get; set; }

        public void Normalize(string defaultDelivery)
        {
            if (string.IsNullOrWhiteSpace(Id))
                Id = ItemPrototypeRuntimeId == 0
                    ? string.IsNullOrWhiteSpace(ItemPrototypeName) ? "unnamed-guaranteed-item" : ItemPrototypeName
                    : ItemPrototypeRuntimeId.ToString();

            ItemPrototypeName = ItemPrototypeName?.Trim() ?? string.Empty;
            ItemRarityPrototype = ItemRarityPrototype?.Trim() ?? string.Empty;
            Quantity = Math.Max(Quantity, 1);
            QuantityCap = Math.Max(QuantityCap, 0);
            ItemLevel = Math.Max(ItemLevel, 0);
            MinRiftLevel = Math.Max(MinRiftLevel, 1);
            MaxRiftLevel = Math.Max(MaxRiftLevel, 0);
            RiftLevelInterval = Math.Max(RiftLevelInterval, 0);
            MinWave = Math.Max(MinWave, 1);
            MaxWave = Math.Max(MaxWave, 0);
            Waves = Waves == null
                ? new()
                : Waves.Where(wave => wave > 0).Distinct().OrderBy(wave => wave).ToList();
            Modes ??= new();
            ContentIds ??= new();
            BossSourceIds ??= new();
            Delivery = string.IsNullOrWhiteSpace(Delivery)
                ? MythicRiftRewardTuning.NormalizeDelivery(defaultDelivery)
                : MythicRiftRewardTuning.NormalizeDelivery(Delivery);
            ClaimPeriod = MythicRiftLootTableTuningBase.NormalizeClaimPeriod(ClaimPeriod);
            ClaimScope = MythicRiftLootTableTuningBase.NormalizeClaimScope(ClaimScope);
        }

        public bool AppliesTo(MythicRiftRunState runState, bool timedSuccess, bool checkpointSuccess)
        {
            if (Enabled == false || (ItemPrototypeRuntimeId == 0 && string.IsNullOrWhiteSpace(ItemPrototypeName)) || runState?.Config == null)
                return false;

            if (SuccessOnly && timedSuccess == false)
                return false;

            if (CheckpointOnly && checkpointSuccess == false)
                return false;

            if (ClassicOnly && runState.Config.Content.BossOnlyCheckpointEligible)
                return false;

            if (MythicRiftRewardTuning.MatchesModes(runState, Modes) == false)
                return false;

            int riftLevel = MythicRiftRewardTuning.GetRewardRiftLevel(runState);
            if (riftLevel < MinRiftLevel || (MaxRiftLevel > 0 && riftLevel > MaxRiftLevel))
                return false;

            if (RiftLevelInterval > 0 && (riftLevel - MinRiftLevel) % RiftLevelInterval != 0)
                return false;

            int wave = MythicRiftRewardTuning.GetRewardWaveNumber(runState);
            if (wave < MinWave || (MaxWave > 0 && wave > MaxWave))
                return false;

            if (Waves.Count > 0 && Waves.Contains(wave) == false)
                return false;

            if (ContentIds.Count > 0 &&
                ContentIds.Any(id => string.Equals(id, runState.Config.Content.Id, StringComparison.OrdinalIgnoreCase)) == false)
            {
                return false;
            }

            return MythicRiftRewardTuning.MatchesBossSourceIds(runState, BossSourceIds);
        }
    }

    public sealed class MythicRiftRandomItemPoolTuning
    {
        public string Id { get; set; }
        public bool Enabled { get; set; } = true;
        public string PrototypeDirectoryPrefix { get; set; }
        public List<string> ItemPrototypePaths { get; set; } = new();
        public string ItemRarityPrototype { get; set; }
        public List<string> ItemRarityPrototypes { get; set; } = new();
        public List<float> ItemRarityWeights { get; set; } = new();
        public List<string> AllowedEquipmentSlots { get; set; } = new();
        public bool RollEachAllowedEquipmentSlot { get; set; }
        public bool RequireAffixes { get; set; }
        public float ChancePercent { get; set; } = 100f;
        public int Rolls { get; set; } = 1;
        public int ItemLevel { get; set; } = 1;
        public int MinRiftLevel { get; set; } = 1;
        public int MaxRiftLevel { get; set; }
        public int MinWave { get; set; } = 1;
        public int MaxWave { get; set; }
        public List<int> Waves { get; set; } = new();
        public bool SuccessOnly { get; set; } = true;
        public bool CheckpointOnly { get; set; }
        public bool ClassicOnly { get; set; }
        public List<string> Modes { get; set; } = new();
        public List<string> ContentIds { get; set; } = new();
        public List<string> BossSourceIds { get; set; } = new();
        public string Delivery { get; set; }
        public string ClaimPeriod { get; set; }
        public string ClaimScope { get; set; }
        public bool ClaimPerRiftLevel { get; set; }

        public void Normalize(string defaultDelivery)
        {
            PrototypeDirectoryPrefix = PrototypeDirectoryPrefix?.Trim().Replace('\\', '/') ?? string.Empty;
            if (PrototypeDirectoryPrefix.Length > 0 && PrototypeDirectoryPrefix.EndsWith('/') == false)
                PrototypeDirectoryPrefix += "/";
            ItemRarityPrototype = ItemRarityPrototype?.Trim() ?? string.Empty;
            ItemRarityPrototypes = ItemRarityPrototypes == null
                ? new()
                : ItemRarityPrototypes
                    .Where(name => string.IsNullOrWhiteSpace(name) == false)
                    .Select(name => name.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            ItemRarityWeights = ItemRarityWeights == null
                ? new()
                : ItemRarityWeights.Select(weight => Math.Max(weight, 0f)).ToList();
            AllowedEquipmentSlots = AllowedEquipmentSlots == null
                ? new()
                : AllowedEquipmentSlots
                    .Where(slot => string.IsNullOrWhiteSpace(slot) == false)
                    .Select(slot => slot.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

            ItemPrototypePaths = ItemPrototypePaths == null
                ? new()
                : ItemPrototypePaths
                    .Where(path => string.IsNullOrWhiteSpace(path) == false)
                    .Select(path => path.Trim().Replace('\\', '/'))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

            if (string.IsNullOrWhiteSpace(Id))
                Id = ItemPrototypePaths.Count > 0
                    ? "explicit-random-item-pool"
                    : string.IsNullOrWhiteSpace(PrototypeDirectoryPrefix) ? "unnamed-random-item-pool" : PrototypeDirectoryPrefix;

            ChancePercent = Math.Clamp(ChancePercent, 0f, 100f);
            Rolls = Math.Max(Rolls, 1);
            ItemLevel = Math.Max(ItemLevel, 1);
            MinRiftLevel = Math.Max(MinRiftLevel, 1);
            MaxRiftLevel = Math.Max(MaxRiftLevel, 0);
            MinWave = Math.Max(MinWave, 1);
            MaxWave = Math.Max(MaxWave, 0);
            Waves = Waves == null
                ? new()
                : Waves.Where(wave => wave > 0).Distinct().OrderBy(wave => wave).ToList();
            Modes ??= new();
            ContentIds ??= new();
            BossSourceIds ??= new();
            Delivery = string.IsNullOrWhiteSpace(Delivery)
                ? MythicRiftRewardTuning.NormalizeDelivery(defaultDelivery)
                : MythicRiftRewardTuning.NormalizeDelivery(Delivery);
            ClaimPeriod = MythicRiftLootTableTuningBase.NormalizeClaimPeriod(ClaimPeriod);
            ClaimScope = MythicRiftLootTableTuningBase.NormalizeClaimScope(ClaimScope);
        }

        public bool AppliesTo(MythicRiftRunState runState, bool timedSuccess, bool checkpointSuccess)
        {
            bool hasExplicitItems = ItemPrototypePaths != null && ItemPrototypePaths.Count > 0;
            if (Enabled == false || (hasExplicitItems == false && string.IsNullOrWhiteSpace(PrototypeDirectoryPrefix)) || runState?.Config == null)
                return false;

            if (SuccessOnly && timedSuccess == false)
                return false;

            if (CheckpointOnly && checkpointSuccess == false)
                return false;

            if (ClassicOnly && runState.Config.Content.BossOnlyCheckpointEligible)
                return false;

            if (MythicRiftRewardTuning.MatchesModes(runState, Modes) == false)
                return false;

            int riftLevel = MythicRiftRewardTuning.GetRewardRiftLevel(runState);
            if (riftLevel < MinRiftLevel || (MaxRiftLevel > 0 && riftLevel > MaxRiftLevel))
                return false;

            int wave = MythicRiftRewardTuning.GetRewardWaveNumber(runState);
            if (wave < MinWave || (MaxWave > 0 && wave > MaxWave))
                return false;

            if (Waves.Count > 0 && Waves.Contains(wave) == false)
                return false;

            if (ContentIds.Count > 0 &&
                ContentIds.Any(id => string.Equals(id, runState.Config.Content.Id, StringComparison.OrdinalIgnoreCase)) == false)
            {
                return false;
            }

            return MythicRiftRewardTuning.MatchesBossSourceIds(runState, BossSourceIds);
        }
    }

    public sealed class MythicRiftRewardShopOfferTuning
    {
        public string Vendor { get; set; } = "rift";
        public string Id { get; set; }
        public string DisplayName { get; set; }
        public string Description { get; set; }
        public bool Enabled { get; set; } = true;
        public int SigilCost { get; set; }
        public string VendorItemPrototypePath { get; set; }
        public string RandomItemPoolId { get; set; }
        public string PrototypeDirectoryPrefix { get; set; }
        public List<string> ItemPrototypePaths { get; set; } = new();
        public string ItemRarityPrototype { get; set; }
        public int ItemRolls { get; set; } = 1;
        public int ItemLevel { get; set; } = 1;
        public string Delivery { get; set; }

        public void Normalize(string defaultDelivery)
        {
            Vendor = string.IsNullOrWhiteSpace(Vendor) ? "rift" : Vendor.Trim();
            if (string.IsNullOrWhiteSpace(Id))
                Id = string.IsNullOrWhiteSpace(DisplayName)
                    ? "unnamed-rift-shop-offer"
                    : DisplayName.Trim().ToLowerInvariant().Replace(' ', '-');

            DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? Id : DisplayName.Trim();
            Description = Description?.Trim() ?? string.Empty;
            SigilCost = Math.Max(SigilCost, 0);
            VendorItemPrototypePath = VendorItemPrototypePath?.Trim().Replace('\\', '/') ?? string.Empty;
            RandomItemPoolId = RandomItemPoolId?.Trim() ?? string.Empty;
            PrototypeDirectoryPrefix = PrototypeDirectoryPrefix?.Trim().Replace('\\', '/') ?? string.Empty;
            if (PrototypeDirectoryPrefix.Length > 0 && PrototypeDirectoryPrefix.EndsWith('/') == false)
                PrototypeDirectoryPrefix += "/";

            ItemPrototypePaths = ItemPrototypePaths == null
                ? new()
                : ItemPrototypePaths
                    .Where(path => string.IsNullOrWhiteSpace(path) == false)
                    .Select(path => path.Trim().Replace('\\', '/'))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

            ItemRarityPrototype = ItemRarityPrototype?.Trim().Replace('\\', '/') ?? string.Empty;

            ItemRolls = Math.Max(ItemRolls, 0);
            ItemLevel = Math.Max(ItemLevel, 1);
            Delivery = string.IsNullOrWhiteSpace(Delivery)
                ? MythicRiftRewardTuning.NormalizeDelivery(defaultDelivery)
                : MythicRiftRewardTuning.NormalizeDelivery(Delivery);
        }

        public bool HasAnyReward => ItemRolls > 0 &&
                                    (string.IsNullOrWhiteSpace(RandomItemPoolId) == false ||
                                     string.IsNullOrWhiteSpace(PrototypeDirectoryPrefix) == false ||
                                     ItemPrototypePaths.Count > 0);
    }
}

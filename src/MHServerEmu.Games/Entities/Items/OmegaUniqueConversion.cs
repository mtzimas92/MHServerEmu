using MHServerEmu.Core.Logging;
using MHServerEmu.Core.Serialization;
using MHServerEmu.Core.System.Random;
using MHServerEmu.Games.Common;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.Prototypes;
using MHServerEmu.Games.Properties;

namespace MHServerEmu.Games.Entities.Items
{
    /// <summary>
    /// Turns saved copies of the old Omega uniques (stock uniques with server-side overrides) into the dedicated items from patch.sip.
    /// Runs when an item is loaded from the database. Plain stock copies do not carry the forced affixes and are left alone.
    /// </summary>
    public static class OmegaUniqueConversion
    {
        private const string UniquePath = "Entity/Items/Armor/UniquePrototypes/";
        private const string AffixPath = "Entity/Items/Affixes/ArmorAffixes/";
        private const string RarityUniqueName = "Entity/Items/Rarity/R6Unique.prototype";
        private const int SeedAttempts = 20000;

        private static readonly Logger Logger = LogManager.CreateLogger();

        // KeptBuiltIns: indexes of the stock built-ins that open the new item's PropertiesBuiltIn list, in the same order.
        // ForcedAffixes: affixes the old override added. The new item has them as built-ins, right after the kept ones.
        // DroppedAffixes: affixes the old override always removed.
        // KeptBuiltIns: roll positions of the built-ins the new item keeps. Same as the stock indexes, except for Unique400:
        // the old code removed its other built-ins before rolling, so stock 0, 1, 4, 5 were rolls 0, 1, 2, 3.
        // RollsVary: false when every built-in of the new item has a fixed value.
        // MergedBuiltIn: roll position of the stock built-in that shares one row with the first forced affix in the new item, or -1.
        // ProcBuiltIn: index of the stock proc, which the new item has right after the forced affixes, or -1.
        private sealed record Rule(string OldName, string NewName, int[] KeptBuiltIns, string[] ForcedAffixes, string[] DroppedAffixes,
            bool RollsVary, int MergedBuiltIn = -1, int ProcBuiltIn = -1)
        {
            public PrototypeId OldRef { get; } = GameDatabase.GetPrototypeRefByName($"{UniquePath}{OldName}.prototype");
            public PrototypeId NewRef { get; } = GameDatabase.GetPrototypeRefByName($"{UniquePath}{NewName}.prototype");
        }

        private static readonly PrototypeId RarityUniqueRef = GameDatabase.GetPrototypeRefByName(RarityUniqueName);

        private static readonly Rule[] Rules =
        [
            new("Avatars/AnyHero/Slot2/Unique294", "OmegaUniques/AnyHero/Slot2/OmegaFireGiantAegis", [0, 2, 4],
                ["Loot20/DefenseAll/DefenseAllT1", "Loot20/BonusHealth/BonusHealthT2", "Loot20/Attributes/StrengthT3", "Loot20/Attributes/EnergyT3",
                 "Loot20/BrutalStrike/BrutalStrikeT1", "Loot20/BrutalDamage/BrutalDamageT1"], [], true, ProcBuiltIn: 10),

            new("Avatars/AnyHero/Slot3/Unique400", "OmegaUniques/AnyHero/Slot3/OmegaNansCane", [0, 2, 3],
                ["Loot20/BonusHealth/BonusHealthT1"], [], true, MergedBuiltIn: 1),

            new("Avatars/AnyHero/Slot4/Unique298", "OmegaUniques/AnyHero/Slot4/OmegaFireGiantGreaves", [0],
                ["Loot20/DamageEnergy/DamageEnergyT2", "Loot20/DamageMental/DamageMentalT2", "Loot20/BonusHealth/BonusHealthT2", "Loot20/CritChance/CritChanceT1",
                 "Loot20/CritDamage/CritDamageT2", "Duration/DurationBonus09to15", "Loot20/MovementSpeed/MovementSpeedT1",
                 "../LegendaryAffixes/StatAllAttributesBonus"], [], true, ProcBuiltIn: 9),

            new("Avatars/AnyHero/Slot5/Unique304", "OmegaUniques/AnyHero/Slot5/OmegaFireGiantHorns", [0],
                ["Loot20/DamageRating/DamageRatingT3", "Loot20/BonusHealth/BonusHealthT2", "Loot20/CritChance/CritChanceT2", "Loot20/BrutalStrike/BrutalStrikeT1",
                 "Loot20/Attributes/FightingT3", "Loot20/Attributes/SpeedT3", "Loot20/DamageSummoner/DamageSummonerT1",
                 "../RingAffixes/BloodstoneAffixes/BloodstoneSummonDuration"], [], true, ProcBuiltIn: 9),

            new("Avatars/AnyHero/Slot5/Unique238", "OmegaUniques/AnyHero/Slot5/OmegaMonumentOfEll", [],
                ["Loot20/CritChance/CritChanceT1", "Loot20/CritDamage/CritDamageT1"],
                ["Loot20/DamageRating/DamageRatingT1", "Loot20/BonusHealth/BonusHealthT1", "Duration/DurationBonus09to15",
                 "../RingAffixes/Prefixes/MeleeDamage", "../RingAffixes/Prefixes/AoeDamage"], false),
        ];

        /// <summary>
        /// Returns the prototype to create for a saved item: the new Omega unique for an old Omega copy, or the saved one otherwise.
        /// </summary>
        public static PrototypeId GetConvertedPrototype(PrototypeId itemProtoRef, byte[] archiveData)
        {
            Rule rule = FindRule(itemProtoRef);
            if (rule == null || archiveData == null || archiveData.Length == 0)
                return itemProtoRef;

            SavedItem savedItem = new(itemProtoRef.As<ItemPrototype>());
            using Archive archive = new(ArchiveSerializeType.Database, archiveData);
            if (!Verify.IsTrue(Serializer.Transfer(archive, ref savedItem), $"Failed to read saved item {itemProtoRef.GetName()}"))
                return itemProtoRef;

            return IsOmegaCopy(rule, savedItem.ItemSpec) ? rule.NewRef : itemProtoRef;
        }

        /// <summary>
        /// Rewrites the <see cref="ItemSpec"/> of an old Omega copy for its new prototype. Binding and crafted affixes are kept.
        /// </summary>
        public static bool TryConvert(ItemSpec itemSpec)
        {
            Rule rule = FindRule(itemSpec.ItemProtoRef);
            if (rule == null || IsOmegaCopy(rule, itemSpec) == false)
                return false;

            int seed = rule.RollsVary ? FindSeed(rule, itemSpec) : itemSpec.Seed;

            List<AffixSpec> affixSpecs = new();
            foreach (AffixSpec affixSpec in itemSpec.AffixSpecs)
            {
                if (FindIndex(rule.ForcedAffixes, affixSpec) < 0 && FindIndex(rule.DroppedAffixes, affixSpec) < 0)
                    affixSpecs.Add(new(affixSpec));
            }

            itemSpec.Set(new ItemSpec(rule.NewRef, itemSpec.RarityProtoRef, itemSpec.ItemLevel, itemSpec.CreditsAmount, affixSpecs, seed, itemSpec.EquippableBy));
            Logger.Info($"Converted {rule.OldRef.GetNameFormatted()} to {rule.NewRef.GetNameFormatted()}");
            return true;
        }

        private static Rule FindRule(PrototypeId itemProtoRef)
        {
            foreach (Rule rule in Rules)
            {
                if (rule.OldRef == itemProtoRef)
                    return rule.OldRef != PrototypeId.Invalid && rule.NewRef != PrototypeId.Invalid ? rule : null;
            }

            return null;
        }

        private static bool IsOmegaCopy(Rule rule, ItemSpec itemSpec)
        {
            if (itemSpec.RarityProtoRef != RarityUniqueRef)
                return false;

            foreach (string forcedAffix in rule.ForcedAffixes)
            {
                if (FindAffix(itemSpec, forcedAffix) == null)
                    return false;
            }

            return true;
        }

        private static AffixSpec FindAffix(ItemSpec itemSpec, string affixName)
        {
            foreach (AffixSpec affixSpec in itemSpec.AffixSpecs)
            {
                if (IsSameAffix(affixName, affixSpec))
                    return affixSpec;
            }

            return null;
        }

        private static int FindIndex(string[] affixNames, AffixSpec affixSpec)
        {
            return Array.FindIndex(affixNames, affixName => IsSameAffix(affixName, affixSpec));
        }

        /// <summary>
        /// Compares affixes ignoring the tier (T1-T3), because older copies can still be saved with a different tier.
        /// </summary>
        private static bool IsSameAffix(string affixName, AffixSpec affixSpec)
        {
            string fullName = affixName.StartsWith("../") ? $"Entity/Items/Affixes/{affixName[3..]}" : AffixPath + affixName;
            string savedName = affixSpec.AffixProto?.DataRef.GetName();
            return savedName != null && RemoveTier(fullName + ".prototype") == RemoveTier(savedName);
        }

        private static string RemoveTier(string affixName)
        {
            string name = affixName[..^".prototype".Length];
            return name.Length > 2 && name[^2] == 'T' && char.IsDigit(name[^1]) ? name[..^2] : name;
        }

        /// <summary>
        /// Picks a seed whose built-in rolls are as close as possible to being at least as good as the old rolls.
        /// </summary>
        private static int FindSeed(Rule rule, ItemSpec itemSpec)
        {
            // Every built-in and every affix property entry takes one float from the random generator, in list order.
            GRandom random = new(itemSpec.Seed);
            float[] builtInRolls = new float[rule.OldRef.As<ItemPrototype>().PropertiesBuiltIn.Length];
            for (int i = 0; i < builtInRolls.Length; i++)
                builtInRolls[i] = random.NextFloat();

            List<float> oldRolls = new();
            foreach (int index in rule.KeptBuiltIns)
                oldRolls.Add(builtInRolls[index]);

            int firstForcedRoll = oldRolls.Count;
            foreach (string forcedAffix in rule.ForcedAffixes)
            {
                AffixSpec affixSpec = FindAffix(itemSpec, forcedAffix);
                random.Seed(affixSpec.Seed);
                int numEntries = affixSpec.AffixProto.PropertyEntries?.Length ?? 0;
                for (int i = 0; i < numEntries; i++)
                    oldRolls.Add(random.NextFloat());
            }

            if (rule.MergedBuiltIn >= 0)
                oldRolls[firstForcedRoll] = Math.Max(oldRolls[firstForcedRoll], builtInRolls[rule.MergedBuiltIn]);

            if (rule.ProcBuiltIn >= 0)
                oldRolls.Add(builtInRolls[rule.ProcBuiltIn]);

            // Seeds come from the old one, so the result is the same every time the item is converted.
            GRandom seedRandom = new(itemSpec.Seed);
            int bestSeed = itemSpec.Seed;
            float bestLoss = float.MaxValue;
            for (int attempt = 0; attempt < SeedAttempts && bestLoss > 0f; attempt++)
            {
                int seed = seedRandom.Next(1, int.MaxValue);
                random.Seed(seed);

                float loss = 0f;
                foreach (float oldRoll in oldRolls)
                    loss = Math.Max(loss, oldRoll - random.NextFloat());

                if (loss < bestLoss)
                {
                    bestLoss = loss;
                    bestSeed = seed;
                }
            }

            return bestSeed;
        }

        /// <summary>
        /// Reads the same data as <see cref="Item.Serialize(Archive)"/> without creating an <see cref="Item"/>.
        /// </summary>
        private sealed class SavedItem(ItemPrototype itemProto) : ISerialize
        {
            private readonly PropertyCollection _properties = new();
            private ConditionCollection _conditionCollection = new(null);
            private ItemSpec _itemSpec = new();

            public ItemSpec ItemSpec { get => _itemSpec; }

            public bool Serialize(Archive archive)
            {
                bool success = _properties.SerializeWithDefault(archive, itemProto?.Properties);
                success &= Serializer.Transfer(archive, ref _conditionCollection);
                success &= Serializer.Transfer(archive, ref _itemSpec);
                return success;
            }
        }
    }
}

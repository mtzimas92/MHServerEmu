using MHServerEmu.Core.Logging;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.Prototypes;
using MHServerEmu.Games.Properties;

namespace MHServerEmu.Games.Entities.Avatars
{
    public partial class Avatar
    {
        /// <summary>
        /// Copies the current Infinity points, synergies and stolen powers to the provided <see cref="LoadoutSelections"/>.
        /// </summary>
        public void GetLoadoutSelections(LoadoutSelections selections)
        {
            foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.AvatarSynergySelected))
            {
                Property.FromParam(kvp.Key, 0, out PrototypeId avatarProtoRef);
                if (kvp.Value)
                    selections.Synergies.Add(avatarProtoRef);
            }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.InfinityPointsSpent))
            {
                Property.FromParam(kvp.Key, 0, out PrototypeId infinityBonusProtoRef);
                long points = kvp.Value;
                if (points > 0)
                    selections.InfinityBonuses.Add(new() { BonusRef = infinityBonusProtoRef, Points = points });
            }

            if (CanStealPowers())
            {
                foreach (var kvp in Properties.IteratePropertyRange(PropertyEnum.AvatarMappedPower))
                {
                    // Skip powers mapped by something other than stealing
                    Property.FromParam(kvp.Key, 0, out PrototypeId originalPowerRef);
                    if (IsStolenPowerAvailable(kvp.Value))
                        selections.StolenPowers.Add(new() { OriginalPowerRef = originalPowerRef, StolenPowerRef = kvp.Value });
                }
            }
#endif
        }

        /// <summary>
        /// Replaces the current Infinity points, synergies and stolen powers with the provided ones.
        /// </summary>
        public void ApplyLoadoutSelections(LoadoutSelections selections)
        {
            ApplyLoadoutSynergies(selections.Synergies);
#if GAME_VERSION_1_52 || GAME_VERSION_1_53
            ApplyLoadoutInfinityBonuses(selections.InfinityBonuses);
            ApplyLoadoutStolenPowers(selections.StolenPowers);
#endif
        }

        private void ApplyLoadoutSynergies(List<PrototypeId> synergies)
        {
            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return;

            Properties.RemovePropertyRange(PropertyEnum.AvatarSynergySelected);

            int count = 0;
            foreach (PrototypeId avatarProtoRef in synergies)
            {
                AvatarPrototype avatarProto = avatarProtoRef.As<AvatarPrototype>();
                if (avatarProto == null || player.GetMaxCharacterLevelAttainedForAvatar(avatarProtoRef) < avatarProto.SynergyUnlockLevel)
                    continue;

                if (++count > GameDatabase.GlobalsPrototype.AvatarSynergyConcurrentLimit)
                    break;

                Properties[PropertyEnum.AvatarSynergySelected, avatarProtoRef] = true;
            }

            UpdateAvatarSynergyCondition();
        }

#if GAME_VERSION_1_52 || GAME_VERSION_1_53
        private void ApplyLoadoutInfinityBonuses(List<LoadoutInfinityBonus> infinityBonuses)
        {
            if (Game.InfinitySystemEnabled == false)
                return;

            Player player = GetOwnerOfType<Player>();
            if (!Verify.IsNotNull(player)) return;

            // Keep the current points if the saved ones cannot be afforded
            long pointsSpent = 0;
            foreach (LoadoutInfinityBonus bonus in infinityBonuses)
                pointsSpent += bonus.Points;

            if (pointsSpent > player.GetTotalInfinityPoints())
                return;

            RespecInfinity(InfinityGem.None);

            foreach (LoadoutInfinityBonus bonus in infinityBonuses)
            {
                if (bonus.BonusRef.As<InfinityGemBonusPrototype>() == null)
                    continue;

                int rank = GetInfinityRankForPointCost(bonus.BonusRef, bonus.Points, out long remainder);
                if (rank <= 0)
                    continue;

                Properties[PropertyEnum.InfinityPointsSpent, bonus.BonusRef] = bonus.Points - remainder;
                Properties[PropertyEnum.InfinityGemBonusRank, bonus.BonusRef] = rank;
            }
        }

        /// <summary>
        /// Swaps the stolen powers without touching the ability bars, because each loadout's bar already has its own stolen powers.
        /// </summary>
        private void ApplyLoadoutStolenPowers(List<LoadoutStolenPower> stolenPowers)
        {
            if (CanStealPowers() == false)
                return;

            LoadoutSelections current = new();
            GetLoadoutSelections(current);

            foreach (LoadoutStolenPower mapping in current.StolenPowers)
            {
                if (stolenPowers.Exists(it => it.OriginalPowerRef == mapping.OriginalPowerRef && it.StolenPowerRef == mapping.StolenPowerRef))
                    continue;

                UnassignPower(mapping.StolenPowerRef);
                Properties.RemoveProperty(new(PropertyEnum.AvatarMappedPower, mapping.OriginalPowerRef));
            }

            // The powers themselves are assigned by the rank update that follows the spec change
            foreach (LoadoutStolenPower mapping in stolenPowers)
            {
                if (mapping.StolenPowerRef.As<PowerPrototype>() == null || IsStolenPowerAvailable(mapping.StolenPowerRef) == false)
                    continue;

                Properties[PropertyEnum.AvatarMappedPower, mapping.OriginalPowerRef] = mapping.StolenPowerRef;
            }
        }
#endif
    }
}

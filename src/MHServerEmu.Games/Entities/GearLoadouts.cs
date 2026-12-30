using MHServerEmu.Core.Serialization;
using MHServerEmu.Games.Common;
using MHServerEmu.Games.GameData;

namespace MHServerEmu.Games.Entities
{
    /// <summary>
    /// Remembers the items, Infinity points, synergies and stolen powers each avatar had in each of its power loadouts.
    /// </summary>
    public sealed class GearLoadouts : ISerialize
    {
        // Key is the avatar's database id
        private Dictionary<ulong, AvatarGearLoadouts> _avatars = new();

        public List<GearLoadoutItem> Get(ulong avatarDbGuid)
        {
            return _avatars.TryGetValue(avatarDbGuid, out AvatarGearLoadouts loadouts) ? loadouts.Items : null;
        }

        public void Set(ulong avatarDbGuid, int specIndex, List<GearLoadoutItem> items)
        {
            if (_avatars.TryGetValue(avatarDbGuid, out AvatarGearLoadouts loadouts) == false)
            {
                loadouts = new();
                _avatars.Add(avatarDbGuid, loadouts);
            }

            loadouts.Items.RemoveAll(item => item.SpecIndex == specIndex);
            loadouts.Items.AddRange(items);
        }

        /// <summary>
        /// Returns <see langword="null"/> if the avatar has not left this loadout yet.
        /// </summary>
        public LoadoutSelections GetSelections(ulong avatarDbGuid, int specIndex)
        {
            return _avatars.TryGetValue(avatarDbGuid, out AvatarGearLoadouts loadouts) ? loadouts.Selections.Find(it => it.SpecIndex == specIndex) : null;
        }

        public void SetSelections(ulong avatarDbGuid, LoadoutSelections selections)
        {
            if (_avatars.TryGetValue(avatarDbGuid, out AvatarGearLoadouts loadouts) == false)
            {
                loadouts = new();
                _avatars.Add(avatarDbGuid, loadouts);
            }

            loadouts.Selections.RemoveAll(it => it.SpecIndex == selections.SpecIndex);
            loadouts.Selections.Add(selections);
        }

        public bool Serialize(Archive archive)
        {
            return Serializer.Transfer(archive, ref _avatars);
        }
    }

    public sealed class AvatarGearLoadouts : ISerialize
    {
        public List<GearLoadoutItem> Items = new();
        public List<LoadoutSelections> Selections = new();

        public bool Serialize(Archive archive)
        {
            bool success = true;
            success &= Serializer.Transfer(archive, ref Items);
            success &= Serializer.Transfer(archive, ref Selections);
            return success;
        }
    }

    public sealed class LoadoutSelections : ISerialize
    {
        public int SpecIndex;
        public List<LoadoutInfinityBonus> InfinityBonuses = new();
        public List<PrototypeId> Synergies = new();
        public List<LoadoutStolenPower> StolenPowers = new();

        public bool Serialize(Archive archive)
        {
            bool success = true;
            success &= Serializer.Transfer(archive, ref SpecIndex);
            success &= Serializer.Transfer(archive, ref InfinityBonuses);
            success &= Serializer.Transfer(archive, ref Synergies);
            success &= Serializer.Transfer(archive, ref StolenPowers);
            return success;
        }
    }

    public sealed class LoadoutInfinityBonus : ISerialize
    {
        public PrototypeId BonusRef;
        public long Points;

        public bool Serialize(Archive archive)
        {
            bool success = true;
            success &= Serializer.Transfer(archive, ref BonusRef);
            success &= Serializer.Transfer(archive, ref Points);
            return success;
        }
    }

    public sealed class LoadoutStolenPower : ISerialize
    {
        public PrototypeId OriginalPowerRef;
        public PrototypeId StolenPowerRef;

        public bool Serialize(Archive archive)
        {
            bool success = true;
            success &= Serializer.Transfer(archive, ref OriginalPowerRef);
            success &= Serializer.Transfer(archive, ref StolenPowerRef);
            return success;
        }
    }

    public sealed class GearLoadoutItem : ISerialize
    {
        public int SpecIndex;
        public PrototypeId InventoryRef;
        public uint Slot;
        public ulong ItemDbGuid;

        public bool Serialize(Archive archive)
        {
            bool success = true;
            success &= Serializer.Transfer(archive, ref SpecIndex);
            success &= Serializer.Transfer(archive, ref InventoryRef);
            success &= Serializer.Transfer(archive, ref Slot);
            success &= Serializer.Transfer(archive, ref ItemDbGuid);
            return success;
        }
    }
}

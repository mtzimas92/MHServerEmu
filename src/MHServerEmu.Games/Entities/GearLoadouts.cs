using MHServerEmu.Core.Serialization;
using MHServerEmu.Games.Common;
using MHServerEmu.Games.GameData;

namespace MHServerEmu.Games.Entities
{
    /// <summary>
    /// Remembers which items each avatar had equipped in each of its power loadouts.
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

        public bool Serialize(Archive archive)
        {
            return Serializer.Transfer(archive, ref _avatars);
        }
    }

    public sealed class AvatarGearLoadouts : ISerialize
    {
        public List<GearLoadoutItem> Items = new();

        public bool Serialize(Archive archive)
        {
            return Serializer.Transfer(archive, ref Items);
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

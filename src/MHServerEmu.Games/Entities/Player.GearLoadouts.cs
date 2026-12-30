using MHServerEmu.Games.Entities.Avatars;
using MHServerEmu.Games.Entities.Inventories;
using MHServerEmu.Games.Entities.Items;
using MHServerEmu.Games.GameData;

namespace MHServerEmu.Games.Entities
{
    public partial class Player
    {
        // Serialized last in Player.Serialize(), so a server without this feature can still load the player.
        private GearLoadouts _gearLoadouts = new();

        /// <summary>
        /// Saves the Infinity points, synergies and stolen powers of the power loadout being left and applies those saved for the new one.
        /// Nothing changes if the new loadout has not been used yet. Has to be called before the active spec index changes,
        /// because the ability bar of the new loadout already contains its stolen powers.
        /// </summary>
        public void SwitchLoadoutSelections(Avatar avatar, int oldSpecIndex, int newSpecIndex)
        {
            if (avatar != CurrentAvatar || avatar.IsInWorld == false)
                return;

            LoadoutSelections current = new() { SpecIndex = oldSpecIndex };
            avatar.GetLoadoutSelections(current);
            _gearLoadouts.SetSelections(avatar.DatabaseUniqueId, current);

            LoadoutSelections saved = _gearLoadouts.GetSelections(avatar.DatabaseUniqueId, newSpecIndex);
            if (saved != null)
                avatar.ApplyLoadoutSelections(saved);
        }

        /// <summary>
        /// Saves the gear worn in the power loadout being left and puts on the gear saved for the new one.
        /// A slot with nothing saved, or whose item is no longer in the bag, keeps what is worn.
        /// </summary>
        public void SwitchGearLoadout(Avatar avatar, int oldSpecIndex, int newSpecIndex)
        {
            if (avatar != CurrentAvatar || avatar.IsInWorld == false)
                return;

            List<GearLoadoutItem> worn = new();
            foreach (Inventory inventory in new InventoryIterator(avatar, InventoryIterationFlags.Equipment))
            {
                if (inventory.ConvenienceLabel == InventoryConvenienceLabel.Costume)
                    continue;

                foreach (var entry in inventory)
                {
                    Item item = Game.EntityManager.GetEntity<Item>(entry.Id);
                    if (item == null || item.DatabaseUniqueId == 0)
                        continue;

                    worn.Add(new() { SpecIndex = oldSpecIndex, InventoryRef = inventory.PrototypeDataRef, Slot = entry.Slot, ItemDbGuid = item.DatabaseUniqueId });
                }
            }

            _gearLoadouts.Set(avatar.DatabaseUniqueId, oldSpecIndex, worn);

            List<GearLoadoutItem> pending = _gearLoadouts.Get(avatar.DatabaseUniqueId).FindAll(item => item.SpecIndex == newSpecIndex);

            // Some items cannot be worn together, so an item may have to wait until another one is taken off
            int remaining;
            do
            {
                remaining = pending.Count;
                pending.RemoveAll(saved => TryEquipSavedGear(avatar, saved));
            } while (pending.Count > 0 && pending.Count < remaining);

            if (pending.Count > 0)
            {
                string text = pending.Count == 1 ? "1 saved item was" : $"{pending.Count} saved items were";
                Game.ChatManager?.SendChatFromCustomSystem(this, $"[Loadout] {text} not put on: not in your bag, or can't be worn now.", showSender: false);
            }
        }

        private bool TryEquipSavedGear(Avatar avatar, GearLoadoutItem saved)
        {
            Item item = Game.EntityManager.GetEntityByDbGuid<Item>(saved.ItemDbGuid);
            if (item == null || item.GetOwnerOfType<Player>() != this)
                return false;

            if (IsInSavedSlot(item, avatar, saved))
                return true;

            // Take items only from the bag or from another slot of the same avatar
            bool isOnAvatar = item.IsEquipped && item.InventoryLocation.ContainerId == avatar.Id;
            bool isInBag = item.InventoryLocation.ContainerId == Id && item.InventoryLocation.InventoryPrototype?.IsPlayerGeneralInventory == true;
            if (isOnAvatar == false && isInBag == false)
                return false;

            InventoryLocation destInvLoc = new(avatar.Id, saved.InventoryRef, saved.Slot);
            if (item.PlayerCanMove(this, ref destInvLoc, out _, out _, out _) == false)
                return false;

            TryInventoryMove(item.Id, avatar.Id, saved.InventoryRef, saved.Slot);

            // The item is gone if it was stacked onto the one already in the slot (relics)
            item = Game.EntityManager.GetEntityByDbGuid<Item>(saved.ItemDbGuid);
            return item == null || IsInSavedSlot(item, avatar, saved);
        }

        private static bool IsInSavedSlot(Item item, Avatar avatar, GearLoadoutItem saved)
        {
            return item.InventoryLocation.ContainerId == avatar.Id
                && item.InventoryLocation.InventoryRef == saved.InventoryRef
                && item.InventoryLocation.Slot == saved.Slot;
        }
    }
}

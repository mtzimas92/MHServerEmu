using System.Diagnostics;
using MHServerEmu.Commands.Attributes;
using MHServerEmu.Core.Logging;
using MHServerEmu.Core.Network;
using MHServerEmu.DatabaseAccess.Models;
using MHServerEmu.Games.Entities;
using MHServerEmu.Games.Entities.Avatars;
using MHServerEmu.Games.Entities.Inventories;
using MHServerEmu.Games.Entities.Items;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.Calligraphy;
using MHServerEmu.Games.GameData.Prototypes;
using MHServerEmu.Games.Loot;
using MHServerEmu.Games.Network;
using MHServerEmu.Games.Properties;

namespace MHServerEmu.Commands.Implementations
{
    [CommandGroup("item")]
    [CommandGroupDescription("Commands for managing items.")]
    public class ItemCommands : CommandGroup
    {
        private static readonly Logger Logger = LogManager.CreateLogger();

        [Command("drop")]
        [CommandDescription("Creates and drops the specified item from the current avatar.")]
        [CommandUsage("item drop [pattern] [level] [count] [rarity]")]
        [CommandUserLevel(AccountUserLevel.Admin)]
        [CommandInvokerType(CommandInvokerType.Client)]
        [CommandParamCount(1)]
        public string Drop(string[] @params, NetClient client)
        {
            PrototypeId itemProtoRef = CommandHelper.FindPrototype(HardcodedBlueprints.Item, @params[0], client);
            if (itemProtoRef == PrototypeId.Invalid) return string.Empty;

            if (@params.Length < 2 || int.TryParse(@params[1], out int level) == false)
                level = 1;

            level = Math.Clamp(level, 1, 75);

            if (@params.Length < 3 || int.TryParse(@params[2], out int count) == false)
                count = 1;

            // Optional rarity, e.g. cosmic. The item's own drop restrictions can still change it.
            PrototypeId rarityProtoRef = PrototypeId.Invalid;
            if (@params.Length >= 4)
            {
                rarityProtoRef = @params[3].ToLowerInvariant() switch
                {
                    "common"   => GameDatabase.GetPrototypeRefByName("Entity/Items/Rarity/R1Common.prototype"),
                    "uncommon" => GameDatabase.GetPrototypeRefByName("Entity/Items/Rarity/R2Uncommon.prototype"),
                    "rare"     => GameDatabase.GetPrototypeRefByName("Entity/Items/Rarity/R3Rare.prototype"),
                    "epic"     => GameDatabase.GetPrototypeRefByName("Entity/Items/Rarity/R4Epic.prototype"),
                    "cosmic"   => GameDatabase.GetPrototypeRefByName("Entity/Items/Rarity/R5Cosmic.prototype"),
                    "unique"   => GameDatabase.GetPrototypeRefByName("Entity/Items/Rarity/R6Unique.prototype"),
                    _          => PrototypeId.Invalid,
                };

                if (rarityProtoRef == PrototypeId.Invalid)
                    return "Unknown rarity. Use common, uncommon, rare, epic, cosmic or unique.";
            }

            PlayerConnection playerConnection = (PlayerConnection)client;
            Player player = playerConnection.Player;
            Avatar avatar = player.CurrentAvatar;

            LootManager lootManager = playerConnection.Game.LootManager;
            
            for (int i = 0; i < count; i++)
            {
                lootManager.SpawnItem(itemProtoRef, LootContext.Drop, player, avatar, level, rarityProtoRef);
                Logger.Debug($"DropItem(): {itemProtoRef.GetName()} from {avatar}");
            }

            return string.Empty;
        }

        [Command("give")]
        [CommandDescription("Creates and gives the specified item to the current player.")]
        [CommandUsage("item give [pattern] [level] [count]")]
        [CommandUserLevel(AccountUserLevel.Admin)]
        [CommandInvokerType(CommandInvokerType.Client)]
        [CommandParamCount(1)]
        public string Give(string[] @params, NetClient client)
        {
            PrototypeId itemProtoRef = CommandHelper.FindPrototype(HardcodedBlueprints.Item, @params[0], client);
            if (itemProtoRef == PrototypeId.Invalid) return string.Empty;

            if (@params.Length < 2 || int.TryParse(@params[1], out int level) == false)
                level = 1;

            level = Math.Clamp(level, 1, 75);

            if (@params.Length < 3 || int.TryParse(@params[2], out int count) == false)
                count = 1;

            PlayerConnection playerConnection = (PlayerConnection)client;
            Player player = playerConnection.Player;

            LootManager lootGenerator = playerConnection.Game.LootManager;

            for (int i = 0; i < count; i++)
                lootGenerator.GiveItem(itemProtoRef, LootContext.CashShop, player, level);
            Logger.Debug($"GiveItem(): {itemProtoRef.GetName()}[{count}] to {player}");

            return string.Empty;
        }

        [Command("destroyindestructible")]
        [CommandDescription("Destroys indestructible items contained in the player's general inventory.")]
        [CommandUsage("item destroyindestructible")]
        [CommandInvokerType(CommandInvokerType.Client)]
        public string DestroyIndestructible(string[] @params, NetClient client)
        {
            PlayerConnection playerConnection = (PlayerConnection)client;
            Player player = playerConnection.Player;
            Inventory general = player.GetInventory(InventoryConvenienceLabel.General);

            List<Item> indestructibleItemList = new();
            foreach (var entry in general)
            {
                Item item = player.Game.EntityManager.GetEntity<Item>(entry.Id);
                if (item == null) continue;

                if (item.ItemPrototype.CanBeDestroyed == false)
                    indestructibleItemList.Add(item);
            }

            foreach (Item item in indestructibleItemList)
                item.Destroy();

            return $"Destroyed {indestructibleItemList.Count} indestructible items.";
        }

        [Command("unbindmonument")]
        [CommandDescription("Removes the binding from Monument of Ell items in the player's general inventory.")]
        [CommandUsage("item unbindmonument")]
        [CommandInvokerType(CommandInvokerType.Client)]
        public string UnbindMonumentOfEll(string[] @params, NetClient client)
        {
            const string MonumentOfEllPrototype = "Entity/Items/Armor/UniquePrototypes/Avatars/AnyHero/Slot5/Unique238.prototype";

            PlayerConnection playerConnection = (PlayerConnection)client;
            Player player = playerConnection.Player;
            Inventory general = player.GetInventory(InventoryConvenienceLabel.General);
            if (general == null)
                return "General inventory not found.";

            PrototypeId monumentOfEllRef = GameDatabase.GetPrototypeRefByName(MonumentOfEllPrototype);
            if (monumentOfEllRef == PrototypeId.Invalid)
                return "Monument of Ell prototype not found.";

            int found = 0;
            int unbound = 0;
            foreach (var entry in general)
            {
                Item item = player.Game.EntityManager.GetEntity<Item>(entry.Id);
                if (item == null || item.PrototypeDataRef != monumentOfEllRef)
                    continue;

                found++;
                if (item.IsBoundToAccount && item.SetBinding(false))
                    unbound++;
            }

            if (found == 0)
                return "Place Monument of Ell in your general inventory before using this command.";

            return unbound > 0
                ? $"Unbound {unbound} Monument of Ell item(s)."
                : "All Monument of Ell items in your general inventory are already unbound.";
        }

        [Command("roll")]
        [CommandDescription("Rolls the specified loot table.")]
        [CommandUsage("item roll [pattern]")]
        [CommandUserLevel(AccountUserLevel.Admin)]
        [CommandInvokerType(CommandInvokerType.Client)]
        [CommandParamCount(1)]
        public string RollLootTable(string[] @params, NetClient client)
        {
            PrototypeId lootTableProtoRef = CommandHelper.FindPrototype(HardcodedBlueprints.LootTable, @params[0], client);
            if (lootTableProtoRef == PrototypeId.Invalid) return string.Empty;

            PlayerConnection playerConnection = (PlayerConnection)client;
            Player player = playerConnection.Player;

            player.Game.LootManager.TestLootTable(lootTableProtoRef, player);

            return $"Finished rolling {lootTableProtoRef.GetName()}, see the server console for results.";
        }

        [Command("rollall")]
        [CommandDescription("Rolls all loot tables.")]
        [CommandUsage("item rollall")]
        [CommandUserLevel(AccountUserLevel.Admin)]
        [CommandInvokerType(CommandInvokerType.Client)]
        public string RollAllLootTables(string[] @params, NetClient client)
        {
            PlayerConnection playerConnection = (PlayerConnection)client;
            Player player = playerConnection.Player;

            int numLootTables = 0;
            Stopwatch stopwatch = Stopwatch.StartNew();

            foreach (PrototypeId lootTableProtoRef in DataDirectory.Instance.IteratePrototypesInHierarchy<LootTablePrototype>(PrototypeIterateFlags.NoAbstractApprovedOnly))
            {
                player.Game.LootManager.TestLootTable(lootTableProtoRef, player);
                numLootTables++;
            }

            stopwatch.Stop();

            return $"Finished rolling {numLootTables} loot tables in {stopwatch.Elapsed.TotalMilliseconds} ms, see the server console for results.";
        }

        [Command("creditchest")]
        [CommandDescription("Converts credits to a sellable chest item.")]
        [CommandUsage("item creditchest")]
        [CommandInvokerType(CommandInvokerType.Client)]
        public string CreditChest(string[] @params, NetClient client)
        {
            const PrototypeId CreditItemProtoRef = (PrototypeId)13983056721138685632; // Entity/Items/Crafting/Ingredients/CreditItem500k.prototype
            const int CreditItemPrice = 500000;

            PlayerConnection playerConnection = (PlayerConnection)client;
            Player player = playerConnection.Player;

            var options = player.Game.CustomGameOptions;

            if (options.EnableCreditChestConversion == false)
                return "Credit chest conversion is disabled by server settings";

            PropertyId creditsProperty = new(PropertyEnum.Currency, GameDatabase.CurrencyGlobalsPrototype.Credits);
            int price = (int)(CreditItemPrice * options.CreditChestConversionMultiplier);

            if (price <= 0)
                return "Failed to calculate credit chest price.";

            if (player.Properties[creditsProperty] < price)
                return $"You need at least {price} credits to use this command.";

            player.Properties.AdjustProperty(-price, creditsProperty);
            player.Game.LootManager.GiveItem(CreditItemProtoRef, LootContext.CashShop, player);

            Logger.Trace($"CreditChest(): {player}");

            return $"Converted {price} credits to a Credit Chest.";
        }

        [Command("cleardeliverybox")]
        [CommandDescription("Destroys all items contained in the delivery box inventory.")]
        [CommandInvokerType(CommandInvokerType.Client)]
        public string ClearDeliveryBox(string[] @params, NetClient client)
        {
            PlayerConnection playerConnection = (PlayerConnection)client;
            Player player = playerConnection.Player;

            Inventory deliveryBox = player.GetInventory(InventoryConvenienceLabel.DeliveryBox);
            if (deliveryBox == null)
                return "Delivery box inventory not found.";

            int count = deliveryBox.Count;
            deliveryBox.DestroyContained();

            return $"Destroyed {count} items contained in the delivery box inventory.";
        }
    }
}

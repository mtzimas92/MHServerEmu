using MHServerEmu.Core.Extensions;
using MHServerEmu.Core.Logging;
using MHServerEmu.Core.Memory;
using MHServerEmu.Games.Entities.Avatars;
using MHServerEmu.Games.Entities.Inventories;
using MHServerEmu.Games.Entities.Items;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.Prototypes;
using MHServerEmu.Games.Loot;
using MHServerEmu.Games.Loot.Specs;
using MHServerEmu.Games.Properties;

namespace MHServerEmu.Games.Entities
{
    public partial class Player
    {
        // The amount comes from the client plugin as one extra entry after the recipe's ingredients (see PlayerConnection.OnTryCraft()).
        public const int CraftAmountLimit = 100;
        public const ulong CraftAmountMax = 0xFFFF;     // "as many as I can make"

        // The results inventory is unlimited, but the client's crafting window shows only this many slots
        private const int CraftResultSlots = 10;

        /// <summary>
        /// Crafts a recipe the requested number of times as a single craft, paid for once. Nothing is made or taken if the player
        /// cannot afford the full amount. Makes (and charges) fewer if the output would not fit in the crafting window.
        /// </summary>
        public CraftingResult CraftAmount(ulong recipeItemId, ulong vendorId, List<ulong> ingredientIds, bool isRecraft, ulong requestedAmount)
        {
            if (requestedAmount <= 1)
                return Craft(recipeItemId, vendorId, ingredientIds, isRecraft);

            if (requestedAmount > CraftAmountLimit && requestedAmount != CraftAmountMax)
                return CraftingResult.CraftingFailed;

            Item recipeItem = Game.EntityManager.GetEntity<Item>(recipeItemId);
            if (!Verify.IsNotNull(recipeItem)) return CraftingResult.CraftingFailed;

            CraftingRecipePrototype recipeProto = recipeItem.Prototype as CraftingRecipePrototype;
            if (!Verify.IsNotNull(recipeProto)) return CraftingResult.CraftingFailed;

            WorldEntity vendor = Game.EntityManager.GetEntity<WorldEntity>(vendorId);
            if (!Verify.IsNotNull(vendor)) return CraftingResult.CraftingFailed;

            Inventory resultsInv = GetInventory(InventoryConvenienceLabel.CraftingResults);
            if (!Verify.IsNotNull(resultsInv)) return CraftingResult.CraftingFailed;

            Avatar avatar = CurrentAvatar;
            if (!Verify.IsNotNull(avatar)) return CraftingResult.CraftingFailed;

            using var neededHandle = DictionaryPool<PrototypeId, int>.Get(out Dictionary<PrototypeId, int> needed);

            if (isRecraft || Game.MythicRiftManager.IsCompletionCrafter(vendor) || CanCraftInBulk(recipeProto, ingredientIds, needed) == false)
            {
                CraftingResult singleResult = Craft(recipeItemId, vendorId, ingredientIds, isRecraft);
                if (singleResult == CraftingResult.Success)
                    SendCraftAmountMessage("This recipe can only be made one at a time.");
                return singleResult;
            }

            // The usual checks for a single craft: vendor, ownership, recipe library, ingredient rules, empty results, cost of one
            CraftingResult canCraftResult = recipeItem.CanCraftRecipe(this, ingredientIds, vendor, false);
            if (canCraftResult != CraftingResult.Success)
                return canCraftResult;

            // Find how many can be made with the ingredients and currencies the player has
            using var stacksHandle = ListPool<Item>.Get(out List<Item> stacks);
            using var availableHandle = DictionaryPool<PrototypeId, int>.Get(out Dictionary<PrototypeId, int> available);
            using var usedHandle = DictionaryPool<PrototypeId, int>.Get(out Dictionary<PrototypeId, int> used);
            GetBulkIngredientStacks(ingredientIds, needed, stacks, available);

            long affordable = CraftAmountLimit;
            foreach (var kvp in needed)
                affordable = Math.Min(affordable, available.GetValueOrDefault(kvp.Key) / kvp.Value);

            using var currencyCostHandle = PropertyCollectionPool.Get(out PropertyCollection currencyCost);
            if (recipeProto.GetCraftingCost(this, ingredientIds, out uint creditsCost, out uint legendaryMarksCost, currencyCost) == false)
                return CraftingResult.InsufficientIngredients;

            CurrencyGlobalsPrototype currencyGlobalsProto = GameDatabase.CurrencyGlobalsPrototype;
            PropertyId creditsPropId = new(PropertyEnum.Currency, currencyGlobalsProto.Credits);
            PropertyId legendaryMarksPropId = new(PropertyEnum.Currency, currencyGlobalsProto.LegendaryMarks);

            long affordableByIngredients = affordable;
            affordable = LimitByCurrency(affordable, creditsPropId, creditsCost);
            long affordableByCredits = affordable;
            affordable = LimitByCurrency(affordable, legendaryMarksPropId, legendaryMarksCost);
            foreach (var kvp in currencyCost.IteratePropertyRange(PropertyEnum.Currency))
                affordable = LimitByCurrency(affordable, kvp.Key, (uint)(int)kvp.Value);

            int amount = requestedAmount == CraftAmountMax ? (int)affordable : (int)requestedAmount;

            if (amount < 1 || amount > affordable)
            {
                SendCraftAmountMessage($"Not enough for {amount}. You can make {affordable} right now. Nothing was used.");

                if (amount > affordableByIngredients)
                    return CraftingResult.InsufficientIngredients;

                return amount > affordableByCredits ? CraftingResult.InsufficientCredits : CraftingResult.InsufficientIngredients;
            }

            // Roll the output of every craft before anything is created or taken
            using var summaryHandle = LootResultSummaryPool.Get(out LootResultSummary summary);
            int numRequested = amount;
            amount = RollBulkCraft(recipeProto, ingredientIds, avatar, numRequested, summary);
            if (amount < 1)
                return CraftingResult.LootRollFailed;

            const LootType LootTypeFilter = LootType.Item | LootType.VendorXP | LootType.CallbackNode;
            if (!Verify.IsTrue((summary.Types & ~LootTypeFilter) == LootType.None, $"Unsupported loot types rolled! lootTypes=[{summary.Types}], recipeItem=[{recipeItem}], amount={amount}, player=[{this}]"))
                return CraftingResult.LootRollFailed;

            MergeItemSpecStacks(summary.ItemSpecs);

            // Create output
            using var ingredientsHandle = ListPool<Item>.Get(out List<Item> noCloneIngredients);
            using var outputItemsHandle = ListPool<Item>.Get(out List<Item> outputItems);

            if (CraftCreateOutputItemsFromSummary(recipeProto, noCloneIngredients, summary, resultsInv, outputItems) == false)
            {
                Verify.IsTrue(false, LoggingLevel.Error, $"Failed to create output items! recipeItem=[{recipeItem}], amount={amount}, player=[{this}]");

                foreach (Item item in outputItems)
                    item?.Destroy();

                return CraftingResult.CraftingFailed;
            }

            // Point of no return from here. The totals fit: each one was compared with what the player has.
            foreach (Item stack in stacks)
            {
                PrototypeId ingredientProtoRef = stack.PrototypeDataRef;
                int quantity = Math.Min(needed[ingredientProtoRef] * amount - used.GetValueOrDefault(ingredientProtoRef), stack.CurrentStackSize);
                if (quantity <= 0)
                    continue;

                used[ingredientProtoRef] = used.GetValueOrDefault(ingredientProtoRef) + quantity;
                stack.DecrementStack(quantity);
            }

            PayBulkCurrency(creditsPropId, creditsCost, amount);
            PayBulkCurrency(legendaryMarksPropId, legendaryMarksCost, amount);
            foreach (var kvp in currencyCost.IteratePropertyRange(PropertyEnum.Currency))
                PayBulkCurrency(kvp.Key, (uint)(int)kvp.Value, amount);

            CraftProcessVendorLoot(summary, vendor);

            SendCraftAmountMessage(amount < numRequested
                ? $"Crafted {amount} times, as many as fit in the crafter's {CraftResultSlots} slots. Only those were charged."
                : $"Crafted {amount} times.");
            Logger.Trace($"CraftAmount(): recipe=[{recipeProto}], amount={amount}, player=[{this}]");

            return CraftingResult.Success;
        }

        /// <summary>
        /// Checks that a recipe only turns stackable ingredients into new items, and counts what a single craft takes.
        /// </summary>
        private bool CanCraftInBulk(CraftingRecipePrototype recipeProto, List<ulong> ingredientIds, Dictionary<PrototypeId, int> needed)
        {
            CraftingInputPrototype[] recipeInputs = recipeProto.RecipeInputs;
            if (recipeInputs.IsNullOrEmpty() || recipeInputs.Length != ingredientIds.Count)
                return false;

            if (recipeProto.OnRecipeComplete != null || recipeProto.CraftingCost?.DependsOnAnyInput == true)
                return false;

            if (recipeProto.RecipeOutput?.Choices == null)
                return false;

            // Recipes that change one of the ingredients (upgrades, rerolls)
            foreach (LootNodePrototype lootNodeProto in recipeProto.RecipeOutput.Choices)
            {
                if (lootNodeProto is LootDropClonePrototype)
                    return false;
            }

            for (int i = 0; i < recipeInputs.Length; i++)
            {
                ItemPrototype ingredientProto;
                int quantity = 1;

                if (recipeInputs[i] is AutoPopulatedInputPrototype autoPopulatedInputProto)
                {
                    ingredientProto = autoPopulatedInputProto.Ingredient;
                    quantity = autoPopulatedInputProto.Quantity;
                }
                else
                {
                    Item ingredient = Game.EntityManager.GetEntity<Item>(ingredientIds[i]);
                    if (ingredient == null || ingredient.IsRelic)
                        return false;

                    ingredientProto = ingredient.ItemPrototype;
                }

                if (ingredientProto?.StackSettings == null || ingredientProto.StackSettings.MaxStacks < 2 || quantity < 1)
                    return false;

                needed[ingredientProto.DataRef] = needed.GetValueOrDefault(ingredientProto.DataRef) + quantity;
            }

            return true;
        }

        /// <summary>
        /// Lists the stacks a bulk craft can take from, starting with the ones the player has put in the crafting window.
        /// </summary>
        private void GetBulkIngredientStacks(List<ulong> ingredientIds, Dictionary<PrototypeId, int> needed, List<Item> stacks, Dictionary<PrototypeId, int> available)
        {
            int numChosen = 0;

            foreach (Inventory inventory in new InventoryIterator(this, InventoryIterationFlags.CraftingIngredients))
            {
                foreach (var entry in inventory)
                {
                    if (needed.ContainsKey(entry.ProtoRef) == false)
                        continue;

                    Item item = Game.EntityManager.GetEntity<Item>(entry.Id);
                    if (item == null || item.IsScheduledToDestroy)
                        continue;

                    if (ingredientIds.Contains(entry.Id))
                        stacks.Insert(numChosen++, item);
                    else
                        stacks.Add(item);

                    available[entry.ProtoRef] = available.GetValueOrDefault(entry.ProtoRef) + item.CurrentStackSize;
                }
            }
        }

        /// <summary>
        /// Rolls up to the requested number of crafts, stopping before the output needs more slots than the client can show.
        /// Returns the number of crafts rolled, or 0 if a roll failed.
        /// </summary>
        private int RollBulkCraft(CraftingRecipePrototype recipeProto, List<ulong> ingredientIds, Avatar avatar, int amount, LootResultSummary summary)
        {
            using var resolverHandle = ItemResolverPool.Get(out ItemResolver resolver);
            resolver.Initialize(Game.Random);

            // Mutations can look at the ingredients
            for (int i = 0; i < ingredientIds.Count; i++)
            {
                Item ingredient = ingredientIds[i] != InvalidId ? Game.EntityManager.GetEntity<Item>(ingredientIds[i]) : null;
                if (ingredient != null)
                    resolver.SetCloneSource(i, new(ingredient.ItemSpec) { StackCount = 1 });
            }

            using var settingsHandle = LootRollSettingsPool.Get(out LootRollSettings settings);
            settings.Player = this;
            settings.UsableAvatar = avatar.AvatarPrototype;
            settings.Level = avatar.CharacterLevel;

            const int MaxRollAttempts = 10;     // same as Craft()

            for (int i = 0; i < amount; i++)
            {
                LootRollResult rollResult = LootRollResult.NoRoll;

                for (int j = 0; j < MaxRollAttempts && rollResult != LootRollResult.Success; j++)
                {
                    resolver.SetContext(LootContext.Crafting, this);    // clears the previous results
                    rollResult = recipeProto.RecipeOutput.RollLootTable(settings, resolver);
                }

                if (rollResult != LootRollResult.Success)
                    return 0;

                using var craftSummaryHandle = LootResultSummaryPool.Get(out LootResultSummary craftSummary);
                resolver.FillLootResultSummary(craftSummary);

                if (i > 0 && CountStacks(summary.ItemSpecs, craftSummary.ItemSpecs) > CraftResultSlots)
                    return i;

                resolver.FillLootResultSummary(summary);
            }

            return amount;
        }

        private static int CountStacks(List<ItemSpec> itemSpecs, List<ItemSpec> addedItemSpecs)
        {
            Dictionary<(PrototypeId, PrototypeId, int), int> totals = new();

            foreach (ItemSpec itemSpec in itemSpecs)
                AddToTotals(itemSpec);

            foreach (ItemSpec itemSpec in addedItemSpecs)
                AddToTotals(itemSpec);

            int numStacks = 0;
            foreach (var kvp in totals)
            {
                int maxStacks = Math.Max(kvp.Key.Item1.As<ItemPrototype>()?.StackSettings?.MaxStacks ?? 1, 1);
                numStacks += (kvp.Value + maxStacks - 1) / maxStacks;
            }

            return numStacks;

            void AddToTotals(ItemSpec itemSpec)
            {
                var key = (itemSpec.ItemProtoRef, itemSpec.RarityProtoRef, itemSpec.ItemLevel);
                totals[key] = totals.GetValueOrDefault(key) + itemSpec.StackCount;
            }
        }

        /// <summary>
        /// Combines identical stackable items into as few stacks as possible.
        /// </summary>
        private static void MergeItemSpecStacks(List<ItemSpec> itemSpecs)
        {
            for (int i = 0; i < itemSpecs.Count; i++)
            {
                ItemSpec target = itemSpecs[i];
                int maxStacks = target.ItemProtoRef.As<ItemPrototype>()?.StackSettings?.MaxStacks ?? 1;
                if (maxStacks < 2)
                    continue;

                for (int j = i + 1; j < itemSpecs.Count && target.StackCount < maxStacks; j++)
                {
                    ItemSpec source = itemSpecs[j];
                    if (source.ItemProtoRef != target.ItemProtoRef || source.RarityProtoRef != target.RarityProtoRef || source.ItemLevel != target.ItemLevel)
                        continue;

                    int moved = Math.Min(maxStacks - target.StackCount, source.StackCount);
                    target.StackCount += moved;
                    source.StackCount -= moved;

                    if (source.StackCount <= 0)
                        itemSpecs.RemoveAt(j--);
                }
            }
        }

        private long LimitByCurrency(long amount, PropertyId currencyPropId, uint cost)
        {
            if (cost == 0)
                return amount;

            long owned = Properties[currencyPropId];
            return Math.Min(amount, Math.Max(owned, 0) / cost);
        }

        private void PayBulkCurrency(PropertyId currencyPropId, uint cost, int amount)
        {
            if (cost > 0)
                Properties.AdjustProperty((int)-(cost * (long)amount), currencyPropId);
        }

        private void SendCraftAmountMessage(string text)
        {
            Game.ChatManager?.SendChatFromCustomSystem(this, $"[Crafting] {text}", showSender: false);
        }
    }
}

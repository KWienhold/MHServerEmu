using System.Collections.Concurrent;
using MHServerEmu.Core.Extensions;
using MHServerEmu.Core.Logging;
using MHServerEmu.Games.Entities;
using MHServerEmu.Games.Entities.Avatars;
using MHServerEmu.Games.Entities.Inventories;
using MHServerEmu.Games.Entities.Items;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.Prototypes;
using MHServerEmu.Games.Loot;
using MHServerEmu.Games.Properties;

namespace MHServerEmu.Games.Bots
{
    /// <summary>
    /// Gives bot avatars gear that matches their level: a randomly rolled item for each unlocked gear slot.
    /// </summary>
    public static class BotGear
    {
        private static readonly Logger Logger = LogManager.CreateLogger();

        // Every equipment slot a player fills with items (costumes and team-up/pet slots are left out)
        private static readonly HashSet<EquipmentInvUISlot> EquipmentSlots = new()
        {
            EquipmentInvUISlot.Gear01, EquipmentInvUISlot.Gear02, EquipmentInvUISlot.Gear03, EquipmentInvUISlot.Gear04, EquipmentInvUISlot.Gear05,
            EquipmentInvUISlot.Artifact01, EquipmentInvUISlot.Artifact02, EquipmentInvUISlot.Artifact03, EquipmentInvUISlot.Artifact04,
            EquipmentInvUISlot.Medal, EquipmentInvUISlot.Relic, EquipmentInvUISlot.Insignia, EquipmentInvUISlot.Ring,
            EquipmentInvUISlot.Legendary, EquipmentInvUISlot.UruForged,
        };

        private const int MaxLevelsBehind = 3;     // Gear is replaced once it is this many levels below the avatar
        private const int MaxRollAttempts = 30;     // Item specs are cheap to roll, entities are only created for the best ones

        // Level each bot item was rolled for, by item database id
        private static readonly ConcurrentDictionary<ulong, int> RolledForLevel = new();

        // Item candidates for each avatar and gear slot, collected once (iterating all item prototypes is slow)
        private static readonly Dictionary<PrototypeId, Dictionary<EquipmentInvUISlot, List<PrototypeId>>> CandidateCache = new();
        private static readonly object CacheLock = new();

        private static readonly Dictionary<string, PrototypeId> Rarities = new(StringComparer.OrdinalIgnoreCase);
        private static bool _raritiesInitialized;

        /// <summary>
        /// Makes sure every unlocked gear slot of the avatar holds an item close to its current level.
        /// </summary>
        public static void UpdateGear(Player player, Avatar avatar)
        {
            AvatarPrototype avatarProto = avatar.AvatarPrototype;
            if (avatarProto == null || avatarProto.EquipmentInventories.IsNullOrEmpty())
                return;

            int level = avatar.CharacterLevel;
            int equipped = 0;

            // Item types already worn, so that e.g. the same artifact is not equipped twice
            HashSet<PrototypeId> wornItems = new();
            List<(AvatarEquipInventoryAssignmentPrototype, Inventory)> slotsToFill = new();

            foreach (AvatarEquipInventoryAssignmentPrototype assignment in avatarProto.EquipmentInventories)
            {
                if (assignment == null || EquipmentSlots.Contains(assignment.UISlot) == false)
                    continue;

                if (level < assignment.UnlocksAtCharacterLevel)
                    continue;

                Inventory inventory = avatar.GetInventoryByRef(assignment.Inventory.DataRef);
                if (inventory == null)
                    continue;

                Item currentItem = GetEquippedItem(avatar, inventory);
                if (currentItem != null && IsItemUpToDate(currentItem, level))
                {
                    wornItems.Add(currentItem.PrototypeDataRef);
                    continue;
                }

                inventory.DestroyContained();
                slotsToFill.Add((assignment, inventory));
            }

            foreach ((AvatarEquipInventoryAssignmentPrototype assignment, Inventory inventory) in slotsToFill)
            {
                if (EquipNewItem(player, avatar, inventory, assignment.UISlot, level, wornItems))
                    equipped++;
            }

            if (equipped > 0)
                Logger.Info($"UpdateGear(): Equipped {equipped} new items on bot avatar {avatar.PrototypeName} (level {level})");
        }

        private static Item GetEquippedItem(Avatar avatar, Inventory inventory)
        {
            foreach (var entry in inventory)
            {
                Item item = avatar.Game.EntityManager.GetEntity<Item>(entry.Id);
                if (item != null)
                    return item;
            }

            return null;
        }

        private static bool IsItemUpToDate(Item item, int level)
        {
            // Items with a fixed level are judged by the level they were rolled for, so they are not rerolled on every region change.
            // After a server restart this information is gone and such items are rolled once more.
            int itemLevel = RolledForLevel.TryGetValue(item.DatabaseUniqueId, out int rolledForLevel) ? rolledForLevel : item.ItemSpec.ItemLevel;
            return itemLevel <= level && itemLevel >= level - MaxLevelsBehind;
        }

        private static bool EquipNewItem(Player player, Avatar avatar, Inventory inventory, EquipmentInvUISlot slot, int level, HashSet<PrototypeId> wornItems)
        {
            List<PrototypeId> candidates = GetCandidates(avatar.AvatarPrototype, slot);
            if (candidates.Count == 0)
            {
                Logger.Debug($"EquipNewItem(): No items exist for {avatar.PrototypeName} in slot {slot}");
                return false;
            }

            Game game = avatar.Game;

            // Many candidates only drop at other levels or rarities. Gear comes in the rarity that fits the level,
            // other slots (medals, artifacts, insignias...) often exist only as uniques, so fall back to other rarities.
            PrototypeId rarityProtoRef = PrototypeId.Invalid;
            List<PrototypeId> droppable = null;
            foreach (PrototypeId rarityCandidate in GetRaritiesForLevel(level))
            {
                droppable = candidates.Where(itemProtoRef => wornItems.Contains(itemProtoRef) == false &&
                    IsDroppable(itemProtoRef, avatar.AvatarPrototype, level, rarityCandidate)).ToList();

                if (droppable.Count > 0)
                {
                    rarityProtoRef = rarityCandidate;
                    break;
                }
            }

            if (rarityProtoRef == PrototypeId.Invalid)
            {
                Logger.Debug($"EquipNewItem(): No item for {avatar.PrototypeName} in slot {slot} at level {level}");
                return false;
            }

            // Some items have a fixed level (many artifacts, relics, legendaries), so roll a few and try them closest to the bot's level first
            List<ItemSpec> specs = new();
            for (int attempt = 0; attempt < MaxRollAttempts; attempt++)
            {
                PrototypeId itemProtoRef = droppable[game.Random.Next(0, droppable.Count)];

                ItemSpec itemSpec = game.LootManager.CreateItemSpec(itemProtoRef, LootContext.Drop, player, level, rarityProtoRef);
                if (itemSpec == null)
                    continue;

                specs.Add(itemSpec);

                // A few good fits are enough
                if (specs.Count(spec => spec.ItemLevel <= level && spec.ItemLevel >= level - MaxLevelsBehind) >= 2)
                    break;
            }

            string lastFailure = "none";

            // Items above the bot's level may have a level requirement it does not meet, so lower levels win ties
            foreach (ItemSpec itemSpec in specs.OrderBy(spec => Math.Abs(spec.ItemLevel - level) * 2 + (spec.ItemLevel > level ? 1 : 0)))
            {
                using var settingsHandle = EntitySettingsPool.Get(out EntitySettings settings);
                settings.EntityRef = itemSpec.ItemProtoRef;
                settings.ItemSpec = itemSpec;

                if (game.EntityManager.CreateEntity(settings) is not Item item)
                    continue;

                // Checked up front, because a failed move logs an error
                InventoryResult canEquipResult = avatar.CanEquip(item, out PropertyEnum propertyRestriction);
                if (canEquipResult != InventoryResult.Success)
                {
                    lastFailure = $"{item.PrototypeName} level {itemSpec.ItemLevel}: {canEquipResult} {propertyRestriction}";
                    item.Destroy();
                    continue;
                }

                InventoryResult result = item.ChangeInventoryLocation(inventory);
                if (result != InventoryResult.Success)
                {
                    Logger.Debug($"EquipNewItem(): Failed to equip {item.PrototypeName} on {avatar.PrototypeName}: {result}");
                    item.Destroy();
                    continue;
                }

                wornItems.Add(itemSpec.ItemProtoRef);
                if (item.DatabaseUniqueId != 0)
                    RolledForLevel[item.DatabaseUniqueId] = level;

                Logger.Trace($"EquipNewItem(): {avatar.PrototypeName} {slot} = {item.PrototypeName} ({itemSpec.RarityProtoRef.GetNameFormatted()}, level {itemSpec.ItemLevel})");
                return true;
            }

            Logger.Debug($"EquipNewItem(): None of the {specs.Count} rolled items for {avatar.PrototypeName} in slot {slot} can be equipped at level {level} " +
                $"(levels {string.Join(",", specs.Select(spec => spec.ItemLevel).Distinct().Order())}, last: {lastFailure})");
            return false;
        }

        private static bool IsDroppable(PrototypeId itemProtoRef, AvatarPrototype avatarProto, int level, PrototypeId rarityProtoRef)
        {
            ItemPrototype itemProto = itemProtoRef.As<ItemPrototype>();
            if (itemProto == null)
                return false;

            // Use the item's own slot (artifacts all map to the first artifact slot but fit into any of them)
            EquipmentInvUISlot slot = itemProto.GetInventorySlotForAgent(avatarProto);

            using var filterArgsHandle = DropFilterArgumentsPool.Get(out DropFilterArguments filterArgs);
            DropFilterArguments.Initialize(filterArgs, itemProto, avatarProto.DataRef, level, rarityProtoRef, 0, slot, LootContext.Drop);
            return itemProto.IsDroppableForRestrictions(filterArgs, RestrictionTestFlags.Level | RestrictionTestFlags.Rarity | RestrictionTestFlags.UsableBy | RestrictionTestFlags.Slot);
        }

        private static List<PrototypeId> GetCandidates(AvatarPrototype avatarProto, EquipmentInvUISlot slot)
        {
            lock (CacheLock)
            {
                if (CandidateCache.TryGetValue(avatarProto.DataRef, out var slotDict) == false)
                {
                    slotDict = CollectCandidates(avatarProto);
                    CandidateCache.Add(avatarProto.DataRef, slotDict);
                }

                return slotDict.TryGetValue(GetCandidateKey(slot), out List<PrototypeId> list) ? list : new();
            }
        }

        private static Dictionary<EquipmentInvUISlot, List<PrototypeId>> CollectCandidates(AvatarPrototype avatarProto)
        {
            Dictionary<EquipmentInvUISlot, List<PrototypeId>> slotDict = new();

            foreach (PrototypeId itemProtoRef in GameDatabase.DataDirectory.IteratePrototypesInHierarchy<ItemPrototype>(PrototypeIterateFlags.NoAbstractApprovedOnly))
            {
                ItemPrototype itemProto = itemProtoRef.As<ItemPrototype>();
                if (itemProto == null || itemProto is CostumePrototype || itemProto.IsLiveTuningEnabled() == false)
                    continue;

                // Leave out developer test items and retired items (marked with a ZZZ prefix in the game data)
                string itemName = itemProtoRef.GetName();
                if (itemName.Contains("Test", StringComparison.OrdinalIgnoreCase) || itemName.Contains("ZZZ", StringComparison.Ordinal))
                    continue;

                if (itemProto.IsUsableByAgent(avatarProto) == false)
                    continue;

                EquipmentInvUISlot slot = GetCandidateKey(itemProto.GetInventorySlotForAgent(avatarProto));
                if (EquipmentSlots.Contains(slot) == false)
                    continue;

                if (slotDict.TryGetValue(slot, out List<PrototypeId> list) == false)
                {
                    list = new();
                    slotDict.Add(slot, list);
                }

                list.Add(itemProtoRef);
            }

            foreach (var kvp in slotDict)
                Logger.Debug($"CollectCandidates(): {avatarProto.DataRef.GetNameFormatted()} {kvp.Key}: {kvp.Value.Count} items, e.g. {string.Join(", ", kvp.Value.Take(5).Select(r => r.GetNameFormatted()))}");

            return slotDict;
        }

        /// <summary>
        /// Artifacts fit into any of the four artifact slots, so they share one candidate list.
        /// </summary>
        private static EquipmentInvUISlot GetCandidateKey(EquipmentInvUISlot slot)
        {
            return slot switch
            {
                EquipmentInvUISlot.Artifact02 or EquipmentInvUISlot.Artifact03 or EquipmentInvUISlot.Artifact04 => EquipmentInvUISlot.Artifact01,
                _ => slot,
            };
        }

        /// <summary>
        /// Returns rarities to try in order: green gear at low levels, blue from level 10 and purple from level 30
        /// (similar to what a player wears at that point), then lower rarities, and uniques last for slots that only have uniques.
        /// Cosmic items are left out, they are endgame loot.
        /// </summary>
        private static IEnumerable<PrototypeId> GetRaritiesForLevel(int level)
        {
            InitializeRarities();

            string[] order = level >= 30 ? ["R4Epic", "R3Rare", "R2Uncommon", "R1Common", "R6Unique"]
                           : level >= 10 ? ["R3Rare", "R2Uncommon", "R1Common", "R6Unique"]
                           : ["R2Uncommon", "R1Common", "R6Unique"];

            foreach (string name in order)
            {
                if (Rarities.TryGetValue(name, out PrototypeId rarityProtoRef))
                    yield return rarityProtoRef;
            }
        }

        private static void InitializeRarities()
        {
            lock (CacheLock)
            {
                if (_raritiesInitialized)
                    return;

                foreach (PrototypeId rarityProtoRef in GameDatabase.DataDirectory.IteratePrototypesInHierarchy<RarityPrototype>(PrototypeIterateFlags.NoAbstractApprovedOnly))
                    Rarities[rarityProtoRef.GetNameFormatted()] = rarityProtoRef;

                Logger.Debug($"InitializeRarities(): {string.Join(", ", Rarities.Keys)}");
                _raritiesInitialized = true;
            }
        }
    }
}

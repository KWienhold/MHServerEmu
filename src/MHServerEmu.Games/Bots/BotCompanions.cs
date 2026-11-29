using MHServerEmu.Core.Config;
using MHServerEmu.Core.Logging;
using MHServerEmu.Core.VectorMath;
using MHServerEmu.Games.Entities;
using MHServerEmu.Games.Entities.Avatars;
using MHServerEmu.Games.Entities.Inventories;
using MHServerEmu.Games.Entities.Items;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.Prototypes;
using MHServerEmu.Games.Loot;
using MHServerEmu.Games.Powers;
using MHServerEmu.Games.Properties;

namespace MHServerEmu.Games.Bots
{
    /// <summary>
    /// Gives bots their own team-up and vanity pet, like players who collected some.
    /// Each bot keeps the same companions for the same hero across sessions.
    /// </summary>
    public static class BotCompanions
    {
        private static readonly Logger Logger = LogManager.CreateLogger();

        private static readonly string[] ExcludedNames = { "zzz", "test" };

        private static readonly object CacheLock = new();
        private static List<PrototypeId> _teamUps;
        private static List<PrototypeId> _petItems;

        /// <summary>
        /// Makes sure the bot's avatar has its team-up summoned and its vanity pet out. Call regularly while the avatar is in the world.
        /// </summary>
        public static void Update(Player player, Avatar avatar)
        {
            if (avatar.IsInWorld == false || avatar.IsDead || avatar.IsExecutingPower)
                return;

            BotsConfig config = ConfigManager.Instance.GetConfig<BotsConfig>();
            Random random = GetCompanionRandom(player, avatar);

            // Roll both choices every time in the same order, so they stay the same for this bot and hero
            bool wantsTeamUp = random.NextSingle() < config.TeamUpChance;
            int teamUpRoll = random.Next();
            bool wantsPet = random.NextSingle() < config.VanityPetChance;
            int petRoll = random.Next();

            if (wantsPet)
                UpdateVanityPet(player, avatar, petRoll);

            if (wantsTeamUp)
                UpdateTeamUp(player, avatar, teamUpRoll);
        }

        private static Random GetCompanionRandom(Player player, Avatar avatar)
        {
            ulong seed = player.DatabaseUniqueId ^ (ulong)avatar.PrototypeDataRef;
            return new((int)(seed ^ (seed >> 32)));
        }

        #region Team-Ups

        private static void UpdateTeamUp(Player player, Avatar avatar, int roll)
        {
            if (avatar.Game.GameOptions.TeamUpSystemEnabled == false)
                return;

            List<PrototypeId> teamUps = GetTeamUps();
            if (teamUps.Count == 0)
                return;

            PrototypeId teamUpProtoRef = teamUps[roll % teamUps.Count];

            if (player.IsTeamUpAgentUnlocked(teamUpProtoRef) == false && player.UnlockTeamUpAgent(teamUpProtoRef, false) == false)
                return;

            Agent teamUp = avatar.CurrentTeamUpAgent;
            if (teamUp == null || teamUp.PrototypeDataRef != teamUpProtoRef)
            {
                if (teamUp != null && teamUp.IsInWorld)
                    avatar.DismissTeamUpAgent(false);

                avatar.SelectTeamUpAgent(teamUpProtoRef);
                teamUp = avatar.CurrentTeamUpAgent;
                if (teamUp == null)
                    return;

                Logger.Trace($"UpdateTeamUp(): {avatar.PrototypeName} of [{player}] picks team-up {teamUp.PrototypeName}");
            }

            if (teamUp.IsInWorld && teamUp.IsDead == false)
                return;

            // Summon it the way a player does, with the team-up power (it has a cooldown after the team-up dies)
            Power summonPower = avatar.GetPower(avatar.TeamUpPowerRef);
            if (summonPower == null)
                return;

            Vector3 position = avatar.RegionLocation.Position;
            if (avatar.CanActivatePower(summonPower, avatar.Id, position) != PowerUseResult.Success)
                return;

            PowerActivationSettings settings = new(avatar.Id, position, position);
            settings.PowerRandomSeed = avatar.Game.Random.Next(1, 10000);
            settings.FXRandomSeed = avatar.Game.Random.Next(1, 10000);

            PowerUseResult result = avatar.ActivatePower(summonPower.PrototypeDataRef, ref settings);
            Logger.Trace($"UpdateTeamUp(): {avatar.PrototypeName} of [{player}] summons {teamUp.PrototypeName}: {result}");
        }

        private static List<PrototypeId> GetTeamUps()
        {
            lock (CacheLock)
            {
                if (_teamUps != null)
                    return _teamUps;

                _teamUps = new();
                foreach (PrototypeId teamUpProtoRef in GameDatabase.DataDirectory.IteratePrototypesInHierarchy<AgentTeamUpPrototype>(PrototypeIterateFlags.NoAbstractApprovedOnly))
                {
                    AgentTeamUpPrototype teamUpProto = teamUpProtoRef.As<AgentTeamUpPrototype>();
                    if (teamUpProto == null || teamUpProto.IsLiveTuningEnabled() == false || IsExcluded(teamUpProtoRef))
                        continue;

                    _teamUps.Add(teamUpProtoRef);
                }

                Logger.Info($"GetTeamUps(): {_teamUps.Count} team-ups available for bots");
                return _teamUps;
            }
        }

        #endregion

        #region Vanity Pets

        private static void UpdateVanityPet(Player player, Avatar avatar, int roll)
        {
            Inventory petInventory = avatar.GetInventory(InventoryConvenienceLabel.PetItem);
            if (petInventory == null)
                return;

            Item petItem = petInventory.Count > 0 ? avatar.Game.EntityManager.GetEntity<Item>(petInventory.GetEntityInSlot(0)) : null;
            if (petItem == null)
            {
                petItem = EquipPetItem(player, avatar, petInventory, roll);
                if (petItem == null)
                    return;
            }

            // The pet item grants a toggled power that summons the vanity pet
            if (avatar.CurrentVanityPet != null)
                return;

            PrototypeId petPowerProtoRef = petItem.OnEquipPower != PrototypeId.Invalid ? petItem.OnEquipPower : petItem.OnUsePower;
            Power petPower = avatar.GetPower(petPowerProtoRef);
            if (petPower == null || (petPower.IsToggled() && petPower.IsToggledOn()))
                return;

            // Item powers have to name the item they come from
            Vector3 position = avatar.RegionLocation.Position;
            if (avatar.CanActivatePower(petPower, avatar.Id, position, PowerActivationSettingsFlags.None, petItem.Id) != PowerUseResult.Success)
                return;

            PowerActivationSettings settings = new(avatar.Id, position, position);
            settings.ItemSourceId = petItem.Id;
            settings.PowerRandomSeed = avatar.Game.Random.Next(1, 10000);
            settings.FXRandomSeed = avatar.Game.Random.Next(1, 10000);

            PowerUseResult result = avatar.ActivatePower(petPower.PrototypeDataRef, ref settings);
            Logger.Trace($"UpdateVanityPet(): {avatar.PrototypeName} of [{player}] calls its pet with {petPower.PrototypeDataRef.GetNameFormatted()}: {result}");
        }

        private static Item EquipPetItem(Player player, Avatar avatar, Inventory petInventory, int roll)
        {
            List<PrototypeId> petItems = GetPetItems();
            if (petItems.Count == 0)
                return null;

            Game game = avatar.Game;

            // Try the bot's own pet first, then a few others in case it cannot be equipped
            for (int i = 0; i < 5; i++)
            {
                PrototypeId petItemProtoRef = petItems[(roll + i) % petItems.Count];

                ItemSpec itemSpec = game.LootManager.CreateItemSpec(petItemProtoRef, LootContext.Drop, player, avatar.CharacterLevel);
                if (itemSpec == null)
                    continue;

                using var settingsHandle = EntitySettingsPool.Get(out EntitySettings settings);
                settings.EntityRef = petItemProtoRef;
                settings.ItemSpec = itemSpec;

                if (game.EntityManager.CreateEntity(settings) is not Item item)
                    continue;

                if (avatar.CanEquip(item, out PropertyEnum _) != InventoryResult.Success || item.ChangeInventoryLocation(petInventory) != InventoryResult.Success)
                {
                    item.Destroy();
                    continue;
                }

                Logger.Trace($"EquipPetItem(): {avatar.PrototypeName} of [{player}] gets pet {item.PrototypeName}");
                return item;
            }

            return null;
        }

        private static List<PrototypeId> GetPetItems()
        {
            lock (CacheLock)
            {
                if (_petItems != null)
                    return _petItems;

                _petItems = new();
                foreach (PrototypeId itemProtoRef in GameDatabase.DataDirectory.IteratePrototypesInHierarchy<ItemPrototype>(PrototypeIterateFlags.NoAbstractApprovedOnly))
                {
                    ItemPrototype itemProto = itemProtoRef.As<ItemPrototype>();
                    if (itemProto == null || itemProto.IsPetItem == false || itemProto.IsLiveTuningEnabled() == false || IsExcluded(itemProtoRef))
                        continue;

                    _petItems.Add(itemProtoRef);
                }

                Logger.Info($"GetPetItems(): {_petItems.Count} pet items available for bots");
                return _petItems;
            }
        }

        #endregion

        #region Talents

        /// <summary>
        /// Enables one talent in each talent group the hero has reached the level for. The picks stay the same for this bot and hero.
        /// Call before the avatar enters the world and again after level changes.
        /// </summary>
        public static void ChooseTalents(Player player, Avatar avatar)
        {
            if (ConfigManager.Instance.GetConfig<BotsConfig>().UseTalents == false)
                return;

            TalentGroupPrototype[] talentGroups = avatar.AvatarPrototype?.TalentGroups;
            if (talentGroups == null || talentGroups.Length == 0)
                return;

            int specIndex = avatar.GetPowerSpecIndexActive();

            // Separate rolls from companions and costume
            Random random = GetCompanionRandom(player, avatar);
            for (int i = 0; i < 8; i++)
                random.Next();

            int enabled = 0;
            foreach (TalentGroupPrototype group in talentGroups)
            {
                TalentEntryPrototype[] entries = group?.Talents;
                int roll = random.Next();
                if (entries == null || entries.Length == 0)
                    continue;

                // Keep whatever is already chosen in this group
                if (entries.Any(entry => entry != null && avatar.IsTalentPowerEnabledForSpec(entry.Talent, specIndex)))
                    continue;

                PrototypeId talentProtoRef = entries[roll % entries.Length]?.Talent ?? PrototypeId.Invalid;
                if (talentProtoRef == PrototypeId.Invalid)
                    continue;

                if (avatar.CanToggleTalentPower(talentProtoRef, specIndex, true, true) != CanToggleTalentResult.Success)
                    continue;

                if (avatar.EnableTalentPower(talentProtoRef, specIndex, true))
                    enabled++;
            }

            if (enabled > 0)
                Logger.Trace($"ChooseTalents(): {avatar.PrototypeName} of [{player}] picked {enabled} talents at level {avatar.CharacterLevel}");
        }

        #endregion

        #region Costumes

        private static readonly Dictionary<PrototypeId, List<PrototypeId>> CostumesByAvatar = new();

        /// <summary>
        /// Puts the bot's hero into one of its costumes (the default look counts as one of them).
        /// The choice stays the same for this bot and hero. Call before the avatar enters the world.
        /// </summary>
        public static void ChooseCostume(Player player, Avatar avatar)
        {
            if (ConfigManager.Instance.GetConfig<BotsConfig>().RandomCostumes == false)
                return;

            List<PrototypeId> costumes = GetCostumes(avatar.PrototypeDataRef);
            if (costumes.Count == 0)
                return;

            // Use a different roll than the companions, so costume and team-up are not linked
            Random random = GetCompanionRandom(player, avatar);
            random.Next();
            random.Next();
            random.Next();
            random.Next();

            // One extra option for the hero's default look
            int index = random.Next(0, costumes.Count + 1);
            PrototypeId costumeProtoRef = index < costumes.Count ? costumes[index] : PrototypeId.Invalid;

            if (avatar.EquippedCostumeRef == costumeProtoRef)
                return;

            avatar.ChangeCostume(costumeProtoRef);
            Logger.Trace($"ChooseCostume(): {avatar.PrototypeName} of [{player}] wears {(costumeProtoRef != PrototypeId.Invalid ? costumeProtoRef.GetNameFormatted() : "the default costume")}");
        }

        private static List<PrototypeId> GetCostumes(PrototypeId avatarProtoRef)
        {
            lock (CacheLock)
            {
                if (CostumesByAvatar.Count == 0)
                {
                    foreach (PrototypeId costumeProtoRef in GameDatabase.DataDirectory.IteratePrototypesInHierarchy<CostumePrototype>(PrototypeIterateFlags.NoAbstractApprovedOnly))
                    {
                        CostumePrototype costumeProto = costumeProtoRef.As<CostumePrototype>();
                        if (costumeProto == null || costumeProto.UsableBy == PrototypeId.Invalid || costumeProto.IsLiveTuningEnabled() == false || IsExcluded(costumeProtoRef))
                            continue;

                        if (CostumesByAvatar.TryGetValue(costumeProto.UsableBy, out List<PrototypeId> list) == false)
                        {
                            list = new();
                            CostumesByAvatar.Add(costumeProto.UsableBy, list);
                        }

                        list.Add(costumeProtoRef);
                    }

                    Logger.Info($"GetCostumes(): {CostumesByAvatar.Values.Sum(list => list.Count)} costumes for {CostumesByAvatar.Count} heroes available for bots");
                }

                return CostumesByAvatar.TryGetValue(avatarProtoRef, out List<PrototypeId> costumes) ? costumes : new();
            }
        }

        #endregion

        private static bool IsExcluded(PrototypeId protoRef)
        {
            string name = protoRef.GetName();
            return ExcludedNames.Any(excluded => name.Contains(excluded, StringComparison.OrdinalIgnoreCase));
        }
    }
}

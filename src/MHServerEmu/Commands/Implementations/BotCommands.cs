using MHServerEmu.Commands.Attributes;
using MHServerEmu.Core.Config;
using MHServerEmu.Games.Bots;
using MHServerEmu.Core.Network;
using MHServerEmu.DatabaseAccess;
using MHServerEmu.DatabaseAccess.Models;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.Prototypes;
using MHServerEmu.Games.Network;
using MHServerEmu.PlayerManagement.Bots;

namespace MHServerEmu.Commands.Implementations
{
    [CommandGroup("bot")]
    [CommandGroupDescription("Commands for adding AI-controlled bot heroes to your party.")]
    public class BotCommands : CommandGroup
    {
        private const PrototypeId ObsoleteAvatarProtoRef = (PrototypeId)6044485448390219466;   // zzzBrevikOLD.prototype

        [Command("add")]
        [CommandDescription("Adds a bot playing the specified hero to your party.")]
        [CommandUsage("bot add [hero]")]
        [CommandInvokerType(CommandInvokerType.Client)]
        [CommandParamCount(1)]
        public string Add(string[] @params, NetClient client)
        {
            PlayerConnection playerConnection = (PlayerConnection)client;

            if (ConfigManager.Instance.GetConfig<BotsConfig>().PlayersCanAddPartyBots == false &&
                client.FrontendClient is IDBAccountOwner accountOwner && accountOwner.Account.UserLevel < AccountUserLevel.Moderator)
            {
                return "Party bots are reserved for moderators and admins on this server.";
            }

            if (TryFindHero(@params[0], out PrototypeId avatarProtoRef, out string error) == false)
                return error;

            BotLoginManager.RequestLogin(playerConnection.Player.DatabaseUniqueId, avatarProtoRef);
            return $"{BotLoginManager.GetBotPlayerName(avatarProtoRef)} is on the way.";
        }

        [Command("remove")]
        [CommandDescription("Removes the bot playing the specified hero, or all of your bots.")]
        [CommandUsage("bot remove [hero|all]")]
        [CommandInvokerType(CommandInvokerType.Client)]
        [CommandParamCount(1)]
        public string Remove(string[] @params, NetClient client)
        {
            PlayerConnection playerConnection = (PlayerConnection)client;
            ulong leaderDbId = playerConnection.Player.DatabaseUniqueId;

            if (string.Equals(@params[0], "all", StringComparison.OrdinalIgnoreCase))
            {
                BotLoginManager.RequestLogout(leaderDbId, PrototypeId.Invalid);
                return "Removing all of your bots.";
            }

            if (TryFindHero(@params[0], out PrototypeId avatarProtoRef, out string error) == false)
                return error;

            BotLoginManager.RequestLogout(leaderDbId, avatarProtoRef);
            return $"Removing {BotLoginManager.GetBotPlayerName(avatarProtoRef)}.";
        }

        [Command("town")]
        [CommandDescription("Sets the number of town bots in the hub you are in (off = none, default = back to the config value).")]
        [CommandUsage("bot town [count|off|default]")]
        [CommandInvokerType(CommandInvokerType.Client)]
        [CommandUserLevel(AccountUserLevel.Admin)]
        public string Town(string[] @params, NetClient client)
        {
            return SetPopulation(@params, client, BotPopulationKind.Town);
        }

        [Command("tower")]
        [CommandDescription("Same as !bot town.")]
        [CommandUsage("bot tower [count|off|default]")]
        [CommandInvokerType(CommandInvokerType.Client)]
        [CommandUserLevel(AccountUserLevel.Admin)]
        public string Tower(string[] @params, NetClient client)
        {
            return SetPopulation(@params, client, BotPopulationKind.Town);
        }

        [Command("zone")]
        [CommandDescription("Sets the number of bots fighting in the public zone you are in (off = none, default = back to the config value).")]
        [CommandUsage("bot zone [count|off|default]")]
        [CommandInvokerType(CommandInvokerType.Client)]
        [CommandUserLevel(AccountUserLevel.Admin)]
        public string Zone(string[] @params, NetClient client)
        {
            return SetPopulation(@params, client, BotPopulationKind.Zone);
        }

        [Command("townfor")]
        [CommandDescription("Sets the number of town bots in the hub of the specified player (-1 = config value).")]
        [CommandUsage("bot townfor [playerName] [count]")]
        [CommandUserLevel(AccountUserLevel.Admin)]
        [CommandParamCount(2)]
        public string TownFor(string[] @params, NetClient client)
        {
            if (int.TryParse(@params[1], out int count) == false)
                return "Usage: !bot townfor [playerName] [count]";

            BotLoginManager.RequestPopulation(0, @params[0], BotPopulationKind.Town, count);
            return $"Requested {count} town bots for the hub of {@params[0]}.";
        }

        [Command("zonefor")]
        [CommandDescription("Sets the number of zone bots in the public zone of the specified player (-1 = config value).")]
        [CommandUsage("bot zonefor [playerName] [count]")]
        [CommandUserLevel(AccountUserLevel.Admin)]
        [CommandParamCount(2)]
        public string ZoneFor(string[] @params, NetClient client)
        {
            if (int.TryParse(@params[1], out int count) == false)
                return "Usage: !bot zonefor [playerName] [count]";

            BotLoginManager.RequestPopulation(0, @params[0], BotPopulationKind.Zone, count);
            return $"Requested {count} zone bots for the zone of {@params[0]}.";
        }

        [Command("list")]
        [CommandDescription("Lists the bots in your party and in the region you are in.")]
        [CommandUsage("bot list")]
        public string List(string[] @params, NetClient client)
        {
            ulong playerDbId = client is PlayerConnection playerConnection ? playerConnection.Player.DatabaseUniqueId : 0;
            ulong regionId = client is PlayerConnection connection ? connection.Player.GetRegion()?.Id ?? 0 : 0;

            List<BotStatus> statuses = BotStatusRegistry.GetAll();
            if (statuses.Count == 0)
                return "No bots are online.";

            // The server console sees every bot
            IEnumerable<BotStatus> party = statuses.Where(status => playerDbId == 0 || status.LeaderDbId == playerDbId);
            IEnumerable<BotStatus> here = statuses.Where(status => playerDbId != 0 && status.LeaderDbId != playerDbId && status.RegionId == regionId);

            List<string> lines = new();
            foreach (BotStatus status in party.OrderBy(status => status.Name))
                lines.Add(status.ToString());

            int hereCount = here.Count();
            if (hereCount > 0)
            {
                lines.Add($"Here: {hereCount} other bots");
                foreach (BotStatus status in here.OrderBy(status => status.Name).Take(20))
                    lines.Add(status.ToString());
            }

            if (lines.Count == 0)
                return $"You have no bots. {statuses.Count} bots are online elsewhere.";

            return string.Join("\n", lines);
        }

        private static string SetPopulation(string[] @params, NetClient client, BotPopulationKind kind)
        {
            PlayerConnection playerConnection = (PlayerConnection)client;
            string kindName = kind == BotPopulationKind.Town ? "town" : "zone";

            int count = BotLoginManager.GetConfiguredCount(kind);
            if (count <= 0)
                count = kind == BotPopulationKind.Town ? 8 : 5;

            if (@params.Length > 0)
            {
                if (string.Equals(@params[0], "off", StringComparison.OrdinalIgnoreCase))
                    count = 0;
                else if (string.Equals(@params[0], "default", StringComparison.OrdinalIgnoreCase))
                    count = -1;
                else if (int.TryParse(@params[0], out int parsedCount))
                    count = Math.Clamp(parsedCount, 0, BotLoginManager.MaxPopulationBots);
                else
                    return $"Usage: !bot {kindName} [count|off|default]";
            }

            RegionBehavior? behavior = playerConnection.Player.GetRegion()?.Behavior;
            if (kind == BotPopulationKind.Town && behavior != RegionBehavior.Town)
                return "Town bots only live in hubs like Avengers Tower.";
            if (kind == BotPopulationKind.Zone && behavior != RegionBehavior.PublicCombatZone)
                return "Zone bots only fight in public zones like Midtown.";

            BotLoginManager.RequestPopulation(playerConnection.Player.DatabaseUniqueId, null, kind, count);

            if (count < 0)
                return $"Using the configured number of {kindName} bots here again ({BotLoginManager.GetConfiguredCount(kind)}).";

            return count > 0 ? $"{count} {kindName} bots here from now on." : $"No {kindName} bots here from now on.";
        }

        [Command("testplayer")]
        [CommandDescription("Test helper: lets the specified bot count as a real player for hub/zone population and remembered parties.")]
        [CommandUsage("bot testplayer [botName] [on|off]")]
        [CommandUserLevel(AccountUserLevel.Admin)]
        [CommandParamCount(2)]
        public string TestPlayer(string[] @params, NetClient client)
        {
            bool enable = string.Equals(@params[1], "on", StringComparison.OrdinalIgnoreCase);
            BotLoginManager.SetTestPlayer(@params[0], enable);
            return $"{@params[0]} {(enable ? "counts" : "no longer counts")} as a real player.";
        }

        [Command("chattest")]
        [CommandDescription("Delivers a chat message to the bots as if the specified player wrote it (room: say, local, party or tell:<botName>).")]
        [CommandUsage("bot chattest [fromPlayer] [room] [text...]")]
        [CommandUserLevel(AccountUserLevel.Admin)]
        [CommandParamCount(3)]
        public string ChatTest(string[] @params, NetClient client)
        {
            string room = @params[1];
            string tellTarget = room.StartsWith("tell:", StringComparison.OrdinalIgnoreCase) ? room[5..] : null;
            string text = string.Join(' ', @params.Skip(2));

            BotLoginManager.InjectChat(@params[0], tellTarget != null ? "tell" : room, text, tellTarget);
            return $"Injected chat from {@params[0]} ({room}): {text}";
        }

        [Command("spawn")]
        [CommandDescription("Logs in a free bot without a leader that fights on its own at the specified start target.")]
        [CommandUsage("bot spawn [hero] [startTarget] [level]")]
        [CommandUserLevel(AccountUserLevel.Admin)]
        [CommandParamCount(2)]
        public string Spawn(string[] @params, NetClient client)
        {
            if (TryFindHero(@params[0], out PrototypeId avatarProtoRef, out string error) == false)
                return error;

            if (TryFindStartTarget(@params[1], out PrototypeId startTargetProtoRef, out error) == false)
                return error;

            int level = 30;
            if (@params.Length > 2 && int.TryParse(@params[2], out int parsedLevel))
                level = Math.Clamp(parsedLevel, 1, 60);

            BotLoginManager.RequestFreeLogin(avatarProtoRef, startTargetProtoRef, level);
            return $"Spawning free bot {BotLoginManager.GetBotPlayerName(avatarProtoRef)} at {startTargetProtoRef.GetNameFormatted()}.";
        }

        [Command("addfor")]
        [CommandDescription("Adds a bot playing the specified hero to the party of the specified player.")]
        [CommandUsage("bot addfor [playerName] [hero]")]
        [CommandUserLevel(AccountUserLevel.Admin)]
        [CommandParamCount(2)]
        public string AddFor(string[] @params, NetClient client)
        {
            if (TryFindHero(@params[1], out PrototypeId avatarProtoRef, out string error) == false)
                return error;

            BotLoginManager.RequestLogin(@params[0], avatarProtoRef);
            return $"{BotLoginManager.GetBotPlayerName(avatarProtoRef)} is on the way to {@params[0]}.";
        }

        [Command("removeall")]
        [CommandDescription("Logs out every bot on the server.")]
        [CommandUsage("bot removeall")]
        [CommandUserLevel(AccountUserLevel.Admin)]
        public string RemoveAll(string[] @params, NetClient client)
        {
            BotLoginManager.RequestLogout(ulong.MaxValue, PrototypeId.Invalid);
            return "Removing all bots.";
        }

        [Command("removefree")]
        [CommandDescription("Logs out all free bots (bots without a leader).")]
        [CommandUsage("bot removefree")]
        [CommandUserLevel(AccountUserLevel.Admin)]
        public string RemoveFree(string[] @params, NetClient client)
        {
            BotLoginManager.RequestLogout(0, PrototypeId.Invalid);
            return "Removing all free bots.";
        }

        [Command("targets")]
        [CommandDescription("Lists start targets for free bots matching the specified filter.")]
        [CommandUsage("bot targets [filter]")]
        [CommandUserLevel(AccountUserLevel.Admin)]
        [CommandParamCount(1)]
        public string Targets(string[] @params, NetClient client)
        {
            List<string> names = new();
            foreach (PrototypeId targetProtoRef in GameDatabase.DataDirectory.IteratePrototypesInHierarchy<RegionConnectionTargetPrototype>(PrototypeIterateFlags.NoAbstractApprovedOnly))
            {
                string name = targetProtoRef.GetName();
                if (name.Contains(@params[0], StringComparison.OrdinalIgnoreCase))
                    names.Add(name);
            }

            if (names.Count == 0)
                return $"No start targets found matching '{@params[0]}'.";

            names.Sort(StringComparer.OrdinalIgnoreCase);
            return string.Join("\n", names.Take(40));
        }

        [Command("heroes")]
        [CommandDescription("Lists heroes bots can play, optionally filtered by name.")]
        [CommandUsage("bot heroes [filter]")]
        public string Heroes(string[] @params, NetClient client)
        {
            string filter = @params.Length > 0 ? @params[0] : string.Empty;

            List<string> names = new();
            foreach (PrototypeId avatarProtoRef in IterateHeroes())
            {
                string name = GetHeroName(avatarProtoRef);
                if (name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    names.Add(name);
            }

            if (names.Count == 0)
                return $"No heroes found matching '{filter}'.";

            names.Sort(StringComparer.OrdinalIgnoreCase);
            return string.Join(", ", names);
        }

        private static IEnumerable<PrototypeId> IterateHeroes()
        {
            foreach (PrototypeId avatarProtoRef in GameDatabase.DataDirectory.IteratePrototypesInHierarchy<AvatarPrototype>(PrototypeIterateFlags.NoAbstractApprovedOnly))
            {
                if (avatarProtoRef != ObsoleteAvatarProtoRef)
                    yield return avatarProtoRef;
            }
        }

        private static string GetHeroName(PrototypeId avatarProtoRef)
        {
            return Path.GetFileNameWithoutExtension(avatarProtoRef.GetName());
        }

        private static bool TryFindStartTarget(string pattern, out PrototypeId startTargetProtoRef, out string error)
        {
            startTargetProtoRef = PrototypeId.Invalid;
            error = string.Empty;

            List<PrototypeId> matches = new();
            foreach (PrototypeId targetProtoRef in GameDatabase.DataDirectory.IteratePrototypesInHierarchy<RegionConnectionTargetPrototype>(PrototypeIterateFlags.NoAbstractApprovedOnly))
            {
                string name = Path.GetFileNameWithoutExtension(targetProtoRef.GetName());
                if (string.Equals(name, pattern, StringComparison.OrdinalIgnoreCase))
                {
                    startTargetProtoRef = targetProtoRef;
                    return true;
                }

                if (name.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                    matches.Add(targetProtoRef);
            }

            if (matches.Count == 1)
            {
                startTargetProtoRef = matches[0];
                return true;
            }

            error = matches.Count == 0
                ? $"No start target found matching '{pattern}'."
                : $"Several start targets match '{pattern}': {string.Join(", ", matches.Take(10).Select(m => Path.GetFileNameWithoutExtension(m.GetName())))}";

            return false;
        }

        private static bool TryFindHero(string pattern, out PrototypeId avatarProtoRef, out string error)
        {
            avatarProtoRef = PrototypeId.Invalid;
            error = string.Empty;

            List<PrototypeId> matches = new();
            foreach (PrototypeId heroRef in IterateHeroes())
            {
                string name = GetHeroName(heroRef);

                // An exact match always wins (e.g. "Thor" vs "ThorJaneFoster")
                if (string.Equals(name, pattern, StringComparison.OrdinalIgnoreCase))
                {
                    avatarProtoRef = heroRef;
                    return true;
                }

                if (name.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                    matches.Add(heroRef);
            }

            if (matches.Count == 1)
            {
                avatarProtoRef = matches[0];
                return true;
            }

            error = matches.Count == 0
                ? $"No hero found matching '{pattern}'. Type !bot heroes for a list."
                : $"Several heroes match '{pattern}': {string.Join(", ", matches.Select(GetHeroName))}";

            return false;
        }
    }
}

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json;
using MHServerEmu.Core.Config;
using MHServerEmu.Core.Helpers;
using MHServerEmu.Core.System.Time;
using MHServerEmu.DatabaseAccess.Models;
using MHServerEmu.Games.Bots;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.Prototypes;
using MHServerEmu.PlayerManagement.Players;
using MHServerEmu.PlayerManagement.Regions;

namespace MHServerEmu.PlayerManagement.Bots
{
    public enum BotPopulationKind
    {
        Town,
        Zone,
    }

    /// <summary>
    /// Keeps hubs and public combat zones populated with hosted bots and brings back remembered party bots.
    /// </summary>
    public partial class BotLoginManager
    {
        public const int MaxPopulationBots = 20;
        private const int MaxSpawnsPerUpdate = 4;   // Spread logins out a little

        private static readonly ConcurrentQueue<PopulationRequest> PopulationRequests = new();

        private readonly Dictionary<ulong, int> _regionCountOverrides = new();      // Region instance id => count set by command
        private readonly Dictionary<ulong, DateTime> _regionLastPlayerTime = new();
        private readonly Dictionary<ulong, DateTime> _regionNextRotationTime = new();
        private readonly HashSet<ulong> _restoredPartyPlayers = new();
        private CooldownTimer _populationTimer = new(TimeSpan.FromSeconds(5));

        private static BotsConfig Config { get => ConfigManager.Instance.GetConfig<BotsConfig>(); }

        // Test helper: bots that count as real players (for headless tests of the population and remembered parties)
        private static readonly ConcurrentDictionary<string, bool> TestPlayerNames = new(StringComparer.OrdinalIgnoreCase);

        public static void SetTestPlayer(string playerName, bool isTestPlayer)
        {
            if (isTestPlayer)
                TestPlayerNames[playerName] = true;
            else
                TestPlayerNames.TryRemove(playerName, out _);
        }

        private static bool CountsAsPlayer(PlayerHandle player)
        {
            return player.Client is not BotFrontendClient || TestPlayerNames.ContainsKey(player.PlayerName);
        }

        /// <summary>
        /// Sets the number of town or zone bots in the region instance the host is in (0 removes them, -1 goes back to the config value).
        /// </summary>
        public static void RequestPopulation(ulong hostDbId, string hostName, BotPopulationKind kind, int count)
        {
            PopulationRequests.Enqueue(new(hostDbId, hostName, kind, Math.Clamp(count, -1, MaxPopulationBots)));
        }

        public static int GetConfiguredCount(BotPopulationKind kind)
        {
            return kind == BotPopulationKind.Town ? Config.TownBotsPerHub : Config.ZoneBotsPerZone;
        }

        private void UpdatePopulation()
        {
            while (PopulationRequests.TryDequeue(out PopulationRequest request))
                ProcessPopulationRequest(request);

            if (_populationTimer.Check() == false)
                return;

            DateTime now = DateTime.UtcNow;

            // Regions with real players in them
            Dictionary<ulong, (PlayerHandle Player, RegionHandle Region)> humanRegions = new();
            bool anyHumanOnline = false;

            foreach (PlayerHandle player in _playerManager.ClientManager.Players)
            {
                if (CountsAsPlayer(player) == false)
                    continue;

                anyHumanOnline = true;

                if (player.State != PlayerHandleState.InGame)
                    continue;

                RestoreRememberedParty(player);

                RegionHandle region = player.ActualRegion;
                if (region == null)
                    continue;

                _regionLastPlayerTime[region.Id] = now;
                humanRegions.TryAdd(region.Id, (player, region));
            }

            ForgetOfflinePlayers();

            // Nobody is online: the bots go home, too
            if (anyHumanOnline == false)
            {
                foreach (PlayerHandle player in _playerManager.ClientManager.Players)
                {
                    if (player.Client is BotFrontendClient botClient && botClient.IsHostedBot && botClient.IsConnected)
                    {
                        Logger.Info($"UpdatePopulation(): No players online, logging out [{botClient}]");
                        botClient.Disconnect();
                    }
                }

                return;
            }

            // Fill the regions players are in
            foreach (var (player, region) in humanRegions.Values)
                EnsurePopulation(player, region, now);

            // Regions nobody has visited for a while give their bots back
            TimeSpan emptyTime = TimeSpan.FromMinutes(Math.Max(Config.EmptyRegionMinutes, 0.5f));
            foreach (PlayerHandle player in _playerManager.ClientManager.Players)
            {
                if (player.Client is not BotFrontendClient botClient || botClient.IsHostedBot == false || botClient.IsConnected == false)
                    continue;

                if (_regionLastPlayerTime.TryGetValue(botClient.PopulationRegionId, out DateTime lastPlayerTime) && now - lastPlayerTime < emptyTime)
                    continue;

                Logger.Info($"UpdatePopulation(): Nobody has been in the region of [{botClient}] for a while, logging out");
                botClient.Disconnect();
            }
        }

        private void ProcessPopulationRequest(in PopulationRequest request)
        {
            PlayerHandle host = request.HostName != null
                ? _playerManager.ClientManager.GetPlayer(request.HostName)
                : _playerManager.ClientManager.GetPlayer(request.HostDbId);

            if (host == null || host.State != PlayerHandleState.InGame || host.ActualRegion == null)
            {
                Logger.Warn($"ProcessPopulationRequest(): Host {request.HostName ?? $"0x{request.HostDbId:X}"} is not in a region");
                return;
            }

            RegionHandle region = host.ActualRegion;
            if (GetPopulationKind(region) != request.Kind)
            {
                Logger.Warn($"ProcessPopulationRequest(): Region {region} of [{host}] does not take {request.Kind} bots");
                return;
            }

            if (request.Count < 0)
                _regionCountOverrides.Remove(region.Id);
            else
                _regionCountOverrides[region.Id] = request.Count;

            Logger.Info($"ProcessPopulationRequest(): {request.Kind} bots in {region} set to {(request.Count < 0 ? "config value" : request.Count)} by [{host}]");
            EnsurePopulation(host, region, DateTime.UtcNow);
        }

        private static BotPopulationKind? GetPopulationKind(RegionHandle region)
        {
            return region.Prototype?.Behavior switch
            {
                RegionBehavior.Town => BotPopulationKind.Town,
                RegionBehavior.PublicCombatZone => BotPopulationKind.Zone,
                _ => null,
            };
        }

        /// <summary>
        /// Logs hosted bots in or out until the region instance has the number it should have.
        /// </summary>
        private void EnsurePopulation(PlayerHandle host, RegionHandle region, DateTime now)
        {
            BotPopulationKind? kind = GetPopulationKind(region);
            if (kind == null)
                return;

            int desired = _regionCountOverrides.TryGetValue(region.Id, out int overrideCount) ? overrideCount : GetConfiguredCount(kind.Value);
            desired = Math.Clamp(desired, 0, MaxPopulationBots);

            List<BotFrontendClient> regionBots = new();
            HashSet<PrototypeId> usedHeroes = new();
            HashSet<ulong> loggedInAccounts = new();
            foreach (PlayerHandle player in _playerManager.ClientManager.Players)
            {
                loggedInAccounts.Add(player.PlayerDbId);

                if (player.Client is not BotFrontendClient botClient)
                    continue;

                usedHeroes.Add(botClient.AvatarProtoRef);
                if (botClient.IsHostedBot && botClient.IsConnected && botClient.PopulationRegionId == region.Id)
                    regionBots.Add(botClient);
            }

            // Too many: send the last ones home
            for (int i = regionBots.Count - 1; i >= desired; i--)
            {
                Logger.Info($"EnsurePopulation(): Logging out [{regionBots[i]}] from {region}");
                regionBots[i].Disconnect();
                regionBots.RemoveAt(i);
            }

            // Now and then somebody leaves (and is replaced on the next update)
            float rotationMinutes = Config.TownRotationMinutes;
            if (rotationMinutes > 0f && regionBots.Count > 0 && regionBots.Count >= desired)
            {
                if (_regionNextRotationTime.TryGetValue(region.Id, out DateTime nextRotation) == false)
                {
                    _regionNextRotationTime[region.Id] = now + GetRotationDelay(rotationMinutes);
                }
                else if (now >= nextRotation)
                {
                    _regionNextRotationTime[region.Id] = now + GetRotationDelay(rotationMinutes);
                    BotFrontendClient leaving = regionBots[Random.Shared.Next(0, regionBots.Count)];
                    Logger.Info($"EnsurePopulation(): [{leaving}] leaves {region} (rotation)");
                    leaving.Disconnect();
                    return;
                }
            }

            int spawnCount = Math.Min(desired - regionBots.Count, MaxSpawnsPerUpdate);
            if (spawnCount <= 0)
                return;

            PrototypeId startTargetProtoRef = FindStartTarget(region.RegionProtoRef);

            List<PrototypeId> heroes = IterateTownBotHeroes().Where(hero => usedHeroes.Contains(hero) == false).ToList();
            Random.Shared.Shuffle(CollectionsMarshal.AsSpan(heroes));

            List<string> names = GetTownBotNames().ToList();
            Random.Shared.Shuffle(CollectionsMarshal.AsSpan(names));

            bool isZone = kind == BotPopulationKind.Zone;
            int heroIndex = 0;
            foreach (string name in names)
            {
                if (spawnCount <= 0 || heroIndex >= heroes.Count)
                    break;

                string email = $"town.{name.ToLowerInvariant()}@{BotEmailDomain}";
                if (GetOrCreateAccount(email, name, out DBAccount account) == false)
                    continue;

                if (loggedInAccounts.Contains((ulong)account.Id))
                    continue;

                // Town bots are mostly high level, like a hub late in the game's life.
                // Zone bots match their host's level once they arrive (level 0).
                int level = isZone ? 0 : (Random.Shared.Next(0, 3) == 0 ? Random.Shared.Next(10, 60) : 60);
                PrototypeId heroProtoRef = heroes[heroIndex++];

                BotFrontendClient client = new(account, 0, heroProtoRef, level)
                {
                    HostDbId = host.PlayerDbId,
                    IsZoneBot = isZone,
                    PopulationRegionId = region.Id,
                };

                if (LogInBotClient(client, account) == false)
                    continue;

                // Player data is loaded when the client is added, so the start target has to be set afterwards.
                if (startTargetProtoRef != PrototypeId.Invalid)
                    account.Player.StartTarget = (long)startTargetProtoRef;

                Logger.Info($"EnsurePopulation(): [{client}] logged in as {heroProtoRef.GetNameFormatted()} (level {(level > 0 ? level.ToString() : "of the host")}) for {region}");
                spawnCount--;
            }
        }

        private static TimeSpan GetRotationDelay(float minutes)
        {
            return TimeSpan.FromMinutes(minutes * (0.5 + Random.Shared.NextDouble()));
        }

        #region Remembered Parties

        private static readonly object PartyStoreLock = new();
        private static Dictionary<ulong, List<ulong>> _partyStore;

        private static string PartyStorePath { get => Path.Combine(FileHelper.DataDirectory, Config.PartyFile); }

        private static Dictionary<ulong, List<ulong>> GetPartyStore()
        {
            if (_partyStore != null)
                return _partyStore;

            _partyStore = new();
            try
            {
                if (File.Exists(PartyStorePath))
                    _partyStore = JsonSerializer.Deserialize<Dictionary<ulong, List<ulong>>>(File.ReadAllText(PartyStorePath)) ?? new();
            }
            catch (Exception e)
            {
                Logger.Warn($"GetPartyStore(): Failed to load {PartyStorePath}: {e.Message}");
            }

            return _partyStore;
        }

        private static void SavePartyStore()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PartyStorePath));
                File.WriteAllText(PartyStorePath, JsonSerializer.Serialize(_partyStore, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception e)
            {
                Logger.Warn($"SavePartyStore(): Failed to save {PartyStorePath}: {e.Message}");
            }
        }

        private static void RememberPartyBot(ulong leaderDbId, PrototypeId avatarProtoRef)
        {
            if (Config.RememberParty == false)
                return;

            lock (PartyStoreLock)
            {
                Dictionary<ulong, List<ulong>> store = GetPartyStore();
                if (store.TryGetValue(leaderDbId, out List<ulong> heroes) == false)
                {
                    heroes = new();
                    store.Add(leaderDbId, heroes);
                }

                if (heroes.Contains((ulong)avatarProtoRef))
                    return;

                heroes.Add((ulong)avatarProtoRef);
                SavePartyStore();
            }
        }

        private static void ForgetPartyBot(ulong leaderDbId, PrototypeId avatarProtoRef)
        {
            if (Config.RememberParty == false)
                return;

            lock (PartyStoreLock)
            {
                Dictionary<ulong, List<ulong>> store = GetPartyStore();
                if (store.TryGetValue(leaderDbId, out List<ulong> heroes) == false)
                    return;

                if (avatarProtoRef == PrototypeId.Invalid)
                    store.Remove(leaderDbId);
                else
                    heroes.Remove((ulong)avatarProtoRef);

                SavePartyStore();
            }
        }

        /// <summary>
        /// Calls the player's remembered party bots once after logging in.
        /// </summary>
        private void RestoreRememberedParty(PlayerHandle player)
        {
            if (_restoredPartyPlayers.Add(player.PlayerDbId) == false)
                return;

            if (Config.RememberParty == false)
                return;

            List<ulong> heroes;
            lock (PartyStoreLock)
            {
                if (GetPartyStore().TryGetValue(player.PlayerDbId, out List<ulong> storedHeroes) == false || storedHeroes.Count == 0)
                    return;

                heroes = new(storedHeroes);
            }

            Logger.Info($"RestoreRememberedParty(): Calling {heroes.Count} remembered bots for [{player}]");
            foreach (ulong hero in heroes)
                LoginRequests.Enqueue(new(player.PlayerDbId, null, (PrototypeId)hero, PrototypeId.Invalid, 0));
        }

        private void ForgetOfflinePlayers()
        {
            _restoredPartyPlayers.RemoveWhere(dbId => _playerManager.ClientManager.GetPlayer(dbId) == null);
        }

        #endregion

        private readonly struct PopulationRequest(ulong hostDbId, string hostName, BotPopulationKind kind, int count)
        {
            public readonly ulong HostDbId = hostDbId;
            public readonly string HostName = hostName;
            public readonly BotPopulationKind Kind = kind;
            public readonly int Count = count;
        }
    }
}

using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Gazillion;
using MHServerEmu.Core.Config;
using MHServerEmu.Core.Helpers;
using MHServerEmu.Core.Logging;
using MHServerEmu.Core.Memory;
using MHServerEmu.Core.Network;
using MHServerEmu.Core.System.Time;
using MHServerEmu.DatabaseAccess.Models;
using MHServerEmu.Games.Bots;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.Prototypes;
using MHServerEmu.PlayerManagement.Matchmaking;
using MHServerEmu.PlayerManagement.Players;
using MHServerEmu.PlayerManagement.Regions;

namespace MHServerEmu.PlayerManagement.Bots
{
    /// <summary>
    /// Logs bot players in and out on behalf of their leader. Requests are thread-safe and processed on the player manager thread.
    /// </summary>
    public partial class BotLoginManager
    {
        private const string BotEmailDomain = "bots.local";
        private const int MaxPlayerNameLength = 16;

        private static readonly Logger Logger = LogManager.CreateLogger();

        private static readonly ConcurrentQueue<BotLoginRequest> LoginRequests = new();
        private static readonly ConcurrentQueue<BotLogoutRequest> LogoutRequests = new();
        // Fallback player-like names for town bots when the name list file is missing
        private static readonly string[] DefaultTownBotNames =
        {
            "NightOwl42", "IronBrewer", "SkyTinker", "QuietStorm", "RedComet7", "PixelPaladin", "MossyKnight", "LunaFrost",
            "GammaGrump", "VelvetJab", "TinCanTitan", "SolarSprout", "NoodleNinja", "CobaltCrow", "MapleMauler", "FuzzyLaser",
            "OldManRiver", "AstroBean", "CrimsonKite", "ZephyrZed", "BlitzBiscuit", "HexHarbor", "RustyRaptor", "EchoVandal",
        };

        private static string[] _townBotNames;

        /// <summary>
        /// Loads the town bot names from the name list file in the Data directory (one name per line, # for comments).
        /// </summary>
        private static string[] GetTownBotNames()
        {
            if (_townBotNames != null)
                return _townBotNames;

            string fileName = ConfigManager.Instance.GetConfig<BotsConfig>().NameListFile;
            string path = Path.Combine(FileHelper.DataDirectory, fileName);

            List<string> names = new();
            if (File.Exists(path))
            {
                foreach (string line in File.ReadAllLines(path))
                {
                    string name = line.Trim();
                    if (name.Length == 0 || name.StartsWith('#'))
                        continue;

                    if (name.Length < 3 || name.Length > MaxPlayerNameLength || name.All(char.IsLetterOrDigit) == false)
                    {
                        Logger.Warn($"GetTownBotNames(): Skipping invalid name '{name}' in {fileName}");
                        continue;
                    }

                    names.Add(name);
                }
            }
            else
            {
                Logger.Warn($"GetTownBotNames(): Name list {path} not found, using the built-in names");
            }

            _townBotNames = names.Count > 0 ? names.Distinct(StringComparer.OrdinalIgnoreCase).ToArray() : DefaultTownBotNames;
            Logger.Info($"GetTownBotNames(): Loaded {_townBotNames.Length} town bot names");
            return _townBotNames;
        }

        private static readonly string[] ExcludedHeroNames = { "zzz", "test" };

        private readonly PlayerManagerService _playerManager;

        private CooldownTimer _partyCheckTimer = new(TimeSpan.FromSeconds(5));
        private CooldownTimer _matchInviteCheckTimer = new(TimeSpan.FromSeconds(1));

        public BotLoginManager(PlayerManagerService playerManager)
        {
            _playerManager = playerManager;
        }

        /// <summary>
        /// Requests a bot playing the specified hero to log in and join the leader's party.
        /// </summary>
        public static void RequestLogin(ulong leaderDbId, PrototypeId avatarProtoRef)
        {
            LoginRequests.Enqueue(new(leaderDbId, null, avatarProtoRef, PrototypeId.Invalid, 0));
        }

        /// <summary>
        /// Requests a bot playing the specified hero to log in and follow the player with the specified name.
        /// </summary>
        public static void RequestLogin(string leaderName, PrototypeId avatarProtoRef)
        {
            LoginRequests.Enqueue(new(0, leaderName, avatarProtoRef, PrototypeId.Invalid, 0));
        }

        /// <summary>
        /// Requests a free bot without a leader that starts at the specified region connection target and fights on its own.
        /// </summary>
        public static void RequestFreeLogin(PrototypeId avatarProtoRef, PrototypeId startTargetProtoRef, int level)
        {
            LoginRequests.Enqueue(new(0, null, avatarProtoRef, startTargetProtoRef, level));
        }

        /// <summary>
        /// Test helper: delivers a chat message to every bot as if the specified player had written it in the specified room ("tell" for a tell to the named bot).
        /// </summary>
        public static void InjectChat(string fromPlayerName, string room, string text, string tellTarget)
        {
            ChatMessageInjections.Enqueue((fromPlayerName, room, text, tellTarget));
        }

        private static readonly ConcurrentQueue<(string From, string Room, string Text, string TellTarget)> ChatMessageInjections = new();

        private void ProcessChatInjections()
        {
            while (ChatMessageInjections.TryDequeue(out var injection))
            {
                ChatMessage theMessage = ChatMessage.CreateBuilder().SetBody(injection.Text).Build();

                foreach (PlayerHandle player in _playerManager.ClientManager.Players)
                {
                    if (player.Client is not BotFrontendClient botClient)
                        continue;

                    if (injection.TellTarget != null)
                    {
                        if (string.Equals(botClient.Account.PlayerName, injection.TellTarget, StringComparison.OrdinalIgnoreCase))
                        {
                            botClient.SendMessage(2, ChatTellMessage.CreateBuilder().SetFromPlayerName(injection.From).SetTheMessage(theMessage).SetPrestigeLevel(0).Build());
                        }
                        continue;
                    }

                    ChatRoomTypes roomType = injection.Room.ToLowerInvariant() switch
                    {
                        "party" => ChatRoomTypes.CHAT_ROOM_TYPE_PARTY,
                        "local" => ChatRoomTypes.CHAT_ROOM_TYPE_LOCAL,
                        _ => ChatRoomTypes.CHAT_ROOM_TYPE_SAY,
                    };

                    botClient.SendMessage(2, ChatNormalMessage.CreateBuilder().SetRoomType(roomType).SetFromPlayerName(injection.From)
                        .SetTheMessage(theMessage).SetPrestigeLevel(0).Build());
                }

                Logger.Info($"ProcessChatInjections(): Injected [{injection.Room}] {injection.From}: {injection.Text}");
            }
        }

        /// <summary>
        /// Requests bots of the specified leader to log out. Pass <see cref="PrototypeId.Invalid"/> to remove all of them.
        /// </summary>
        public static void RequestLogout(ulong leaderDbId, PrototypeId avatarProtoRef)
        {
            LogoutRequests.Enqueue(new(leaderDbId, avatarProtoRef));
        }

        /// <summary>
        /// Returns the player name used for the bot that plays the specified hero.
        /// </summary>
        public static string GetBotPlayerName(PrototypeId avatarProtoRef)
        {
            string heroName = Path.GetFileNameWithoutExtension(avatarProtoRef.GetName());
            string playerName = "Bot" + new string(heroName.Where(char.IsLetterOrDigit).ToArray());
            return playerName.Length > MaxPlayerNameLength ? playerName[..MaxPlayerNameLength] : playerName;
        }

        public void Update()
        {
            while (LogoutRequests.TryDequeue(out BotLogoutRequest logoutRequest))
                ProcessLogout(logoutRequest);

            while (LoginRequests.TryDequeue(out BotLoginRequest loginRequest))
                ProcessLogin(loginRequest);

            UpdatePopulation();

            ProcessChatInjections();

            if (_partyCheckTimer.Check())
                EnsureBotsInLeaderParty();

            if (_matchInviteCheckTimer.Check())
                AcceptMatchInvites();
        }

        /// <summary>
        /// Accepts match invites (e.g. Holo-Sim, X-Defense) for bots once their leader has accepted the same invite.
        /// A party only enters the match region when every member accepts.
        /// </summary>
        private void AcceptMatchInvites()
        {
            using var botsHandle = HashSetPool<PlayerHandle>.Get(out HashSet<PlayerHandle> botsToAccept);

            foreach (PlayerHandle bot in _playerManager.ClientManager.Players)
            {
                if (bot.Client is not BotFrontendClient botClient || botClient.HasLeader == false)
                    continue;

                RegionRequestGroup group = bot.RegionRequestGroup;
                if (group == null || group.Match == null)
                    continue;

                bool botInvitePending = false;
                bool leaderAccepted = false;

                foreach (RegionRequestGroupMember member in group)
                {
                    if (member.Player == bot)
                        botInvitePending = member.State == RegionRequestGroupMember.MatchInvitePendingState.Instance;
                    else if (member.Player.PlayerDbId == botClient.LeaderDbId)
                        leaderAccepted = member.State == RegionRequestGroupMember.MatchInviteAcceptedState.Instance;
                }

                if (botInvitePending && leaderAccepted)
                    botsToAccept.Add(bot);
            }

            // Accepting changes the group's member states, so it happens after iterating
            foreach (PlayerHandle bot in botsToAccept)
            {
                Logger.Info($"AcceptMatchInvites(): Bot [{bot}] accepts the match invite of its leader's group");
                bot.RegionRequestGroup?.ReceiveMatchInviteResponse(bot, true);
            }
        }

        /// <summary>
        /// Puts bots back into their leader's party if they lost it (e.g. the leader left and created a new party).
        /// Bots need the party to follow their leader into private regions.
        /// </summary>
        private void EnsureBotsInLeaderParty()
        {
            foreach (PlayerHandle bot in _playerManager.ClientManager.Players)
            {
                if (bot.Client is not BotFrontendClient botClient)
                    continue;

                if (botClient.HasLeader == false)
                    continue;

                if (bot.CurrentParty != null || bot.PendingParty != null || bot.State != PlayerHandleState.InGame)
                    continue;

                PlayerHandle leader = _playerManager.ClientManager.GetPlayer(botClient.LeaderDbId);
                if (leader == null || leader.State != PlayerHandleState.InGame)
                    continue;

                JoinLeaderParty(leader, bot);
            }
        }

        /// <summary>
        /// Disconnects all bots, used when the server shuts down (bots have no frontend connection that would be closed for them).
        /// </summary>
        public void DisconnectAll()
        {
            foreach (PlayerHandle player in _playerManager.ClientManager.Players)
            {
                if (player.Client is BotFrontendClient botClient)
                    botClient.Disconnect();
            }
        }

        private void ProcessLogin(in BotLoginRequest request)
        {
            bool isFreeBot = request.LeaderDbId == 0 && request.LeaderName == null;

            PlayerHandle leader = null;
            if (isFreeBot == false)
            {
                leader = request.LeaderName != null
                    ? _playerManager.ClientManager.GetPlayer(request.LeaderName)
                    : _playerManager.ClientManager.GetPlayer(request.LeaderDbId);

                if (leader == null || leader.State != PlayerHandleState.InGame)
                {
                    Logger.Warn($"ProcessLogin(): Leader {request.LeaderName ?? $"0x{request.LeaderDbId:X}"} is not in a game");
                    return;
                }
            }

            string playerName = GetBotPlayerName(request.AvatarProtoRef);
            string email = $"{playerName.ToLowerInvariant()}@{BotEmailDomain}";

            if (GetOrCreateAccount(email, playerName, out DBAccount account) == false)
                return;

            if (_playerManager.ClientManager.GetPlayer((ulong)account.Id) != null)
            {
                Logger.Info($"ProcessLogin(): Bot {playerName} is already logged in");
                return;
            }

            BotFrontendClient client = new(account, leader != null ? leader.PlayerDbId : 0, request.AvatarProtoRef, request.Level);

            if (LogInBotClient(client, account) == false)
                return;

            PlayerHandle bot = _playerManager.ClientManager.GetPlayer(client.DbId);
            if (bot == null)
                return;

            if (isFreeBot)
            {
                // Player data is loaded when the client is added, so the start target has to be set afterwards.
                if (request.StartTargetProtoRef != PrototypeId.Invalid)
                    account.Player.StartTarget = (long)request.StartTargetProtoRef;

                Logger.Info($"ProcessLogin(): Free bot [{client}] logged in at {((PrototypeId)account.Player.StartTarget).GetNameFormatted()}");
                return;
            }

            // Join the leader's party right away, so that the bot can follow the leader into private regions.
            JoinLeaderParty(leader, bot);

            // Bring the bot back on the leader's next login
            RememberPartyBot(leader.PlayerDbId, request.AvatarProtoRef);

            Logger.Info($"ProcessLogin(): Bot [{client}] logged in for leader [{leader}]");
        }

        private bool LogInBotClient(BotFrontendClient client, DBAccount account)
        {
            if (_playerManager.SessionManager.AssignBotSession(client, account) == false)
                return false;

            _playerManager.LoginQueueManager.AddPendingBotClient(client);

            if (_playerManager.ClientManager.AddClient(client) == false)
            {
                Logger.Warn($"LogInBotClient(): Failed to add bot client [{client}]");
                return false;
            }

            // A real client connects to the grouping manager on its own mux channel. Bots need it too for chat, tells and party chat.
            ServerManager.Instance.SendMessageToService(GameServiceType.GroupingManager, new ServiceMessage.AddClient(client));

            return _playerManager.ClientManager.GetPlayer(client.DbId) != null;
        }

        private static PrototypeId FindStartTarget(PrototypeId regionProtoRef)
        {
            // Prefer the hub's waypoint, otherwise take any target in the region
            PrototypeId anyTarget = PrototypeId.Invalid;
            foreach (PrototypeId targetProtoRef in GameDatabase.DataDirectory.IteratePrototypesInHierarchy<RegionConnectionTargetPrototype>(PrototypeIterateFlags.NoAbstractApprovedOnly))
            {
                if (targetProtoRef.As<RegionConnectionTargetPrototype>()?.Region != regionProtoRef)
                    continue;

                if (targetProtoRef.GetName().Contains("WPTarget", StringComparison.OrdinalIgnoreCase))
                    return targetProtoRef;

                if (anyTarget == PrototypeId.Invalid)
                    anyTarget = targetProtoRef;
            }

            return anyTarget;
        }

        private static IEnumerable<PrototypeId> IterateTownBotHeroes()
        {
            foreach (PrototypeId avatarProtoRef in GameDatabase.DataDirectory.IteratePrototypesInHierarchy<AvatarPrototype>(PrototypeIterateFlags.NoAbstractApprovedOnly))
            {
                string name = avatarProtoRef.GetName();
                if (ExcludedHeroNames.Any(excluded => name.Contains(excluded, StringComparison.OrdinalIgnoreCase)))
                    continue;

                yield return avatarProtoRef;
            }
        }

        private void ProcessLogout(in BotLogoutRequest request)
        {
            // A leader sending bots away does not want them back on the next login
            if (request.LeaderDbId != 0 && request.LeaderDbId != ulong.MaxValue)
                ForgetPartyBot(request.LeaderDbId, request.AvatarProtoRef);

            foreach (PlayerHandle player in _playerManager.ClientManager.Players)
            {
                if (player.Client is not BotFrontendClient botClient)
                    continue;

                // Leader id 0 targets free bots, ulong.MaxValue targets every bot
                if (request.LeaderDbId != ulong.MaxValue && botClient.LeaderDbId != request.LeaderDbId)
                    continue;

                if (request.AvatarProtoRef != PrototypeId.Invalid && botClient.AvatarProtoRef != request.AvatarProtoRef)
                    continue;

                Logger.Info($"ProcessLogout(): Logging out bot [{botClient}]");
                botClient.Disconnect();
            }
        }

        private static bool GetOrCreateAccount(string email, string playerName, out DBAccount account)
        {
            if (AccountManager.TryGetAccountByEmail(email, out account))
                return true;

            // Nobody logs in to bot accounts manually, so the password is random.
            string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

            AccountOperationResult result = AccountManager.CreateAccount(email, playerName, password);
            if (result != AccountOperationResult.Success)
            {
                Logger.Warn($"GetOrCreateAccount(): Failed to create bot account {playerName}: {AccountManager.GetOperationResultString(result, email, playerName)}");
                return false;
            }

            return AccountManager.TryGetAccountByEmail(email, out account);
        }

        private void JoinLeaderParty(PlayerHandle leader, PlayerHandle bot)
        {
            if (leader.CurrentParty != null && leader.CurrentParty.Leader != leader)
            {
                Logger.Trace($"JoinLeaderParty(): Leader [{leader}] is not the leader of their party, bot [{bot}] stays solo");
                return;
            }

            PartyOperationPayload invite = PartyOperationPayload.CreateBuilder()
                .SetRequestingPlayerDbId(leader.PlayerDbId)
                .SetRequestingPlayerName(leader.PlayerName)
                .SetTargetPlayerDbId(bot.PlayerDbId)
                .SetTargetPlayerName(bot.PlayerName)
                .SetOperation(GroupingOperationType.eGOP_InvitePlayer)
                .Build();

            if (DoPartyOperation(invite) != GroupingOperationResult.eGOPR_Success)
                return;

            PartyOperationPayload accept = PartyOperationPayload.CreateBuilder()
                .SetRequestingPlayerDbId(bot.PlayerDbId)
                .SetRequestingPlayerName(bot.PlayerName)
                .SetOperation(GroupingOperationType.eGOP_AcceptInvite)
                .Build();

            DoPartyOperation(accept);
        }

        /// <summary>
        /// Same as handling a PartyOperationRequest from a game, but synchronous.
        /// </summary>
        private GroupingOperationResult DoPartyOperation(PartyOperationPayload request)
        {
            using var playersToNotifyHandle = HashSetPool<PlayerHandle>.Get(out HashSet<PlayerHandle> playersToNotify);

            GroupingOperationResult result = _playerManager.PartyManager.DoPartyOperation(ref request, playersToNotify);
            Logger.Trace($"DoPartyOperation(): {request.Operation} from {request.RequestingPlayerName} => {result}");

            foreach (PlayerHandle player in playersToNotify)
            {
                if (player.CurrentGame == null)
                    continue;

                ServiceMessage.PartyOperationRequestServerResult message = new(player.CurrentGame.Id, player.PlayerDbId, request, result);
                ServerManager.Instance.SendMessageToService(GameServiceType.GameInstance, message);
            }

            return result;
        }

        private readonly struct BotLoginRequest(ulong leaderDbId, string leaderName, PrototypeId avatarProtoRef, PrototypeId startTargetProtoRef, int level)
        {
            public readonly ulong LeaderDbId = leaderDbId;
            public readonly string LeaderName = leaderName;
            public readonly PrototypeId AvatarProtoRef = avatarProtoRef;
            public readonly PrototypeId StartTargetProtoRef = startTargetProtoRef;
            public readonly int Level = level;
        }

        private readonly struct BotLogoutRequest(ulong leaderDbId, PrototypeId avatarProtoRef)
        {
            public readonly ulong LeaderDbId = leaderDbId;
            public readonly PrototypeId AvatarProtoRef = avatarProtoRef;
        }
    }
}

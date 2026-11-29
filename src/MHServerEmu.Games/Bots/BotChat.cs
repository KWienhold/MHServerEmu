using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Gazillion;
using Google.ProtocolBuffers;
using MHServerEmu.Core.Config;
using MHServerEmu.Core.Helpers;
using MHServerEmu.Core.Logging;
using MHServerEmu.Core.VectorMath;
using MHServerEmu.Games.Entities;
using MHServerEmu.Games.Entities.Avatars;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.Regions;

namespace MHServerEmu.Games.Bots
{
    /// <summary>
    /// Things that happen to a bot it may comment on in party chat.
    /// </summary>
    public enum BotChatEvent
    {
        PartyJoin,
        PartyBoss,
        PartyRetreat,
        PartyDeath,
        PartyLevelUp,
        PartyKillStreak,
    }

    /// <summary>
    /// Orders a leader can give their party bots in party chat.
    /// </summary>
    public enum BotCommand
    {
        Stay,
        Follow,
        Come,
        Aggressive,
        Passive,
        Ultimate,
    }

    /// <summary>
    /// Chat lines for bots, loaded from the chat file in the Data directory (see <see cref="BotsConfig.ChatFile"/>).
    /// </summary>
    public class BotChatLines
    {
        public Dictionary<string, string[]> Keywords { get; set; } = new();
        public Dictionary<string, string[]> Commands { get; set; } = new();
        public Dictionary<string, string[]> CommandAck { get; set; } = new();

        public string[] ReplyGreeting { get; set; } = Array.Empty<string>();
        public string[] ReplyThanks { get; set; } = Array.Empty<string>();
        public string[] ReplyBye { get; set; } = Array.Empty<string>();
        public string[] ReplyPraise { get; set; } = Array.Empty<string>();
        public string[] ReplyQuestion { get; set; } = Array.Empty<string>();
        public string[] ReplyGeneric { get; set; } = Array.Empty<string>();
        public string[] ReplyTell { get; set; } = Array.Empty<string>();

        public string[] GreetPlayer { get; set; } = Array.Empty<string>();
        public string[] TownIdle { get; set; } = Array.Empty<string>();
        public string[][] Conversations { get; set; } = Array.Empty<string[]>();

        public string[] PartyJoin { get; set; } = Array.Empty<string>();
        public string[] PartyBoss { get; set; } = Array.Empty<string>();
        public string[] PartyRetreat { get; set; } = Array.Empty<string>();
        public string[] PartyDeath { get; set; } = Array.Empty<string>();
        public string[] PartyLevelUp { get; set; } = Array.Empty<string>();
        public string[] PartyKillStreak { get; set; } = Array.Empty<string>();

        public string[] GetEventLines(BotChatEvent chatEvent)
        {
            return chatEvent switch
            {
                BotChatEvent.PartyJoin => PartyJoin,
                BotChatEvent.PartyBoss => PartyBoss,
                BotChatEvent.PartyRetreat => PartyRetreat,
                BotChatEvent.PartyDeath => PartyDeath,
                BotChatEvent.PartyLevelUp => PartyLevelUp,
                BotChatEvent.PartyKillStreak => PartyKillStreak,
                _ => Array.Empty<string>(),
            };
        }
    }

    /// <summary>
    /// Lets a single bot talk: comments in party chat, small talk in hubs and replies when players talk to it.
    /// Messages are sent through the regular chat system, so they show up for players like any other chat.
    /// </summary>
    public class BotChat
    {
        private static readonly Logger Logger = LogManager.CreateLogger();

        // Chance (before ChatFrequency) to comment on an event, and how often a bot talks on its own at most
        private static readonly Dictionary<BotChatEvent, float> EventChances = new()
        {
            { BotChatEvent.PartyJoin, 0.6f },
            { BotChatEvent.PartyBoss, 0.35f },
            { BotChatEvent.PartyRetreat, 0.3f },
            { BotChatEvent.PartyDeath, 0.5f },
            { BotChatEvent.PartyLevelUp, 0.5f },
            { BotChatEvent.PartyKillStreak, 0.15f },
        };

        private static readonly TimeSpan OwnLineCooldown = TimeSpan.FromSeconds(20);           // Per bot
        private static readonly TimeSpan PartyLineCooldown = TimeSpan.FromSeconds(8);          // Per leader, across all of their bots
        private static readonly TimeSpan GreetCooldown = TimeSpan.FromSeconds(45);             // Per greeted player, across all bots
        private static readonly TimeSpan ReplyClaimTime = TimeSpan.FromSeconds(10);
        private const float GreetDistance = 450f;
        private const float GreetChance = 0.35f;
        private const float UnmentionedReplyChance = 0.5f;

        // Bot names, so bots do not answer each other's chat (conversations between bots are arranged directly)
        private static readonly ConcurrentDictionary<string, BotChat> BotsByName = new(StringComparer.OrdinalIgnoreCase);

        // One bot answers each message: the first one to claim it
        private static readonly ConcurrentDictionary<string, DateTime> ReplyClaims = new();
        private static readonly ConcurrentDictionary<string, DateTime> LastGreetTimes = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<ulong, DateTime> LastPartyLineTimes = new();

        private static readonly ConcurrentDictionary<ulong, TimeSpan> ConversationBusyUntil = new();     // Per region

        private const int RecentLineCount = 12;
        private static readonly HashSet<string> RecentLines = new();
        private static readonly Queue<string> RecentLineOrder = new();

        private static BotChatLines _lines;
        private static readonly object LinesLock = new();

        private readonly Game _game;
        private readonly BotFrontendClient _client;
        private readonly List<PendingLine> _pendingLines = new();
        private readonly HashSet<ulong> _greetedPlayers = new();

        private TimeSpan _lastOwnLineTime = TimeSpan.FromHours(-1);
        private TimeSpan _nextIdleChatTime;

        public string Name { get => _client.Account.PlayerName; }

        /// <summary>Called when the leader gives this bot an order in party chat.</summary>
        public Action<BotCommand> CommandHandler { get; set; }

        /// <summary>Called to play an emote (comma-separated name keywords, e.g. "Wave").</summary>
        public Action<string> EmoteHandler { get; set; }

        public BotChat(Game game, BotFrontendClient client)
        {
            _game = game;
            _client = client;
            BotsByName[Name] = this;

            // Hub small talk starts a while after arriving
            _nextIdleChatTime = game.CurrentTime + TimeSpan.FromSeconds(20 + game.Random.NextFloat() * 60f);
        }

        public static bool IsBotName(string playerName)
        {
            return playerName != null && BotsByName.ContainsKey(playerName);
        }

        public void OnRemoved()
        {
            BotsByName.TryRemove(new KeyValuePair<string, BotChat>(Name, this));
        }

        #region Lines

        private static BotsConfig Config { get => ConfigManager.Instance.GetConfig<BotsConfig>(); }

        public static BotChatLines GetLines()
        {
            lock (LinesLock)
            {
                if (_lines != null)
                    return _lines;

                string path = Path.Combine(FileHelper.DataDirectory, Config.ChatFile);
                try
                {
                    _lines = File.Exists(path)
                        ? JsonSerializer.Deserialize<BotChatLines>(File.ReadAllText(path), new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                        : null;
                }
                catch (Exception e)
                {
                    Logger.Warn($"GetLines(): Failed to load bot chat file {path}: {e.Message}");
                }

                if (_lines == null)
                {
                    Logger.Warn($"GetLines(): Bot chat file {path} not found or invalid, bots will stay quiet");
                    _lines = new();
                }
                else
                {
                    Logger.Info($"GetLines(): Loaded bot chat lines from {Config.ChatFile}");
                }

                return _lines;
            }
        }

        private string Fill(string line, string playerName)
        {
            Avatar avatar = _client.Session != null ? GetAvatar() : null;
            string heroName = avatar != null ? GetHeroDisplayName(avatar) : "my hero";
            int level = avatar?.CharacterLevel ?? 1;

            return line.Replace("{player}", playerName ?? "everyone")
                .Replace("{name}", Name)
                .Replace("{hero}", heroName)
                .Replace("{level}", level.ToString());
        }

        private Avatar GetAvatar()
        {
            return _game.EntityManager.GetEntityByDbGuid<Player>(_client.DbId)?.CurrentAvatar;
        }

        private static string GetHeroDisplayName(Avatar avatar)
        {
            // Prototype names are close to the display names (e.g. "CaptainAmerica" => "Captain America")
            string name = avatar.PrototypeDataRef.GetNameFormatted();
            StringBuilder sb = new(name.Length + 4);
            for (int i = 0; i < name.Length; i++)
            {
                if (i > 0 && char.IsUpper(name[i]) && char.IsLower(name[i - 1]))
                    sb.Append(' ');
                sb.Append(name[i]);
            }
            return sb.ToString();
        }

        /// <summary>
        /// Picks a random line, avoiding lines any bot said recently.
        /// </summary>
        private string PickLine(string[] lines)
        {
            if (lines == null || lines.Length == 0)
                return null;

            string line = null;
            for (int i = 0; i < 5; i++)
            {
                line = lines[_game.Random.Next(0, lines.Length)];
                if (IsRecentLine(line) == false)
                    break;
            }

            RememberLine(line);
            return line;
        }

        private static bool IsRecentLine(string line)
        {
            lock (RecentLines)
                return RecentLines.Contains(line);
        }

        private static void RememberLine(string line)
        {
            lock (RecentLines)
            {
                RecentLines.Add(line);
                RecentLineOrder.Enqueue(line);
                while (RecentLineOrder.Count > RecentLineCount)
                    RecentLines.Remove(RecentLineOrder.Dequeue());
            }
        }

        #endregion

        #region Sending

        private void Queue(TimeSpan delay, ChatRoomTypes roomType, string text, string tellTarget = null)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;

            _pendingLines.Add(new(_game.CurrentTime + delay, roomType, text, tellTarget));
        }

        public void Update(Player player)
        {
            if (_pendingLines.Count == 0)
                return;

            TimeSpan now = _game.CurrentTime;
            for (int i = 0; i < _pendingLines.Count; i++)
            {
                PendingLine line = _pendingLines[i];
                if (now < line.Time)
                    continue;

                _pendingLines.RemoveAt(i--);
                Send(player, line);
            }
        }

        private void Send(Player player, in PendingLine line)
        {
            Logger.Trace($"Send(): [{Name}] {(line.TellTarget != null ? $"tell {line.TellTarget}" : line.RoomType)}: {line.Text}");

            ChatMessage message = ChatMessage.CreateBuilder().SetBody(line.Text).Build();

            if (line.TellTarget != null)
            {
                NetMessageTell tell = NetMessageTell.CreateBuilder()
                    .SetTargetPlayerName(line.TellTarget)
                    .SetTheMessage(message)
                    .Build();

                _game.ChatManager.HandleTell(player, tell);
                return;
            }

            // Party chat only works in a party
            if (line.RoomType == ChatRoomTypes.CHAT_ROOM_TYPE_PARTY && player.IsInParty == false)
                return;

            NetMessageChat chat = NetMessageChat.CreateBuilder()
                .SetRoomType(line.RoomType)
                .SetTheMessage(message)
                .Build();

            _game.ChatManager.HandleChat(player, chat);
        }

        #endregion

        #region Party Events

        /// <summary>
        /// Lets the bot comment on something that happened in party chat, sometimes.
        /// </summary>
        public void OnEvent(BotChatEvent chatEvent, string leaderName = null)
        {
            BotsConfig config = Config;
            if (config.EnableChat == false || _client.HasLeader == false)
                return;

            TimeSpan now = _game.CurrentTime;
            if (now - _lastOwnLineTime < OwnLineCooldown && chatEvent != BotChatEvent.PartyJoin)
                return;

            if (_game.Random.NextFloat() >= EventChances[chatEvent] * config.ChatFrequency)
                return;

            // Several bots of the same leader should not all talk at once
            DateTime realNow = DateTime.UtcNow;
            if (LastPartyLineTimes.TryGetValue(_client.LeaderDbId, out DateTime lastPartyLine) && realNow - lastPartyLine < PartyLineCooldown)
                return;

            string line = PickLine(GetLines().GetEventLines(chatEvent));
            if (line == null)
                return;

            LastPartyLineTimes[_client.LeaderDbId] = realNow;
            _lastOwnLineTime = now;
            Queue(TimeSpan.FromSeconds(0.5 + _game.Random.NextFloat() * 1.5f), ChatRoomTypes.CHAT_ROOM_TYPE_PARTY, Fill(line, leaderName));
        }

        #endregion

        #region Hub Small Talk

        /// <summary>
        /// Small talk for town bots: greets players who walk by, says something now and then or starts a short chat with another bot.
        /// </summary>
        public void UpdateTown(Avatar avatar, IEnumerable<BotController> otherBots)
        {
            BotsConfig config = Config;
            if (config.EnableChat == false || config.ChatFrequency <= 0f)
                return;

            TimeSpan now = _game.CurrentTime;

            GreetNearbyPlayers(avatar, now);

            if (now < _nextIdleChatTime)
                return;

            // Roughly every 1.5 to 4 minutes per bot at frequency 1
            float frequency = MathF.Max(config.ChatFrequency, 0.05f);
            _nextIdleChatTime = now + TimeSpan.FromSeconds((90 + _game.Random.NextFloat() * 150f) / frequency);

            if (now - _lastOwnLineTime < OwnLineCooldown)
                return;

            BotChatLines lines = GetLines();

            // Talk to a bot standing close by, otherwise say something to everyone around
            BotController partner = null;
            if (lines.Conversations.Length > 0 && _game.Random.NextFloat() < 0.5f)
            {
                Vector3 position = avatar.RegionLocation.Position;
                partner = otherBots
                    .Where(bot => bot.Chat != this && bot.Client.IsTownBot)
                    .Select(bot => (bot, avatar: bot.Connection.Player?.CurrentAvatar))
                    .Where(pair => pair.avatar != null && pair.avatar.IsInWorld && pair.avatar.Region == avatar.Region &&
                        Vector3.Distance2D(pair.avatar.RegionLocation.Position, position) < 900f)
                    .Select(pair => pair.bot)
                    .OrderBy(_ => _game.Random.Next())
                    .FirstOrDefault();
            }

            // One conversation at a time per region, so bots do not talk over each other
            ulong regionId = avatar.Region.Id;
            if (ConversationBusyUntil.TryGetValue(regionId, out TimeSpan busyUntil) && now < busyUntil)
                return;

            _lastOwnLineTime = now;

            if (partner != null && partner.Chat._pendingLines.Count == 0 && now - partner.Chat._lastOwnLineTime >= OwnLineCooldown)
            {
                string[] conversation = PickConversation(lines);
                if (conversation != null && conversation.Length > 0)
                {
                    Queue(TimeSpan.Zero, ChatRoomTypes.CHAT_ROOM_TYPE_SAY, Fill(conversation[0], partner.Chat.Name));

                    // The partner answers each following line a few seconds later, taking turns
                    TimeSpan delay = TimeSpan.Zero;
                    for (int i = 1; i < conversation.Length; i++)
                    {
                        delay += TimeSpan.FromSeconds(2.5 + _game.Random.NextFloat() * 3f);
                        BotChat speaker = i % 2 == 1 ? partner.Chat : this;
                        BotChat listener = i % 2 == 1 ? this : partner.Chat;
                        speaker.Queue(delay, ChatRoomTypes.CHAT_ROOM_TYPE_SAY, speaker.Fill(conversation[i], listener.Name));
                    }

                    _lastOwnLineTime = now + delay;
                    partner.Chat._lastOwnLineTime = now + delay;
                    ConversationBusyUntil[regionId] = now + delay + TimeSpan.FromSeconds(6);
                }

                return;
            }

            ConversationBusyUntil[regionId] = now + TimeSpan.FromSeconds(4);
            Queue(TimeSpan.Zero, ChatRoomTypes.CHAT_ROOM_TYPE_SAY, Fill(PickLine(lines.TownIdle), null));
        }

        private string[] PickConversation(BotChatLines lines)
        {
            string[] conversation = null;
            for (int i = 0; i < 5; i++)
            {
                conversation = lines.Conversations[_game.Random.Next(0, lines.Conversations.Length)];
                if (conversation.Length > 0 && IsRecentLine(conversation[0]) == false)
                    break;
            }

            if (conversation?.Length > 0)
                RememberLine(conversation[0]);

            return conversation;
        }

        private void GreetNearbyPlayers(Avatar avatar, TimeSpan now)
        {
            Region region = avatar.Region;
            if (region == null)
                return;

            foreach (Player otherPlayer in new PlayerIterator(region))
            {
                if (IsBotName(otherPlayer.GetName()))
                    continue;

                Avatar otherAvatar = otherPlayer.CurrentAvatar;
                if (otherAvatar == null || otherAvatar.IsInWorld == false)
                    continue;

                if (_greetedPlayers.Contains(otherPlayer.DatabaseUniqueId))
                    continue;

                if (Vector3.Distance2D(otherAvatar.RegionLocation.Position, avatar.RegionLocation.Position) > GreetDistance)
                    continue;

                // Decide once per player and session
                _greetedPlayers.Add(otherPlayer.DatabaseUniqueId);

                if (_game.Random.NextFloat() >= GreetChance * Config.ChatFrequency)
                    continue;

                string playerName = otherPlayer.GetName();
                DateTime realNow = DateTime.UtcNow;
                if (LastGreetTimes.TryGetValue(playerName, out DateTime lastGreet) && realNow - lastGreet < GreetCooldown)
                    continue;

                LastGreetTimes[playerName] = realNow;
                _lastOwnLineTime = now;
                EmoteHandler?.Invoke("Wave");
                Queue(TimeSpan.FromSeconds(0.5 + _game.Random.NextFloat() * 2f), ChatRoomTypes.CHAT_ROOM_TYPE_SAY, Fill(PickLine(GetLines().GreetPlayer), playerName));
            }
        }

        #endregion

        #region Replies

        /// <summary>
        /// Handles a chat message the server delivered to this bot. Returns true if it was a chat message.
        /// </summary>
        public bool OnMessage(IMessage message)
        {
            switch (message)
            {
                case ChatNormalMessage normalMessage:
                    OnChat(normalMessage.RoomType, normalMessage.FromPlayerName, normalMessage.TheMessage?.Body);
                    return true;

                case ChatTellMessage tellMessage:
                    OnTell(tellMessage.FromPlayerName, tellMessage.TheMessage?.Body);
                    return true;
            }

            return false;
        }

        private void OnChat(ChatRoomTypes roomType, string fromPlayerName, string body)
        {
            if (Config.EnableChat == false || string.IsNullOrWhiteSpace(body) || string.IsNullOrEmpty(fromPlayerName))
                return;

            // Ignore other bots, the server and commands
            if (IsBotName(fromPlayerName) || body.StartsWith('!'))
                return;

            // Orders for party bots
            if (roomType == ChatRoomTypes.CHAT_ROOM_TYPE_PARTY && _client.HasLeader && TryHandleCommand(fromPlayerName, body))
                return;

            ChatRoomTypes replyRoom;
            switch (roomType)
            {
                case ChatRoomTypes.CHAT_ROOM_TYPE_PARTY:
                    // Only bots in the speaker's party answer there
                    if (_client.HasLeader == false)
                        return;
                    replyRoom = ChatRoomTypes.CHAT_ROOM_TYPE_PARTY;
                    break;

                case ChatRoomTypes.CHAT_ROOM_TYPE_SAY:
                case ChatRoomTypes.CHAT_ROOM_TYPE_LOCAL:
                    // Party bots keep party matters in party chat, town bots answer where they were spoken to
                    replyRoom = _client.HasLeader ? ChatRoomTypes.CHAT_ROOM_TYPE_PARTY : ChatRoomTypes.CHAT_ROOM_TYPE_SAY;
                    if (_client.HasLeader && IsMentioned(body) == false)
                        return;
                    break;

                default:
                    return;
            }

            bool mentioned = IsMentioned(body);
            string[] replyLines = ChooseReplyLines(body, mentioned, roomType == ChatRoomTypes.CHAT_ROOM_TYPE_PARTY);
            if (replyLines == null)
                return;

            if (mentioned == false && _game.Random.NextFloat() >= UnmentionedReplyChance)
                return;

            // Bots that were named answer first, the others only if nobody did
            TimeSpan delay = mentioned
                ? TimeSpan.FromSeconds(0.8 + _game.Random.NextFloat() * 1.2f)
                : TimeSpan.FromSeconds(2.2 + _game.Random.NextFloat() * 2.5f);

            string claimKey = $"{fromPlayerName}|{body}";
            DateTime realNow = DateTime.UtcNow;
            CleanUpClaims(realNow);

            if (mentioned)
            {
                // A named bot always answers, unless another named bot got there first
                if (ReplyClaims.TryGetValue(claimKey + "|named", out _))
                    return;
                ReplyClaims[claimKey + "|named"] = realNow;
                ReplyClaims[claimKey] = realNow;
            }
            else if (ReplyClaims.TryAdd(claimKey, realNow) == false)
            {
                return;
            }

            string line = PickLine(replyLines);
            Queue(delay, replyRoom, Fill(line, fromPlayerName));
            _lastOwnLineTime = _game.CurrentTime;
        }

        private void OnTell(string fromPlayerName, string body)
        {
            if (Config.EnableChat == false || string.IsNullOrWhiteSpace(body) || IsBotName(fromPlayerName))
                return;

            string[] replyLines = ChooseReplyLines(body, true, false);
            if (replyLines == null || replyLines == GetLines().ReplyGeneric)
                replyLines = GetLines().ReplyTell;

            string line = PickLine(replyLines);
            Queue(TimeSpan.FromSeconds(1.5 + _game.Random.NextFloat() * 2.5f), ChatRoomTypes.CHAT_ROOM_TYPE_SAY, Fill(line, fromPlayerName), fromPlayerName);
        }

        /// <summary>
        /// Recognizes short orders like "stay", "storm come" or "all passive" in party chat. Returns true if the message was an order.
        /// Orders without a name go to all party bots; with names only to the named ones. One bot confirms.
        /// </summary>
        private bool TryHandleCommand(string fromPlayerName, string body)
        {
            string words = NormalizeWords(body);
            if (words.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 6)
                return false;

            BotChatLines lines = GetLines();
            // The longest matching keyword wins ("stay close" is passive, not stay)
            BotCommand? command = null;
            int bestLength = 0;
            foreach (var kvp in lines.Commands)
            {
                if (Enum.TryParse(kvp.Key, true, out BotCommand candidate) == false)
                    continue;

                foreach (string keyword in kvp.Value)
                {
                    string normalized = NormalizeWords(keyword).Trim();
                    if (normalized.Length > bestLength && words.Contains($" {normalized} "))
                    {
                        command = candidate;
                        bestLength = normalized.Length;
                    }
                }
            }

            if (command == null)
                return false;

            // If any of this leader's bots is named, the order is only for the named ones
            bool anyBotNamed = BotsByName.Values.Any(bot => bot._client.LeaderDbId == _client.LeaderDbId && bot.IsMentioned(body));
            if (anyBotNamed && IsMentioned(body) == false)
                return true;

            CommandHandler?.Invoke(command.Value);

            // One confirmation per order
            DateTime realNow = DateTime.UtcNow;
            CleanUpClaims(realNow);
            if (ReplyClaims.TryAdd($"order|{fromPlayerName}|{body}", realNow) &&
                lines.CommandAck.TryGetValue(command.Value.ToString(), out string[] ackLines))
            {
                string ack = PickLine(ackLines);
                Queue(TimeSpan.FromSeconds(0.6 + _game.Random.NextFloat() * 0.8f), ChatRoomTypes.CHAT_ROOM_TYPE_PARTY, Fill(ack, fromPlayerName));
                _lastOwnLineTime = _game.CurrentTime;
            }

            return true;
        }

        private string[] ChooseReplyLines(string body, bool mentioned, bool isParty)
        {
            BotChatLines lines = GetLines();
            string words = NormalizeWords(body);

            if (HasKeyword(words, "Greeting")) return lines.ReplyGreeting;
            if (HasKeyword(words, "Thanks")) return lines.ReplyThanks;
            if (HasKeyword(words, "Bye")) return lines.ReplyBye;
            if (HasKeyword(words, "Praise")) return lines.ReplyPraise;
            if (body.TrimEnd().EndsWith('?') && (mentioned || isParty)) return lines.ReplyQuestion;
            if (mentioned) return lines.ReplyGeneric;

            return null;
        }

        private bool IsMentioned(string body)
        {
            string words = NormalizeWords(body);
            if (words.Contains($" {Name.ToLowerInvariant()} "))
                return true;

            Avatar avatar = GetAvatar();
            if (avatar == null)
                return false;

            // The hero's name counts as well ("storm, come here"), also each part of it ("cap" does not, "captain" does)
            string heroName = GetHeroDisplayName(avatar).ToLowerInvariant();
            if (words.Contains($" {heroName} "))
                return true;

            foreach (string part in heroName.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.Length >= 4 && words.Contains($" {part} "))
                    return true;
            }

            return false;
        }

        private static bool HasKeyword(string words, string category)
        {
            if (GetLines().Keywords.TryGetValue(category, out string[] keywords) == false)
                return false;

            foreach (string keyword in keywords)
            {
                if (words.Contains($" {NormalizeWords(keyword).Trim()} "))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Lowercases the text and keeps only words separated by single spaces, with a space at both ends for whole-word matching.
        /// </summary>
        private static string NormalizeWords(string text)
        {
            StringBuilder sb = new(text.Length + 2);
            sb.Append(' ');
            bool lastWasSpace = true;
            foreach (char c in text.ToLowerInvariant())
            {
                if (char.IsLetterOrDigit(c))
                {
                    sb.Append(c);
                    lastWasSpace = false;
                }
                else if (lastWasSpace == false)
                {
                    sb.Append(' ');
                    lastWasSpace = true;
                }
            }

            if (lastWasSpace == false)
                sb.Append(' ');

            return sb.ToString();
        }

        private static void CleanUpClaims(DateTime now)
        {
            if (ReplyClaims.Count < 64)
                return;

            foreach (var kvp in ReplyClaims)
            {
                if (now - kvp.Value > ReplyClaimTime)
                    ReplyClaims.TryRemove(kvp);
            }
        }

        #endregion

        private readonly struct PendingLine(TimeSpan time, ChatRoomTypes roomType, string text, string tellTarget)
        {
            public readonly TimeSpan Time = time;
            public readonly ChatRoomTypes RoomType = roomType;
            public readonly string Text = text;
            public readonly string TellTarget = tellTarget;
        }
    }
}

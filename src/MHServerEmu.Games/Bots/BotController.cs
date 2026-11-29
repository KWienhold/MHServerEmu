using Gazillion;
using Google.ProtocolBuffers;
using MHServerEmu.Core.Collisions;
using MHServerEmu.Core.Config;
using MHServerEmu.Core.Logging;
using MHServerEmu.Core.System.Time;
using MHServerEmu.Core.VectorMath;
using MHServerEmu.Games.Entities;
using MHServerEmu.Games.Entities.Avatars;
using MHServerEmu.Games.Entities.Locomotion;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.GameData.Prototypes;
using MHServerEmu.Games.Missions;
using MHServerEmu.Games.Navi;
using MHServerEmu.Games.Network;
using MHServerEmu.Games.Populations;
using MHServerEmu.Games.Powers;
using MHServerEmu.Games.Properties;
using MHServerEmu.Games.Regions;

namespace MHServerEmu.Games.Bots
{
    /// <summary>
    /// Drives a single bot player: acknowledges loading messages a real client would answer and controls the bot's avatar.
    /// </summary>
    public class BotController
    {
        private static readonly Logger Logger = LogManager.CreateLogger();

        private static readonly TimeSpan ThinkInterval = TimeSpan.FromMilliseconds(200);
        private static readonly TimeSpan ResurrectDelay = TimeSpan.FromSeconds(6);
        private static readonly TimeSpan TeleportCooldown = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan LeaderMissingTimeout = TimeSpan.FromSeconds(90);
        private static readonly TimeSpan PowerFailLogInterval = TimeSpan.FromSeconds(10);

        private const float FollowStartDistance = 280f;     // Start walking towards the leader beyond this distance
        private const float FollowStopDistance = 160f;      // Range kept from the leader while following
        private const float TeleportDistance = 1200f;       // Teleport to the leader beyond this distance
        private const float LeaderLeashRadius = 800f;       // Bots fight enemies within this distance of their leader
        private const float FreeBotSearchRadius = 1200f;    // Free bots fight enemies this close, further ones are found by exploring

        private const float StuckDistance = 450f;           // A bot this far from its leader...
        private const float StuckMoveTolerance = 60f;       // ...that has not moved or come closer by this much...
        private static readonly TimeSpan StuckTimeout = TimeSpan.FromSeconds(3);   // ...for this long teleports

        // Powers on the action bar the bot fights with, the ultimate first
        private static readonly AbilitySlot[] CombatSlots =
        {
            AbilitySlot.DedicatedUltimateSlot,
            AbilitySlot.ActionKey0, AbilitySlot.ActionKey1, AbilitySlot.ActionKey2,
            AbilitySlot.ActionKey3, AbilitySlot.ActionKey4, AbilitySlot.ActionKey5,
            AbilitySlot.SecondaryAction, AbilitySlot.PrimaryAction,
        };

        private const float ClusterRadius = 300f;           // Enemies within this distance of the target count as a group
        private const int AreaPowerMinEnemies = 3;          // Prefer area powers against groups of at least this size
        private const int UltimateMinEnemies = 6;           // Use the ultimate on bosses or groups of at least this size
        private const float RangedHeroMinRange = 200f;      // Heroes whose basic power reaches this far count as ranged

        private const float HealHealthFraction = 0.4f;      // Use the medkit below this health
        private const float RetreatHealthFraction = 0.3f;   // Fall back to the leader below this health...
        private const float RetreatEndHealthFraction = 0.6f;// ...until health is back above this...
        private static readonly TimeSpan RetreatDuration = TimeSpan.FromSeconds(6);  // ...or this time is up
        private static readonly TimeSpan RetreatCooldown = TimeSpan.FromSeconds(20);
        private const float RetreatFollowDistance = 60f;

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<PrototypeId, bool> LoggedPowers = new();

        private static readonly TimeSpan CompanionCheckInterval = TimeSpan.FromSeconds(5);
        private TimeSpan _nextCompanionCheckTime;

        private readonly Dictionary<string, int> _powerUseCounts = new();
        private int _heals;
        private int _retreats;
        private TimeSpan _retreatUntil;
        private TimeSpan _nextRetreatTime;

        private TimeSpan _stuckSince;
        private Vector3 _stuckCheckPosition;
        private float _stuckCheckLeaderDistance;
        private float _lastLeaderDistance;

        private readonly Game _game;

        private TimeSpan _nextThinkTime;
        private TimeSpan _deathTime;
        private TimeSpan _nextTeleportTime;
        private TimeSpan _leaderMissingSince;
        private TimeSpan _nextPowerFailLogTime;

        private static readonly TimeSpan StatusLogInterval = TimeSpan.FromSeconds(10);
        private TimeSpan _nextStatusLogTime;
        private int _powersUsed;
        private int _kills;

        private static readonly TimeSpan TargetGiveUpTime = TimeSpan.FromSeconds(6);
        private static readonly TimeSpan IgnoredTargetDuration = TimeSpan.FromSeconds(20);
        private readonly Dictionary<ulong, TimeSpan> _ignoredTargets = new();
        private TimeSpan _targetProgressTime;
        private bool _targetReachableOnFoot;
        private bool _followingForSight;
        private long _targetHealth;
        private float _targetDistance;
        private static readonly TimeSpan BossGiveUpTime = TimeSpan.FromSeconds(20);


        private ulong _targetId;
        private ulong _followedEntityId;

        public PlayerConnection Connection { get; }
        public BotFrontendClient Client { get; }
        public BotChat Chat { get; }

        // Orders from the leader in party chat
        private const float StayLeashRadius = 500f;
        private const float PassiveLeashRadius = 350f;
        private bool _staying;
        private Vector3 _stayPosition;
        private bool _passive;
        private bool _comeRequested;
        private bool _forceUltimate;

        private static readonly TimeSpan StatusUpdateInterval = TimeSpan.FromSeconds(2);
        private TimeSpan _nextStatusUpdateTime;

        private bool _announcedJoin;
        private readonly Queue<TimeSpan> _recentKillTimes = new();
        private static readonly TimeSpan KillStreakWindow = TimeSpan.FromSeconds(12);
        private const int KillStreakCount = 8;

        public BotController(Game game, PlayerConnection connection, BotFrontendClient client)
        {
            _game = game;
            Connection = connection;
            Client = client;
            Chat = new(game, client);
            Chat.CommandHandler = ExecuteCommand;
            Chat.EmoteHandler = PlayEmote;
        }

        #region Orders

        /// <summary>
        /// Carries out an order the leader gave in party chat.
        /// </summary>
        private void ExecuteCommand(BotCommand command)
        {
            Avatar avatar = Connection.Player?.CurrentAvatar;
            Logger.Trace($"ExecuteCommand(): Bot [{this}] follows order {command}");

            switch (command)
            {
                case BotCommand.Stay:
                    if (avatar == null || avatar.IsInWorld == false)
                        return;
                    _staying = true;
                    _stayPosition = avatar.RegionLocation.Position;
                    StopMoving(avatar);
                    avatar.Locomotor?.Stop();
                    break;

                case BotCommand.Follow:
                    _staying = false;
                    break;

                case BotCommand.Come:
                    _staying = false;
                    _comeRequested = true;
                    _retreatUntil = TimeSpan.Zero;
                    break;

                case BotCommand.Aggressive:
                    _passive = false;
                    break;

                case BotCommand.Passive:
                    _passive = true;
                    break;

                case BotCommand.Ultimate:
                    _forceUltimate = true;
                    break;
            }
        }

        private string GetActivityText()
        {
            if (Client.IsTownBot)
                return _townWalking ? "strolling" : "hanging out";

            if (Client.IsZoneBot)
                return _targetId != Entity.InvalidId ? "fighting" : "patrolling";

            if (Client.HasLeader == false)
                return "free";

            string activity = _staying ? "holding position" : "following";
            if (_passive)
                activity += ", passive";
            if (_forceUltimate)
                activity += ", ultimate ready";
            return activity;
        }

        private void UpdateStatus(Player player, TimeSpan now)
        {
            if (now < _nextStatusUpdateTime)
                return;

            _nextStatusUpdateTime = now + StatusUpdateInterval;

            Avatar avatar = player.CurrentAvatar;
            if (avatar == null)
                return;

            long healthMax = Math.Max((long)avatar.Properties[PropertyEnum.HealthMax], 1);
            int healthPercent = (int)(100 * (long)avatar.Properties[PropertyEnum.Health] / healthMax);
            string role = Client.HasLeader ? "party" : Client.IsZoneBot ? "zone" : Client.IsTownBot ? "town" : "free";

            BotStatusRegistry.Update(new(Client.DbId, Chat.Name, avatar.PrototypeDataRef.GetNameFormatted(), avatar.CharacterLevel, healthPercent,
                avatar.Region?.PrototypeDataRef.GetNameFormatted() ?? "loading", avatar.Region?.Id ?? 0, Client.LeaderDbId, role,
                avatar.IsDead ? "dead" : GetActivityText()));
        }

        #endregion

        #region Emotes

        private static readonly TimeSpan EmoteCooldown = TimeSpan.FromSeconds(8);
        private TimeSpan _nextEmoteTime;
        private static int _loggedEmotePowers;

        /// <summary>
        /// Plays an emote whose name contains one of the comma-separated keywords (e.g. "Wave" or "Dance,Cheer").
        /// </summary>
        private void PlayEmote(string keywords)
        {
            if (ConfigManager.Instance.GetConfig<BotsConfig>().UseEmotes == false)
                return;

            Avatar avatar = Connection.Player?.CurrentAvatar;
            if (avatar == null || avatar.IsInWorld == false || avatar.IsDead || avatar.IsExecutingPower)
                return;

            TimeSpan now = _game.CurrentTime;
            if (now < _nextEmoteTime)
                return;

            string[] wanted = keywords.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            List<Power> emotes = new();
            List<string> allEmotes = new();
            foreach (var kvp in avatar.PowerCollection)
            {
                Power power = kvp.Value.Power;
                if (power?.Prototype == null || power.IsEmotePower() == false)
                    continue;

                string name = power.PrototypeDataRef.GetNameFormatted();
                allEmotes.Add(name);
                if (wanted.Any(keyword => name.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
                    emotes.Add(power);
            }

            if (Interlocked.Exchange(ref _loggedEmotePowers, 1) == 0)
                Logger.Debug($"PlayEmote(): Emotes available to bots: {string.Join(", ", allEmotes)}");

            if (emotes.Count == 0)
                return;

            Power emote = emotes[_game.Random.Next(0, emotes.Count)];
            Vector3 position = avatar.RegionLocation.Position;
            if (avatar.CanActivatePower(emote, avatar.Id, position) != PowerUseResult.Success)
                return;

            PowerActivationSettings settings = new(avatar.Id, position, position);
            settings.PowerRandomSeed = _game.Random.Next(1, 10000);
            settings.FXRandomSeed = _game.Random.Next(1, 10000);

            if (avatar.ActivatePower(emote.PrototypeDataRef, ref settings) == PowerUseResult.Success)
            {
                _nextEmoteTime = now + EmoteCooldown;
                Logger.Trace($"PlayEmote(): Bot [{this}] plays {emote.PrototypeDataRef.GetNameFormatted()}");
            }
        }

        #endregion

        public override string ToString()
        {
            return Connection.ToString();
        }

        public void Update()
        {
            Player player = Connection.Player;
            if (player == null || player.IsDestroyed)
                return;

            ProcessMessages(player);
            Chat.Update(player);
            UpdateStatus(player, _game.CurrentTime);

            TimeSpan now = _game.CurrentTime;
            if (now < _nextThinkTime)
                return;

            _nextThinkTime = now + ThinkInterval;
            Think(player, now);

            if (now >= _nextStatusLogTime)
            {
                _nextStatusLogTime = now + StatusLogInterval;
                LogStatus(player);
            }
        }

        private void LogStatus(Player player)
        {
            Avatar avatar = player.CurrentAvatar;
            if (avatar == null || avatar.IsInWorld == false)
                return;

            Agent target = _game.EntityManager.GetEntity<Agent>(_targetId);
            Logger.Trace($"Status [{this}]: pos={avatar.RegionLocation.Position.ToStringNames()} health={(long)avatar.Properties[PropertyEnum.Health]}/{(long)avatar.Properties[PropertyEnum.HealthMax]} " +
                $"level={avatar.CharacterLevel} leaderDistance={_lastLeaderDistance:0} xp={(long)avatar.Properties[PropertyEnum.ExperiencePoints]} moving={avatar.Locomotor?.IsMoving} " +
                $"target={target?.PrototypeName ?? "none"}{(target != null ? $" ({(long)target.Properties[PropertyEnum.Health]}/{(long)target.Properties[PropertyEnum.HealthMax]} at {Vector3.Distance2D(avatar.RegionLocation.Position, target.RegionLocation.Position):0}, sight={avatar.LineOfSightTo(target)})" : string.Empty)} activePower={avatar.ActivePowerRef.GetNameFormatted()} ignored={_ignoredTargets.Count} powersUsed={_powersUsed} kills={_kills} heals={_heals} retreats={_retreats} " +
                $"powers=[{string.Join(", ", _powerUseCounts.OrderByDescending(kvp => kvp.Value).Select(kvp => $"{kvp.Key}:{kvp.Value}"))}]");
        }

        #region Messages

        /// <summary>
        /// Answers the messages a real game client has to acknowledge to make progress (loading cells, loading screens, cinematics).
        /// </summary>
        private void ProcessMessages(Player player)
        {
            while (Client.TryDequeueMessage(out IMessage message))
            {
                switch (message)
                {
                    case NetMessageCellCreate cellCreate:
                        player.OnCellLoaded(cellCreate.CellId, player.AOI.RegionId);
                        break;

                    case NetMessageDequeueLoadingScreen:
                        player.OnLoadingScreenFinished();
                        break;

                    case NetMessagePlayKismetSeq playKismetSeq:
                        player.OnPlayKismetSeqDone((PrototypeId)playKismetSeq.KismetSeqPrototypeId, 0);
                        break;

                    case NetMessageQueueFullscreenMovie queueFullscreenMovie:
                        player.OnFullscreenMovieFinished((PrototypeId)queueFullscreenMovie.MoviePrototypeId, true, 0);
                        break;

                    default:
                        // Players talking to the bot
                        Chat.OnMessage(message);
                        break;
                }
            }
        }

        #endregion

        #region Behavior

        private void Think(Player player, TimeSpan now)
        {
            Avatar avatar = player.CurrentAvatar;
            if (avatar == null || avatar.IsInWorld == false || player.IsOnLoadingScreen)
                return;

            if (avatar.IsDead)
            {
                HandleDeath(player, avatar, now);
                return;
            }

            _deathTime = TimeSpan.Zero;

            // Keep the team-up and vanity pet out
            if (now >= _nextCompanionCheckTime)
            {
                _nextCompanionCheckTime = now + CompanionCheckInterval;
                BotCompanions.Update(player, avatar);
            }

            // Town bots walk around their hub, zone bots fight in their zone
            if (Client.IsHostedBot)
            {
                ThinkTownBot(player, avatar, now);
                return;
            }

            // Free bots hunt enemies on their own
            if (Client.HasLeader == false)
            {
                if (TryHeal(avatar, now))
                    return;

                Agent freeTarget = FindTarget(avatar, avatar.RegionLocation.Position, FreeBotSearchRadius, float.MaxValue);
                if (freeTarget != null)
                    Attack(avatar, freeTarget, now);
                else
                {
                    ReleaseHeldPower(avatar);
                    Roam(avatar, now);
                }

                return;
            }

            // Find the leader, log out if they are gone for good
            Player leaderPlayer = _game.EntityManager.GetEntityByDbGuid<Player>(Client.LeaderDbId);
            Avatar leaderAvatar = leaderPlayer?.CurrentAvatar;
            if (leaderAvatar == null || leaderAvatar.IsInWorld == false)
            {
                if (_leaderMissingSince == TimeSpan.Zero)
                    _leaderMissingSince = now;
                else if (now - _leaderMissingSince > LeaderMissingTimeout)
                {
                    Logger.Info($"Think(): Leader of bot [{this}] is gone, logging out");
                    Client.Disconnect();
                    return;
                }

                // The leader is in a region that runs in another game instance (e.g. a private story region).
                // A remote teleport lets the player manager move the bot there.
                if (leaderPlayer == null)
                    TryTeleportToLeader(player, now);

                return;
            }

            _leaderMissingSince = TimeSpan.Zero;

            // Keep the leader's level: a stronger bot would make the region spawn stronger enemies
            if (avatar.CharacterLevel != leaderAvatar.CharacterLevel)
            {
                Logger.Trace($"Think(): Bot [{this}] changes level {avatar.CharacterLevel} => {leaderAvatar.CharacterLevel} to match its leader");
                bool levelUp = leaderAvatar.CharacterLevel > avatar.CharacterLevel && _announcedJoin;
                avatar.InitializeLevel(leaderAvatar.CharacterLevel);
                BotGear.UpdateGear(player, avatar);
                BotCompanions.ChooseTalents(player, avatar);

                if (levelUp)
                    Chat.OnEvent(BotChatEvent.PartyLevelUp, leaderPlayer.GetName());
            }

            // Stay with the leader (a "stay" order ends when the leader leaves the region)
            if (leaderAvatar.Region != avatar.Region)
            {
                _staying = false;
                TryTeleportToLeader(player, now);
                return;
            }

            float leaderDistance = Vector3.Distance2D(avatar.RegionLocation.Position, leaderAvatar.RegionLocation.Position);
            _lastLeaderDistance = leaderDistance;

            // "come": catch up right away
            if (_comeRequested)
            {
                _comeRequested = false;
                if (leaderDistance > 350f)
                {
                    _nextTeleportTime = TimeSpan.Zero;
                    TryTeleportToLeader(player, now);
                    return;
                }
            }

            if (_staying == false && leaderDistance > TeleportDistance)
            {
                TryTeleportToLeader(player, now);
                return;
            }

            // Say hello once the bot has arrived at its leader
            if (_announcedJoin == false && leaderDistance < 600f)
            {
                _announcedJoin = true;
                Chat.OnEvent(BotChatEvent.PartyJoin, leaderPlayer.GetName());
            }

            // Heal up or fall back to the leader when hurt
            if (TryHeal(avatar, now))
                return;

            if (_staying == false && UpdateRetreat(avatar, leaderAvatar, now))
                return;

            // Fight enemies around the leader (or around the spot the bot was told to hold).
            // Passive bots only defend the area right around their leader.
            Vector3 leashCenter = _staying ? _stayPosition : leaderAvatar.RegionLocation.Position;
            float leashRadius = _staying ? StayLeashRadius : (_passive ? PassiveLeashRadius : LeaderLeashRadius);

            Agent target = FindTarget(avatar, leashCenter, leashRadius, leashRadius);
            if (target != null)
            {
                _stuckSince = TimeSpan.Zero;
                Attack(avatar, target, now);
                return;
            }

            ReleaseHeldPower(avatar);

            // Holding a position: walk back to it after fighting
            if (_staying)
            {
                float stayDistance = Vector3.Distance2D(avatar.RegionLocation.Position, _stayPosition);
                if (stayDistance > 120f && avatar.Locomotor != null && (avatar.Locomotor.IsMoving == false || _followedEntityId != Entity.InvalidId))
                {
                    _followedEntityId = Entity.InvalidId;
                    LocomotionOptions options = new();
                    avatar.Locomotor.PathTo(_stayPosition, ref options);
                }

                return;
            }

            // Otherwise follow, and catch up by teleporting when following does not work

            if (IsStuckBehindLeader(avatar, leaderDistance, now))
            {
                TryTeleportToLeader(player, now);
                return;
            }

            Follow(avatar, leaderAvatar, leaderDistance);
        }

        /// <summary>
        /// Returns true if the bot has been far from its leader for a while without getting any closer (e.g. no path).
        /// </summary>
        private bool IsStuckBehindLeader(Avatar avatar, float leaderDistance, TimeSpan now)
        {
            if (leaderDistance < StuckDistance)
            {
                _stuckSince = TimeSpan.Zero;
                return false;
            }

            Vector3 position = avatar.RegionLocation.Position;
            if (_stuckSince == TimeSpan.Zero || Vector3.Distance2D(position, _stuckCheckPosition) > StuckMoveTolerance || leaderDistance < _stuckCheckLeaderDistance - StuckMoveTolerance)
            {
                _stuckSince = now;
                _stuckCheckPosition = position;
                _stuckCheckLeaderDistance = leaderDistance;
                return false;
            }

            if (now - _stuckSince < StuckTimeout)
                return false;

            Logger.Trace($"IsStuckBehindLeader(): Bot [{this}] is stuck {leaderDistance:0} units away from its leader");
            _stuckSince = TimeSpan.Zero;
            return true;
        }

        /// <summary>
        /// Runs back to the leader for a few seconds when health is low. Returns true while retreating.
        /// </summary>
        private bool UpdateRetreat(Avatar avatar, Avatar leaderAvatar, TimeSpan now)
        {
            float health = GetHealthFraction(avatar);

            if (_retreatUntil == TimeSpan.Zero)
            {
                if (health > RetreatHealthFraction || now < _nextRetreatTime)
                    return false;

                Logger.Trace($"UpdateRetreat(): Bot [{this}] falls back to its leader at {health:P0} health");
                ReleaseHeldPower(avatar);
                Chat.OnEvent(BotChatEvent.PartyRetreat, leaderAvatar.GetOwnerOfType<Player>()?.GetName());
                _retreats++;
                _retreatUntil = now + RetreatDuration;
                _targetId = Entity.InvalidId;
                _followedEntityId = Entity.InvalidId;
            }

            if (now >= _retreatUntil || health >= RetreatEndHealthFraction)
            {
                _retreatUntil = TimeSpan.Zero;
                _nextRetreatTime = now + RetreatCooldown;
                StopMoving(avatar);
                return false;
            }

            if (avatar.Locomotor != null && (_followedEntityId != leaderAvatar.Id || IsLocomotorIdle(avatar)))
            {
                avatar.Locomotor.FollowEntity(leaderAvatar.Id, RetreatFollowDistance);
                _followedEntityId = leaderAvatar.Id;
            }

            return true;
        }

        private void HandleDeath(Player player, Avatar avatar, TimeSpan now)
        {
            if (_deathTime == TimeSpan.Zero)
            {
                _deathTime = now;
                ReleaseHeldPower(avatar);
                Chat.OnEvent(BotChatEvent.PartyDeath);
                _retreatUntil = TimeSpan.Zero;
                _targetId = Entity.InvalidId;
                _followedEntityId = Entity.InvalidId;
                return;
            }

            if (now - _deathTime < ResurrectDelay)
                return;

            Logger.Trace($"HandleDeath(): Resurrecting bot [{this}]");
            avatar.Resurrect();
            _deathTime = TimeSpan.Zero;
        }

        private void TryTeleportToLeader(Player player, TimeSpan now)
        {
            if (now < _nextTeleportTime)
                return;

            _nextTeleportTime = now + TeleportCooldown;
            ReleaseHeldPower(player.CurrentAvatar);
            _targetId = Entity.InvalidId;
            _followedEntityId = Entity.InvalidId;

            Logger.Trace($"TryTeleportToLeader(): Bot [{this}] teleporting to its leader");

            using var teleporterHandle = TeleporterPool.Get(out Teleporter teleporter);
            teleporter.Initialize(player, TeleportContextEnum.TeleportContext_Party);
            teleporter.TeleportToPlayer(Client.LeaderDbId);
        }

        private void Follow(Avatar avatar, WorldEntity followTarget, float distance)
        {
            if (followTarget is Avatar)
                _targetId = Entity.InvalidId;

            if (avatar.Locomotor == null)
                return;

            if (distance > FollowStartDistance)
            {
                if (_followedEntityId != followTarget.Id || IsLocomotorIdle(avatar))
                {
                    avatar.Locomotor.FollowEntity(followTarget.Id, FollowStopDistance);
                    _followedEntityId = followTarget.Id;
                }
            }
            else if (_followedEntityId != Entity.InvalidId && distance < FollowStopDistance)
            {
                StopMoving(avatar);
            }
        }

        /// <summary>
        /// Returns true if the bot can walk up to the target, or hit it from where it stands with its basic power.
        /// </summary>
        private bool IsTargetReachable(Avatar avatar, Agent target, out bool reachableOnFoot)
        {
            reachableOnFoot = false;

            Locomotor locomotor = avatar.Locomotor;
            if (locomotor == null)
                return true;

            reachableOnFoot = locomotor.GeneratePath(_probePath, target.RegionLocation.Position, PathGenerationFlags.Default, 0f, target) == NaviPathResult.Success;
            if (reachableOnFoot)
                return true;

            // Ranged heroes can still shoot at a target on a ledge that is within range
            Power primaryPower = avatar.GetPowerInSlot(AbilitySlot.PrimaryAction);
            if (primaryPower == null)
                return false;

            return primaryPower.IsInRange(target, RangeCheckType.Activation);
        }

        private void Attack(Avatar avatar, Agent target, TimeSpan now)
        {
            if (target.Id != _targetId)
            {
                // Targets the bot can neither walk to nor hit from where it stands (on a ledge, behind a fence) are left alone for a while
                if (IsTargetReachable(avatar, target, out _targetReachableOnFoot) == false)
                {
                    _ignoredTargets[target.Id] = now + IgnoredTargetDuration;
                    _targetId = Entity.InvalidId;
                    return;
                }

                _targetId = target.Id;
                _targetProgressTime = now;
                _targetHealth = (long)target.Properties[PropertyEnum.Health];
                _targetDistance = Vector3.Distance2D(avatar.RegionLocation.Position, target.RegionLocation.Position);

                if (target.GetRankPrototype()?.IsRankBossOrMiniBoss == true)
                    Chat.OnEvent(BotChatEvent.PartyBoss);
            }

            // Progress means the target loses health or the bot gets closer to it. Using powers alone does not count:
            // some targets (spawners, immune or unreachable enemies) never lose health.
            long targetHealth = (long)target.Properties[PropertyEnum.Health];
            float targetDistance = Vector3.Distance2D(avatar.RegionLocation.Position, target.RegionLocation.Position);
            if (targetHealth < _targetHealth || targetDistance < _targetDistance - 50f)
            {
                _targetProgressTime = now;
                _targetDistance = targetDistance;
            }
            _targetHealth = targetHealth;

            // Keep holding beams and charged shots until it is time to let go
            if (UpdateHeldPower(avatar, target, now))
                return;

            // Give up on targets we cannot hurt or reach, try them again later (bosses get longer, they can be immune for a while)
            TimeSpan giveUpTime = target.GetRankPrototype()?.IsRankBossOrMiniBoss == true ? BossGiveUpTime : TargetGiveUpTime;
            if (now - _targetProgressTime > giveUpTime)
            {
                _ignoredTargets[target.Id] = now + IgnoredTargetDuration;
                _targetId = Entity.InvalidId;
                StopMoving(avatar);
                return;
            }

            Power primaryPower = avatar.GetPowerInSlot(AbilitySlot.PrimaryAction);
            if (primaryPower == null)
            {
                LogPowerFailure(now, $"Bot [{this}] has no power in its primary slot");
                Follow(avatar, target, Vector3.Distance2D(avatar.RegionLocation.Position, target.RegionLocation.Position));
                return;
            }

            if (avatar.IsExecutingPower)
                return;

            // Powers do not go through walls: without a line of sight the bot only moves
            bool lineOfSight = avatar.LineOfSightTo(target);
            Power power = ChoosePower(avatar, target, primaryPower, lineOfSight);

            // Approach the target until it is in range of the basic power and in sight (around corners, the path leads there)
            if (power == null)
            {
                bool inRange = primaryPower.IsInRange(target, RangeCheckType.Activation);
                if ((inRange == false || lineOfSight == false) && (_followedEntityId != target.Id || IsLocomotorIdle(avatar) || _followingForSight != (lineOfSight == false)))
                {
                    // Out of sight: walk right up to it, the path goes around the obstacle
                    float range = lineOfSight ? MathF.Max(primaryPower.GetRange() * 0.8f, 30f) : 40f;
                    avatar.Locomotor?.FollowEntity(target.Id, range);
                    _followedEntityId = target.Id;
                    _followingForSight = lineOfSight == false;
                }

                return;
            }

            StopMoving(avatar);

            Vector3 targetPosition = target.RegionLocation.Position;
            avatar.Locomotor?.LookAt(targetPosition);

            PowerActivationSettings settings = new(avatar.RegionLocation.Position);
            settings.TargetEntityId = power.GetTargetingShape() == TargetingShapeType.Self ? avatar.Id : target.Id;
            settings.TargetPosition = targetPosition;
            settings.FXRandomSeed = _game.Random.Next(1, 10000);
            settings.PowerRandomSeed = _game.Random.Next(1, 10000);

            HeldPowerKind heldKind = GetHeldPowerKind(power);
            PowerUseResult result = heldKind == HeldPowerKind.None
                ? avatar.ActivatePower(power.PrototypeDataRef, ref settings)
                : ActivateHeldPower(avatar, power, heldKind, ref settings, now);

            if (result == PowerUseResult.Success)
            {
                _powersUsed++;

                string powerName = power.PrototypeDataRef.GetNameFormatted();
                if (_powerUseCounts.ContainsKey(powerName) == false && LoggedPowers.TryAdd(power.PrototypeDataRef, true))
                {
                    Logger.Debug($"Attack(): Bot [{this}] first use of {powerName}: shape={power.GetTargetingShape()} needsTarget={power.NeedsTarget()} range={power.GetRange():0} " +
                        $"aoe={power.GetAOERadius():0} movement={power.IsMovementPower()} toggled={power.IsToggled()} recurring={power.IsRecurring()} channel={power.IsChannelingPower()} " +
                        $"cancelOnRelease={power.IsCancelledOnRelease()} charge={power.GetChargingTime().TotalMilliseconds:0} cooldown={power.GetCooldownDuration().TotalSeconds:0.#} distance={Vector3.Distance2D(avatar.RegionLocation.Position, targetPosition):0}");
                }

                if (heldKind != HeldPowerKind.None)
                    powerName += $"/{heldKind}";
                else if (power.IsToggled())
                    powerName += "/Toggle";
                else if (power.IsMovementPower())
                    powerName += "/Move";
                else if (power.IsChannelingPower())
                    powerName += "/Channel";
                else if (power.GetChargingTime() > TimeSpan.Zero)
                    powerName += "/Charge";
                _powerUseCounts[powerName] = _powerUseCounts.GetValueOrDefault(powerName) + 1;

                if (Power.IsUltimatePower(power.Prototype))
                    _forceUltimate = false;
            }
            else if (result != PowerUseResult.PowerInProgress && result != PowerUseResult.MinimumReactivateTime)
                LogPowerFailure(now, $"Bot [{this}] failed to activate {power.PrototypeDataRef.GetNameFormatted()}: {result}");
        }

        /// <summary>
        /// Picks the best power on the bot's action bar that can be used on the target right now, or null if none is in range.
        /// </summary>
        private Power ChoosePower(Avatar avatar, Agent target, Power primaryPower, bool lineOfSight)
        {
            Vector3 targetPosition = target.RegionLocation.Position;
            float targetDistance = Vector3.Distance2D(avatar.RegionLocation.Position, targetPosition);
            int nearbyEnemies = CountEnemiesNear(avatar, targetPosition, ClusterRadius);
            bool isBossTarget = target.GetRankPrototype()?.IsRankBossOrMiniBoss == true;
            float primaryRange = primaryPower.GetRange();

            Power bestPower = null;
            float bestScore = float.MinValue;

            foreach (AbilitySlot slot in CombatSlots)
            {
                Power power = GetPowerForSlot(avatar, slot);
                if (power == null || IsUsableByBot(power) == false)
                    continue;

                // Out of sight nothing is used, not even area powers around the bot: they would hit a wall and look like attacking thin air
                if (lineOfSight == false)
                    continue;

                float score = ScorePower(power, targetDistance, primaryRange, nearbyEnemies, isBossTarget);
                if (score <= bestScore)
                    continue;

                ulong targetId = power.GetTargetingShape() == TargetingShapeType.Self ? avatar.Id : target.Id;
                if (avatar.CanActivatePower(power, targetId, targetPosition) != PowerUseResult.Success)
                    continue;

                bestPower = power;
                bestScore = score;
            }

            return bestPower;
        }

        private float ScorePower(Power power, float targetDistance, float primaryRange, int nearbyEnemies, bool isBossTarget)
        {
            PowerPrototype powerProto = power.Prototype;
            bool hasCooldown = power.GetCooldownDuration() > TimeSpan.Zero;
            bool isAreaPower = power.TargetsAOE() || power.IsOwnerCenteredAOE();

            // Owner-centered area powers and self buffs only make sense close to the enemies
            if (power.IsOwnerCenteredAOE() || power.GetTargetingShape() == TargetingShapeType.Self)
            {
                float reach = MathF.Max(power.GetAOERadius(), 150f);
                if (targetDistance > reach)
                    return float.MinValue;
            }

            // Activating a toggle that is on would switch it off again
            if (power.IsToggled() && power.IsToggledOn())
                return float.MinValue;

            float score;
            if (Power.IsUltimatePower(powerProto))
            {
                // Save the ultimate for bosses and large groups
                if (isBossTarget == false && nearbyEnemies < UltimateMinEnemies && _forceUltimate == false)
                    return float.MinValue;
                score = 100f;
            }
            else if (power.IsToggled())
                score = 60f;    // Auras and stances are switched on once and stay on
            else if (power.IsMovementPower())
            {
                // Leaping at a target there is no path to fails, so only use them on targets the bot can walk to
                if (_targetReachableOnFoot == false)
                    return float.MinValue;

                // Leaps and dashes into the enemies: melee heroes use them freely,
                // ranged heroes only to close in on targets beyond their basic power's range
                if (primaryRange >= RangedHeroMinRange && targetDistance <= primaryRange)
                    return float.MinValue;
                score = 35f;
            }
            else if (isAreaPower && nearbyEnemies >= AreaPowerMinEnemies)
                score = hasCooldown ? 70f : 55f;
            else if (hasCooldown)
                score = 50f;
            else if (power.GetEnduranceCost(ManaType.Type1, false) > 0f || power.GetEnduranceCost(ManaType.Type2, false) > 0f)
                score = 30f;    // Spenders, used while there is spirit/endurance left
            else
                score = 10f;    // Basic powers that build up resources

            // A bit of randomness, so bots with several similar powers mix them
            return score + _game.Random.NextFloat() * 8f;
        }

        /// <summary>
        /// Travel powers and item powers are left out, everything else on the action bar is fair game.
        /// </summary>
        private static bool IsUsableByBot(Power power)
        {
            if (power.Prototype == null)
                return false;

            if (power.IsTravelPower() || power.IsItemPower())
                return false;

            return true;
        }

        #region Held Powers

        // Powers a player has to hold the button for (beams, hold-and-release shots, channels cancelled on release)
        private enum HeldPowerKind { None, Recurring, Channel, HoldAndRelease }

        private static readonly TimeSpan HeldPowerStartTimeout = TimeSpan.FromMilliseconds(600);
        private static readonly TimeSpan MaxHoldTime = TimeSpan.FromSeconds(4);
        private static readonly TimeSpan MinHoldTime = TimeSpan.FromSeconds(1.5);

        private HeldPowerKind _heldPowerKind;
        private PrototypeId _heldPowerRef;
        private ulong _heldTargetId;
        private TimeSpan _heldSince;
        private TimeSpan _heldUntil;

        private bool IsHoldingPower { get => _heldPowerKind != HeldPowerKind.None; }

        private static HeldPowerKind GetHeldPowerKind(Power power)
        {
            if (power.IsSecondActivateOnRelease())
                return HeldPowerKind.HoldAndRelease;

            if (power.IsRecurring())
                return HeldPowerKind.Recurring;

            // Other channels end on their own after their loop time, only the ones cancelled on release need to be let go
            if (power.IsChannelingPower() && power.IsCancelledOnRelease())
                return HeldPowerKind.Channel;

            return HeldPowerKind.None;
        }

        private TimeSpan GetHoldDuration(Power power, HeldPowerKind kind)
        {
            TimeSpan duration;

            if (kind == HeldPowerKind.HoldAndRelease && power.Prototype.ExtraActivation is SecondaryActivateOnReleasePrototype releaseProto)
            {
                // Hold until fully charged
                int releaseTimeMS = releaseProto.MaxReleaseTimeMS > 0 ? releaseProto.MaxReleaseTimeMS : releaseProto.MinReleaseTimeMS;
                duration = TimeSpan.FromMilliseconds(releaseTimeMS + 50);
            }
            else
            {
                // Keep beams and channels up for a few seconds, but at least as long as they have to run
                duration = MinHoldTime + TimeSpan.FromSeconds(_game.Random.NextFloat() * 1.5f);
                TimeSpan minTime = power.GetChannelMinTime();
                if (minTime > duration)
                    duration = minTime;
            }

            return Clock.Min(duration, MaxHoldTime);
        }

        /// <summary>
        /// Starts a power the bot has to keep holding. Recurring powers are kept up through the avatar's continuous power,
        /// just like a client does while its button is pressed.
        /// </summary>
        private PowerUseResult ActivateHeldPower(Avatar avatar, Power power, HeldPowerKind kind, ref PowerActivationSettings settings, TimeSpan now)
        {
            if (kind == HeldPowerKind.Recurring)
                avatar.SetContinuousPower(power.PrototypeDataRef, settings.TargetEntityId, settings.TargetPosition, settings.PowerRandomSeed, false);

            PowerUseResult result = avatar.ActivatePower(power.PrototypeDataRef, ref settings);
            if (result != PowerUseResult.Success)
            {
                if (kind == HeldPowerKind.Recurring)
                    avatar.SetContinuousPower(PrototypeId.Invalid, Entity.InvalidId, Vector3.Zero, 0, false);

                return result;
            }

            _heldPowerKind = kind;
            _heldPowerRef = power.PrototypeDataRef;
            _heldTargetId = settings.TargetEntityId;
            _heldSince = now;
            _heldUntil = now + GetHoldDuration(power, kind);
            return result;
        }

        /// <summary>
        /// Keeps holding the current held power on the target, or lets go once it is time. Returns true while the bot is busy with it.
        /// </summary>
        private bool UpdateHeldPower(Avatar avatar, Agent target, TimeSpan now)
        {
            if (IsHoldingPower == false)
                return false;

            Power power = avatar.GetPower(_heldPowerRef);
            if (power == null)
            {
                ClearHeldPower();
                return false;
            }

            bool targetGone = target == null || target.IsDead || target.IsInWorld == false;
            bool timeUp = now >= _heldUntil;

            switch (_heldPowerKind)
            {
                case HeldPowerKind.Recurring:
                    // The power ended on its own (e.g. out of spirit or interrupted)
                    if (power.IsActive == false && now - _heldSince > HeldPowerStartTimeout)
                    {
                        ReleaseHeldPower(avatar);
                        return false;
                    }

                    if (timeUp || targetGone)
                    {
                        ReleaseHeldPower(avatar);
                        return true;
                    }

                    // Sweep the beam over to a new target
                    if (target.Id != _heldTargetId)
                    {
                        avatar.SetContinuousPower(_heldPowerRef, target.Id, target.RegionLocation.Position, _game.Random.Next(1, 10000), false);
                        _heldTargetId = target.Id;
                    }

                    avatar.Locomotor?.LookAt(target.RegionLocation.Position);
                    return true;

                case HeldPowerKind.Channel:
                    if (power.IsActive == false && now - _heldSince > HeldPowerStartTimeout)
                    {
                        ClearHeldPower();
                        return false;
                    }

                    if (timeUp || targetGone)
                    {
                        ReleaseHeldPower(avatar);
                        return true;
                    }

                    return true;

                case HeldPowerKind.HoldAndRelease:
                    if (timeUp || targetGone)
                    {
                        ReleaseHeldPower(avatar, target);
                        return true;
                    }

                    if (target != null)
                        avatar.Locomotor?.LookAt(target.RegionLocation.Position);

                    return true;
            }

            return false;
        }

        /// <summary>
        /// Lets go of the held power the way a client does when its button is released.
        /// </summary>
        private void ReleaseHeldPower(Avatar avatar, Agent target = null)
        {
            if (IsHoldingPower == false)
                return;

            Power power = avatar?.GetPower(_heldPowerRef);

            switch (_heldPowerKind)
            {
                case HeldPowerKind.Recurring:
                    if (avatar != null && avatar.ContinuousPowerDataRef == _heldPowerRef)
                        avatar.SetContinuousPower(PrototypeId.Invalid, Entity.InvalidId, Vector3.Zero, 0, false);
                    break;

                case HeldPowerKind.Channel:
                    if (power != null && power.IsActive)
                        power.EndPower(EndPowerFlags.ExplicitCancel | EndPowerFlags.ClientRequest);
                    break;

                case HeldPowerKind.HoldAndRelease:
                    if (power != null && avatar.IsInWorld && avatar.IsDead == false)
                    {
                        PowerActivationSettings settings = new(avatar.RegionLocation.Position);
                        if (target != null && target.IsInWorld && target.IsDead == false)
                        {
                            settings.TargetEntityId = target.Id;
                            settings.TargetPosition = target.RegionLocation.Position;
                        }
                        else
                        {
                            // Fire straight ahead if the target is gone
                            settings.TargetPosition = avatar.RegionLocation.Position + avatar.Forward * 200f;
                        }

                        power.ReleaseVariableActivation(ref settings);
                    }
                    break;
            }

            ClearHeldPower();
        }

        private void ClearHeldPower()
        {
            _heldPowerKind = HeldPowerKind.None;
            _heldPowerRef = PrototypeId.Invalid;
            _heldTargetId = Entity.InvalidId;
        }

        #endregion

        private int CountEnemiesNear(Avatar avatar, Vector3 position, float radius)
        {
            Region region = avatar.Region;
            if (region == null)
                return 0;

            int count = 0;
            foreach (WorldEntity worldEntity in region.IterateEntitiesInVolume(new Sphere(position, radius), new()))
            {
                if (worldEntity is Agent agent && IsValidTarget(avatar, position, float.MaxValue, agent))
                    count++;
            }

            return count;
        }

        /// <summary>
        /// Uses the medkit in the dedicated heal slot when health is low. Returns true if it was used.
        /// </summary>
        private bool TryHeal(Avatar avatar, TimeSpan now)
        {
            if (avatar.IsExecutingPower || GetHealthFraction(avatar) > HealHealthFraction)
                return false;

            Power healPower = GetPowerForSlot(avatar, AbilitySlot.DedicatedHealSlot);
            if (healPower == null)
            {
                LogPowerFailure(now, $"Bot [{this}] has no power in its heal slot");
                return false;
            }

            PowerUseResult canActivateResult = avatar.CanActivatePower(healPower, avatar.Id, avatar.RegionLocation.Position);
            if (canActivateResult != PowerUseResult.Success)
            {
                if (canActivateResult != PowerUseResult.PowerInProgress && healPower.IsOnCooldown() == false)
                    LogPowerFailure(now, $"Bot [{this}] cannot use {healPower.PrototypeDataRef.GetNameFormatted()}: {canActivateResult}");
                return false;
            }

            ReleaseHeldPower(avatar);

            PowerActivationSettings settings = new(avatar.RegionLocation.Position);
            settings.TargetEntityId = avatar.Id;
            settings.TargetPosition = avatar.RegionLocation.Position;
            settings.FXRandomSeed = _game.Random.Next(1, 10000);
            settings.PowerRandomSeed = _game.Random.Next(1, 10000);

            if (avatar.ActivatePower(healPower.PrototypeDataRef, ref settings) != PowerUseResult.Success)
                return false;

            Logger.Trace($"TryHeal(): Bot [{this}] used {healPower.PrototypeDataRef.GetNameFormatted()} at {GetHealthFraction(avatar):P0} health");
            _heals++;
            return true;
        }

        /// <summary>
        /// The server does not track the dedicated heal and ultimate slots (the client fills them), so these powers are looked up directly.
        /// </summary>
        private static Power GetPowerForSlot(Avatar avatar, AbilitySlot slot)
        {
            switch (slot)
            {
                case AbilitySlot.DedicatedHealSlot:
                    return avatar.GetPower(GameDatabase.GlobalsPrototype.AvatarHealPower);

                case AbilitySlot.DedicatedUltimateSlot:
                    PrototypeId ultimateRef = avatar.AvatarPrototype?.UltimatePowerRef ?? PrototypeId.Invalid;
                    return ultimateRef != PrototypeId.Invalid ? avatar.GetPower(ultimateRef) : null;

                default:
                    return avatar.GetPowerInSlot(slot);
            }
        }

        private static float GetHealthFraction(Avatar avatar)
        {
            long healthMax = avatar.Properties[PropertyEnum.HealthMax];
            return healthMax > 0 ? (float)(long)avatar.Properties[PropertyEnum.Health] / healthMax : 1f;
        }

        #region Exploring

        private const float DistantEnemySearchRadius = 6000f;
        private const float PreferredEnemyDistance = 2000f;     // Enemies further away only draw the bot into unexplored parts
        private const float RoamProgressDistance = 60f;
        private static readonly TimeSpan RoamStuckTime = TimeSpan.FromSeconds(2.5);
        private const int MaxCellCandidates = 6;

        private readonly GeneratedPath _probePath = new();
        private int _roamFailures;
        private TimeSpan _lastRoamTime;
        private Vector3 _roamFailurePosition;
        private const int MaxRoamFailures = 3;
        private readonly HashSet<uint> _visitedCells = new();
        private readonly HashSet<uint> _unreachableCells = new();
        private ulong _roamRegionId;
        private Vector3 _roamGoal;
        private uint _roamGoalCellId;
        private Vector3 _roamProgressPosition;
        private TimeSpan _roamProgressTime;
        private ulong _roamObjectiveId;
        private readonly Dictionary<ulong, int> _objectiveRoamFailures = new();
        private const int MaxObjectiveRoamFailures = 3;
        private long _roamObjectiveSpotId;
        private readonly HashSet<long> _visitedObjectiveSpots = new();
        private readonly Dictionary<long, int> _objectiveSpotFailures = new();
        private const float ObjectiveSpotVisitDistance = 700f;
        private static readonly TimeSpan ObjectivePathRetryTime = TimeSpan.FromSeconds(30);
        private readonly Dictionary<long, TimeSpan> _objectiveSpotRetryTimes = new();
        private readonly Dictionary<ulong, TimeSpan> _objectiveEnemyRetryTimes = new();

        /// <summary>
        /// Explores the region when no enemy is close: walks towards enemies further away, then towards the region's objective
        /// enemies (bosses and enemies shown on the map, wherever they are, also while they are still dormant), otherwise cell
        /// by cell through parts of the region the bot has not been to yet. Exploring also makes the region spawn enemies around the bot.
        /// Only goals the navigation mesh has a complete path to are used, and the bot picks a new goal when it gets stuck.
        /// </summary>
        private void Roam(Avatar avatar, TimeSpan now)
        {
            Locomotor locomotor = avatar.Locomotor;
            Region region = avatar.Region;
            if (locomotor == null || region == null)
                return;

            if (_followedEntityId != Entity.InvalidId)
                StopMoving(avatar);

            // Start over in a new region
            if (_roamRegionId != region.Id)
            {
                _roamRegionId = region.Id;
                _visitedCells.Clear();
                _unreachableCells.Clear();
                _objectiveRoamFailures.Clear();
                _visitedObjectiveSpots.Clear();
                _objectiveSpotFailures.Clear();
                _objectiveSpotRetryTimes.Clear();
                _objectiveEnemyRetryTimes.Clear();
                _roamGoal = Vector3.Zero;
            }

            Vector3 position = avatar.RegionLocation.Position;
            Cell currentCell = avatar.Cell;
            if (currentCell != null)
                _visitedCells.Add(currentCell.Id);

            MarkVisitedObjectiveSpots(avatar);

            // Fighting, picking up loot or healing in between stops the locomotor: that goal is stale, not blocked
            if (now - _lastRoamTime > ThinkInterval * 2)
            {
                _roamGoal = Vector3.Zero;
                _roamGoalCellId = 0;
            }
            _lastRoamTime = now;

            float goalDistance = _roamGoal != Vector3.Zero ? Vector3.Distance2D(position, _roamGoal) : 0f;

            // On the way: keep going while making progress
            if (_roamGoal != Vector3.Zero && locomotor.IsEnabled && goalDistance > 120f)
            {
                if (Vector3.Distance2D(position, _roamProgressPosition) > RoamProgressDistance)
                {
                    _roamProgressPosition = position;
                    _roamProgressTime = now;
                    _roamFailures = 0;
                    return;
                }

                if (now - _roamProgressTime < RoamStuckTime)
                    return;

                OnRoamBlocked(avatar, "no progress");
            }
            else if (_roamGoal != Vector3.Zero && goalDistance > 120f && locomotor.HasPath && locomotor.IsPathComplete() == false)
            {
                // The locomotor gave up before the goal: something not on the navigation mesh is in the way (a car, a crowd, a door)
                OnRoamBlocked(avatar, "locomotor gave up");
            }
            else if (_roamGoal != Vector3.Zero)
            {
                _roamFailures = 0;

                // Arrived at an objective enemy that still cannot be fought (it stays dormant or untargetable): try others first
                if (_roamObjectiveId != Entity.InvalidId)
                    _objectiveRoamFailures[_roamObjectiveId] = _objectiveRoamFailures.GetValueOrDefault(_roamObjectiveId) + 1;

                // Arrived at an objective spot without getting close enough (it is on a ledge): it does not count as visited
                if (_roamObjectiveSpotId != 0 && _visitedObjectiveSpots.Contains(_roamObjectiveSpotId) == false)
                    _objectiveSpotFailures[_roamObjectiveSpotId] = _objectiveSpotFailures.GetValueOrDefault(_roamObjectiveSpotId) + 1;
            }

            _roamGoal = Vector3.Zero;
            _roamGoalCellId = 0;

            // After getting blocked, first step aside in some other direction
            bool found = _roamFailures > 0
                ? TryRoamToRandomSpot(avatar) || TryRoamToDistantEnemy(avatar, true) || TryRoamToNextCell(avatar, region)
                : TryRoamToDistantEnemy(avatar, true) || TryRoamToObjectiveEnemy(avatar) || TryRoamToObjectiveSpot(avatar) || TryRoamToNextCell(avatar, region) || TryRoamToDistantEnemy(avatar, false) || TryRoamToRandomSpot(avatar);

            if (found)
            {
                _roamProgressPosition = position;
                _roamProgressTime = now;
            }
        }

        /// <summary>
        /// Gives up on the current goal. After several failures in a row at the same spot the bot is nudged past the obstacle.
        /// </summary>
        private void OnRoamBlocked(Avatar avatar, string reason)
        {
            Vector3 position = avatar.RegionLocation.Position;
            Logger.Trace($"OnRoamBlocked(): Bot [{this}] is blocked on the way to {_roamGoal.ToStringNames()} ({reason}) at {position.ToStringNames()} after {(_game.CurrentTime - _roamProgressTime).TotalSeconds:0.0}s, moved {Vector3.Distance2D(position, _roamProgressPosition):0}");

            if (_roamGoalCellId != 0)
                _unreachableCells.Add(_roamGoalCellId);

            if (_roamObjectiveId != Entity.InvalidId)
                _objectiveRoamFailures[_roamObjectiveId] = _objectiveRoamFailures.GetValueOrDefault(_roamObjectiveId) + 1;

            if (_roamObjectiveSpotId != 0)
                _objectiveSpotFailures[_roamObjectiveSpotId] = _objectiveSpotFailures.GetValueOrDefault(_roamObjectiveSpotId) + 1;

            if (avatar.Locomotor.IsEnabled)
                avatar.Locomotor.Stop();

            if (_roamFailures == 0 || Vector3.Distance2D(position, _roamFailurePosition) > 150f)
            {
                _roamFailures = 1;
                _roamFailurePosition = position;
                return;
            }

            _roamFailures++;
            if (_roamFailures < MaxRoamFailures)
                return;

            // Last resort: a short hop towards the goal, onto the navigation mesh
            Vector3 direction = Vector3.SafeNormalize2D(_roamGoal - position);
            for (float hop = 250f; hop >= 100f; hop -= 50f)
            {
                Vector3 hopPosition = RegionLocation.ProjectToFloor(avatar.Region, position + direction * hop);
                if (Avatar.AdjustStartPositionIfNeeded(avatar.Region, ref hopPosition) == false)
                    continue;

                ChangePositionResult result = avatar.ChangeRegionPosition(hopPosition, null, ChangePositionFlags.Teleport);
                if (result == ChangePositionResult.PositionChanged || result == ChangePositionResult.Teleport)
                {
                    Logger.Trace($"OnRoamBlocked(): Bot [{this}] hopped {hop:0} units past an obstacle");
                    break;
                }
            }

            _roamFailures = 0;
        }

        /// <summary>
        /// Starts walking to the goal if the navigation mesh has a complete path there.
        /// </summary>
        private bool TryRoamTo(Avatar avatar, Vector3 goal, uint goalCellId)
        {
            Locomotor locomotor = avatar.Locomotor;
            if (locomotor.GeneratePath(_probePath, goal, PathGenerationFlags.Default) != NaviPathResult.Success)
                return false;

            LocomotionOptions options = new();
            if (locomotor.PathTo(goal, ref options) == false)
                return false;

            _roamGoal = goal;
            _roamGoalCellId = goalCellId;
            _roamObjectiveId = Entity.InvalidId;
            _roamObjectiveSpotId = 0;
            return true;
        }

        /// <summary>
        /// Bosses, mini bosses and enemies with a map icon (like the lieutenants in terminals that have to die before the boss
        /// shows up). Dormant ones count too: they only wake up when a player comes close.
        /// </summary>
        internal static bool IsObjectiveEnemy(Avatar avatar, Agent agent)
        {
            if (agent is Avatar || agent.IsAliveInWorld == false || agent.Region != avatar.Region)
                return false;

            if (avatar.IsHostileTo(agent) == false || (agent.IsDormant == false && agent.IsTargetable(avatar) == false))
                return false;

            if (agent.WorldEntityPrototype?.Icons?.MapIcon is PrototypeId mapIcon && mapIcon != PrototypeId.Invalid)
                return true;

            return agent.GetRankPrototype()?.IsRankBossOrMiniBoss == true;
        }

        /// <summary>
        /// Spawn spots of the region's mission encounters and bosses (what the map shows for objectives like terminal lieutenants).
        /// Their enemies only spawn once a player comes close, so these spots have to be visited.
        /// </summary>
        private static bool IsObjectiveSpot(SpawnReservation reservation)
        {
            if (reservation.State == MarkerState.Free || reservation.MissionRef == PrototypeId.Invalid)
                return false;

            string markerName = reservation.MarkerRef.GetNameFormatted();
            return markerName.StartsWith("EncounterOpenMission", StringComparison.Ordinal) || markerName.StartsWith("Boss", StringComparison.Ordinal);
        }

        // Reservation ids are only unique within their cell
        private static long GetSpotKey(SpawnReservation reservation) => ((long)(reservation.Cell?.Id ?? 0) << 32) | (uint)reservation.Id;

        private void MarkVisitedObjectiveSpots(Avatar avatar)
        {
            Vector3 position = avatar.RegionLocation.Position;
            foreach (SpawnReservation reservation in avatar.Region.SpawnMarkerRegistry.IterateReservationsInVolume(new Sphere(position, ObjectiveSpotVisitDistance)))
            {
                if (IsObjectiveSpot(reservation) && Vector3.Distance2D(position, reservation.MarkerPos) <= ObjectiveSpotVisitDistance)
                    _visitedObjectiveSpots.Add(GetSpotKey(reservation));
            }
        }

        /// <summary>
        /// Objective spots and their state, for the log.
        /// </summary>
        internal string DescribeObjectives(Avatar avatar)
        {
            List<string> parts = new();
            foreach (SpawnReservation reservation in avatar.Region.SpawnMarkerRegistry.IterateReservationsInVolume(new Sphere(avatar.RegionLocation.Position, 100000f)))
            {
                if (IsObjectiveSpot(reservation) == false)
                    continue;

                long key = GetSpotKey(reservation);
                parts.Add($"{reservation.MissionRef.GetNameFormatted()} at {reservation.MarkerPos.ToStringNames()} visited={_visitedObjectiveSpots.Contains(key)} mission={GetSpotMissionState(avatar, reservation)} failures={_objectiveSpotFailures.GetValueOrDefault(key)} retry={_game.CurrentTime < _objectiveSpotRetryTimes.GetValueOrDefault(key)}");
            }

            foreach (WorldEntity worldEntity in avatar.Region.Entities)
            {
                if (worldEntity is Agent agent && agent.GetRankPrototype()?.IsRankBossOrMiniBoss == true)
                    parts.Add($"{agent.PrototypeName} alive={agent.IsAliveInWorld} dormant={agent.IsDormant} hostile={avatar.IsHostileTo(agent)} targetable={agent.IsTargetable(avatar)}");
            }

            return string.Join("; ", parts);
        }

        private static MissionState GetSpotMissionState(Avatar avatar, SpawnReservation reservation)
        {
            return avatar.Region.MissionManager?.FindMissionByDataRef(reservation.MissionRef)?.State ?? MissionState.Invalid;
        }

        /// <summary>
        /// A spot still needs the bot while it has not been there, or while its mission is running: a boss like Kurse in terminals
        /// only shows up at its already visited spot once the lieutenants are dead.
        /// </summary>
        private bool IsObjectiveSpotPending(Avatar avatar, SpawnReservation reservation)
        {
            if (_objectiveSpotFailures.GetValueOrDefault(GetSpotKey(reservation)) >= MaxObjectiveRoamFailures)
                return false;

            return _visitedObjectiveSpots.Contains(GetSpotKey(reservation)) == false || GetSpotMissionState(avatar, reservation) == MissionState.Active;
        }

        /// <summary>
        /// Objective spots the bot still has to go to (and can still try to reach).
        /// </summary>
        internal bool HasPendingObjectiveSpots(Avatar avatar)
        {
            foreach (SpawnReservation reservation in avatar.Region.SpawnMarkerRegistry.IterateReservationsInVolume(new Sphere(avatar.RegionLocation.Position, 100000f)))
            {
                if (IsObjectiveSpot(reservation) && IsObjectiveSpotPending(avatar, reservation))
                    return true;
            }

            return false;
        }

        private bool TryRoamToObjectiveSpot(Avatar avatar)
        {
            Vector3 position = avatar.RegionLocation.Position;

            List<(float Distance, SpawnReservation Reservation)> spots = new();
            foreach (SpawnReservation reservation in avatar.Region.SpawnMarkerRegistry.IterateReservationsInVolume(new Sphere(position, 100000f)))
            {
                if (IsObjectiveSpot(reservation) == false || IsObjectiveSpotPending(avatar, reservation) == false)
                    continue;

                if (_game.CurrentTime < _objectiveSpotRetryTimes.GetValueOrDefault(GetSpotKey(reservation)))
                    continue;

                // At a running mission's spot already: wait there for what it spawns instead of walking to it again
                float distance = Vector3.Distance2D(position, reservation.MarkerPos);
                if (distance <= ObjectiveSpotVisitDistance)
                    continue;

                spots.Add((distance, reservation));
            }

            foreach (var spot in spots.OrderBy(spot => spot.Distance).Take(3))
            {
                if (TryRoamTo(avatar, spot.Reservation.MarkerPos, 0))
                {
                    _roamObjectiveSpotId = GetSpotKey(spot.Reservation);
                    Logger.Trace($"TryRoamToObjectiveSpot(): Bot [{this}] heads to {spot.Reservation.MarkerRef.GetNameFormatted()} ({spot.Reservation.MissionRef.GetNameFormatted()}) at {spot.Reservation.MarkerPos.ToStringNames()}, {spot.Distance:0} away");
                    return true;
                }

                // No path right now (often only for a while, from where the bot stands): try again later
                _objectiveSpotRetryTimes[GetSpotKey(spot.Reservation)] = _game.CurrentTime + ObjectivePathRetryTime;
            }

            return false;
        }

        /// <summary>
        /// Walks towards the nearest objective enemy anywhere in the region.
        /// </summary>
        private bool TryRoamToObjectiveEnemy(Avatar avatar)
        {
            Vector3 position = avatar.RegionLocation.Position;

            List<(float Distance, Agent Agent)> objectives = new();
            foreach (WorldEntity worldEntity in avatar.Region.Entities)
            {
                if (worldEntity is not Agent agent || IsObjectiveEnemy(avatar, agent) == false)
                    continue;

                if (_objectiveRoamFailures.GetValueOrDefault(agent.Id) >= MaxObjectiveRoamFailures)
                    continue;

                if (_game.CurrentTime < _objectiveEnemyRetryTimes.GetValueOrDefault(agent.Id))
                    continue;

                objectives.Add((Vector3.Distance2D(position, agent.RegionLocation.Position), agent));
            }

            foreach (var objective in objectives.OrderBy(objective => objective.Distance).Take(3))
            {
                if (TryRoamTo(avatar, objective.Agent.RegionLocation.Position, 0))
                {
                    _roamObjectiveId = objective.Agent.Id;
                    Logger.Trace($"TryRoamToObjectiveEnemy(): Bot [{this}] heads to {objective.Agent.PrototypeName} (dormant={objective.Agent.IsDormant}), {objective.Distance:0} away");
                    return true;
                }

                _objectiveEnemyRetryTimes[objective.Agent.Id] = _game.CurrentTime + ObjectivePathRetryTime;
            }

            return false;
        }

        /// <summary>
        /// Walks towards an enemy further away. With <paramref name="preferredOnly"/>, only enemies close by or in parts of the
        /// region the bot has not explored yet count, so it does not keep running back to areas it has already cleared.
        /// </summary>
        private bool TryRoamToDistantEnemy(Avatar avatar, bool preferredOnly)
        {
            Region region = avatar.Region;
            Vector3 position = avatar.RegionLocation.Position;

            // The closest few enemies further away, nearest first
            List<(float Distance, Agent Agent)> enemies = new();
            foreach (WorldEntity worldEntity in region.IterateEntitiesInVolume(new Sphere(position, DistantEnemySearchRadius), new()))
            {
                if (worldEntity is not Agent agent || IsValidTarget(avatar, position, float.MaxValue, agent) == false)
                    continue;

                float distance = Vector3.Distance2D(position, agent.RegionLocation.Position);
                if (preferredOnly && distance > PreferredEnemyDistance)
                {
                    Cell enemyCell = agent.Cell;
                    if (enemyCell == null || _visitedCells.Contains(enemyCell.Id))
                        continue;
                }

                enemies.Add((distance, agent));
            }

            foreach (var enemy in enemies.OrderBy(enemy => enemy.Distance).Take(4))
            {
                if (TryRoamTo(avatar, enemy.Agent.RegionLocation.Position, 0))
                    return true;
            }

            return false;
        }

        private bool TryRoamToNextCell(Avatar avatar, Region region)
        {
            Vector3 position = avatar.RegionLocation.Position;

            List<(float Distance, Cell Cell)> cells = new();
            foreach (Cell cell in region.Cells)
            {
                if (_visitedCells.Contains(cell.Id) || _unreachableCells.Contains(cell.Id))
                    continue;

                cells.Add((Vector3.Distance2D(position, cell.RegionBounds.Center), cell));
            }

            // Everything explored: go around again
            if (cells.Count == 0)
            {
                if (_visitedCells.Count > 1)
                {
                    Logger.Trace($"Roam(): Bot [{this}] explored all of {region.PrototypeName}, starting over");
                    _visitedCells.Clear();
                }

                return false;
            }

            foreach (var entry in cells.OrderBy(entry => entry.Distance).Take(MaxCellCandidates))
            {
                Cell cell = entry.Cell;

                // The cell's center may be inside a wall, so try a few points around it as well
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    Vector3 point = cell.RegionBounds.Center;
                    if (attempt > 0)
                    {
                        float angle = _game.Random.NextFloat() * MathF.PI * 2f;
                        float distance = 150f + _game.Random.NextFloat() * 350f;
                        point = new(point.X + MathF.Cos(angle) * distance, point.Y + MathF.Sin(angle) * distance, point.Z);
                    }

                    Vector3 goal = RegionLocation.ProjectToFloor(region, cell, point);
                    if (TryRoamTo(avatar, goal, cell.Id))
                        return true;
                }

                _unreachableCells.Add(cell.Id);
            }

            return false;
        }

        private bool TryRoamToRandomSpot(Avatar avatar)
        {
            Vector3 origin = avatar.RegionLocation.Position;
            for (int i = 0; i < 8; i++)
            {
                float angle = _game.Random.NextFloat() * MathF.PI * 2f;
                float distance = 400f + _game.Random.NextFloat() * 800f;
                Vector3 destination = new(origin.X + MathF.Cos(angle) * distance, origin.Y + MathF.Sin(angle) * distance, origin.Z);

                if (TryRoamTo(avatar, RegionLocation.ProjectToFloor(avatar.Region, destination), 0))
                    return true;
            }

            return false;
        }

        #endregion

        private void OnKill()
        {
            TimeSpan now = _game.CurrentTime;
            _recentKillTimes.Enqueue(now);
            while (_recentKillTimes.Count > 0 && now - _recentKillTimes.Peek() > KillStreakWindow)
                _recentKillTimes.Dequeue();

            if (_recentKillTimes.Count >= KillStreakCount)
            {
                _recentKillTimes.Clear();
                Chat.OnEvent(BotChatEvent.PartyKillStreak);
            }
        }

        #region Town Bots

        private static readonly TimeSpan TownJoinHostTime = TimeSpan.FromSeconds(60);       // Try to reach the host's instance this long after login
        private static readonly TimeSpan TownSpotRefreshInterval = TimeSpan.FromSeconds(30);
        private const float TownSpotSearchRadius = 4000f;

        private TimeSpan _townLoginTime;
        private bool _townSettled;
        private TimeSpan _townIdleUntil;
        private TimeSpan _townWalkStartTime;
        private bool _townWalking;
        private Vector3 _townLookAtPosition;
        private TimeSpan _nextTownSpotRefreshTime;
        private readonly List<ulong> _townSpots = new();

        /// <summary>
        /// Town bots join their host's hub instance once and then stroll between vendors, other players and random spots.
        /// They do not follow the host when the host leaves the hub.
        /// </summary>
        private void ThinkTownBot(Player player, Avatar avatar, TimeSpan now)
        {
            if (_townLoginTime == TimeSpan.Zero)
                _townLoginTime = now;

            if (_townSettled == false)
            {
                // The bot belongs to one region instance: the one its host was in when the bot was called
                Avatar hostAvatar = _game.EntityManager.GetEntityByDbGuid<Player>(Client.HostDbId)?.CurrentAvatar;
                bool hostHere = hostAvatar != null && hostAvatar.IsInWorld && hostAvatar.Region == avatar.Region;
                bool inOwnRegion = avatar.Region != null && avatar.Region.Id == Client.PopulationRegionId;

                if (inOwnRegion || hostHere || now - _townLoginTime > TownJoinHostTime)
                {
                    _townSettled = true;
                    Logger.Trace($"ThinkTownBot(): Bot [{this}] settles in {avatar.Region?.PrototypeName} (own instance: {inOwnRegion}, host here: {hostHere})");

                    // Zone bots fight at about their host's level
                    if (Client.IsZoneBot && Client.Level <= 0 && hostHere)
                    {
                        int level = Math.Clamp(hostAvatar.CharacterLevel + _game.Random.Next(-2, 2), 1, 60);
                        if (avatar.CharacterLevel != level)
                        {
                            avatar.InitializeLevel(level);
                            BotGear.UpdateGear(player, avatar);
                            BotCompanions.ChooseTalents(player, avatar);
                        }
                    }
                }
                else
                {
                    // The host is in another instance of a hub: go there
                    if (now >= _nextTeleportTime)
                    {
                        _nextTeleportTime = now + TeleportCooldown;
                        Logger.Trace($"ThinkTownBot(): Town bot [{this}] joins its host's instance");

                        using var teleporterHandle = TeleporterPool.Get(out Teleporter teleporter);
                        teleporter.Initialize(player, TeleportContextEnum.TeleportContext_Party);
                        teleporter.TeleportToPlayer(Client.HostDbId);
                    }

                    return;
                }
            }

            // Zone bots fight their way through the zone like other players
            if (Client.IsZoneBot)
            {
                if (TryHeal(avatar, now))
                    return;

                Agent zoneTarget = FindTarget(avatar, avatar.RegionLocation.Position, FreeBotSearchRadius, float.MaxValue);
                if (zoneTarget != null)
                    Attack(avatar, zoneTarget, now);
                else
                {
                    ReleaseHeldPower(avatar);
                    Roam(avatar, now);
                }

                return;
            }

            // Greetings and small talk
            Chat.UpdateTown(avatar, _game.BotManager.Bots);

            Locomotor locomotor = avatar.Locomotor;
            if (locomotor == null)
                return;

            // Walking to the next spot
            if (_townWalking)
            {
                bool arrived = locomotor.IsEnabled == false || locomotor.IsMoving == false;
                if (arrived && now - _townWalkStartTime > TimeSpan.FromSeconds(1) || now - _townWalkStartTime > TimeSpan.FromSeconds(25))
                {
                    if (locomotor.IsEnabled && locomotor.IsMoving)
                        locomotor.Stop();

                    _townWalking = false;
                    _townIdleUntil = now + TimeSpan.FromSeconds(3 + _game.Random.NextFloat() * 12f);

                    // Now and then show off a little
                    if (_game.Random.NextFloat() < 0.15f)
                        PlayEmote("Cheer,Laugh,Bow,Salute,Point,ShowOff,Pose,Agree,Yawn,Bored,Listen");

                    if (_townLookAtPosition != Vector3.Zero)
                        locomotor.LookAt(_townLookAtPosition);
                }

                return;
            }

            // Standing around for a bit
            if (now < _townIdleUntil)
                return;

            if (TryWalkToTownSpot(avatar, now))
            {
                _townWalking = true;
                _townWalkStartTime = now;
            }
            else
            {
                _townIdleUntil = now + TimeSpan.FromSeconds(2);
            }
        }

        private bool TryWalkToTownSpot(Avatar avatar, TimeSpan now)
        {
            Locomotor locomotor = avatar.Locomotor;
            Vector3 origin = avatar.RegionLocation.Position;

            RefreshTownSpots(avatar, now);

            // Mostly walk up to vendors, NPCs, waypoints and other players, sometimes just somewhere
            if (_townSpots.Count > 0 && _game.Random.NextFloat() < 0.7f)
            {
                for (int i = 0; i < 4; i++)
                {
                    WorldEntity spot = _game.EntityManager.GetEntity<WorldEntity>(_townSpots[_game.Random.Next(0, _townSpots.Count)]);
                    if (spot == null || spot.IsInWorld == false || spot.Region != avatar.Region)
                        continue;

                    Vector3 spotPosition = spot.RegionLocation.Position;
                    if (Vector3.Distance2D(origin, spotPosition) < 150f)
                        continue;

                    // Stop a little in front of it, a bit to the side so bots do not stack up
                    float angle = _game.Random.NextFloat() * MathF.PI * 2f;
                    float distance = spot.Bounds.Radius + 60f + _game.Random.NextFloat() * 80f;
                    Vector3 destination = new(spotPosition.X + MathF.Cos(angle) * distance, spotPosition.Y + MathF.Sin(angle) * distance, spotPosition.Z);

                    LocomotionOptions spotOptions = new();
                    if (locomotor.PathTo(destination, ref spotOptions))
                    {
                        _townLookAtPosition = spotPosition;
                        return true;
                    }
                }
            }

            for (int i = 0; i < 6; i++)
            {
                float angle = _game.Random.NextFloat() * MathF.PI * 2f;
                float distance = 250f + _game.Random.NextFloat() * 800f;
                Vector3 destination = new(origin.X + MathF.Cos(angle) * distance, origin.Y + MathF.Sin(angle) * distance, origin.Z);

                LocomotionOptions options = new();
                if (locomotor.PathTo(destination, ref options))
                {
                    _townLookAtPosition = Vector3.Zero;
                    return true;
                }
            }

            return false;
        }

        private void RefreshTownSpots(Avatar avatar, TimeSpan now)
        {
            if (now < _nextTownSpotRefreshTime)
                return;

            _nextTownSpotRefreshTime = now + TownSpotRefreshInterval;
            _townSpots.Clear();

            Region region = avatar.Region;
            if (region == null)
                return;

            foreach (WorldEntity worldEntity in region.IterateEntitiesInVolume(new Sphere(avatar.RegionLocation.Position, TownSpotSearchRadius), new()))
            {
                if (worldEntity == avatar || worldEntity.IsInWorld == false || worldEntity.IsDead)
                    continue;

                // Other heroes, NPCs and vendors (anything friendly that stands around), waypoints and region exits
                bool isSpot = worldEntity switch
                {
                    Avatar => true,
                    Transition => true,
                    Agent agent => agent.IsHostileTo(avatar) == false,
                    _ => false,
                };

                if (isSpot)
                    _townSpots.Add(worldEntity.Id);
            }
        }

        #endregion

        private static bool IsLocomotorIdle(Avatar avatar)
        {
            // The locomotor disables itself when it gives up following an entity
            Locomotor locomotor = avatar.Locomotor;
            return locomotor != null && (locomotor.IsEnabled == false || locomotor.IsFollowingEntity == false);
        }

        private void StopMoving(Avatar avatar)
        {
            if (_followedEntityId == Entity.InvalidId)
                return;

            if (avatar.Locomotor != null && avatar.Locomotor.IsEnabled)
                avatar.Locomotor.Stop();

            _followedEntityId = Entity.InvalidId;
        }

        private Agent FindTarget(Avatar avatar, Vector3 leashCenter, float searchRadius, float leashRadius)
        {
            Region region = avatar.Region;
            if (region == null)
                return null;

            // Keep the current target while it is valid
            Agent currentTarget = _game.EntityManager.GetEntity<Agent>(_targetId);
            if (currentTarget != null)
            {
                if (IsValidTarget(avatar, leashCenter, leashRadius, currentTarget))
                    return currentTarget;

                if (currentTarget.IsDead)
                {
                    _kills++;
                    if (currentTarget.GetRankPrototype()?.IsRankBossOrMiniBoss == true)
                        Logger.Info($"FindTarget(): Bot [{this}] defeated {currentTarget.PrototypeName} ({currentTarget.GetRankPrototype().Rank}) in {currentTarget.Region?.PrototypeName}");
                    OnKill();
                }
            }

            _targetId = Entity.InvalidId;

            // Forget ignored targets once their time is up
            if (_ignoredTargets.Count > 0)
            {
                TimeSpan now = _game.CurrentTime;
                foreach (var kvp in _ignoredTargets)
                {
                    if (kvp.Value <= now)
                        _ignoredTargets.Remove(kvp.Key);
                }
            }

            // Search around the leash center (the leader), but prefer enemies close to the bot
            Vector3 avatarPosition = avatar.RegionLocation.Position;
            Sphere searchVolume = new(leashCenter, searchRadius);

            Agent bestTarget = null;
            float bestDistanceSq = float.MaxValue;

            foreach (WorldEntity worldEntity in region.IterateEntitiesInVolume(searchVolume, new()))
            {
                if (worldEntity is not Agent agent)
                    continue;

                if (_ignoredTargets.ContainsKey(agent.Id) || IsValidTarget(avatar, leashCenter, leashRadius, agent) == false)
                    continue;

                float distanceSq = Vector3.DistanceSquared2D(avatarPosition, agent.RegionLocation.Position);
                if (distanceSq < bestDistanceSq)
                {
                    bestDistanceSq = distanceSq;
                    bestTarget = agent;
                }
            }

            return bestTarget;
        }

        private static bool IsValidTarget(Avatar avatar, Vector3 leashCenter, float leashRadius, Agent agent)
        {
            if (agent is Avatar)
                return false;

            if (agent.IsAliveInWorld == false || agent.IsDormant)
                return false;

            if (agent.Region != avatar.Region)
                return false;

            if (avatar.IsHostileTo(agent) == false || agent.IsTargetable(avatar) == false)
                return false;

            if (leashRadius == float.MaxValue)
                return true;

            float leashDistanceSq = Vector3.DistanceSquared2D(leashCenter, agent.RegionLocation.Position);
            return leashDistanceSq <= leashRadius * leashRadius;
        }

        private void LogPowerFailure(TimeSpan now, string message)
        {
            if (now < _nextPowerFailLogTime)
                return;

            _nextPowerFailLogTime = now + PowerFailLogInterval;
            Logger.Debug(message);
        }

        #endregion
    }
}

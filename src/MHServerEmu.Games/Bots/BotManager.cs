using MHServerEmu.Core.Logging;
using MHServerEmu.Games.Entities;
using MHServerEmu.Games.Entities.Avatars;
using MHServerEmu.Games.Entities.Inventories;
using MHServerEmu.Games.GameData;
using MHServerEmu.Games.Network;

namespace MHServerEmu.Games.Bots
{
    /// <summary>
    /// Keeps track of bot players in a <see cref="Game"/> and updates their <see cref="BotController"/> instances every frame.
    /// </summary>
    public class BotManager
    {
        private static readonly Logger Logger = LogManager.CreateLogger();

        private readonly Game _game;
        private readonly List<BotController> _bots = new();

        public int Count { get => _bots.Count; }
        public IReadOnlyList<BotController> Bots { get => _bots; }

        public BotManager(Game game)
        {
            _game = game;
        }

        /// <summary>
        /// Prepares a freshly loaded bot player before it enters the world: selects its hero and matches the leader's level.
        /// </summary>
        public void OnBotConnectionInitialized(PlayerConnection connection, BotFrontendClient client)
        {
            Player player = connection.Player;
            if (!Verify.IsNotNull(player)) return;

            SetUpAvatar(player, client);

            _bots.Add(new(_game, connection, client));
            Logger.Info($"Bot [{connection}] joined game [{_game}] as {player.CurrentAvatar?.PrototypeDataRef.GetNameFormatted()} (level {player.CurrentAvatar?.CharacterLevel})");
        }

        public void OnConnectionRemoved(PlayerConnection connection)
        {
            for (int i = _bots.Count - 1; i >= 0; i--)
            {
                if (_bots[i].Connection == connection)
                {
                    Logger.Info($"Bot [{connection}] left game [{_game}]");
                    _bots[i].Chat.OnRemoved();
                    BotStatusRegistry.Remove(_bots[i].Client.DbId);
                    _bots.RemoveAt(i);
                }
            }
        }

        public void Update()
        {
            foreach (BotController bot in _bots)
                bot.Update();
        }

        private void SetUpAvatar(Player player, BotFrontendClient client)
        {
            PrototypeId avatarProtoRef = client.AvatarProtoRef;

            Avatar avatar = player.GetAvatar(avatarProtoRef);
            if (!Verify.IsNotNull(avatar, $"Bot [{player}] has no avatar {avatarProtoRef.GetNameFormatted()}"))
                return;

            // Bots play any hero they are asked to, this does not affect the leader's account.
            AvatarUnlockType unlockType = player.GetAvatarUnlockType(avatarProtoRef);
            if (unlockType == AvatarUnlockType.None || unlockType == AvatarUnlockType.Starter)
                player.UnlockAvatar(avatarProtoRef, AvatarUnlockType.Default, false);

            avatar.IsBotControlled = true;

            if (player.CurrentAvatar != avatar)
            {
                Inventory avatarInPlay = player.GetInventory(InventoryConvenienceLabel.AvatarInPlay);
                InventoryResult result = avatar.ChangeInventoryLocation(avatarInPlay, 0);
                Verify.IsTrue(result == InventoryResult.Success, $"Failed to put {avatarProtoRef.GetNameFormatted()} in play for bot [{player}] ({result})");
            }

            // Match the level of the leader's current hero unless a level was requested
            // (the controller keeps matching it later in case the leader is in another game right now).
            int targetLevel = client.Level;
            if (targetLevel <= 0 && client.HasLeader)
            {
                Avatar leaderAvatar = _game.EntityManager.GetEntityByDbGuid<Player>(client.LeaderDbId)?.CurrentAvatar;
                if (leaderAvatar != null)
                    targetLevel = leaderAvatar.CharacterLevel;
            }

            // Bots are never stronger than their leader, otherwise the region scales its enemies up to the bot's level
            if (targetLevel > 0 && avatar.CharacterLevel != targetLevel)
                avatar.InitializeLevel(targetLevel);

            BotGear.UpdateGear(player, avatar);
            BotCompanions.ChooseCostume(player, avatar);
            BotCompanions.ChooseTalents(player, avatar);
        }
    }
}

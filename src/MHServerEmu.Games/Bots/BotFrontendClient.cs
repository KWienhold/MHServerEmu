using System.Collections.Concurrent;
using Google.ProtocolBuffers;
using MHServerEmu.Core.Network;
using MHServerEmu.DatabaseAccess;
using MHServerEmu.DatabaseAccess.Models;
using MHServerEmu.Games.GameData;

namespace MHServerEmu.Games.Bots
{
    /// <summary>
    /// An in-process <see cref="IFrontendClient"/> that represents a bot player. There is no remote game client behind it:
    /// outgoing messages are queued for the game-side <see cref="BotManager"/>, which answers the few of them a real client must acknowledge.
    /// </summary>
    public sealed class BotFrontendClient : IFrontendClient, IDBAccountOwner
    {
        // Messages are posted from the game thread and from service threads (player manager, grouping manager).
        private readonly ConcurrentQueue<IMessage> _incomingMessages = new();

        private volatile bool _isConnected = true;

        public IFrontendSession Session { get; private set; }
        public DBAccount Account { get; }

        public bool IsConnected { get => _isConnected; }
        public ulong DbId { get => (ulong)Account.Id; }

        /// <summary>
        /// Database id of the player this bot follows. 0 for free bots that roam on their own.
        /// </summary>
        public ulong LeaderDbId { get; }

        /// <summary>
        /// The hero this bot plays.
        /// </summary>
        public PrototypeId AvatarProtoRef { get; }

        /// <summary>
        /// Minimum level of the bot's hero. 0 matches the leader's level.
        /// </summary>
        public int Level { get; }

        public bool HasLeader { get => LeaderDbId != 0; }

        /// <summary>
        /// Database id of the player whose hub instance this town bot joins. 0 for bots that are not town bots.
        /// Town bots are not in anyone's party: they join the host once and then walk around the hub on their own.
        /// </summary>
        public ulong HostDbId { get; init; }

        /// <summary>
        /// Zone bots are hosted bots in public combat zones: they join the host's instance and fight there on their own.
        /// </summary>
        public bool IsZoneBot { get; init; }

        /// <summary>
        /// Id of the region instance this hosted bot populates.
        /// </summary>
        public ulong PopulationRegionId { get; init; }

        public bool IsHostedBot { get => HostDbId != 0; }
        public bool IsTownBot { get => HostDbId != 0 && IsZoneBot == false; }

        public BotFrontendClient(DBAccount account, ulong leaderDbId, PrototypeId avatarProtoRef, int level = 0)
        {
            Account = account;
            LeaderDbId = leaderDbId;
            AvatarProtoRef = avatarProtoRef;
            Level = level;
        }

        public override string ToString()
        {
            if (IsHostedBot)
                return $"Bot Account={Account}, {(IsZoneBot ? "Zone" : "Town")} Host=0x{HostDbId:X}";

            return $"Bot Account={Account}, Leader=0x{LeaderDbId:X}";
        }

        #region IFrontendClient Implementation

        public void Disconnect()
        {
            if (_isConnected == false)
                return;

            _isConnected = false;

            // Mirror what a disconnecting FrontendClient does for its player manager and grouping manager mux channels.
            ServiceMessage.RemoveClient removeClient = new(this);
            ServerManager.Instance.SendMessageToService(GameServiceType.PlayerManager, removeClient);
            ServerManager.Instance.SendMessageToService(GameServiceType.GroupingManager, removeClient);
        }

        public void SuspendReceiveTimeout()
        {
            // Bots have no network connection that could time out.
        }

        public bool AssignSession(IFrontendSession session)
        {
            if (Session != null)
                return false;

            Session = session;
            return true;
        }

        public bool HandleIncomingMessageBuffer(ushort muxId, in MessageBuffer messageBuffer)
        {
            // Bots never receive raw message buffers from the network.
            messageBuffer.Destroy();
            return false;
        }

        public void SendMuxCommand(ushort muxId, MuxCommand command)
        {
        }

        public void SendMessage(ushort muxId, IMessage message)
        {
            if (_isConnected)
                _incomingMessages.Enqueue(message);
        }

        public void SendMessageList(ushort muxId, List<IMessage> messageList)
        {
            if (_isConnected == false)
                return;

            foreach (IMessage message in messageList)
                _incomingMessages.Enqueue(message);
        }

        #endregion

        /// <summary>
        /// Retrieves the next message the server has sent to this bot. Called from the game thread.
        /// </summary>
        public bool TryDequeueMessage(out IMessage message)
        {
            return _incomingMessages.TryDequeue(out message);
        }
    }
}

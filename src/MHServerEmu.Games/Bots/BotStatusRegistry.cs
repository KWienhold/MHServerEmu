using System.Collections.Concurrent;

namespace MHServerEmu.Games.Bots
{
    /// <summary>
    /// A snapshot of what a bot is doing, for !bot list.
    /// </summary>
    public record BotStatus(ulong DbId, string Name, string Hero, int Level, int HealthPercent, string RegionName, ulong RegionId,
        ulong LeaderDbId, string Role, string Activity)
    {
        public override string ToString()
        {
            return $"{Name}: {Hero} {Level}, {HealthPercent}% health, {RegionName}, {Role}, {Activity}";
        }
    }

    /// <summary>
    /// Bot status snapshots, written by the game threads and read by commands.
    /// </summary>
    public static class BotStatusRegistry
    {
        private static readonly ConcurrentDictionary<ulong, BotStatus> Statuses = new();

        public static void Update(BotStatus status)
        {
            Statuses[status.DbId] = status;
        }

        public static void Remove(ulong dbId)
        {
            Statuses.TryRemove(dbId, out _);
        }

        public static List<BotStatus> GetAll()
        {
            return Statuses.Values.ToList();
        }
    }
}

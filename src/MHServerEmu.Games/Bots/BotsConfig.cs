using MHServerEmu.Core.Config;

namespace MHServerEmu.Games.Bots
{
    /// <summary>
    /// Settings for AI-controlled bot players ([Bots] section of Config.ini).
    /// </summary>
    public class BotsConfig : ConfigContainer
    {
        /// <summary>Town bots in every hub instance a player is in (0 = only on request with !bot town).</summary>
        public int TownBotsPerHub { get; private set; } = 8;

        /// <summary>Zone bots in every public combat zone instance a player is in (0 = only on request with !bot zone).</summary>
        public int ZoneBotsPerZone { get; private set; } = 0;

        /// <summary>Minutes a hub or zone keeps its bots after the last player left it.</summary>
        public float EmptyRegionMinutes { get; private set; } = 10f;

        /// <summary>Text file with one player name per line for town bots (relative to the Data directory).</summary>
        public string NameListFile { get; private set; } = "Bots/BotNames.txt";

        /// <summary>Chance for a bot to bring its own team-up.</summary>
        public float TeamUpChance { get; private set; } = 0.8f;

        /// <summary>Chance for a bot to have a vanity pet.</summary>
        public float VanityPetChance { get; private set; } = 0.8f;

        /// <summary>Bots wear a random costume of their hero (the same one every time for the same bot and hero).</summary>
        public bool RandomCostumes { get; private set; } = true;

        /// <summary>Bots pick one talent per talent group (the same ones every time for the same bot and hero).</summary>
        public bool UseTalents { get; private set; } = true;

        /// <summary>Town bots wave, cheer, bow and so on now and then.</summary>
        public bool UseEmotes { get; private set; } = true;

        /// <summary>Every this many minutes on average, one town bot leaves and another one arrives (0 = never).</summary>
        public float TownRotationMinutes { get; private set; } = 15f;

        /// <summary>Lets every player call bots into their party with !bot add (otherwise only moderators and admins).</summary>
        public bool PlayersCanAddPartyBots { get; private set; } = true;

        /// <summary>Remembers each player's party bots and brings them back on the next login.</summary>
        public bool RememberParty { get; private set; } = true;

        /// <summary>File for remembered parties (relative to the Data directory).</summary>
        public string PartyFile { get; private set; } = "Bots/Parties.json";

        /// <summary>Enables bot chat (greetings, banter, replies).</summary>
        public bool EnableChat { get; private set; } = true;

        /// <summary>Chat line file (relative to the Data directory). Ships with Bots/BotChat.en.json and Bots/BotChat.de.json.</summary>
        public string ChatFile { get; private set; } = "Bots/BotChat.en.json";

        /// <summary>Scales how often bots talk on their own (0 = only when spoken to).</summary>
        public float ChatFrequency { get; private set; } = 1f;
    }
}

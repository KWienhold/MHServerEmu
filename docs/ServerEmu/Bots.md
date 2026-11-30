# Bots

Bots are AI-controlled players that run inside the server. They log in like real players, but there is no game client behind them: the server moves them, fights with them and answers for them. This makes the game feel alive on small private servers, where you would otherwise play alone.

There are three kinds of bots:

- **Party bots** join your party, follow you everywhere (including private story regions, Holo-Sim and other match regions) and fight with you.
- **Town bots** stroll around hubs like Avengers Tower, chat, greet people and use emotes.
- **Zone bots** fight their way through public combat zones like Midtown at about your level.

## Features

- **Combat**: bots use every power on their action bar, including channeled powers, held beams, hold-and-release powers, toggles and movement powers (leaps, dashes). They save their ultimate for bosses and large groups, use the medkit at low health and fall back to their leader when hurt.
- **Leveling**: party bots always have exactly the level of their leader, so regions do not scale enemies up. Bots do not earn experience of their own.
- **Gear**: bots wear level-appropriate gear in every unlocked equipment slot (gear, artifacts, medal, relic, insignia, ring, legendary), rolled with the regular loot system and replaced as they level.
- **Talents**: bots pick one talent per talent group.
- **Looks and companions**: bots wear a random costume of their hero and bring a team-up and a vanity pet. These choices stay the same for the same bot and hero.
- **Chat**: bots comment on what happens in party chat, make small talk in hubs (including short conversations between bots) and answer greetings, thanks and questions in say chat, party chat and tells. Lines come from editable JSON files (English and German included); there is no language model involved.
- **Orders**: you can give your party bots orders in party chat (see below).
- **Population**: hubs and public zones are filled automatically with town and zone bots whenever a player is in them. Now and then a town bot leaves and another one arrives.
- **Remembered party**: your party bots come back automatically on your next login.

## Commands

| Command | Who | Description |
| --- | --- | --- |
| `!bot add [hero]` | Everyone (see `PlayersCanAddPartyBots`) | Adds a bot playing the hero to your party. |
| `!bot remove [hero\|all]` | Everyone | Sends one or all of your party bots home (they are also forgotten for the next login). |
| `!bot heroes [filter]` | Everyone | Lists heroes bots can play. |
| `!bot list` | Everyone | Lists your party bots and the bots around you with level, health, region and activity. |
| `!bot town [count\|off\|default]` | Admin | Sets the number of town bots in the hub instance you are in. `default` goes back to the config value. Alias: `!bot tower`. |
| `!bot zone [count\|off\|default]` | Admin | Sets the number of zone bots in the public zone instance you are in. |
| `!bot spawn [hero] [startTarget] [level]` | Admin | Logs in a free bot without a leader that fights on its own. |
| `!bot targets [filter]` | Admin | Lists start targets for `!bot spawn`. |
| `!bot addfor [player] [hero]` | Admin | Adds a party bot for another player. |
| `!bot townfor [player] [count]`, `!bot zonefor [player] [count]` | Admin | Like `town` / `zone` for another player's region (-1 = config value). |
| `!bot removefree`, `!bot removeall` | Admin | Logs out all bots without a leader / all bots. |
| `!bot testplayer [bot] [on\|off]`, `!bot chattest [from] [say\|party\|local\|tell:Bot] [text]` | Admin | Test helpers for running the server without a game client (see Testing). |

Admin commands also work from the server console.

## Orders in party chat

Type one of these in party chat. With a bot's name or hero name in the message ("storm stay") only that bot obeys, otherwise all of your bots do. One bot confirms the order.

| Order | Example keywords | Effect |
| --- | --- | --- |
| Stay | `stay`, `wait`, `hold position` | Holds the current spot and fights enemies around it. Ends when you leave the region. |
| Follow | `follow`, `follow me`, `lets go` | Follows you again. |
| Come | `come`, `come here`, `regroup` | Follows you again and teleports to you if far away. |
| Aggressive | `aggressive`, `attack` | Fights enemies up to 800 units from you (default). |
| Passive | `passive`, `defensive`, `stay close` | Only fights enemies close to you. |
| Ultimate | `ult`, `ult now` | Uses the ultimate on the next target, even if it is not a boss. |

The keywords are defined in the chat file (`Commands` section) and can be changed or extended there.

## Configuration

All settings are in the `[Bots]` section of `Config.ini` (or `ConfigOverride.ini`).

| Setting | Default | Description |
| --- | --- | --- |
| `TownBotsPerHub` | 8 | Town bots in every hub instance a player is in (0 = only with `!bot town`). |
| `ZoneBotsPerZone` | 0 | Zone bots in every public combat zone instance a player is in (0 = only with `!bot zone`). |
| `EmptyRegionMinutes` | 10 | Minutes a hub or zone keeps its bots after the last player left it. |
| `TownRotationMinutes` | 15 | On average every this many minutes one town or zone bot leaves and another one arrives (0 = never). |
| `NameListFile` | `Bots/BotNames.txt` | Player names for town and zone bots, one per line. |
| `TeamUpChance` | 0.8 | Chance for a bot to bring a team-up. |
| `VanityPetChance` | 0.8 | Chance for a bot to have a vanity pet. |
| `RandomCostumes` | true | Bots wear a random costume of their hero. |
| `UseTalents` | true | Bots pick talents. |
| `UseEmotes` | true | Town bots wave, cheer, bow and so on. |
| `PlayersCanAddPartyBots` | true | Lets every player use `!bot add` (otherwise only moderators and admins). |
| `RememberParty` | true | Brings your party bots back on your next login. |
| `PartyFile` | `Bots/Parties.json` | Where remembered parties are stored. |
| `EnableChat` | true | Enables bot chat. |
| `ChatFile` | `Bots/BotChat.en.json` | Chat lines. `Bots/BotChat.de.json` contains German lines. |
| `ChatFrequency` | 1.0 | Scales how often bots talk on their own (0 = only when spoken to). |

The files live in the `Data` directory next to `MHServerEmu.exe` and can be edited freely. Party bots are named after their hero (`BotStorm`), town and zone bots use names from the name list.

## How it works

- `MHServerEmu.Games/Bots/BotFrontendClient.cs` is an in-process `IFrontendClient`. Bots get a session (`SessionManager.AssignBotSession`), skip the login queue and are registered with the player manager and the grouping manager like real clients, so parties, chat, tells and region transfers work unchanged.
- `MHServerEmu.PlayerManagement/Bots/BotLoginManager*.cs` logs bots in and out, keeps them in their leader's party, accepts match invites after the leader, populates hubs and zones and remembers parties.
- `MHServerEmu.Games/Bots/BotManager.cs` and `BotController.cs` run on the game thread. The controller answers the few messages a client has to acknowledge (cell loading, loading screens, cinematics) and drives the avatar. Bot avatars are movement authoritative on the server (`Avatar.IsBotControlled`).
- `BotGear.cs`, `BotCompanions.cs` and `BotChat.cs` handle gear, team-ups/pets/costumes/talents and chat.

Changes to existing server code are small: hooks in `Game`, `PlayerConnectionManager`, `PlayerManagerService`, `ClientManager`, `LoginQueueManager`, `SessionManager` and `PlayerHandle`, `Avatar.IsMovementAuthoritative`/`AwardXP` for bot avatars, and an optional rarity parameter for `LootManager.CreateItemSpec`.

## Testing

`tools/Run-ConsoleTest.ps1` starts a server without a window, feeds it console commands with delays and saves the output, for example:

```powershell
.\tools\Run-ConsoleTest.ps1 -ServerDir <dir with MHServerEmu.exe> -Steps @("wait 35", "!bot spawn Wolverine NPEAvengersTowerHubWPtarget 60", "wait 15", "!bot testplayer BotWolverine on", "wait 30", "!bot list")
```

`-TimeScale 10` (1 to 10) lets server time run that much faster, so `wait 60` covers 10 game minutes; the server start does not get faster. It sets the environment variable `MHSERVEREMU_TIME_SCALE`, which must never be used with real clients connected.

`!bot testplayer` lets a bot count as a real player, so hub and zone population and remembered parties can be tested without a game client. `!bot chattest` delivers a chat message to the bots as if a player wrote it.

## Limitations

- Bots do not pick up loot, use crafting, vendors or the stash.
- Talent picks are random, not optimized builds.
- Chat replies come from fixed line lists chosen by keywords, so bots cannot hold a real conversation.
- Uru-forged slots stay empty (those items only come from crafting).
- Tested with the 1.52 client only.

This feature was developed with the help of an AI coding assistant (Claude).

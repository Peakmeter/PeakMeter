# Game data tables

The lookup tables in this folder are extracted from AION 2 game data (© NCSOFT) and were taken from
open-source meters licensed under GPL-3.0, which is why AionMeter as a whole is distributed under GPL-3.0
(see `../LICENSE`).

| File | Source |
|---|---|
| `skills/*.json`, `npcs/*.json`, `dungeons/*.json`, `dot_skill_ids.json`, `servers.json`, `skill_icons.json` | [taengu/A2Tools-DPS-Meter](https://github.com/taengu/A2Tools-DPS-Meter) `src/data`, commit `d783401` (2026-12-18, data serial 2026121701; Season 2), GPL-3.0 |
| `healing_skill_ids.json` | [Kuroukihime/AIon2-Dps-Meter](https://github.com/Kuroukihime/AIon2-Dps-Meter) `GameData/Assets`, commit `2e8d67d` (2026-10-01), GPL-3.0 |
| `src/AionMeter.App/Assets/Classes/*.png` (class emblems; brawler downscaled to 128 px) | same repository, `AionDpsMeter.UI/Assets/Classes`, commit `2e8d67d`, GPL-3.0 |
| `items.json` (item code → English name and icon file) | built from the item list of [AION 2 Hub's crafting calculator](https://aion2hub.com/tools/crafting-calculator) (2026-10-30). German names of gathering materials added by PeakMeter, as the German client shows them. Icons are not bundled: they load from the game's official image server |
| `boss_portraits.json` (NPC code → portrait file) | built from [MetaBot.GG's boss list](https://metabot.gg/en/aion-2/bosses) (2026-10-05): each dungeon boss's portrait file, matched to every NPC code with the same English name in `npcs/en.json`. The portraits themselves are not bundled: the app downloads them from MetaBot.GG at runtime (credit: [MetaBot.GG](https://metabot.gg)) |

Skill icons are not bundled either: PeakMeter downloads them at runtime from the game's official image server
(`assets.playnccdn.com/static-aion2-gamedata/resources/`, © NCSOFT), the same way A2Tools-DPS-Meter does, and keeps
them in `%AppData%\PeakMeter\icons`.

The stagger share follows A2Tools-DPS-Meter's documented layout of the stagger gauge record (`05 E0`) and its rule
for which hit took stagger (`src-tauri/src/combat/stagger.rs`, GPL-3.0), reimplemented in C#.

`abnormals/*.json` (buff and debuff names) and `abnormal_icons.json` (their icon file names, from `abnormals.json`) come
from [taengu/A2Tools-DPS-Meter](https://github.com/taengu/A2Tools-DPS-Meter) `src/data`, commit `5c6f02c` (2026-10-27),
GPL-3.0; the buff record layout (`2a 38`, `2b 38`, `2c 38`) follows its `src-tauri/src/capture/abnormal.rs` (itself
ported from Seralth's Daevalog, GPL-3.0), reimplemented in C#. Buff icons are downloaded at runtime like skill icons.

`pets.json` (pet names, genus, and which monsters drop each pet's souls) is built from
[taengu/A2Tools-Plugins](https://github.com/taengu/A2Tools-Plugins) `plugins/pet-souls/pets.js` and `sources.js`, commit
`072af60` (2026-10-27), GPL-3.0, themselves from the game's tables. The pet records (`00 90` list, `0D 90` souls,
`14 90` level) follow that plugin's decoders, reimplemented in C#. The pet window's "Map" buttons open
[Aion 2 Timers](https://www.aion2timers.com/map/)' interactive map at the monster's spawns (the link the plugin uses);
nothing of that site is bundled.

`field_boss_slots.json` (which boss holds which place in the in-game field boss list, opcode `01 91`) comes from
[taengu/A2Tools-DPS-Meter](https://github.com/taengu/A2Tools-DPS-Meter) `src-tauri/src/capture/field_bosses.rs`, commit
`69f63e2` (2026-10-18), GPL-3.0, itself from the game's tables.

The party handling (rosters `02 97` read wherever they appear, other parties' rosters from the party finder told
apart by party key, partial rosters merged, `13 92` / `1D 97` as leaving the party) follows A2Tools-DPS-Meter
(`src-tauri/src/capture/stream_processor.rs`, `combat/data_storage.rs`, GPL-3.0), reimplemented in C#.

The optional character portrait comes from NCSOFT's official character search (`api-search.plaync.com`) and profile
image server (`profileimg.plaync.com`), the ones the AION 2 website uses, and is kept in `%AppData%\PeakMeter\portraits`.

Formats AionMeter reads (every file is optional):

- `skills/<lang>.json` — `{ "16040000": "Skill name", … }`
- `npcs/<lang>.json` — `{ "2000002": { "name": "…", "isBoss": false, "isDummy": false }, … }`
- `dungeons/<lang>.json` — `{ "600021": { "name": "Fire Temple" }, … }` (map id → name)
- `servers.json` — `{ "servers": { "2305": { "en": "…", "ru": "…" } } }`
- `dot_skill_ids.json`, `healing_skill_ids.json` — arrays of skill codes
- `field_boss_maps.json` — `{ "maps": { "1110": { "block": 2400, "en": "Altgard", "ru": "Альтгард" } } }`: a map's field boss
  list (opcode 01 91) holds its bosses in NPC-code order, all from one block of a thousand codes. Established on the
  2026-10-06 EU capture against the in-game list (24 of 24 slots).
- `boss_portraits.json` — `{ "portraits": { "2300471": "2300471", "2300104": "f/mob_berc_01", … } }` (file name on
  metabot.gg/web/aion2/npcs/ without `.webp`; NPCs not listed are tried under their own code)

Missing languages fall back to `en`.

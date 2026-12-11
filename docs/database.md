# Database structure

GameApi keeps one PostgreSQL database (`ConnectionStrings:gameapidb`), managed by EF Core migrations
(`Data/Migrations`). It holds five tables, all about tournaments played on Board Game Arena (BGA):

| Table | Kind | Filled by |
|---|---|---|
| [`Games`](#games) | Copy of upstream data | The sync, from altered-bga-api's `GET /api/games` |
| [`PlayerGames`](#playergames) | Copy of upstream data | The sync, same feed |
| [`Tournaments`](#tournaments) | Computed | Consolidation, from `Games` + `PlayerGames` |
| [`PlayerTournaments`](#playertournaments) | Computed, plus hand-entered corrections | Consolidation, and `POST .../adjustment` for the `Admin*` columns |
| [`SyncCursors`](#synccursors) | Bookkeeping | The sync |

The schema described here is the one in `Data/Migrations/GameApiDbContextModelSnapshot.cs` on `main`. The
entity classes are in `Data/Entities`, the keys and indexes in `Data/GameApiDbContext.cs`.

## How data flows in

```mermaid
flowchart LR
    bga["altered-bga-api<br/>GET /api/games"] -->|"every 5 min,<br/>pages of 200"| sync["ConsolidationPass"]
    sync -->|"insert or replace"| games[("Games<br/>PlayerGames")]
    sync -->|"advance"| cursor[("SyncCursors")]
    games -->|"recompute each<br/>touched tournament"| agg[("Tournaments<br/>PlayerTournaments")]
    admin["Admin<br/>ApiKeys:Adjustment"] -->|"Admin* columns"| agg
    agg --> readers["Websites (/api/tournaments...)<br/>DeckApi (/api/tournament-decks)"]
```

1. `ConsolidationWorker` runs a pass at startup and then every `Consolidation:Interval` (5 minutes by default).
2. A pass reads `SyncCursors.Since` and asks altered-bga-api for every game received after it, in pages of
   `Consolidation:PageSize` (200).
3. Each game is written to `Games`. A game already present (same BGA table id, e.g. a rematch) is updated in
   place, and its `PlayerGames` rows are deleted and written again.
4. Every tournament a new or updated game belongs to (and the one it belonged to before, if it moved) is
   recomputed from **all** of its games: the `Tournaments` row and one `PlayerTournaments` row per player.
5. `SyncCursors.Since` moves to the last game read.

Before the first pass, three backfills run at every startup and do nothing once their work is done:
`TournamentParentIdBackfill` (corrects `Games.TournamentParentId` for old tournaments, see
[below](#things-to-know)), `TournamentMetadataBackfill` (fills `Mode` and `LastGameAt`) and
`DeckStatsBackfill` (adds per-deck wins and losses to `DecksJson`).

Nothing seeds the database: a fresh one is empty until the first pass reaches altered-bga-api.

## Relationships

```mermaid
erDiagram
    Games ||--o{ PlayerGames : "TableId (FK, cascade)"
    Games }o..o| Tournaments : "TournamentParentId (no FK)"
    Tournaments ||..o{ PlayerTournaments : "TournamentParentId (no FK)"
    PlayerGames }o..o| PlayerTournaments : "TournamentParentId + BgaUserId (no FK)"

    Games {
        bigint TableId PK
        timestamptz ReceivedAt
        text Format
        bigint TournamentId
        text TournamentName
        bigint TournamentParentId
        text TournamentGroup
    }
    PlayerGames {
        bigint Id PK
        bigint TableId FK
        text BgaUserId
        text BgaName
        boolean IsWinner
        text Deck
        text PlayedCards
        text ReunionUserId
        text ReunionPseudo
    }
    Tournaments {
        bigint TournamentParentId PK
        text TournamentParentName
        integer TotalGames
        integer TotalPlayers
        text Mode
        timestamptz LastGameAt
        timestamptz ComputedAt
        timestamptz RefreshedAt
    }
    PlayerTournaments {
        bigint TournamentParentId PK
        text BgaUserId PK
        text BgaName
        text ReunionUserId
        text ReunionPseudo
        integer Wins
        integer Losses
        integer DecksPlayed
        text MainDeck
        text Faction
        text Hero
        text DecksJson
        integer AdminWinsAdjustment
        integer AdminLossesAdjustment
        text AdminAdjustmentNote
        timestamptz ComputedAt
        timestamptz RefreshedAt
    }
    SyncCursors {
        text Id PK
        timestamptz Since
        timestamptz UpdatedAt
    }
```

`PlayerGames.TableId → Games.TableId` is the only foreign key (`FK_PlayerGames_Games_TableId`, `ON DELETE
CASCADE`). The dotted links are logical: the aggregates are matched to games by `TournamentParentId` and
`BgaUserId` in code, not by constraints.

## Tables

Table and column names are PascalCase and must be quoted in SQL: `SELECT "TableId" FROM "Games"`.

Text columns are `text` with no length limit, and every non-key text column is nullable. `timestamptz` is
`timestamp with time zone`; values are stored in UTC.

### `Games`

One row per BGA game (a BGA *table*), as altered-bga-api recorded it.

| Column | Type | Null | Meaning |
|---|---|---|---|
| `TableId` | `bigint` | PK | BGA's table id. Not generated: it comes from BGA. A rematch at the same table overwrites the row. |
| `ReceivedAt` | `timestamptz` | no | When altered-bga-api received the game. The sync pages on it. |
| `Format` | `text` | yes | The game's deck format as BGA names it (Frontier, Sealed, All Uniques...). |
| `TournamentId` | `bigint` | yes | The BGA tournament *stage* the game was played in. Null outside tournaments. |
| `TournamentName` | `text` | yes | The stage's own name, e.g. `Winter Cup - Round 2`. |
| `TournamentParentId` | `bigint` | yes | The tournament the stage belongs to; all stages of one event share it. Equal to `TournamentId` when the stage is the tournament itself. The `Tournaments` aggregate is keyed on it. |
| `TournamentGroup` | `text` | yes | The group within the stage, as BGA reports it. |

Indexes: `IX_Games_ReceivedAt`, `IX_Games_TournamentParentId`.

### `PlayerGames`

One row per player in a game.

| Column | Type | Null | Meaning |
|---|---|---|---|
| `Id` | `bigint` | PK | Identity column, generated by Postgres. Changes whenever the game is re-synced, since its rows are rewritten. |
| `TableId` | `bigint` | no | The game (`Games.TableId`). |
| `BgaUserId` | `text` | yes | The player's BGA user id. Rows without one are left out of the aggregates. |
| `BgaName` | `text` | yes | The player's BGA name at the time of the game. |
| `IsWinner` | `boolean` | no | Whether this player won. A game where no player has it set has no recognized winner. |
| `Deck` | `text` | yes | The decklist, compressed with Deckfmt (see [Decks](#decks)), exactly as altered-bga-api stored it. |
| `PlayedCards` | `text` | yes | The cards the player played, in the same compressed form. Stored but not read by GameApi today. |
| `ReunionUserId` | `text` | yes | The player's ReUnion account (Keycloak `sub`), when their BGA account is linked to one. |
| `ReunionPseudo` | `text` | yes | The player's ReUnion pseudo, under the same condition. |

Index: `IX_PlayerGames_TableId_BgaUserId` on (`TableId`, `BgaUserId`). It is not unique.

### `Tournaments`

One row per tournament (per `TournamentParentId` that at least one game carries). Every column is computed,
and the row is rewritten whenever one of the tournament's games changes. A tournament left with no games is
deleted, along with its `PlayerTournaments` rows.

| Column | Type | Null | Meaning |
|---|---|---|---|
| `TournamentParentId` | `bigint` | PK | BGA's parent tournament id. Not generated. |
| `TournamentParentName` | `text` | yes | The tournament's name. Taken from the stage whose `TournamentId` equals the parent id when there is one; otherwise worked out from the stage names by cutting their last ` - <stage>` part (`TournamentNameResolver`). |
| `TotalGames` | `integer` | no | Number of games across all stages. |
| `TotalPlayers` | `integer` | no | Distinct `BgaUserId`s across all stages. |
| `Mode` | `text` | yes | The tournament's format: the first non-empty `Games.Format` of its games. |
| `LastGameAt` | `timestamptz` | yes | `ReceivedAt` of its latest game. |
| `ComputedAt` | `timestamptz` | no | When the row was last recomputed. |
| `RefreshedAt` | `timestamptz` | no | Same as `ComputedAt` today (both set on every recompute). |

No secondary index. `GET /api/tournaments` filters on `Mode` and `TotalPlayers` and sorts on
`LastGameAt ?? ComputedAt`.

### `PlayerTournaments`

One row per player per tournament. Computed columns are rebuilt on every recompute of the tournament; the
`Admin*` columns are only ever written by `POST /api/tournaments/{id}/players/{bgaUserId}/adjustment`.

| Column | Type | Null | Meaning |
|---|---|---|---|
| `TournamentParentId` | `bigint` | PK | The tournament. |
| `BgaUserId` | `text` | PK | The player. |
| `BgaName` | `text` | yes | BGA name from the player's latest game in the tournament. |
| `ReunionUserId` | `text` | yes | ReUnion account from the player's latest game that carried one. A later game without one doesn't erase it. |
| `ReunionPseudo` | `text` | yes | ReUnion pseudo, same rule. The API exposes it as the player's public name. |
| `Wins` | `integer` | no | Games won. |
| `Losses` | `integer` | no | Games lost, counting only games where someone won. |
| `DecksPlayed` | `integer` | no | Number of distinct decklists used. |
| `MainDeck` | `text` | yes | The most-played decklist (ties: first played), compressed. Same value as the first entry of `DecksJson`. |
| `Faction` | `text` | yes | The faction most of `MainDeck`'s cards belong to: `AX`, `BR`, `LY`, `MU`, `OR`, `YZ` (or `NE`). |
| `Hero` | `text` | yes | `MainDeck`'s hero, as one reference per hero whatever the print, e.g. `ALT_CORE_B_AX_01_C`, `ALT_CYCLONE_B_BR_65_C`. |
| `DecksJson` | `text` | yes | Every decklist the player used, as JSON (see [Decks](#decks)). |
| `AdminWinsAdjustment` | `integer` | no | Hand-entered correction added to `Wins` when read (`0` by default). |
| `AdminLossesAdjustment` | `integer` | no | Hand-entered correction added to `Losses` when read. |
| `AdminAdjustmentNote` | `text` | yes | Why the correction was made. Required by the route whenever it sets an adjustment. |
| `ComputedAt` | `timestamptz` | no | When a computed column last actually changed. DeckApi's feed pages on it, so a recompute that changes nothing leaves it alone. |
| `RefreshedAt` | `timestamptz` | no | When a recompute last looked at the row. |

Index: `IX_PlayerTournaments_ComputedAt_TournamentParentId_BgaUserId`, the paging key of
`GET /api/tournament-decks`.

### `SyncCursors`

A single row recording how far the sync has read.

| Column | Type | Null | Meaning |
|---|---|---|---|
| `Id` | `text` | PK | Always `GameSync`. |
| `Since` | `timestamptz` | yes | `ReceivedAt` of the last game read. Null before the first pass: read from the beginning. |
| `UpdatedAt` | `timestamptz` | no | When the last pass finished. |

## Decks

`PlayerGames.Deck`, `PlayerGames.PlayedCards` and `PlayerTournaments.MainDeck` hold a decklist compressed by
the Deckfmt codec (`Deckfmt/Deckfmt.cs`) into a base64url string. Decoded, it is one `<quantity> <card
reference>` per line:

```text
1 ALT_DUSTER_A_AX_85_C
3 ALT_CORE_B_BR_19_C
```

A card reference reads `ALT_<set>_<product>_<faction>_<number>_<rarity>`. The codec's tables (sets,
factions, rarities) come from `Deckfmt/Config/*.json` and from CardApi's published manifest
(`Deckfmt:ManifestUrl`); they are kept in memory, not in the database.

`PlayerTournaments.DecksJson` is a JSON array, most-played deck first, with PascalCase keys:

```json
[
  { "Deck": "<compressed deck>", "Games": 3, "Wins": 2, "Losses": 1, "LastPlayedAt": "2026-11-20T19:42:10+00:00" },
  { "Deck": "<compressed deck>", "Games": 1, "Wins": 0, "Losses": 1, "LastPlayedAt": "2026-11-18T20:05:33+00:00" }
]
```

Older rows may only carry `Deck` and `Games`; `DeckStatsBackfill` rebuilds them at startup.

## Example

Made-up rows for one game from the second round of a tournament, to show how the tables relate. The parent name `Winter Cup` is cut from the stage name `Winter Cup - Round 2`. Compressed decks are
shown as `<deck A>`.

`Games`

| TableId | ReceivedAt | Format | TournamentId | TournamentName | TournamentParentId | TournamentGroup |
|---|---|---|---|---|---|---|
| 812345678 | 2026-11-20 19:42:10+00 | Frontier | 700002 | Winter Cup - Round 2 | 700000 | null |

`PlayerGames`

| Id | TableId | BgaUserId | BgaName | IsWinner | Deck | PlayedCards | ReunionUserId | ReunionPseudo |
|---|---|---|---|---|---|---|---|---|
| 1041 | 812345678 | 84120001 | Mira | true | `<deck A>` | `<cards>` | 3f1c...-kc-sub | mira |
| 1042 | 812345678 | 84120002 | Tobias | false | `<deck B>` | `<cards>` | null | null |

`Tournaments`

| TournamentParentId | TournamentParentName | TotalGames | TotalPlayers | Mode | LastGameAt |
|---|---|---|---|---|---|
| 700000 | Winter Cup | 1 | 2 | Frontier | 2026-11-20 19:42:10+00 |

`PlayerTournaments` (computed and admin columns, timestamps left out)

| TournamentParentId | BgaUserId | BgaName | ReunionPseudo | Wins | Losses | DecksPlayed | MainDeck | Faction | Hero | AdminWinsAdjustment | AdminAdjustmentNote |
|---|---|---|---|---|---|---|---|---|---|---|---|
| 700000 | 84120001 | Mira | mira | 1 | 0 | 1 | `<deck A>` | AX | ALT_DUSTER_B_AX_85_C | 0 | null |
| 700000 | 84120002 | Tobias | null | 0 | 1 | 1 | `<deck B>` | BR | ALT_CORE_B_BR_02_C | 0 | null |

`SyncCursors`

| Id | Since | UpdatedAt |
|---|---|---|
| GameSync | 2026-11-20 19:42:10+00 | 2026-11-20 19:45:00+00 |

## Things to know

- **`Games.TournamentParentId` can differ from altered-bga-api's.** `TournamentParentIdBackfill` re-parents
  old self-parented stages locally (a `<name> - Stage 2` stage and its `Stage 1 - Group 1/2` siblings move to
  the Stage 2 id minus 2), the same rule altered-bga-api applied on its side.
- **Removed players can stay.** A tournament with no games left is deleted with its players, but a player
  whose games all moved to another tournament keeps their `PlayerTournaments` row in the old one.
- **`Tournaments.ComputedAt` moves on every recompute**, unlike `PlayerTournaments.ComputedAt`, which moves
  only when something changed.
- **`PlayerGames` has no uniqueness on (`TableId`, `BgaUserId`).** The sync's delete-and-rewrite keeps one
  row per player per game.
- **`ReunionUserId` is the link to the rest of ReUnion.** It is the player's Keycloak `sub`, the same id the
  other ReUnion services use for an account.
- **One data migration rewrote rows.** `20260924143434_BackfillTournamentParentName` sets the names of
  tournaments 597924 and 602986 directly; every other migration only changes the schema.

## Migrations

| Migration | Change |
|---|---|
| `20260923120922_Initial` | Creates the five tables, the foreign key and the `Games`/`PlayerGames` indexes. |
| `20260924143434_BackfillTournamentParentName` | Data only: fixes two tournament names. |
| `20260926165711_AddTournamentModeAndLastGameAt` | Adds `Tournaments.Mode` and `Tournaments.LastGameAt`. |
| `20260926170105_AddDecksJsonToPlayerTournament` | Adds `PlayerTournaments.DecksJson`. |
| `20261121201117_AddReunionIdentityAndDeckStats` | Adds `ReunionUserId` and `ReunionPseudo` to `PlayerGames` and `PlayerTournaments`, and the `PlayerTournaments` `ComputedAt` index. |

Migrations are applied by the `migrations` image (`build/Dockerfile`), an EF Core bundle run once per deploy;
the app itself never migrates. To add one locally:

```powershell
dotnet ef migrations add <Name> --output-dir Data/Migrations
```

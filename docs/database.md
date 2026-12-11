# Database structure

GameApi keeps one PostgreSQL database (`ConnectionStrings:gameapidb`), managed by EF Core migrations
(`Data/Migrations`). It holds seven tables, from two sources that are kept apart:

| Table | Kind | Filled by |
|---|---|---|
| **Board Game Arena (BGA) tournaments** | | |
| [`Games`](#games) | Copy of upstream data | The sync, from altered-bga-api's `GET /api/games` |
| [`PlayerGames`](#playergames) | Copy of upstream data | The sync, same feed |
| [`Tournaments`](#tournaments) | Computed | Consolidation, from `Games` + `PlayerGames` |
| [`PlayerTournaments`](#playertournaments) | Computed, plus hand-entered corrections | Consolidation, and `POST .../adjustment` for the `Admin*` columns |
| [`SyncCursors`](#synccursors) | Bookkeeping | The sync |
| **Altered Arena games** | | |
| [`GamesV2`](#gamesv2) | Sent by the game server | `POST /api/archives`, when a game ends |
| [`PlayerGamesV2`](#playergamesv2) | Sent by the game server | Same request |

The two sources share no keys. They meet on the player's ReUnion account (`ReunionUserId`), and are only
brought together when reading (see [Reading both sources](#reading-both-sources)).

The schema described here is the one in `Data/Migrations/GameApiDbContextModelSnapshot.cs`. The entity
classes are in `Data/Entities`, the keys and indexes in `Data/GameApiDbContext.cs`.

## How data flows in

### BGA tournaments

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

### Altered Arena games

```mermaid
flowchart LR
    server["Game server<br/>(nextgen-rust)"] -->|"POST /api/archives<br/>metadata + archive"| api["ArchivesHandler"]
    api -->|"archive, byte for byte"| store[("Object storage<br/>&lt;GameId&gt;.archive.jsonl.zst")]
    api -->|"game and seats"| v2[("GamesV2<br/>PlayerGamesV2")]
    v2 -->|"GET /api/archives"| lobby["Lobby (MatchMaking)"]
    store -->|"GET /api/archives/{gameId}"| server
```

1. When a game ends, the game server sends its archive and a JSON description of the game (see the README's
   "Altered Arena game archives" section for the contract), with `ApiKeys:GameServer`.
2. The archive is written to the archive store (`Archives:Storage`: an S3 bucket, or a local folder in
   development), never to the database. It is at most `Archives:MaxArchiveBytes` (200 KB) compressed.
3. Then one `GamesV2` row and one `PlayerGamesV2` row per seat are written, in one transaction. Each seat's
   decklist arrives as plain text and is stored Deckfmt-compressed.
4. A game is written once: the same archive sent again changes nothing, and a different archive under a
   stored `GameId` is refused.

The lobby lists games from these tables; the game server reads archives back from the store.

Nothing seeds the database: a fresh one is empty until the first pass reaches altered-bga-api and the first
game server sends a game.

## Relationships

### BGA tournaments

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

### Altered Arena games

```mermaid
erDiagram
    GamesV2 ||--|{ PlayerGamesV2 : "GameId (FK, cascade)"

    GamesV2 {
        varchar64 GameId PK
        text Mode
        text Format
        boolean IsPrivate
        text Status
        smallint Winner
        boolean IsDraw
        text EndReason
        integer Days
        bigint DurationMs
        timestamptz CreatedAt
        timestamptz StartedAt
        timestamptz EndedAt
        text Engine
        text ArchiveFormat
        text ArchiveKey
        bigint ArchiveSizeBytes
        char64 ArchiveSha256
        timestamptz ReceivedAt
    }
    PlayerGamesV2 {
        varchar64 GameId PK, FK
        smallint Seat PK
        smallint Team
        text ReunionUserId
        text Name
        text Bot
        boolean IsWinner
        text Deck
    }
```

`PlayerGamesV2.GameId → GamesV2.GameId` (`FK_PlayerGamesV2_GamesV2_GameId`, `ON DELETE CASCADE`). Nothing
links these tables to the BGA ones.

## Tables

Table and column names are PascalCase and must be quoted in SQL: `SELECT "TableId" FROM "Games"`.

In the BGA tables, text columns are `text` with no length limit and every non-key text column is nullable;
the Altered Arena tables say per column. `timestamptz` is `timestamp with time zone`; values are stored in
UTC.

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

### `GamesV2`

One row per game played on a game server (Altered Arena), written once when the game ends.

| Column | Type | Null | Meaning |
|---|---|---|---|
| `GameId` | `varchar(64)` | PK | The game server's id: 16 random hex digits today, e.g. `3f9a01c27be04d11`. Kept as text because it is also the archive's file name and the id in URLs. |
| `Mode` | `text` | no | `oneVsOne` or `twoVsTwo`. |
| `Format` | `text` | yes | The deck format (Frontier, Sealed...), when the server knows it. Same idea as `Games.Format`. |
| `IsPrivate` | `boolean` | no | A private room's game (a game against a friend), as opposed to matchmaking. |
| `Status` | `text` | no | `finished`, `abandoned` (the players left) or `voided` (the server could not carry the game on after a restart). |
| `Winner` | `smallint` | yes | The winning team. In 1v1 the team is the seat. In 2v2, `0` means seats {0, 2} won and `1` means seats {1, 3} won. Null when nobody won: a draw, or a game that did not finish. |
| `IsDraw` | `boolean` | no | The game ended in a draw. |
| `EndReason` | `text` | yes | Why it ended: `checkVictory`, `tiebreaker`, `concession`, `cardEffect`, `timeUp`, `timeout` for a win; `timeUp`, `agreed` for a draw. Null when it did not finish. |
| `Days` | `integer` | no | The day the game ended on. |
| `DurationMs` | `bigint` | no | Game time in milliseconds. |
| `CreatedAt` | `timestamptz` | yes | When the game was created on the server. |
| `StartedAt` | `timestamptz` | yes | When its last seat joined. |
| `EndedAt` | `timestamptz` | no | When it ended. The list route sorts on it. |
| `Engine` | `text` | no | The nextgen-rust release that played the game, e.g. `0.7.0`. |
| `ArchiveFormat` | `text` | no | The archive format's version, e.g. `1.0`. |
| `ArchiveKey` | `text` | no | The archive's key in the archive store: `<GameId>.archive.jsonl.zst`. The file itself is not in the database. |
| `ArchiveSizeBytes` | `bigint` | no | The archive's size, compressed. At most `Archives:MaxArchiveBytes` (200 KB). |
| `ArchiveSha256` | `char(64)` | no | Lowercase hex SHA-256 of the archive. A resend has the same hash; a different archive under the same `GameId` is refused. |
| `ReceivedAt` | `timestamptz` | no | When GameApi stored the game. |

Indexes: `IX_GamesV2_EndedAt`, `IX_GamesV2_ReceivedAt`.

### `PlayerGamesV2`

One row per seat of a `GamesV2` game: 2 in 1v1, 4 in 2v2.

| Column | Type | Null | Meaning |
|---|---|---|---|
| `GameId` | `varchar(64)` | PK | The game (`GamesV2.GameId`). |
| `Seat` | `smallint` | PK | 0-based, as in the archive. |
| `Team` | `smallint` | no | Numbered as `GamesV2.Winner`: the seat in 1v1; `Seat % 2` in 2v2. |
| `ReunionUserId` | `text` | yes | The player's ReUnion account (Keycloak `sub`), their only identity here. Null for a guest (private rooms allow them) or an AI. |
| `Name` | `text` | yes | The name the seat played under, kept for display. |
| `Bot` | `text` | yes | The AI that played the seat (e.g. `deck:zhen-zephyr`), null for a person. |
| `IsWinner` | `boolean` | no | True for the seats of the winning team (`Team = Winner`). |
| `Deck` | `text` | yes | The decklist as submitted, Deckfmt-compressed like `PlayerGames.Deck` (see [Decks](#decks)). Null when the server sent none, or when it could not be encoded (a card the Deckfmt tables don't know). |

Index: `IX_PlayerGamesV2_ReunionUserId`. The key is the seat, not the player: a seat may have no account, so
nothing stops one account from holding two seats.

## Decks

`PlayerGames.Deck`, `PlayerGames.PlayedCards`, `PlayerTournaments.MainDeck` and `PlayerGamesV2.Deck` hold a
decklist compressed by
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

Made-up rows to show how the tables relate. First, a BGA game from the second round of a tournament. The parent name `Winter Cup` is cut from the stage name `Winter Cup - Round 2`. Compressed decks are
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

An Altered Arena game: Mira (the same ReUnion account as above) beats an AI in a 1v1.

`GamesV2` (archive columns abridged)

| GameId | Mode | Format | IsPrivate | Status | Winner | IsDraw | EndReason | Days | DurationMs | EndedAt | Engine | ArchiveKey | ArchiveSizeBytes |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 3f9a01c27be04d11 | oneVsOne | Frontier | false | finished | 0 | false | checkVictory | 6 | 912345 | 2026-12-10 21:15:55+00 | 0.7.0 | 3f9a01c27be04d11.archive.jsonl.zst | 14302 |

`PlayerGamesV2`

| GameId | Seat | Team | ReunionUserId | Name | Bot | IsWinner | Deck |
|---|---|---|---|---|---|---|---|
| 3f9a01c27be04d11 | 0 | 0 | 3f1c...-kc-sub | mira | null | true | `<deck A>` |
| 3f9a01c27be04d11 | 1 | 1 | null | null | deck:zhen-zephyr | false | `<deck C>` |

## Reading both sources

The BGA and Altered Arena tables are only brought together when reading, on `ReunionUserId`. For example, every
game of one player, from both sources:

```sql
SELECT 'bga' AS "Source", g."TableId"::text AS "GameId", g."ReceivedAt" AS "PlayedAt", g."Format",
       p."ReunionUserId", p."IsWinner", p."Deck"
FROM "Games" g JOIN "PlayerGames" p ON p."TableId" = g."TableId"
UNION ALL
SELECT 'arena', g."GameId", g."EndedAt", g."Format", p."ReunionUserId", p."IsWinner", p."Deck"
FROM "GamesV2" g JOIN "PlayerGamesV2" p ON p."GameId" = g."GameId";
```

Add `WHERE p."ReunionUserId" = '<sub>'` to each half for one player. A BGA player shows up only once their
BGA account is linked to ReUnion; an Arena guest or AI never does.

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
  other ReUnion services use for an account, and the only thing the BGA and Altered Arena tables share.
- **An Arena game's archive is not in the database.** `GamesV2.ArchiveKey` names it in the archive store;
  deleting a row does not delete the file, nor the other way round.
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
| `20261211032520_AddGamesV2` | Creates `GamesV2` and `PlayerGamesV2`, their foreign key and indexes. |

Migrations are applied by the `migrations` image (`build/Dockerfile`), an EF Core bundle run once per deploy;
the app itself never migrates. To add one locally:

```powershell
dotnet ef migrations add <Name> --output-dir Data/Migrations
```

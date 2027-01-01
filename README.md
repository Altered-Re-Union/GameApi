# GameApi

Consolidation service for Altered tournament data. Split out of
`altered-bga-api` so that gateway -- which BGA depends on for every deck
selection and end-of-game call -- doesn't also carry the cost of building
tournament aggregates. `altered-bga-api` still owns raw ingestion
(`POST /games/register`) and stays a thin, latency-sensitive pass-through;
this service polls its `GET /api/games` feed and does the expensive part on
its own schedule, in its own database, against its own load.

## What it does

A background worker ([`Consolidation/ConsolidationWorker.cs`](Consolidation/ConsolidationWorker.cs),
logic in [`Consolidation/ConsolidationPass.cs`](Consolidation/ConsolidationPass.cs))
polls `altered-bga-api`'s `GET /api/games` on an interval (`Consolidation:Interval`,
5 minutes by default), pulling **every** game -- tournament or not -- since
the last pass. Each pulled game is mirrored into a local `Game`/`PlayerGame`
copy, then every parent tournament touched by new games is fully rebuilt
from that local mirror's entire history into two computed tables:

- **`Tournament`** -- one row per parent tournament: its resolved name
  (`TournamentParentName`, the longest prefix its stages' names share -- see
  [`Consolidation/TournamentNameResolver.cs`](Consolidation/TournamentNameResolver.cs)),
  total games, total distinct players.
- **`PlayerTournament`** -- one row per player per parent tournament: wins,
  losses, decks played, their main (most-used) decklist, and a faction
  derived by decoding that decklist (see
  [`Consolidation/DeckFactionResolver.cs`](Consolidation/DeckFactionResolver.cs)) --
  faction is not carried on the raw feed at all, it's computed here from
  decoded deck content, and so will `Hero` once a fixed hero-eligible card
  reference list exists to match against (currently an unpopulated column).
  Each distinct decklist (`DecksJson`) also carries its own games / wins /
  losses / last-played timestamp (same win/loss rule as the player totals),
  and the row carries the player's ReUnion (Keycloak) account id and pseudo,
  taken from their most recent game in the tournament that had one --
  `altered-bga-api`'s feed appends `reunionUserId` / `reunionPseudo` to each
  player. `ComputedAt` only moves when a row's computed content actually
  changes (`RefreshedAt` moves on every pass that looks at it).

Every player row also carries an **admin differential** --
`AdminWinsAdjustment` / `AdminLossesAdjustment` / `AdminAdjustmentNote` --
for manual corrections (an admin override, a BGA bug, a game played
off-platform). These are additive on top of the computed `Wins`/`Losses` and
are never touched by a recompute; a caller wanting the effective total adds
them itself.

## API

Separate auth models, by how privileged the route is and who calls it:

- `GET /api/tournaments` -- every tournament with a computed aggregate.
- `GET /api/tournaments/{tournamentParentId}/players` -- every player's
  row for that tournament, decklist still `DeckfmtCodec`-compressed.

  Both require `Authorization: Bearer <token>` -- an AlteredAuth (Keycloak)
  access token carrying the `bga-game-history` scope, validated by this
  service itself (standard OIDC/JWKS via `Keycloak:Authority`, see
  `Security/BgaJwtAuth.cs` and the `BgaGameHistory` authorization policy in
  `Program.cs`). `401` with no/invalid token, `403` with a valid token
  missing the scope. This is the surface a website/other reader calls, so it
  goes through the same user-facing identity provider as the rest of the
  ecosystem rather than a service-specific secret.

- `POST /api/tournaments/{tournamentParentId}/players/{bgaUserId}/adjustment`
  -- body `{ winsAdjustment, lossesAdjustment, note }`, `note` required
  non-empty (the audit trail the field exists for).

  Rewriting a recorded result is a privileged action, not just reading one --
  so this route is deliberately **not** gated on the `bga-game-history` scope
  every reader holds. It requires `Authorization: Bearer <key>` matching its
  own `ApiKeys:Adjustment` secret instead; a valid `bga-game-history`-scoped
  token alone does not unlock it. `401` on a missing/wrong key.

- `GET /api/tournament-decks?after=<cursor>&pageSize=<1..500, default 200>`
  -- service-to-service feed for DeckApi, which publishes tournament
  decklists under the player's ReUnion identity. One item per
  `PlayerTournament` row (linked to a ReUnion account or not), with the
  tournament's name/mode, `bgaUserId`, `reunionUserId`, `pseudo` (ReUnion
  pseudo) and every decklist with its `games`/`wins`/`losses`/`lastPlayedAt`.
  No `bgaName`, no admin adjustments (those are per player, not per deck).
  Keyset-paginated on (`computedAt`, `tournamentParentId`, `bgaUserId`):
  `next` is an opaque cursor (the incoming `after` when the page is empty),
  so a caller polls forever with the last `next` and sees every new or
  changed row. `Authorization: Bearer <key>` matching `ApiKeys:DeckApi`;
  `401` on a missing/wrong key, and always `401` while that key is
  unconfigured. `400` on a malformed cursor.

### Altered Arena game archives

Every game played on Altered Arena is kept, to replay it and attach it to a bug report
(Altered-Re-Union/GameApi#5). The nextgen-rust game server writes each finished game as an archive,
`<game id>.archive.jsonl.zst` (JSON Lines, zstd: `GameEngine/docs/game-archive-format.md` in
Altered-Re-Union/Game). GameApi stores it **byte for byte, as one object per game** in the archive store
(`Archives:Storage`, below), never recompressed, and the game and its seats in the database (`GamesV2`,
`PlayerGamesV2`, kept apart from the BGA mirror and joined to it only when reading, on the player's ReUnion
account). Code in [`Archives/`](Archives/); full reference in [docs/api/archives.md](docs/api/archives.md).

- `POST /api/archives` -- called by the game server when a game ends. `Authorization: Bearer <key>`
  matching `ApiKeys:GameServer` (`401` otherwise, and always `401` while unset). Body
  `multipart/form-data` with two parts:
  - `metadata`: JSON, a field or a file part. Dates are Unix time in milliseconds, as in the archive.

    ```json
    {
      "game": "3f9a01c27be04d11",
      "archiveFormat": "1.0",
      "engine": "0.7.0",
      "mode": "oneVsOne",
      "format": "Frontier",
      "private": false,
      "createdAt": 1767225600000,
      "startedAt": 1767225642000,
      "endedAt": 1767226555000,
      "seats": [
        { "name": "Alice", "account": "<keycloak sub>", "deck": "1 ALT_CORE_B_AX_01_C\n3 ALT_CORE_B_AX_04_C\n..." },
        { "name": "Zhen", "bot": "deck:zhen-zephyr", "deck": "..." }
      ],
      "result": { "status": "finished", "winner": { "team": 0, "winners": [0], "reason": "checkVictory" },
                  "days": 6, "steps": 74, "duration": 912345 }
    }
    ```

    - Required: `game` (1-64 letters, digits, `-`, `_`), `archiveFormat` and `engine` (the archive header's
      `format` and `engine`), `mode` (`oneVsOne` or `twoVsTwo`), `endedAt`, `seats` and `result`.
    - `seats`: exactly 2 in `oneVsOne`, 4 in `twoVsTwo`, in seat order; `{}` for a seat with nothing to say.
      `account` is the player's ReUnion (Keycloak) `sub` as the lobby gives it (none for a guest or an AI);
      `deck` is the decklist as submitted, one `<quantity> <card reference>` per line. GameApi stores it
      Deckfmt-compressed, like the BGA decks; a deck it cannot encode (a card its tables don't know) is
      logged and the game stored without it.
    - `result` is the archive's end line, sent as it is (unknown keys such as `steps` are ignored): `status`
      (`finished`, `abandoned`, `voided`), then `winner` (`team` 0 or 1) or `draw` for a finished game and
      neither otherwise, `days` and `duration`. Teams: in `oneVsOne` the team is the seat; in `twoVsTwo`,
      team 0 is seats 0 and 2, team 1 seats 1 and 3.
    - `format` (the deck format) and `private` (a private room's game) are what the lobby knows, both optional.
  - `archive`: the `.archive.jsonl.zst` file as the server wrote it (zstd, checked by its magic number), at
    most `Archives:MaxArchiveBytes` compressed: **200 KB by default**, 12 to 15 times an ordinary game.

  Answers:
  - `201` with an acknowledgment `{ game, objectKey, sizeBytes, sha256, receivedAt, duplicate }` once the
    object **and** its rows are written (the server may then delete its journal).
  - `200` with `duplicate: true` for the same archive sent again: it changes nothing.
  - `409` for a different archive under a game id already stored (two games sharing an id): the first is
    kept, and the server should log it.
  - `413` for an archive over the limit, with the limit in the body for the server's log:
    `{ "error": "The archive is 204801 bytes. An archive may be at most 204800 bytes (200 KB) compressed.",
    "maxArchiveBytes": 204800, "archiveBytes": 204801 }`. A request far over it is refused before it is
    read, with the same `error` ending and `archiveBytes: null`.
  - `400` on bad metadata or a file that isn't zstd, with the first problem in `error`.

**Who may read a game is not GameApi's call.** The lobby (MatchMaking) decides it -- a player of the game, a
tournament's owner for the games of their tournament, an admin -- from the player's token and what it knows.
The lobby lists the games here; to replay one, it has the game server load the archive, so the file never
passes through the lobby. Both read routes are service-to-service, and no Keycloak token opens them:

- `GET /api/archives?account=<sub>&page=&pageSize=<1..100, default 20>` -- for the lobby: `Authorization:
  Bearer <key>` matching `ApiKeys:Lobby` (`401` otherwise, always `401` while unset). The stored games, newest
  first (`endedAt`): `{ games, totalCount, page, pageSize }`, each game with `mode`, `format`, `private`,
  `status`, `winner`, `draw`, `endReason`, `days`, `durationMs`, its dates, `engine`, `sizeBytes`, and its
  seats as `{ seat, team, name, bot, account, winner, deck }` (`deck` Deckfmt-compressed). `account` keeps the
  games that account played a seat of; without it, every game.
- `GET /api/archives/{gameId}` -- for the game server: `Authorization: Bearer <key>` matching
  `ApiKeys:GameServer`, the key it stores archives with (`401` otherwise, the lobby's key included). The
  archive as stored (`application/zstd`, attachment `<game id>.archive.jsonl.zst`), `404` for an unknown game.
  It still carries its own `metadata` key (names and accounts of every seat, see the format doc, section 1).

While `Archives:Storage` is empty every archive route answers `503`, so the service still starts where no
bucket is configured.

The players route's `bgaName` is slated for removal once the website reads
`pseudo` (the ReUnion pseudo) instead; new consumers should use `pseudo`.

## Run locally

`docker-compose.yaml` starts what GameApi needs on your machine: Postgres on `localhost:5432` (db `gameapidb`,
user and password `postgres`, as in `appsettings.Development.json`) with the migrations applied, and an
S3-compatible store on `localhost:9000` with an empty `gameapi-archives` bucket (web console on
`localhost:9001`, user `gameapi`, password `gameapi-dev-secret`). The store is
[Silo](https://github.com/pgsty/silo), the maintained fork of MinIO, which no longer publishes images. Then run
GameApi itself on `http://localhost:5080`, with archives in a local folder or in that store:

```powershell
docker compose up -d
```

```powershell
dotnet run
```

```powershell
dotnet run --launch-profile s3
```

| Launch profile | Archives go to |
|---|---|
| `filesystem` (default) | `archives-dev/`, git-ignored (`Archives:Storage=filesystem`) |
| `s3` | the compose file's store, through the same S3 code as preprod/prod |

The `migrations` service applies the migrations of the code checked out when its image was built: after
pulling or adding a migration, run `docker compose up -d --build migrations` (or `dotnet ef database update`).
`docker compose down -v` deletes the database and the bucket's contents.

The consolidation worker also polls `altered-bga-api` (`AlteredBgaApi:BaseUrl`, `AlteredBgaApi:ApiKey`
matching its `ApiKeys:GameSync`). Without one running locally, leave `AlteredBgaApi__BaseUrl` empty
(or set `$env:Consolidation__Enabled='false'`) to disable the worker cleanly. In Development the game server's key is
`dev-gameserver-key` and the lobby's `dev-lobby-key`; [docs/api/archives.md](docs/api/archives.md#examples)
has `curl.exe` calls to try the archive routes.

On preprod/prod, archives go to the Object Storage bucket (AlteredOps#44):

| Setting | |
|---|---|
| `Archives__Storage` | `s3` |
| `Archives__S3__ServiceUrl` | e.g. `https://s3.fr-par.scw.cloud` |
| `Archives__S3__Region` | e.g. `fr-par` |
| `Archives__S3__Bucket` | the archives bucket |
| `Archives__S3__AccessKey` / `Archives__S3__SecretKey` | GameApi's own IAM keys |
| `Archives__S3__KeyPrefix` | optional, empty by default |
| `ApiKeys__GameServer` | the key the game server sends to store and load archives |
| `ApiKeys__Lobby` | the key the lobby (MatchMaking) sends to list games |

Objects are written with `Content-Type: application/zstd`, path-style addressing, and no flexible checksums
(AWS SDK v4 sends them by default; S3-compatible stores don't all accept them).

## Tests

`GameApi.Tests` (xUnit) needs no external services -- the consolidation
worker's core logic (`ConsolidationPass`) is tested against EF Core's
InMemory provider with a scripted `IGameSyncClient` standing in for
`altered-bga-api`, so nothing needs to reach a real Postgres or a real
gateway:

```
dotnet test
```

## Deckfmt tables

The Deckfmt codec tables (sets, factions, rarities, products) are embedded (`Deckfmt/Config/v*.json`) and also
published by CardApi (`deckfmt/manifest.json` in the formats bucket): a new set is a new revision of the latest
version, a set whose numbers no longer fit a new version. `DeckfmtTablesRefresher` reads the manifest at startup and
every `Deckfmt:RefreshSeconds` (default 600), and loads a table when it is newer than the one in use, matches its
sha256 and keeps every code of the revision it replaces. Anything else is logged and the tables in use stay, the
embedded ones at worst. `Deckfmt:ManifestUrl` (default: the prod bucket) empty = embedded tables only. The same code
lives in DeckApi and altered-bga-api / GameApi: keep the three copies identical.

## Deploy

Same shape as `altered-bga-api`: `build/Dockerfile` (`app` and `migrations`
targets) built and pushed by `.github/workflows/publish.yml`. Wiring this
into `AlteredOps` and choosing a `bga-api.altered.re`-equivalent hostname is
a follow-up, not done by this scaffold.

## Check the local data

With `docker compose up -d` running (see [Run locally](#run-locally)):

**Archives (Silo):** the web console is at <http://localhost:9001>, user `gameapi`, password `gameapi-dev-secret`.
Each stored archive is in the `gameapi-archives` bucket as `<game id>.archive.jsonl.zst`.

**Games (Postgres):** query the `GamesV2` and `PlayerGamesV2` tables with `psql` in the container:

```powershell
docker compose exec postgres psql -U postgres -d gameapidb -c 'select "GameId", "Mode", "Winner", "EndedAt", "ArchiveSizeBytes" from "GamesV2" order by "ReceivedAt" desc'
```

```powershell
docker compose exec postgres psql -U postgres -d gameapidb -c 'select "GameId", "Seat", "Team", "ReunionUserId", "IsWinner" from "PlayerGamesV2"'
```

A desktop client (DBeaver, pgAdmin, DataGrip...) connects with host `localhost`, port `5432`, database
`gameapidb`, user and password `postgres`.

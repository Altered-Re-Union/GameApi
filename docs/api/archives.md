# Archives API

The routes through which Altered Arena games reach GameApi and are read back (Altered-Re-Union/GameApi#5).

When a game ends, the nextgen-rust game server sends its archive, `<game id>.archive.jsonl.zst` (format:
`GameEngine/docs/game-archive-format.md` in Altered-Re-Union/Game), together with a JSON description of the
game. GameApi keeps the archive byte for byte in the archive store (an S3 bucket, or a local folder in
development) and the game in the `GamesV2` and `PlayerGamesV2` tables (see [the database
doc](../database.md#gamesv2)).

| Route | Called by | Key | Purpose |
|---|---|---|---|
| [`POST /api/archives`](#post-apiarchives) | Game server | `ApiKeys:GameServer` | Store a finished game |
| [`GET /api/archives`](#get-apiarchives) | Lobby (MatchMaking) | `ApiKeys:Lobby` | List stored games |
| [`GET /api/archives/{gameId}`](#get-apiarchivesgameid) | Game server | `ApiKeys:GameServer` | Load a game's archive to replay it |

The code is in [`Archives/`](../../Archives/), the routes in [`Program.cs`](../../Program.cs).

## Access

Every route is service-to-service: it takes a static API key as `Authorization: Bearer <key>`, compared in
constant time. A missing or wrong key gets `401` with an empty body, and so does every request while the key
is not configured. A Keycloak token opens none of these routes, and each key opens only its own routes: the
lobby's key gets `401` on the game server's routes and the other way round.

**GameApi does not decide who may see a game.** The lobby does, from the player's token and its own rules (a
player of the game, a tournament's owner, an admin). It lists games here, and to replay one it has the game
server load the archive, so the file never passes through the lobby.

| Setting | Environment variable | Used by |
|---|---|---|
| `ApiKeys:GameServer` | `ApiKeys__GameServer` | `POST /api/archives`, `GET /api/archives/{gameId}` |
| `ApiKeys:Lobby` | `ApiKeys__Lobby` | `GET /api/archives` |

## Conventions

- JSON keys are camelCase. Dates **sent** are Unix time in milliseconds, UTC, as the archive writes them;
  dates **returned** are ISO 8601 strings with an offset (`2026-12-10T21:15:55+00:00`).
- Errors are `{ "error": "<the first problem found>" }`, with extra keys where noted. `503` and `500` are
  `application/problem+json`.
- Every route answers `503` while `Archives:Storage` is empty, so the service still starts where no archive
  store is configured.
- **Teams.** In `oneVsOne` a seat's team is its seat (0 or 1). In `twoVsTwo`, team `0` is seats 0 and 2,
  team `1` is seats 1 and 3. `winner` and `team` use the same numbers.

## `POST /api/archives`

Stores a finished game. Called by the game server once per game when it ends; it may delete the game's
journal once it gets `201` or `200`.

**Request:** `multipart/form-data` with two parts.

| Part | Content |
|---|---|
| `metadata` | The game, as JSON ([below](#metadata)). A plain form field or a file part (`-F metadata=@meta.json`). |
| `archive` | The `.archive.jsonl.zst` file as the server wrote it, at most **200 KB** ([size limit](#size-limit)). Its file name is not read: the game id comes from the metadata. |

### Metadata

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
    { "name": "Zhen", "bot": "deck:zhen-zephyr", "deck": "1 ALT_CORE_B_BR_02_C\n..." }
  ],
  "result": {
    "status": "finished",
    "winner": { "team": 0, "winners": [0], "reason": "checkVictory" },
    "days": 6,
    "steps": 74,
    "duration": 912345
  }
}
```

| Key | Required | Rules | Stored as |
|---|---|---|---|
| `game` | yes | 1 to 64 letters, digits, `-` or `_` | `GamesV2.GameId` |
| `archiveFormat` | yes | At most 16 characters. The archive header's `format`. | `ArchiveFormat` |
| `engine` | yes | At most 64 characters. The archive header's `engine`. | `Engine` |
| `mode` | yes | `oneVsOne` or `twoVsTwo` | `Mode` |
| `format` | no | At most 32 characters. The deck format (Frontier, Sealed...), as the lobby knows it. | `Format` |
| `private` | no | `true` for a private room's game. Default `false`. | `IsPrivate` |
| `createdAt` | no | Unix ms | `CreatedAt` |
| `startedAt` | no | Unix ms | `StartedAt` |
| `endedAt` | yes | Unix ms | `EndedAt` |
| `seats` | yes | Exactly 2 in `oneVsOne`, 4 in `twoVsTwo`, in seat order ([below](#seats)) | `PlayerGamesV2` rows |
| `result` | yes | The archive's end line ([below](#result)) | `Status`, `Winner`, `IsDraw`, `EndReason`, `Days`, `DurationMs` |

Text values hold no control characters (a deck's line breaks excepted). Empty or blank optional text counts
as absent. Unknown keys are ignored anywhere in the metadata.

#### Seats

Each entry is an object, `{}` for a seat with nothing to say.

| Key | Rules | Stored as |
|---|---|---|
| `name` | At most 128 characters. The name the seat played under. | `PlayerGamesV2.Name` |
| `account` | At most 128 characters. The player's ReUnion account (Keycloak `sub`), as the lobby gives it. None for a guest or an AI. | `ReunionUserId` |
| `bot` | At most 128 characters. The AI that played the seat. | `Bot` |
| `deck` | At most 16,384 characters. The decklist as submitted, one `<quantity> <card reference>` per line. | `Deck`, Deckfmt-compressed |

A deck GameApi cannot encode (a card its Deckfmt tables don't know) does not refuse the game: it is logged
and the seat stored without a deck.

#### Result

The archive's end line can be sent as it is: `type`, `steps`, `winner.winners` and `metadata` are ignored.

| Key | Rules |
|---|---|
| `status` | `finished`, `abandoned` or `voided` |
| `winner` | `{ team, reason? }` with `team` 0 or 1. Only for a finished game. |
| `draw` | `{ reason? }`. Only for a finished game. |
| `days` | Integer, at least 0. The day the game ended on. |
| `duration` | Integer, at least 0. Game time in milliseconds. |

A `finished` game has exactly one of `winner` and `draw`; any other status has neither. `reason` is at most
32 characters (`checkVictory`, `concession`, `timeUp`...).

### Responses

| Status | When | Body |
|---|---|---|
| `201 Created` | Stored. `Location: /api/archives/{gameId}` | [Acknowledgment](#acknowledgment), `duplicate: false` |
| `200 OK` | The same archive was already stored for this game (a resend). Nothing changes. | Acknowledgment of the stored game, `duplicate: true` |
| `400 Bad Request` | Not multipart, a part missing, metadata that breaks a rule above, or an archive that isn't zstd (checked by its magic number) | `{ "error" }` |
| `401 Unauthorized` | Not the game server's key | empty |
| `409 Conflict` | A **different** archive is already stored under this game id: two games share the id. The first is kept. | `{ "error", "storedSha256" }` |
| `413 Payload Too Large` | The archive, or the whole request, is too large ([below](#size-limit)) | `{ "error", "maxArchiveBytes", "archiveBytes" }` |
| `503 Service Unavailable` | No archive store is configured | problem details |

The checks run in that order: key, archive store configured, request size, form, metadata, archive part,
archive size, zstd. So a request with bad metadata and an oversized archive gets `400`.

#### Acknowledgment

```json
{
  "game": "3f9a01c27be04d11",
  "objectKey": "3f9a01c27be04d11.archive.jsonl.zst",
  "sizeBytes": 14302,
  "sha256": "9d5e8c...",
  "receivedAt": "2026-12-10T21:15:57.123+00:00",
  "duplicate": false
}
```

`sha256` is the lowercase hex SHA-256 of the archive as received. It comes once both the archive and the
game's rows are written.

#### Size limit

An archive is at most `Archives:MaxArchiveBytes` compressed: **204,800 bytes (200 KB)** by default, 12 to 15
times an ordinary game (a game of 150 actions is about 14 KB). Exactly the limit is accepted.

```json
{
  "error": "The archive is 204801 bytes. An archive may be at most 204800 bytes (200 KB) compressed.",
  "maxArchiveBytes": 204800,
  "archiveBytes": 204801
}
```

A request larger than the limit plus 64 KB (room for the metadata) is refused before its body is read. Its
`error` starts with the request's size instead (`The request is 1048932 bytes, more than an archive and its
metadata may be.`), and `archiveBytes` is `null`. The game server is expected to log the `error` and not
retry: the same archive will be refused again.

#### Sending twice

A game is stored once, under its id:

- The same archive again (same SHA-256), even concurrently, gets `200` with `duplicate: true`. A server that
  restarts can safely send again every game it has no acknowledgment for.
- A different archive under a stored id gets `409`. Game ids are random, and each server only checks its own
  games, so two servers can in rare cases pick the same id. The second game is then not stored; the game
  server should log it.

## `GET /api/archives`

Lists stored games, newest first. Called by the lobby, which chooses what to show each player.

| Query | Default | Meaning |
|---|---|---|
| `account` | none | Only the games where one seat is this ReUnion account (Keycloak `sub`). Without it, every game. |
| `page` | `1` | 1-based. Below 1 counts as 1. |
| `pageSize` | `20` | 1 to 100. Outside that range counts as 20. |

Games are sorted by `endedAt`, newest first, then by game id.

### Responses

| Status | Body |
|---|---|
| `200 OK` | The page, below |
| `401 Unauthorized` | empty: not the lobby's key |
| `503 Service Unavailable` | problem details: no archive store configured |

```json
{
  "games": [
    {
      "game": "3f9a01c27be04d11",
      "mode": "oneVsOne",
      "format": "Frontier",
      "private": false,
      "status": "finished",
      "winner": 0,
      "draw": false,
      "endReason": "checkVictory",
      "days": 6,
      "durationMs": 912345,
      "createdAt": "2026-12-10T21:00:00+00:00",
      "startedAt": "2026-12-10T21:00:42+00:00",
      "endedAt": "2026-12-10T21:15:55+00:00",
      "receivedAt": "2026-12-10T21:15:57.123+00:00",
      "engine": "0.7.0",
      "seats": [
        { "seat": 0, "team": 0, "name": "Alice", "bot": null, "account": "<keycloak sub>", "winner": true, "deck": "<Deckfmt>" },
        { "seat": 1, "team": 1, "name": "Zhen", "bot": "deck:zhen-zephyr", "account": null, "winner": false, "deck": "<Deckfmt>" }
      ],
      "sizeBytes": 14302
    }
  ],
  "totalCount": 1,
  "page": 1,
  "pageSize": 20
}
```

| Field | Meaning |
|---|---|
| `winner` | The winning team ([Conventions](#conventions)), `null` when nobody won |
| `draw` | The game ended in a draw |
| `endReason` | The result's `winner.reason` or `draw.reason`, `null` when the game did not finish |
| `durationMs` | Game time |
| `sizeBytes` | The archive's size, compressed |
| `seats[].account` | Every seat's account is returned: the lobby is trusted and decides what to pass on |
| `seats[].winner` | The seat is on the winning team |
| `seats[].deck` | The decklist, Deckfmt-compressed (base64url); `null` if none was stored. `DeckfmtCodec.DecodeList` gives it back as text. |

## `GET /api/archives/{gameId}`

Returns a game's archive exactly as it was stored. Called by the game server to replay a game, once the lobby
has decided the player may see it.

### Responses

| Status | When | Body |
|---|---|---|
| `200 OK` | Found | The archive, `Content-Type: application/zstd`, `Content-Disposition: attachment; filename=<game id>.archive.jsonl.zst` |
| `401 Unauthorized` | Not the game server's key | empty |
| `404 Not Found` | No such game, or an id that isn't 1 to 64 letters, digits, `-` or `_` | `{ "error": "No such game." }` |
| `500 Internal Server Error` | The game is in the database but its file is missing from the store (logged as an error) | problem details |
| `503 Service Unavailable` | No archive store configured | problem details |

The archive still holds its `metadata` key, with every seat's name and account (format doc, section 1). The
format doc requires the accounts to be removed before an archive is handed out: that is the game server's
job, not GameApi's.

## Examples

With GameApi running locally on port 5080 and the Development keys (see the README's "Run locally"):

```powershell
curl.exe -i -X POST http://localhost:5080/api/archives -H "Authorization: Bearer dev-gameserver-key" -F "metadata=@meta.json;type=application/json" -F "archive=@GameApi.Tests/Archives/Fixtures/game-1.archive.jsonl.zst;type=application/zstd"
```

```powershell
curl.exe -H "Authorization: Bearer dev-lobby-key" "http://localhost:5080/api/archives?account=sample-account-0&pageSize=10"
```

```powershell
curl.exe -H "Authorization: Bearer dev-gameserver-key" -o game-1.archive.jsonl.zst http://localhost:5080/api/archives/game-1
```

## Configuration

| Setting | Default | Meaning |
|---|---|---|
| `Archives:Storage` | empty | `s3`, `filesystem`, or empty (routes answer `503`). Development uses `filesystem`. |
| `Archives:Directory` | empty | The folder `filesystem` storage writes to. Development uses `archives-dev`. |
| `Archives:MaxArchiveBytes` | `204800` | The largest archive accepted, compressed |
| `Archives:S3:ServiceUrl`, `Bucket`, `AccessKey`, `SecretKey` | empty | The bucket and GameApi's keys to it. Required for `s3`. |
| `Archives:S3:Region` | empty | The bucket's region (e.g. `fr-par`), when the store needs one |
| `Archives:S3:KeyPrefix` | empty | Prefix put before every object key |

A misconfigured `s3` or `filesystem` store stops the service at startup rather than failing on the first
upload.

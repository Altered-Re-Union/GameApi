namespace GameApi.Data.Entities;

/// <summary>
/// One game played on a nextgen-rust game server (Altered Arena), as the server sent it with its
/// archive when the game ended (POST /api/archives, see Archives/ArchivesHandler). Unrelated to the
/// BGA mirror in <see cref="Game"/>: the two are only brought together when reading, on the players'
/// ReUnion account.
/// </summary>
public class GameV2
{
    /// <summary>The server's game id (16 hex digits today), kept as text: it is also the archive's file name and the id in URLs.</summary>
    public string GameId { get; set; } = default!;

    /// <summary><c>oneVsOne</c> or <c>twoVsTwo</c>, as the archive's header says.</summary>
    public string Mode { get; set; } = default!;

    /// <summary>The deck format (Frontier, Sealed...), when the server knows it. Same idea as <see cref="Game.Format"/>.</summary>
    public string? Format { get; set; }

    /// <summary>A private room's game (a game against a friend), as opposed to matchmaking.</summary>
    public bool IsPrivate { get; set; }

    /// <summary><c>finished</c>, <c>abandoned</c> or <c>voided</c>, the archive's end line <c>status</c>.</summary>
    public string Status { get; set; } = default!;

    /// <summary>
    /// The winning team, null when nobody won (a draw, or a game that did not finish). In 1v1 the team
    /// is the seat. In 2v2, 0 means seats {0, 2} won and 1 means seats {1, 3} won.
    /// </summary>
    public short? Winner { get; set; }

    public bool IsDraw { get; set; }

    /// <summary>Why the game ended: the end line's <c>winner.reason</c> or <c>draw.reason</c> (<c>checkVictory</c>, <c>concession</c>, <c>timeUp</c>...).</summary>
    public string? EndReason { get; set; }

    /// <summary>The day the game ended on.</summary>
    public int Days { get; set; }

    /// <summary>Game time, in milliseconds: the end line's <c>duration</c>.</summary>
    public long DurationMs { get; set; }

    /// <summary>When the game was created on the server.</summary>
    public DateTimeOffset? CreatedAt { get; set; }

    /// <summary>When its last seat joined.</summary>
    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset EndedAt { get; set; }

    /// <summary>The nextgen-rust release that played the game.</summary>
    public string Engine { get; set; } = default!;

    /// <summary>The archive format's version (<c>1.0</c>).</summary>
    public string ArchiveFormat { get; set; } = default!;

    /// <summary>The archive's key in the archive store: <c>&lt;GameId&gt;.archive.jsonl.zst</c>.</summary>
    public string ArchiveKey { get; set; } = default!;

    public long ArchiveSizeBytes { get; set; }

    /// <summary>Lowercase hex SHA-256 of the archive: tells a resend (same hash) from another game under the same id.</summary>
    public string ArchiveSha256 { get; set; } = default!;

    /// <summary>When GameApi stored the game.</summary>
    public DateTimeOffset ReceivedAt { get; set; }

    public List<PlayerGameV2> Players { get; set; } = [];
}

/// <summary>One seat of a <see cref="GameV2"/>. A seat may have no account: a guest, or an AI.</summary>
public class PlayerGameV2
{
    public string GameId { get; set; } = default!;

    /// <summary>0-based, as in the archive.</summary>
    public short Seat { get; set; }

    /// <summary>Same numbering as <see cref="GameV2.Winner"/>: the seat in 1v1, seat % 2 in 2v2.</summary>
    public short Team { get; set; }

    /// <summary>The player's ReUnion account (Keycloak <c>sub</c>), their only identity here. Null for a guest or an AI.</summary>
    public string? ReunionUserId { get; set; }

    /// <summary>The name the seat played under, kept for display.</summary>
    public string? Name { get; set; }

    /// <summary>The AI that played the seat (<c>deck:zhen-zephyr</c>), null for a person.</summary>
    public string? Bot { get; set; }

    /// <summary>True for the seats of the winning team.</summary>
    public bool IsWinner { get; set; }

    /// <summary>The seat's decklist, compressed with Deckfmt like <see cref="PlayerGame.Deck"/>. Null when the server sent none, or it could not be encoded.</summary>
    public string? Deck { get; set; }

    public GameV2 Game { get; set; } = null!;
}

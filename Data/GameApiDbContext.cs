using GameApi.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace GameApi.Data;

public class GameApiDbContext(DbContextOptions<GameApiDbContext> options) : DbContext(options)
{
    public DbSet<Game> Games => Set<Game>();

    public DbSet<PlayerGame> PlayerGames => Set<PlayerGame>();

    public DbSet<Tournament> Tournaments => Set<Tournament>();

    public DbSet<PlayerTournament> PlayerTournaments => Set<PlayerTournament>();

    public DbSet<SyncCursor> SyncCursors => Set<SyncCursor>();

    public DbSet<GameV2> GamesV2 => Set<GameV2>();

    public DbSet<PlayerGameV2> PlayerGamesV2 => Set<PlayerGameV2>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Game>(e =>
        {
            e.HasKey(x => x.TableId);
            e.Property(x => x.TableId).ValueGeneratedNever();
            e.HasIndex(x => x.ReceivedAt);
            e.HasIndex(x => x.TournamentParentId);
        });

        b.Entity<PlayerGame>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.TableId, x.BgaUserId });
            e.HasOne(x => x.Game)
                .WithMany(g => g.PlayerGames)
                .HasForeignKey(x => x.TableId);
        });

        b.Entity<Tournament>(e =>
        {
            e.HasKey(x => x.TournamentParentId);
            // Never database-generated: the key is BGA's own parent tournament id.
            e.Property(x => x.TournamentParentId).ValueGeneratedNever();
        });

        b.Entity<PlayerTournament>(e =>
        {
            e.HasKey(x => new { x.TournamentParentId, x.BgaUserId });
            // Keyset for GET /api/tournament-decks (see Tournaments/TournamentDecksHandler).
            e.HasIndex(x => new { x.ComputedAt, x.TournamentParentId, x.BgaUserId });
        });

        b.Entity<SyncCursor>(e =>
        {
            e.HasKey(x => x.Id);
        });

        // Altered Arena games (Archives/ArchivesHandler), apart from the BGA mirror above.
        b.Entity<GameV2>(e =>
        {
            e.ToTable("GamesV2");
            e.HasKey(x => x.GameId);
            e.Property(x => x.GameId).HasMaxLength(64);
            e.Property(x => x.ArchiveSha256).HasMaxLength(64).IsFixedLength();
            e.HasIndex(x => x.ReceivedAt);
            e.HasIndex(x => x.EndedAt);
        });

        b.Entity<PlayerGameV2>(e =>
        {
            e.ToTable("PlayerGamesV2");
            e.HasKey(x => new { x.GameId, x.Seat });
            e.Property(x => x.GameId).HasMaxLength(64);
            e.HasIndex(x => x.ReunionUserId);
            e.HasOne(x => x.Game)
                .WithMany(g => g.Players)
                .HasForeignKey(x => x.GameId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}

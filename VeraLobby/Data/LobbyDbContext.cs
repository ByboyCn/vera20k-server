//! The lobby's durable state: an account's identity and the matches it played.

using Microsoft.EntityFrameworkCore;

namespace VeraLobby.Data;

public class Account
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public long CreatedAt { get; set; }
    public int Wins { get; set; }
    public int Losses { get; set; }
    public int Draws { get; set; }
}

public class MatchRecord
{
    public string Id { get; set; } = "";
    public string AccountId { get; set; } = "";
    public string Result { get; set; } = "";
    public string Map { get; set; } = "";
    public string Mode { get; set; } = "";
    public int Players { get; set; }
    public long DurationSeconds { get; set; }
    public long EndedAt { get; set; }
}

public class LobbyDbContext(DbContextOptions<LobbyDbContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<MatchRecord> Matches => Set<MatchRecord>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.Entity<Account>(account =>
        {
            account.HasKey(a => a.Id);
            // A name identifies one account whatever its case.
            account.HasIndex(a => a.Name).IsUnique();
            account.Property(a => a.Name).UseCollation("NOCASE");
        });
        builder.Entity<MatchRecord>(match =>
        {
            match.HasKey(m => m.Id);
            match.HasIndex(m => new { m.AccountId, m.EndedAt });
        });
    }
}

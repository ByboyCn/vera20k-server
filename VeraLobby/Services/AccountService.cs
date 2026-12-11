//! Account operations: registration, sign-in and the match tally.

using Konscious.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using VeraLobby.Data;

namespace VeraLobby.Services;

public sealed record AccountResult(Account? Account, string? Code, string? Message)
{
    public static AccountResult Ok(Account account) => new(account, null, null);
    public static AccountResult Fail(string code, string message) => new(null, code, message);
}

public sealed class AccountService(IDbContextFactory<LobbyDbContext> factory)
{
    public async Task<AccountResult> RegisterAsync(string name, string password, CancellationToken cancellation)
    {
        var error = Validate(name, password);
        if (error is not null) return AccountResult.Fail("invalid_request", error);

        await using var db = await factory.CreateDbContextAsync(cancellation);
        var taken = await db.Accounts.AnyAsync(a => a.Name == name, cancellation);
        if (taken) return AccountResult.Fail("name_unavailable", "That name is already registered.");

        var account = new Account
        {
            Id = Guid.NewGuid().ToString(),
            Name = name,
            PasswordHash = Hash(password),
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        db.Accounts.Add(account);
        await db.SaveChangesAsync(cancellation);
        return AccountResult.Ok(account);
    }

    public async Task<AccountResult> SignInAsync(string name, string password, CancellationToken cancellation)
    {
        await using var db = await factory.CreateDbContextAsync(cancellation);
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.Name == name, cancellation);
        if (account is null)
            return AccountResult.Fail("invalid_credentials", "No account has that name.");
        if (!Verify(account.PasswordHash, password))
            return AccountResult.Fail("invalid_credentials", "That password does not match.");
        return AccountResult.Ok(account);
    }

    public async Task<Account?> GetAsync(string id, CancellationToken cancellation)
    {
        await using var db = await factory.CreateDbContextAsync(cancellation);
        return await db.Accounts.FirstOrDefaultAsync(a => a.Id == id, cancellation);
    }

    public async Task<List<MatchRecord>> RecentMatchesAsync(string accountId, int limit, CancellationToken cancellation)
    {
        await using var db = await factory.CreateDbContextAsync(cancellation);
        return await db.Matches
            .Where(m => m.AccountId == accountId)
            .OrderByDescending(m => m.EndedAt)
            .Take(limit)
            .ToListAsync(cancellation);
    }

    public async Task<List<Account>> LadderAsync(int limit, CancellationToken cancellation)
    {
        await using var db = await factory.CreateDbContextAsync(cancellation);
        return await db.Accounts
            .Where(a => a.Wins + a.Losses + a.Draws > 0)
            .OrderByDescending(a => a.Wins)
            .ThenBy(a => a.Losses)
            .Take(limit)
            .ToListAsync(cancellation);
    }

    /// <summary>Record one finished match for each signed-in member.</summary>
    public async Task RecordMatchAsync(IReadOnlyList<string> accountIds, string result,
        string map, string mode, int players, long duration, string matchId, CancellationToken cancellation)
    {
        if (accountIds.Count == 0) return;
        await using var db = await factory.CreateDbContextAsync(cancellation);
        var ended = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var accountId in accountIds)
        {
            db.Matches.Add(new MatchRecord
            {
                Id = $"{matchId}:{accountId}",
                AccountId = accountId,
                Result = result,
                Map = map,
                Mode = mode,
                Players = players,
                DurationSeconds = duration,
                EndedAt = ended,
            });
            var account = await db.Accounts.FirstOrDefaultAsync(a => a.Id == accountId, cancellation);
            if (account is null) continue;
            switch (result)
            {
                case "won": account.Wins++; break;
                case "lost": account.Losses++; break;
                default: account.Draws++; break;
            }
        }
        await db.SaveChangesAsync(cancellation);
    }

    private static string? Validate(string name, string password)
    {
        var nameOk = name.Length is >= 1 and <= 24
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
        var passwordOk = password.Length is >= 8 and <= 128;
        if (nameOk && passwordOk) return null;
        return "Names are 1-24 ASCII letters, digits, _ or -; passwords need 8 or more characters.";
    }

    private static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        using var argon = new Argon2id(Encoding.UTF8.GetBytes(password))
        {
            Salt = salt,
            DegreeOfParallelism = 2,
            MemorySize = 19456,
            Iterations = 2,
        };
        var hash = argon.GetBytes(32);
        return $"{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
    }

    private static bool Verify(string stored, string password)
    {
        var parts = stored.Split(':');
        if (parts.Length != 2) return false;
        var salt = Convert.FromBase64String(parts[0]);
        var expected = Convert.FromBase64String(parts[1]);
        using var argon = new Argon2id(Encoding.UTF8.GetBytes(password))
        {
            Salt = salt,
            DegreeOfParallelism = 2,
            MemorySize = 19456,
            Iterations = 2,
        };
        return CryptographicOperations.FixedTimeEquals(argon.GetBytes(expected.Length), expected);
    }
}

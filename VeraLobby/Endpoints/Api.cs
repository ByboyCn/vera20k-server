//! The lobby protocol v4's HTTP surface: sign-in, accounts, the room list and
//! the command channel the game drives.

using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using VeraLobby.Data;
using VeraLobby.Models;
using VeraLobby.Services;

namespace VeraLobby.Endpoints;

public static class Api
{
    private const int SessionTtlSeconds = 3600;
    private const int ChatLimitBytes = 2048;

    public static void MapLobby(this WebApplication app)
    {
        app.MapGet("/health", () => Results.Json(new { protocol = 4 }));

        app.MapPost("/v1/sessions", SignIn);
        app.MapPost("/v1/accounts", Register);
        app.MapGet("/v1/accounts/me", MyAccount);
        app.MapGet("/v1/accounts/ladder", Ladder);
        app.MapGet("/v1/events", Events);
        app.MapGet("/v1/channels", Channels);
        app.MapGet("/v1/lobby", PublicLobby);
        app.MapGet("/v1/stats", Stats);
        app.MapPost("/v1/commands", Commands);
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static IResult Error(int status, string code, string message) =>
        Results.Json(new { error = new { code, message } }, statusCode: status);

    private static string? Bearer(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.Ordinal) ? header["Bearer ".Length..] : null;
    }

    // ------------------------------------------------------------- sessions ---

    private static async Task<IResult> SignIn(HttpContext context, SignInRequest request,
        LobbyState state, AccountService accounts, CancellationToken cancellation)
    {
        if (request.Protocol != 4)
            return Error(426, "upgrade_required",
                "This lobby needs VERA20k protocol 4. Please update your game.");

        var name = request.Nickname;
        var nameOk = name.Length is >= 1 and <= 24
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
        if (!nameOk)
            return Error(400, "invalid_name", "Names are 1-24 ASCII letters, digits, _ or -.");

        Account? account = null;
        if (!string.IsNullOrEmpty(request.Password))
        {
            var result = await accounts.SignInAsync(name, request.Password, cancellation);
            if (result.Account is null)
                return Error(401, result.Code!, result.Message!);
            account = result.Account;
        }

        var clash = state.Write(writer =>
        {
            foreach (var session in writer.Sessions.Values)
            {
                if (!session.Nickname.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                // A signed-in account replaces only its own earlier session.
                if (account is not null && session.AccountId == account.Id) continue;
                return true;
            }
            return false;
        });
        if (clash) return Error(409, "name_unavailable", "That name is in use right now.");

        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var playerId = account is not null && Guid.TryParse(account.Id, out var parsed) ? parsed : Guid.NewGuid();
        var expires = Now() + SessionTtlSeconds;
        var session = new Session
        {
            PlayerId = playerId,
            Nickname = name,
            Token = token,
            ExpiresAt = expires,
            AccountId = account?.Id,
        };
        state.Write(writer => { writer.Sessions[token] = session; return true; });

        var body = new JsonObject
        {
            ["player_id"] = playerId.ToString(),
            ["nickname"] = name,
            ["token"] = token,
            ["expires_at"] = expires,
        };
        if (account is not null)
        {
            body["account"] = new JsonObject
            {
                ["id"] = account.Id,
                ["name"] = account.Name,
                ["wins"] = account.Wins,
                ["losses"] = account.Losses,
                ["draws"] = account.Draws,
            };
        }
        return Results.Json(body);
    }

    private static async Task<IResult> Register(RegisterRequest request, AccountService accounts,
        CancellationToken cancellation)
    {
        var result = await accounts.RegisterAsync(request.Name, request.Password, cancellation);
        if (result.Account is null) return Error(409, result.Code!, result.Message!);
        return Results.Json(new
        {
            id = result.Account.Id,
            name = result.Account.Name,
            created_at = result.Account.CreatedAt,
        });
    }

    private static async Task<IResult> MyAccount(HttpContext context, LobbyState state,
        AccountService accounts, CancellationToken cancellation)
    {
        var token = Bearer(context);
        var accountId = state.Read(view =>
            token is not null && view.Sessions.TryGetValue(token, out var session) ? session.AccountId : null);
        if (accountId is null) return Error(401, "guest", "This session has no account.");

        var account = await accounts.GetAsync(accountId, cancellation);
        if (account is null) return Error(404, "not_found", "No such account.");
        var matches = await accounts.RecentMatchesAsync(accountId, 50, cancellation);
        return Results.Json(new
        {
            id = account.Id,
            name = account.Name,
            created_at = account.CreatedAt,
            wins = account.Wins,
            losses = account.Losses,
            draws = account.Draws,
            matches = matches.Select(m => new
            {
                match_id = m.Id,
                result = m.Result,
                map = m.Map,
                mode = m.Mode,
                players = m.Players,
                duration_s = m.DurationSeconds,
                ended_at = m.EndedAt,
            }),
        });
    }

    private static async Task<IResult> Ladder(AccountService accounts, CancellationToken cancellation) =>
        Results.Json(new
        {
            players = (await accounts.LadderAsync(100, cancellation)).Select(a => new
            {
                player_id = a.Id,
                name = a.Name,
                wins = a.Wins,
                losses = a.Losses,
                draws = a.Draws,
            }),
        });

    // --------------------------------------------------------------- events ---

    private static IResult Events(HttpContext context, long? after, LobbyState state)
    {
        var token = Bearer(context);
        return state.Read(view =>
        {
            if (token is null || !view.Sessions.TryGetValue(token, out var session))
                return Error(401, "unauthorized", "missing or unknown bearer");
            if (session.ExpiresAt <= Now())
                return Error(401, "unauthorized", "session expired");
            session.ExpiresAt = Now() + SessionTtlSeconds;
            return Results.Json(EventsPayload(session, after ?? 0));
        });
    }

    private static JsonObject EventsPayload(Session session, long after)
    {
        var events = new JsonArray();
        long cursor = after;
        lock (session.Events)
        {
            foreach (var (sequence, kind, payload) in session.Events)
            {
                if (sequence <= after) continue;
                events.Add(new JsonObject
                {
                    ["sequence"] = sequence,
                    ["kind"] = kind,
                    ["payload"] = payload?.DeepClone(),
                });
                cursor = sequence;
            }
        }
        return new JsonObject { ["events"] = events, ["cursor"] = cursor };
    }

    // ------------------------------------------------------------- channels ---

    private static IResult Channels(HttpContext context, int? kind, LobbyState state)
    {
        var token = Bearer(context);
        return state.Read(view =>
        {
            if (token is null || !view.Sessions.TryGetValue(token, out _))
                return Error(401, "unauthorized", "missing or unknown bearer");
            var channels = new JsonArray();
            if (kind == 41)
            {
                foreach (var room in view.Rooms.Values) channels.Add(ChannelJson(room));
                return Results.Json(new { kind = 41, channels });
            }
            var waiting = view.Sessions.Values.Count(s => s.RoomId is null);
            channels.Add(new JsonObject
            {
                ["id"] = "public",
                ["kind"] = 0,
                ["max_users"] = 250,
                ["users"] = waiting,
                ["tournament"] = 0,
                ["flags"] = 0,
                ["game_flags"] = 0,
                ["ping"] = -1,
                ["name"] = "Lob_41_2",
                ["ex_info"] = "",
            });
            return Results.Json(new { kind = 0, channels });
        });
    }

    private static JsonObject ChannelJson(Room room) => new()
    {
        ["id"] = room.Id.ToString(),
        ["kind"] = 41,
        ["max_users"] = room.MaxUsers,
        ["users"] = room.Members.Count,
        ["tournament"] = 0,
        ["flags"] = room.Password is null ? 0 : 256,
        ["game_flags"] = 0,
        ["ping"] = -1,
        ["name"] = room.Name,
        ["ex_info"] = "",
        ["map_name"] = room.MapName,
        ["mode_name"] = room.ModeName,
        ["started"] = room.MatchId is not null,
    };

    private static JsonObject MemberJson(Member member, Guid owner) => new()
    {
        ["player_id"] = member.PlayerId.ToString(),
        ["name"] = member.Name,
        ["flags"] = member.PlayerId == owner ? 1 : 0,
        ["squad"] = 0,
        ["clan_name"] = "",
        ["clan_tag"] = "",
    };

    private static IResult PublicLobby(LobbyState state) => state.Read(view =>
    {
        var rooms = new JsonArray();
        foreach (var room in view.Rooms.Values)
        {
            var owner = view.Sessions.Values.FirstOrDefault(s => s.PlayerId == room.Owner)?.Nickname ?? "";
            rooms.Add(new JsonObject
            {
                ["id"] = room.Id.ToString(),
                ["name"] = room.Name,
                ["owner"] = owner,
                ["map"] = string.IsNullOrEmpty(room.MapName) ? "随机地图" : room.MapName,
                ["mode"] = string.IsNullOrEmpty(room.ModeName) ? "作战" : room.ModeName,
                ["users"] = room.Members.Count,
                ["max_users"] = room.MaxUsers,
                ["password"] = room.Password is not null,
                ["started"] = room.MatchId is not null,
                ["full"] = room.Members.Count >= room.MaxUsers,
                ["created_at"] = room.CreatedAt,
            });
        }
        return Results.Json(new
        {
            rooms,
            online = view.Sessions.Count,
            in_game = view.Rooms.Values.Where(r => r.MatchId is not null).Sum(r => r.Members.Count),
            open_games = view.Rooms.Values.Count(r => r.MatchId is null),
        });
    });

    private static IResult Stats(LobbyState state) => state.Read(view => Results.Json(new
    {
        online = view.Sessions.Count,
        in_game = view.Rooms.Values.Where(r => r.MatchId is not null).Sum(r => r.Members.Count),
        open_games = view.Rooms.Values.Count(r => r.MatchId is null),
    }));

    // ------------------------------------------------------------- commands ---

    private static async Task<IResult> Commands(HttpContext context, CommandRequest request,
        LobbyState state, TicketService tickets, AccountService accounts, CancellationToken cancellation)
    {
        var token = Bearer(context);
        if (token is null) return Error(401, "unauthorized", "missing bearer");

        var outcome = state.Read(view =>
            view.Sessions.TryGetValue(token, out var session) ? session : null);
        if (outcome is null) return Error(401, "unauthorized", "missing or unknown bearer");

        var results = await CommandRouter.RunAsync(request, token, state, tickets, accounts, cancellation);
        if (results.Error is not null) return Error(results.Status, results.Error, results.Message ?? "");

        return state.Read(view =>
        {
            var session = view.Sessions.GetValueOrDefault(token);
            return session is null
                ? Results.Json(new { events = new JsonArray(), cursor = 0L })
                : Results.Json(EventsPayload(session, request.After));
        });
    }

    public record Outcome(int Status, string? Error, string? Message)
    {
        public static Outcome Ok => new(0, null, null);
        public static Outcome Fail(int status, string error, string message) => new(status, error, message);
    }
}

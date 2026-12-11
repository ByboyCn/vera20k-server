//! The operation dispatch the game drives through POST /v1/commands: rooms,
//! readiness, the relay grant and the match result.

using System.Text.Json;
using System.Text.Json.Nodes;
using VeraLobby.Data;
using VeraLobby.Models;
using VeraLobby.Services;

namespace VeraLobby.Endpoints;

/// <summary>What a finishing match hands the account store.</summary>
public sealed record RecordedFinish(
    List<string> AccountIds,
    string MatchId,
    string Map,
    string Mode,
    int Players,
    string Result);

public static class CommandRouter
{
    public static async Task<Api.Outcome> RunAsync(CommandRequest request, string token,
        LobbyState state, TicketService tickets, AccountService accounts, CancellationToken cancellation)
    {
        var payload = request.Payload.ValueKind == JsonValueKind.Undefined
            ? new JsonObject() : JsonNode.Parse(request.Payload.GetRawText()) as JsonObject ?? new JsonObject();

        return request.Operation switch
        {
            "create" => Create(token, payload, state),
            "join" => Join(token, payload, state),
            "leave" => Leave(token, state),
            "logout" => Logout(token, state),
            "chat" => Chat(token, payload, state),
            "options" => Options(token, payload, state),
            "choices" => Choices(token, payload, state),
            "ready" => Ready(token, payload, state),
            "start" => Start(token, payload, state, tickets),
            "relay_ready" => RelayReady(token, state, tickets),
            "renew_relay" => RenewRelay(token, state, tickets),
            "finish" => await Finish(token, payload, state, accounts, cancellation),
            "kick" => Kick(token, payload, state),
            "advertise" or "ping" or "locales" or "buddies" or "add_buddy"
                or "remove_buddy" or "locate" or "ladder" or "balance"
                or "latency_ready" or "set_locale" or "map_upload" => Api.Outcome.Ok,
            _ => Api.Outcome.Fail(400, "unknown_operation", $"unknown operation {request.Operation}"),
        };
    }

    private static string? Nick(LobbyState state, Guid playerId) => state.Read(view =>
        view.Sessions.Values.FirstOrDefault(s => s.PlayerId == playerId)?.Nickname);

    private static void EmitRoom(LobbyState state, Guid roomId, string? except, string kind, JsonNode payload)
    {
        state.Write(writer =>
        {
            foreach (var session in writer.Sessions.Values)
            {
                if (session.RoomId != roomId || session.Token == except) continue;
                session.Emit(kind, payload.DeepClone());
            }
            return true;
        });
    }

    private static Api.Outcome Create(string token, JsonObject payload, LobbyState state) =>
        state.Write(writer =>
        {
            if (!writer.Sessions.TryGetValue(token, out var session))
                return Api.Outcome.Fail(401, "unauthorized", "unknown bearer");
            if (session.RoomId is not null)
                return Api.Outcome.Fail(409, "room_busy", "already in a room");

            var channel = payload["channel"] as JsonObject;
            var name = channel?["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name)) name = $"{session.Nickname}'s_game";
            var maxUsers = channel?["max_users"]?.GetValue<int>() ?? 8;
            if (maxUsers is < 1 or > 30) maxUsers = 8;
            var key = payload["key"]?.GetValue<string>() ?? "";

            var room = new Room
            {
                Id = Guid.NewGuid(),
                Name = name!,
                Owner = session.PlayerId,
                Password = string.IsNullOrEmpty(key) ? null : key,
                MaxUsers = maxUsers,
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };
            room.Members.Add(new Member { PlayerId = session.PlayerId, Name = session.Nickname });
            writer.Rooms[room.Id] = room;
            session.RoomId = room.Id;

            var members = new JsonArray();
            members.Add(MemberJson(room.Members[0], room.Owner));
            session.Emit("created", new JsonObject { ["channel"] = ChannelJson(room), ["members"] = members });
            return Api.Outcome.Ok;
        });

    private static Api.Outcome Join(string token, JsonObject payload, LobbyState state) =>
        state.Write(writer =>
        {
            if (!writer.Sessions.TryGetValue(token, out var session))
                return Api.Outcome.Fail(401, "unauthorized", "unknown bearer");
            if (session.RoomId is not null)
                return Api.Outcome.Fail(409, "room_busy", "already in a room");

            var want = payload["channel"]?.GetValue<string>() ?? "";
            var key = payload["key"]?.GetValue<string>() ?? "";
            var room = writer.Rooms.Values.FirstOrDefault(r => r.Name.Equals(want, StringComparison.OrdinalIgnoreCase));
            if (room is null) return Api.Outcome.Fail(404, "not_found", "no such room");
            if (room.Members.Count >= room.MaxUsers)
                return Api.Outcome.Fail(409, "room_full", "the room is full");
            if (room.Password is not null && room.Password != key)
                return Api.Outcome.Fail(403, "wrong_password", "wrong room password");

            room.Members.Add(new Member { PlayerId = session.PlayerId, Name = session.Nickname });
            session.RoomId = room.Id;

            var members = new JsonArray();
            foreach (var member in room.Members) members.Add(MemberJson(member, room.Owner));
            session.Emit("joined", new JsonObject { ["channel"] = ChannelJson(room), ["members"] = members });

            foreach (var other in writer.Sessions.Values)
            {
                if (other.RoomId != room.Id || other.Token == token) continue;
                other.Emit("member_joined", new JsonObject
                {
                    ["member"] = MemberJson(new Member { PlayerId = session.PlayerId, Name = session.Nickname }, room.Owner),
                });
            }
            return Api.Outcome.Ok;
        });

    private static Api.Outcome Leave(string token, LobbyState state) =>
        state.Write(writer => { Detach(writer, token); return Api.Outcome.Ok; });

    private static Api.Outcome Logout(string token, LobbyState state) =>
        state.Write(writer =>
        {
            Detach(writer, token);
            writer.Sessions.Remove(token);
            return Api.Outcome.Ok;
        });

    private static void Detach(StateWriter writer, string token)
    {
        if (!writer.Sessions.TryGetValue(token, out var session) || session.RoomId is null) return;
        var roomId = session.RoomId.Value;
        if (writer.Rooms.TryGetValue(roomId, out var room))
        {
            room.Members.RemoveAll(m => m.PlayerId == session.PlayerId);
            foreach (var other in writer.Sessions.Values)
            {
                if (other.RoomId != roomId || other.Token == token) continue;
                other.Emit("member_left", new JsonObject { ["name"] = session.Nickname });
            }
            if (room.Members.Count == 0) writer.Rooms.Remove(roomId);
        }
        session.RoomId = null;
    }

    private static Api.Outcome Chat(string token, JsonObject payload, LobbyState state) =>
        state.Write(writer =>
        {
            if (!writer.Sessions.TryGetValue(token, out var session))
                return Api.Outcome.Fail(401, "unauthorized", "unknown bearer");
            if (session.RoomId is null) return Api.Outcome.Fail(409, "not_in_room", "not in a room");
            var roomId = session.RoomId.Value;
            var text = payload["text"]?.GetValue<string>() ?? "";
            if (System.Text.Encoding.UTF8.GetByteCount(text) > 2048)
                return Api.Outcome.Fail(400, "chat_too_long", "chat text is too long");

            var line = new JsonObject
            {
                ["from"] = new JsonObject
                {
                    ["player_id"] = session.PlayerId.ToString(),
                    ["name"] = session.Nickname,
                    ["flags"] = 0, ["squad"] = 0, ["clan_name"] = "", ["clan_tag"] = "",
                },
                ["text"] = text,
                ["private"] = false,
                ["action"] = payload["action"]?.GetValue<bool>() ?? false,
                ["sent_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };
            foreach (var other in writer.Sessions.Values)
            {
                if (other.RoomId != roomId) continue;
                other.Emit("chat", line.DeepClone());
            }
            return Api.Outcome.Ok;
        });

    private static Api.Outcome Options(string token, JsonObject payload, LobbyState state) =>
        state.Write(writer =>
        {
            if (!writer.Sessions.TryGetValue(token, out var session))
                return Api.Outcome.Fail(401, "unauthorized", "unknown bearer");
            if (session.RoomId is null) return Api.Outcome.Fail(409, "not_in_room", "not in a room");
            if (!writer.Rooms.TryGetValue(session.RoomId.Value, out var room))
                return Api.Outcome.Fail(409, "not_in_room", "not in a room");
            if (room.Owner != session.PlayerId)
                return Api.Outcome.Fail(403, "forbidden", "only the host can set options");

            var options = payload["options"] as JsonObject;
            if (options?["map"]?.GetValue<string>() is { } map) room.MapName = map;
            if (options?["mode"]?.GetValue<string>() is { } mode) room.ModeName = mode;
            room.Revision++;
            foreach (var member in room.Members)
                if (member.PlayerId != session.PlayerId) member.Ready = false;

            var notice = new JsonObject
            {
                ["revision"] = room.Revision,
                ["options"] = options?.DeepClone(),
            };
            foreach (var other in writer.Sessions.Values)
            {
                if (other.RoomId != room.Id) continue;
                other.Emit("options", notice.DeepClone());
            }
            return Api.Outcome.Ok;
        });

    private static Api.Outcome Choices(string token, JsonObject payload, LobbyState state) =>
        state.Write(writer =>
        {
            if (!writer.Sessions.TryGetValue(token, out var session))
                return Api.Outcome.Fail(401, "unauthorized", "unknown bearer");
            if (session.RoomId is null || !writer.Rooms.TryGetValue(session.RoomId.Value, out var room))
                return Api.Outcome.Fail(409, "not_in_room", "not in a room");
            var member = room.Members.FirstOrDefault(m => m.PlayerId == session.PlayerId);
            if (member is not null)
                member.Observer = payload["observer"]?.GetValue<bool>() ?? false;
            var notice = new JsonObject
            {
                ["from"] = session.Nickname,
                ["row"] = payload["row"]?.DeepClone(),
                ["slot"] = payload["slot"]?.DeepClone(),
                ["observer"] = payload["observer"]?.GetValue<bool>() ?? false,
            };
            foreach (var other in writer.Sessions.Values)
            {
                if (other.RoomId != room.Id || other.Token == token) continue;
                other.Emit("choices", notice.DeepClone());
            }
            return Api.Outcome.Ok;
        });

    private static Api.Outcome Ready(string token, JsonObject payload, LobbyState state) =>
        state.Write(writer =>
        {
            if (!writer.Sessions.TryGetValue(token, out var session))
                return Api.Outcome.Fail(401, "unauthorized", "unknown bearer");
            if (session.RoomId is null || !writer.Rooms.TryGetValue(session.RoomId.Value, out var room))
                return Api.Outcome.Fail(409, "not_in_room", "not in a room");
            var ready = payload["ready"]?.GetValue<bool>() ?? false;
            var member = room.Members.FirstOrDefault(m => m.PlayerId == session.PlayerId);
            if (member is not null) member.Ready = ready;
            var notice = new JsonObject
            {
                ["from"] = session.Nickname,
                ["ready"] = ready,
                ["revision"] = room.Revision,
            };
            foreach (var other in writer.Sessions.Values)
            {
                if (other.RoomId != room.Id) continue;
                other.Emit("ready", notice.DeepClone());
            }
            return Api.Outcome.Ok;
        });

    private static Api.Outcome Start(string token, JsonObject payload, LobbyState state, TicketService tickets) =>
        state.Write(writer =>
        {
            if (!writer.Sessions.TryGetValue(token, out var session))
                return Api.Outcome.Fail(401, "unauthorized", "unknown bearer");
            if (session.RoomId is null || !writer.Rooms.TryGetValue(session.RoomId.Value, out var room))
                return Api.Outcome.Fail(409, "not_in_room", "not in a room");
            if (room.Owner != session.PlayerId)
                return Api.Outcome.Fail(403, "forbidden", "only the host can start");
            if (room.Members.Count < 2)
                return Api.Outcome.Fail(409, "not_ready", "a start needs at least two playing participants");
            if (room.Members.Any(m => !m.Ready))
                return Api.Outcome.Fail(409, "not_ready", "not everyone is ready");

            room.MatchId = Guid.NewGuid();
            var match = room.MatchId.Value;
            var room16 = match.ToByteArray();
            var certExpiry = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 6 * 3600;
            var mask = room.Members.Count >= 32 ? uint.MaxValue : (1u << room.Members.Count) - 1;
            writer.CountGame();

            foreach (var (member, index) in room.Members.Select((m, i) => (m, i)))
            {
                var peer = writer.Sessions.Values.FirstOrDefault(s => s.PlayerId == member.PlayerId);
                if (peer is null) continue;
                var grant = tickets.Grant(room16, (byte)index, member.PlayerId.ToByteArray(), 1, certExpiry, mask);
                var users = new JsonArray();
                foreach (var (other, seat) in room.Members.Select((m, i) => (m, i)))
                {
                    users.Add(new JsonObject
                    {
                        ["player_id"] = other.PlayerId.ToString(),
                        ["name"] = other.Name,
                        ["flags"] = 0,
                        ["source_index"] = seat,
                    });
                }
                peer.Emit("game_started", new JsonObject
                {
                    ["match_id"] = match.ToString(),
                    ["revision"] = room.Revision,
                    ["seed"] = room.Seed,
                    ["users"] = users,
                    ["relay"] = grant,
                });
                peer.Emit("start_confirmed", new JsonObject { ["match_id"] = match.ToString() });
            }
            return Api.Outcome.Ok;
        });

    private static Api.Outcome RelayReady(string token, LobbyState state, TicketService tickets)
    {
        var info = state.Read<(Room Room, Session Session)?>(view =>
        {
            if (!view.Sessions.TryGetValue(token, out var session) || session.RoomId is null) return null;
            if (!view.Rooms.TryGetValue(session.RoomId.Value, out var room) || room.MatchId is null) return null;
            return (room, session);
        });
        if (info is null) return Api.Outcome.Fail(409, "no_match", "no match running");

        return state.Write(writer =>
        {
            if (!writer.Rooms.TryGetValue(info.Value.Room.Id, out var room) || room.MatchId is null)
                return Api.Outcome.Fail(409, "no_match", "no match running");
            if (!room.RelayReady.Contains(info.Value.Session.PlayerId))
                room.RelayReady.Add(info.Value.Session.PlayerId);
            if (room.RelayReady.Count < room.Members.Count) return Api.Outcome.Ok;

            var match = room.MatchId.Value;
            var room16 = match.ToByteArray();
            var certExpiry = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 6 * 3600;
            var mask = room.Members.Count >= 32 ? uint.MaxValue : (1u << room.Members.Count) - 1;
            foreach (var (member, index) in room.Members.Select((m, i) => (m, i)))
            {
                var peer = writer.Sessions.Values.FirstOrDefault(s => s.PlayerId == member.PlayerId);
                if (peer is null) continue;
                peer.Emit("timing_confirmed", new JsonObject
                {
                    ["match_id"] = match.ToString(),
                    ["pings"] = new JsonArray(),
                    ["relay"] = tickets.Grant(room16, (byte)index, member.PlayerId.ToByteArray(), 1, certExpiry, mask),
                });
            }
            return Api.Outcome.Ok;
        });
    }

    private static Api.Outcome RenewRelay(string token, LobbyState state, TicketService tickets) =>
        state.Write(writer =>
        {
            if (!writer.Sessions.TryGetValue(token, out var session))
                return Api.Outcome.Fail(401, "unauthorized", "unknown bearer");
            if (session.RoomId is null || !writer.Rooms.TryGetValue(session.RoomId.Value, out var room))
                return Api.Outcome.Fail(409, "not_in_room", "not in a room");
            if (room.MatchId is null) return Api.Outcome.Fail(409, "no_match", "no match running");

            var index = room.Members.FindIndex(m => m.PlayerId == session.PlayerId);
            if (index < 0) return Api.Outcome.Fail(409, "not_in_room", "not in a room");
            var certExpiry = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 6 * 3600;
            var mask = room.Members.Count >= 32 ? uint.MaxValue : (1u << room.Members.Count) - 1;
            session.Emit("relay_renewed", new JsonObject
            {
                ["match_id"] = room.MatchId.Value.ToString(),
                ["relay"] = tickets.Grant(room.MatchId.Value.ToByteArray(), (byte)index,
                    session.PlayerId.ToByteArray(), 1, certExpiry, mask),
            });
            return Api.Outcome.Ok;
        });

    private static async Task<Api.Outcome> Finish(string token, JsonObject payload, LobbyState state,
        AccountService accounts, CancellationToken cancellation)
    {
        // Take what the database needs, then record outside the lobby lock.
        var snapshot = state.Write<RecordedFinish?>(writer =>
        {
            if (!writer.Sessions.TryGetValue(token, out var session) || session.RoomId is null) return null;
            if (!writer.Rooms.TryGetValue(session.RoomId.Value, out var room)) return null;

            var accountIds = writer.Sessions.Values
                .Where(s => s.RoomId == room.Id && s.AccountId is not null)
                .Select(s => s.AccountId!)
                .ToList();
            return new RecordedFinish(
                accountIds,
                room.MatchId?.ToString() ?? "",
                room.MapName,
                room.ModeName,
                room.Members.Count,
                payload["result"]?.GetValue<string>() ?? "draw");
        });
        if (snapshot is null) return Api.Outcome.Fail(409, "not_in_room", "not in a room");

        var recorded = snapshot;
        var result = recorded.Result is "won" or "lost" or "draw" ? recorded.Result : "draw";
        await accounts.RecordMatchAsync(recorded.AccountIds, result,
            recorded.Map, recorded.Mode, recorded.Players, 0,
            recorded.MatchId, cancellation);

        state.Write(writer =>
        {
            if (!writer.Sessions.TryGetValue(token, out var session) || session.RoomId is null) return false;
            if (!writer.Rooms.TryGetValue(session.RoomId.Value, out var room)) return false;
            room.MatchId = null;
            room.RelayReady.Clear();
            foreach (var member in room.Members) member.Ready = false;

            var members = new JsonArray();
            foreach (var member in room.Members) members.Add(MemberJson(member, room.Owner));
            foreach (var other in writer.Sessions.Values)
            {
                if (other.RoomId != room.Id) continue;
                other.Emit("room_reopened", new JsonObject
                {
                    ["channel"] = ChannelJson(room),
                    ["members"] = members.DeepClone(),
                });
            }
            return true;
        });
        return Api.Outcome.Ok;
    }

    private static Api.Outcome Kick(string token, JsonObject payload, LobbyState state) =>
        state.Write(writer =>
        {
            if (!writer.Sessions.TryGetValue(token, out var session))
                return Api.Outcome.Fail(401, "unauthorized", "unknown bearer");
            if (session.RoomId is null || !writer.Rooms.TryGetValue(session.RoomId.Value, out var room))
                return Api.Outcome.Fail(409, "not_in_room", "not in a room");
            if (room.Owner != session.PlayerId)
                return Api.Outcome.Fail(403, "forbidden", "only the host can kick");

            var target = payload["name"]?.GetValue<string>() ?? "";
            var victim = writer.Sessions.Values.FirstOrDefault(s =>
                s.RoomId == room.Id && s.Nickname.Equals(target, StringComparison.OrdinalIgnoreCase));
            if (victim is null) return Api.Outcome.Ok;

            foreach (var other in writer.Sessions.Values)
            {
                if (other.RoomId != room.Id) continue;
                other.Emit("kicked", new JsonObject
                {
                    ["channel"] = new JsonObject { ["name"] = room.Name },
                    ["user"] = new JsonObject
                    {
                        ["player_id"] = victim.PlayerId.ToString(),
                        ["name"] = victim.Nickname,
                        ["flags"] = 0, ["squad"] = 0, ["clan_name"] = "", ["clan_tag"] = "",
                    },
                    ["by"] = new JsonObject
                    {
                        ["player_id"] = session.PlayerId.ToString(),
                        ["name"] = session.Nickname,
                        ["flags"] = 0, ["squad"] = 0, ["clan_name"] = "", ["clan_tag"] = "",
                    },
                });
            }
            Detach(writer, victim.Token);
            return Api.Outcome.Ok;
        });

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
}

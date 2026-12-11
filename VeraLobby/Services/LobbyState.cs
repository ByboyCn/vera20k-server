//! The lobby's live state: who is signed in, what rooms they are in, and the
//! events each session has yet to read. Accounts are durable; this is not.

using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace VeraLobby.Services;

public sealed class Member
{
    public required Guid PlayerId { get; init; }
    public required string Name { get; init; }
    public bool Ready { get; set; }
    public bool Observer { get; set; }
}

public sealed class Room
{
    public required Guid Id { get; init; }
    public required string Name { get; set; }
    public required Guid Owner { get; set; }
    public string? Password { get; set; }
    public int MaxUsers { get; set; } = 8;
    public List<Member> Members { get; } = new();
    public long Revision { get; set; }
    public uint Seed { get; set; }
    public string MapName { get; set; } = "";
    public string ModeName { get; set; } = "";
    public Guid? MatchId { get; set; }
    public long CreatedAt { get; init; }
    public List<Guid> RelayReady { get; } = new();
}

public sealed class Session
{
    public required Guid PlayerId { get; init; }
    public required string Nickname { get; init; }
    public required string Token { get; init; }
    public long ExpiresAt { get; set; }
    public Guid? RoomId { get; set; }
    public string? AccountId { get; init; }
    public List<(long Sequence, string Kind, JsonNode Payload)> Events { get; } = new();

    public void Emit(string kind, JsonNode payload)
    {
        lock (Events)
        {
            Events.Add((Events.Count + 1, kind, payload));
            // The page polls; a long-lived session does not need every event.
            if (Events.Count > 4096) Events.RemoveRange(0, Events.Count - 4096);
        }
    }
}

/// <summary>The lobby's mutable state, guarded by one lock.</summary>
public sealed class LobbyState
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Session> _byToken = new();
    private readonly Dictionary<Guid, Room> _rooms = new();

    public long GamesTotal { get; private set; }
    public long Games24h { get; private set; }

    public T Read<T>(Func<StateView, T> read)
    {
        lock (_gate) return read(new StateView(_byToken, _rooms));
    }

    public T Write<T>(Func<StateWriter, T> write)
    {
        lock (_gate)
            return write(new StateWriter(_byToken, _rooms,
                total => GamesTotal = total, recent => Games24h = recent, () => (GamesTotal, Games24h)));
    }
}

public readonly struct StateView(
    Dictionary<string, Session> sessions,
    Dictionary<Guid, Room> rooms)
{
    public IReadOnlyDictionary<string, Session> Sessions => sessions;
    public IReadOnlyDictionary<Guid, Room> Rooms => rooms;
}

public readonly struct StateWriter(
    Dictionary<string, Session> sessions,
    Dictionary<Guid, Room> rooms,
    Action<long> setTotal,
    Action<long> setRecent,
    Func<(long Total, long Recent)> games)
{
    public Dictionary<string, Session> Sessions => sessions;
    public Dictionary<Guid, Room> Rooms => rooms;
    public void CountGame() { var current = games(); setTotal(current.Total + 1); setRecent(current.Recent + 1); }
    public (long Total, long Recent) Games => games();
}

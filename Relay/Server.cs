//! The UDP gameplay relay: one socket, one dictionary of hops, and the
//! handshake and forwarding rules services/relay/README.md states.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Relay.Protocol;

namespace Relay;

/// <summary>One admitted client, at one address, under one session.</summary>
public sealed class Hop
{
    public required byte[] TicketBytes { get; init; }
    public required Ticket Ticket { get; init; }
    public required byte[] PacketKey { get; init; }
    public IPEndPoint EndPoint { get; set; } = default!;
    /// <summary>The random non-zero session the relay names this hop by.</summary>
    public uint Session { get; set; }
    public uint OutSequence { get; set; }
    public uint InSequence { get; set; }
    public long AdmittedAt { get; init; }
    public bool Ready { get; set; }
}

/// <summary>The aggregate counters the relay prints once a minute.</summary>
public sealed class Counters
{
    public long Received, Forwarded, SendErrors, Malformed, Authentication,
        Expired, Replay, Unregistered, Full, RateLimited;

    public override string ToString() =>
        $"received={Received} forwarded={Forwarded} send_errors={SendErrors} " +
        $"malformed={Malformed} authentication={Authentication} expired={Expired} " +
        $"replay={Replay} unregistered={Unregistered} full={Full} rate_limited={RateLimited}";
}

/// <summary>The relay process: bind, loop, forward.</summary>
public sealed class RelayServer
{
    private readonly TicketKey _key;
    private readonly IPEndPoint _bind;
    private readonly int _maxClients;
    private readonly Socket _socket;
    // Sessions are keyed by the ids the relay hands out; tickets by room+source.
    private readonly ConcurrentDictionary<uint, Hop> _bySession = new();
    private readonly ConcurrentDictionary<string, Hop> _bySeat = new();
    private readonly Counters _counters = new();
    private readonly RandomNumberGenerator _random = RandomNumberGenerator.Create();

    public RelayServer(TicketKey key, IPEndPoint bind, int maxClients)
    {
        _key = key;
        _bind = bind;
        _maxClients = maxClients;
        _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _socket.Bind(bind);
    }

    public async Task RunAsync(CancellationToken stopping)
    {
        Console.WriteLine($"VERA20k relay listening on {_bind}");
        _ = Task.Run(() => ReportAsync(stopping), stopping);
        var buffer = new byte[2048];
        while (!stopping.IsCancellationRequested)
        {
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            SocketReceiveFromResult result;
            try
            {
                result = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, from, stopping);
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { continue; }
            var datagram = buffer.AsSpan(0, result.ReceivedBytes).ToArray();
            var source = (IPEndPoint)result.RemoteEndPoint;
            try { Handle(datagram, source); }
            catch (Exception error) { Console.Error.WriteLine($"relay: {error.Message}"); }
        }
    }

    private void Handle(byte[] datagram, IPEndPoint source)
    {
        Interlocked.Increment(ref _counters.Received);
        if (datagram.Length < Limits.EnvelopeLength)
        {
            Interlocked.Increment(ref _counters.Malformed);
            return;
        }

        var header = datagram.AsSpan(0, 5);
        var version = (header[0] >> 5) & 0x07;
        var kind = (byte)(header[0] & 0x1F);
        if (version != 3)
        {
            Interlocked.Increment(ref _counters.Malformed);
            return;
        }
        var session = BitConverter.ToUInt32(datagram.AsSpan(1, 4));
        var sequence = BitConverter.ToUInt32(datagram.AsSpan(5, 4));
        var payload = datagram.AsSpan(9, datagram.Length - Limits.EnvelopeLength);
        var tag = datagram.AsSpan(datagram.Length - 4);

        if (kind is Kinds.Hello or Kinds.Confirm)
        {
            Admit(payload, source, kind == Kinds.Confirm);
            return;
        }
        if (session == 0 || !_bySession.TryGetValue(session, out var hop))
        {
            Interlocked.Increment(ref _counters.Unregistered);
            return;
        }
        if (!Authenticate(hop, datagram, tag))
        {
            Interlocked.Increment(ref _counters.Authentication);
            return;
        }
        if (sequence <= hop.InSequence)
        {
            Interlocked.Increment(ref _counters.Replay);
            return;
        }
        hop.InSequence = sequence;
        hop.EndPoint = source;

        if (kind != Kinds.Data || payload.Length < 1)
            return;
        // DATA carries a target seat (or the broadcast value) then the message.
        var target = payload[0];
        var message = payload.Slice(1);
        if (target == Kinds.Broadcast)
        {
            foreach (var peer in _bySeat.Values)
            {
                if (peer.Ticket.Room.AsSpan().SequenceEqual(hop.Ticket.Room))
                    Send(peer, hop.Ticket.Source, message);
            }
        }
        else if (target < Limits.MaxPeers)
        {
            var seat = $"{Convert.ToHexString(hop.Ticket.Room)}:{target}";
            if (_bySeat.TryGetValue(seat, out var peer))
                Send(peer, hop.Ticket.Source, message);
        }
    }

    /// <summary>HELLO and CONFIRM: verify a ticket, then name the hop a session.</summary>
    private void Admit(ReadOnlySpan<byte> ticket, IPEndPoint source, bool confirm)
    {
        if (ticket.Length != Limits.TicketLength)
        {
            Interlocked.Increment(ref _counters.Malformed);
            return;
        }
        var signature = ticket.Slice(Limits.TicketBodyLength);
        if (!TicketCrypto.Verify(_key, signature, ticket))
        {
            Interlocked.Increment(ref _counters.Authentication);
            return;
        }
        if (!Ticket.TryParse(ticket, out var parsed))
        {
            Interlocked.Increment(ref _counters.Malformed);
            return;
        }
        var now = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!parsed.IsLive(now))
        {
            Interlocked.Increment(ref _counters.Expired);
            return;
        }
        if (_bySession.Count >= _maxClients)
        {
            Interlocked.Increment(ref _counters.Full);
            return;
        }

        var seat = $"{Convert.ToHexString(parsed.Room)}:{parsed.Source}";
        if (_bySeat.TryGetValue(seat, out var existing))
        {
            // A renewal keeps the seat and takes a new session.
            if (!parsed.SameIdentity(existing.Ticket) || parsed.Nonce.AsSpan().SequenceEqual(existing.Ticket.Nonce))
            {
                Interlocked.Increment(ref _counters.Malformed);
                return;
            }
            _bySession.TryRemove(existing.Session, out _);
        }

        var hop = new Hop
        {
            TicketBytes = ticket.ToArray(),
            Ticket = parsed,
            PacketKey = TicketCrypto.DerivePacketKey(_key, ticket),
            EndPoint = source,
            Session = NextSession(),
            AdmittedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        _bySession[hop.Session] = hop;
        _bySeat[seat] = hop;

        if (confirm)
        {
            hop.Ready = true;
            // READY carries the assigned session in the envelope at sequence 1.
            SendEnvelope(hop, Kinds.Ready, ReadOnlySpan<byte>.Empty, sequence: 1);
        }
    }

    private uint NextSession()
    {
        Span<byte> bytes = stackalloc byte[4];
        for (var attempt = 0; attempt < 32; attempt++)
        {
            _random.GetBytes(bytes);
            var candidate = BitConverter.ToUInt32(bytes);
            if (candidate != 0 && !_bySession.ContainsKey(candidate))
                return candidate;
        }
        throw new InvalidOperationException("no free session id");
    }

    private bool Authenticate(Hop hop, ReadOnlySpan<byte> datagram, ReadOnlySpan<byte> tag)
    {
        using var hmac = new HMACSHA256(hop.PacketKey);
        var signed = datagram.Slice(0, datagram.Length - 4);
        var buffer = new byte["VERA20k relay client v3\0"u8.Length + signed.Length];
        "VERA20k relay client v3\0"u8.CopyTo(buffer);
        signed.CopyTo(buffer.AsSpan("VERA20k relay client v3\0"u8.Length));
        var expected = hmac.ComputeHash(buffer);
        return CryptographicOperations.FixedTimeEquals(
            expected.AsSpan(0, 4), tag);
    }

    /// <summary>Forward one message to `hop` as DATA from `from`.</summary>
    private void Send(Hop hop, byte from, ReadOnlySpan<byte> message)
    {
        if (message.Length + 1 > Limits.MaxPayload)
            return;
        var payload = new byte[message.Length + 1];
        payload[0] = from;
        message.CopyTo(payload.AsSpan(1));
        SendEnvelope(hop, Kinds.Data, payload, hop.OutSequence + 1);
    }

    private void SendEnvelope(Hop hop, byte kind, ReadOnlySpan<byte> payload, uint sequence)
    {
        var datagram = new byte[Limits.EnvelopeLength + payload.Length];
        datagram[0] = (byte)((3 << 5) | kind);
        BitConverter.TryWriteBytes(datagram.AsSpan(1, 4), hop.Session);
        BitConverter.TryWriteBytes(datagram.AsSpan(5, 4), sequence);
        payload.CopyTo(datagram.AsSpan(9));
        using var hmac = new HMACSHA256(hop.PacketKey);
        var buffer = new byte["VERA20k relay server v3\0"u8.Length + datagram.Length - 4];
        "VERA20k relay server v3\0"u8.CopyTo(buffer);
        datagram.AsSpan(0, datagram.Length - 4).CopyTo(buffer.AsSpan("VERA20k relay server v3\0"u8.Length));
        var tag = hmac.ComputeHash(buffer);
        tag.AsSpan(0, 4).CopyTo(datagram.AsSpan(datagram.Length - 4));
        try
        {
            _socket.SendTo(datagram, hop.EndPoint);
            hop.OutSequence = sequence;
            Interlocked.Increment(ref _counters.Forwarded);
        }
        catch (SocketException)
        {
            Interlocked.Increment(ref _counters.SendErrors);
        }
    }

    private async Task ReportAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(60), stopping); }
            catch (OperationCanceledException) { break; }
            Console.WriteLine($"VERA20k relay interval_s=60 sessions={_bySession.Count} {_counters}");
        }
    }

    /// <summary>The envelope's kind byte.</summary>
    public static class Kinds
    {
        public const byte Hello = 1;
        public const byte Challenge = 2;
        public const byte Confirm = 3;
        public const byte Ready = 4;
        public const byte Data = 5;
        public const byte Leave = 6;
        public const byte Broadcast = 0xFF;
    }
}

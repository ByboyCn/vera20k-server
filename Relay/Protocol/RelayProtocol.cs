//! The relay's wire format, byte for byte the one services/relay-protocol
//! defines: a 98-byte v2 hop ticket, its derived packet key, the VO2C ordering
//! certificate, and the 13-byte envelope around every datagram.

using System.Security.Cryptography;
using System.Text;

namespace Relay.Protocol;

/// <summary>The relay's shared secret with the lobby (32 bytes).</summary>
public sealed class TicketKey
{
    private readonly byte[] _bytes;

    public TicketKey(byte[] bytes)
    {
        if (bytes.Length != 32)
            throw new ArgumentException("the ticket key must be 32 bytes", nameof(bytes));
        _bytes = bytes;
    }

    /// <summary>Read the key from a file of 64 hex digits, the relay's own format.</summary>
    public static TicketKey FromHexFile(string path)
    {
        var text = File.ReadAllText(path).Trim();
        if (text.Length != 64)
            throw new InvalidOperationException($"{path}: expected 64 hex digits, found {text.Length}");
        return new TicketKey(Convert.FromHexString(text));
    }

    internal byte[] Mac(ReadOnlySpan<byte> domain, ReadOnlySpan<byte> message)
    {
        using var hmac = new HMACSHA256(_bytes);
        var buffer = new byte[domain.Length + message.Length];
        domain.CopyTo(buffer);
        message.CopyTo(buffer.AsSpan(domain.Length));
        return hmac.ComputeHash(buffer);
    }
}

/// <summary>The domains the protocol signs under. A wrong domain is a wrong MAC.</summary>
public static class Domains
{
    public static ReadOnlySpan<byte> Ticket => "VERA20k relay ticket v2\0"u8;
    public static ReadOnlySpan<byte> PacketKey => "VERA20k relay packet key v2\0"u8;
    public static ReadOnlySpan<byte> CertificateV2 => "VERA20k relay ordering certificate v2\0"u8;
}

/// <summary>The limits the shared codec enforces.</summary>
public static class Limits
{
    /// <summary>A v2 player ticket, signature included.</summary>
    public const int TicketLength = 98;
    /// <summary>The signed part of a ticket: version through generation.</summary>
    public const int TicketBodyLength = 66;
    public const byte TicketVersion = 2;
    /// <summary>Watch tickets carry a different first byte and the same length.</summary>
    public const byte WatchTicketVersion = 3;
    /// <summary>Seats a match may address, `source` 0..29.</summary>
    public const int MaxPeers = 30;
    /// <summary>The longest lifetime a ticket may claim from the lobby.</summary>
    public const long MaxTicketLifetimeSeconds = 300;
    /// <summary>The 13-byte envelope around one datagram.</summary>
    public const int EnvelopeLength = 13;
    public const int MaxPayload = 720;
    /// <summary>A VO2C ordering certificate, signature included.</summary>
    public const int OrderingCertificateV2Length = 67;
}

/// <summary>One parsed v2 player ticket.</summary>
public readonly record struct Ticket(
    byte[] Room,
    byte Source,
    ulong Expires,
    byte[] Nonce,
    byte[] Player,
    ulong Generation)
{
    /// <summary>Parse a signed ticket, refusing anything the relay would refuse.</summary>
    public static bool TryParse(ReadOnlySpan<byte> bytes, out Ticket ticket)
    {
        ticket = default;
        if (bytes.Length != Limits.TicketLength || bytes[0] != Limits.TicketVersion)
            return false;
        if (bytes[17] >= Limits.MaxPeers)
            return false;
        var room = bytes.Slice(1, 16).ToArray();
        var nonce = bytes.Slice(26, 16).ToArray();
        var player = bytes.Slice(42, 16).ToArray();
        var expires = BitConverter.ToUInt64(bytes.Slice(18, 8));
        var generation = BitConverter.ToUInt64(bytes.Slice(58, 8));
        if (generation == 0 || player.All(b => b == 0))
            return false;
        ticket = new Ticket(room, bytes[17], expires, nonce, player, generation);
        return true;
    }

    /// <summary>Whether `now` still lies inside the ticket's lifetime.</summary>
    public bool IsLive(ulong now) => Expires > now && Expires <= now + Limits.MaxTicketLifetimeSeconds;

    /// <summary>The same player in the same seat; a renewal keeps all of it.</summary>
    public bool SameIdentity(Ticket other) =>
        Room.AsSpan().SequenceEqual(other.Room)
        && Source == other.Source
        && Player.AsSpan().SequenceEqual(other.Player)
        && Generation == other.Generation;
}

/// <summary>The signature and key operations the lobby and the relay share.</summary>
public static class TicketCrypto
{
    /// <summary>Sign a 98-byte v2 ticket: HMAC over the first 66 bytes.</summary>
    public static byte[] Sign(TicketKey key, Ticket ticket)
    {
        if (ticket.Source >= Limits.MaxPeers || ticket.Generation == 0)
            throw new ArgumentException("invalid ticket identity");
        if (ticket.Room.Length != 16 || ticket.Nonce.Length != 16 || ticket.Player.Length != 16)
            throw new ArgumentException("ticket fields must be 16 bytes");
        if (ticket.Player.All(b => b == 0))
            throw new ArgumentException("a ticket needs a player");

        var bytes = new byte[Limits.TicketLength];
        bytes[0] = Limits.TicketVersion;
        ticket.Room.CopyTo(bytes, 1);
        bytes[17] = ticket.Source;
        BitConverter.TryWriteBytes(bytes.AsSpan(18, 8), ticket.Expires);
        ticket.Nonce.CopyTo(bytes, 26);
        ticket.Player.CopyTo(bytes, 42);
        BitConverter.TryWriteBytes(bytes.AsSpan(58, 8), ticket.Generation);

        var signature = key.Mac(Domains.Ticket, bytes.AsSpan(0, Limits.TicketBodyLength));
        signature.CopyTo(bytes, Limits.TicketBodyLength);
        return bytes;
    }

    /// <summary>Verify a ticket's signature in constant time.</summary>
    public static bool Verify(TicketKey key, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> ticket)
    {
        if (ticket.Length != Limits.TicketLength)
            return false;
        var expected = key.Mac(Domains.Ticket, ticket.Slice(0, Limits.TicketBodyLength));
        return CryptographicOperations.FixedTimeEquals(expected, signature);
    }

    /// <summary>The per-hop packet key: HMAC over the whole signed ticket.</summary>
    public static byte[] DerivePacketKey(TicketKey key, ReadOnlySpan<byte> ticket) =>
        key.Mac(Domains.PacketKey, ticket);

    /// <summary>Sign a VO2C ordering certificate (67 bytes).</summary>
    public static byte[] SignOrderingCertificate(
        TicketKey key, byte[] room, uint sourcesMask, ushort tickHz, ulong expires, byte flags)
    {
        if (room.Length != 16) throw new ArgumentException("a room id is 16 bytes");
        if (sourcesMask == 0 || (sourcesMask >> Limits.MaxPeers) != 0)
            throw new ArgumentException("the source mask names no seat outside the match");
        var bytes = new byte[Limits.OrderingCertificateV2Length];
        Encoding.ASCII.GetBytes("VO2C").CopyTo(bytes, 0);
        room.CopyTo(bytes, 4);
        BitConverter.TryWriteBytes(bytes.AsSpan(20, 4), sourcesMask);
        BitConverter.TryWriteBytes(bytes.AsSpan(24, 2), tickHz);
        BitConverter.TryWriteBytes(bytes.AsSpan(26, 8), expires);
        bytes[34] = flags;
        var tag = key.Mac(Domains.CertificateV2, bytes.AsSpan(0, 35));
        tag.CopyTo(bytes, 35);
        return bytes;
    }
}

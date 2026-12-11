//! Signs the relay tickets the lobby hands out: the same 98-byte v2 ticket and
//! VO2C certificate the relay verifies.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace VeraLobby.Services;

public sealed class TicketService
{
    private readonly byte[] _key;
    private readonly string _relayAddress;
    private readonly ushort _tickHz;

    private static ReadOnlySpan<byte> TicketDomain => "VERA20k relay ticket v2\0"u8;
    private static ReadOnlySpan<byte> KeyDomain => "VERA20k relay packet key v2\0"u8;
    private static ReadOnlySpan<byte> CertDomain => "VERA20k relay ordering certificate v2\0"u8;

    public TicketService(byte[] key, string relayAddress, ushort tickHz)
    {
        if (key.Length != 32) throw new ArgumentException("the ticket key is 32 bytes");
        _key = key;
        _relayAddress = relayAddress;
        _tickHz = tickHz;
    }

    public static TicketService FromEnvironment()
    {
        var hex = (Environment.GetEnvironmentVariable("VERA_TICKET_KEY_HEX") ?? "").Trim();
        if (hex.Length != 64)
            throw new InvalidOperationException("VERA_TICKET_KEY_HEX must be 64 hex digits");
        var address = Environment.GetEnvironmentVariable("VERA_RELAY_ADDRESS") ?? "127.0.0.1:5000";
        var hz = ushort.TryParse(Environment.GetEnvironmentVariable("VERA_TICK_HZ"), out var parsed)
            ? parsed : (ushort)45;
        return new TicketService(Convert.FromHexString(hex), address, hz);
    }

    /// <summary>One player's grant for a match: ticket, key and certificate.</summary>
    public JsonNode Grant(byte[] room16, byte source, byte[] player16, ulong generation,
        ulong certExpiry, uint mask)
    {
        var expires = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300;
        var ticket = SignTicket(room16, source, expires, player16, generation);
        var packetKey = Mac(KeyDomain, ticket);
        var certificate = SignCertificate(room16, mask, certExpiry);
        return new System.Text.Json.Nodes.JsonObject
        {
            ["address"] = _relayAddress,
            ["ticket"] = Base64Url(ticket),
            ["packet_key"] = Base64Url(packetKey),
            ["payload_key"] = Base64Url(RandomNumberGenerator.GetBytes(32)),
            ["source_index"] = source,
            ["ordering_certificate"] = Base64Url(certificate),
        };
    }

    private byte[] SignTicket(byte[] room, byte source, ulong expires, byte[] player, ulong generation)
    {
        if (source >= 30 || generation == 0) throw new ArgumentException("invalid ticket identity");
        var body = new byte[66];
        body[0] = 2;
        room.CopyTo(body, 1);
        body[17] = source;
        BitConverter.TryWriteBytes(body.AsSpan(18, 8), expires);
        RandomNumberGenerator.Fill(body.AsSpan(26, 16));
        player.CopyTo(body, 42);
        BitConverter.TryWriteBytes(body.AsSpan(58, 8), generation);
        var signature = Mac(TicketDomain, body);
        var ticket = new byte[98];
        body.CopyTo(ticket, 0);
        signature.CopyTo(ticket, 66);
        return ticket;
    }

    private byte[] SignCertificate(byte[] room, uint mask, ulong expires)
    {
        var bytes = new byte[67];
        Encoding.ASCII.GetBytes("VO2C").CopyTo(bytes, 0);
        room.CopyTo(bytes, 4);
        BitConverter.TryWriteBytes(bytes.AsSpan(20, 4), mask);
        BitConverter.TryWriteBytes(bytes.AsSpan(24, 2), _tickHz);
        BitConverter.TryWriteBytes(bytes.AsSpan(26, 8), expires);
        bytes[34] = 0;
        var tag = Mac(CertDomain, bytes.AsSpan(0, 35).ToArray());
        tag.CopyTo(bytes, 35);
        return bytes;
    }

    private byte[] Mac(ReadOnlySpan<byte> domain, byte[] message)
    {
        using var hmac = new HMACSHA256(_key);
        var buffer = new byte[domain.Length + message.Length];
        domain.CopyTo(buffer);
        message.CopyTo(buffer, domain.Length);
        return hmac.ComputeHash(buffer);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

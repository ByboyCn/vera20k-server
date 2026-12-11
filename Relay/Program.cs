//! The relay's entry point: read its key and bind address from the environment
//! the deployment sets, then serve until a signal ends it.

using System.Net;
using Relay;
using Relay.Protocol;

var bindText = Environment.GetEnvironmentVariable("VERA_RELAY_BIND") ?? "0.0.0.0:5000";
var keyPath = Environment.GetEnvironmentVariable("VERA_RELAY_KEY_FILE")
    ?? "/etc/vera20k/relay-ticket-key";
var maxClients = int.TryParse(Environment.GetEnvironmentVariable("VERA_RELAY_MAX_CLIENTS"), out var parsed)
    ? parsed
    : 200;

var bind = ParseEndPoint(bindText);
if (!File.Exists(keyPath))
{
    Console.Error.WriteLine($"relay: no ticket key at {keyPath}");
    return 1;
}
var key = TicketKey.FromHexFile(keyPath);

using var stopping = new CancellationTokenSource();
Console.CancelKeyPress += (_, eventArgs) => { eventArgs.Cancel = true; stopping.Cancel(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => stopping.Cancel();

var server = new RelayServer(key, bind, maxClients);
await server.RunAsync(stopping.Token);
return 0;

static IPEndPoint ParseEndPoint(string text)
{
    var parts = text.Split(':');
    if (parts.Length != 2 || !int.TryParse(parts[1], out var port))
        throw new InvalidOperationException($"VERA_RELAY_BIND must be address:port, found {text}");
    return new IPEndPoint(IPAddress.Parse(parts[0]), port);
}

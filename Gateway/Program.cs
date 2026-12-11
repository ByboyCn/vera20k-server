//! The browser gateway: a WebSocket that carries the relay's datagrams and
//! proxies the lobby's HTTP so the page talks to one origin.

using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

var lobby = Environment.GetEnvironmentVariable("VERA_LOBBY_URL") ?? "http://127.0.0.1:8790";
var webOrigin = Environment.GetEnvironmentVariable("VERA_WEB_ORIGIN") ?? "http://localhost:8080";
var relayAllow = (Environment.GetEnvironmentVariable("VERA_RELAYS") ?? "")
    .Split(',', StringSplitOptions.RemoveEmptyEntries)
    .Select(entry => entry.Trim())
    .ToHashSet(StringComparer.Ordinal);

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy
    .WithOrigins(webOrigin).AllowAnyHeader().AllowAnyMethod()));
var app = builder.Build();
app.UseCors();
// AcceptWebSocketAsync needs this middleware before any endpoint runs.
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

// The lobby's API, proxied so the page never crosses an origin for /v1.
var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
app.Map("/v1/{**path}", async (HttpContext context, string? path) =>
{
    var target = $"{lobby}/v1/{path}{context.Request.QueryString}";
    using var request = new HttpRequestMessage(
        new HttpMethod(context.Request.Method), target);
    if (context.Request.Headers.Authorization.Count > 0)
        request.Headers.TryAddWithoutValidation("Authorization",
            context.Request.Headers.Authorization.ToString());
    if (context.Request.ContentLength > 0 || context.Request.Method is "POST" or "PUT")
    {
        using var reader = new StreamReader(context.Request.Body);
        request.Content = new StringContent(await reader.ReadToEndAsync(),
            Encoding.UTF8, "application/json");
    }
    try
    {
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        context.Response.StatusCode = (int)response.StatusCode;
        if (response.Content.Headers.ContentType?.ToString() is { } type)
            context.Response.ContentType = type;
        await response.Content.CopyToAsync(context.Response.Body);
    }
    catch (Exception error)
    {
        context.Response.StatusCode = 502;
        await context.Response.WriteAsJsonAsync(new { error = new { code = "upstream", message = error.Message } });
    }
});

// A catch-all segment: the target carries a colon, which a two-segment
// template reads ambiguously.
app.Map("/game/{**rest}", async (HttpContext context, string? rest) =>
{
    var parts = (rest ?? "").Split('/');
    if (parts.Length != 2) { context.Response.StatusCode = 404; return; }
    var (kind, target) = (parts[0], parts[1]);
    if (!context.WebSockets.IsWebSocketRequest)
    {
        context.Response.StatusCode = 400;
        return;
    }
    var origin = context.Request.Headers.Origin.ToString();
    if (!string.IsNullOrEmpty(origin) && origin != webOrigin)
    {
        context.Response.StatusCode = 403;
        return;
    }
    // Only relays the deployment names may be dialled.
    if (kind != "primary" || !relayAllow.Contains(target))
    {
        context.Response.StatusCode = 403;
        return;
    }

    var address = target.Split(':');
    if (address.Length != 2 || !int.TryParse(address[1], out var port))
    {
        context.Response.StatusCode = 400;
        return;
    }

    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    using var udp = new System.Net.Sockets.UdpClient(0);
    udp.Connect(IPAddress.Parse(address[0]), port);
    using var stopping = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);

    var upstream = Task.Run(async () =>
    {
        var buffer = new byte[2048];
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var received = await udp.ReceiveAsync(stopping.Token);
                await socket.SendAsync(received.Buffer, WebSocketMessageType.Binary, true, stopping.Token);
            }
        }
        catch { /* the peer or the page went away */ }
    }, stopping.Token);

    var buffer = new byte[2048];
    try
    {
        while (socket.State == WebSocketState.Open && !stopping.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(buffer, stopping.Token);
            if (result.MessageType == WebSocketMessageType.Close) break;
            if (result.MessageType != WebSocketMessageType.Binary) continue;
            await udp.SendAsync(buffer.AsMemory(0, result.Count), stopping.Token);
        }
    }
    catch { /* a closed socket is a normal end */ }
    finally
    {
        stopping.Cancel();
        try { await upstream; } catch { }
    }
});

/// <summary>
/// A live feed for the web page: the room list and the events of the signed-in
/// session, pushed instead of polled. The engine inside the wasm package keeps
/// its own HTTP polling; this serves the platform page beside it.
/// </summary>
app.Map("/feed", async (HttpContext context) =>
{
    if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
    var origin = context.Request.Headers.Origin.ToString();
    if (!string.IsNullOrEmpty(origin) && origin != webOrigin) { context.Response.StatusCode = 403; return; }

    using var socket = await context.WebSockets.AcceptWebSocketAsync();
    using var stopping = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);

    // The page hands its lobby token as a subprotocol-free query value; it is
    // forwarded as a bearer only for that session's own events.
    var token = context.Request.Query["token"].ToString();
    var lastRooms = "";
    var cursor = 0L;
    var lastPing = DateTime.UtcNow;

    var send = async (string json) =>
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        await socket.SendAsync(bytes, WebSocketMessageType.Text, true, stopping.Token);
    };

    var loop = Task.Run(async () =>
    {
        while (!stopping.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            try
            {
                // The room list changes far less often than a poll interval.
                string rooms;
                try
                {
                    using var found = await http.GetAsync($"{lobby}/v1/lobby", stopping.Token);
                    rooms = await found.Content.ReadAsStringAsync(stopping.Token);
                }
                catch { rooms = ""; }

                if (rooms.Length > 0 && rooms != lastRooms)
                {
                    lastRooms = rooms;
                    var envelope = JsonSerializer.Serialize(new { kind = "lobby", data = JsonDocument.Parse(rooms).RootElement });
                    await send(envelope);
                }

                // The player's own events, only while a session token is present.
                if (!string.IsNullOrEmpty(token))
                {
                    try
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, $"{lobby}/v1/events?after={cursor}");
                        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
                        using var response = await http.SendAsync(request, stopping.Token);
                        if (response.IsSuccessStatusCode)
                        {
                            var body = await response.Content.ReadAsStringAsync(stopping.Token);
                            var parsed = JsonDocument.Parse(body).RootElement;
                            if (parsed.TryGetProperty("cursor", out var at)) cursor = at.GetInt64();
                            if (parsed.TryGetProperty("events", out var list) && list.GetArrayLength() > 0)
                            {
                                var envelope = JsonSerializer.Serialize(new { kind = "events", data = list });
                                await send(envelope);
                            }
                        }
                    }
                    catch { }
                }

                // A quiet line keeps intermediaries from closing an idle socket.
                if ((DateTime.UtcNow - lastPing).TotalSeconds >= 20)
                {
                    lastPing = DateTime.UtcNow;
                    await send(JsonSerializer.Serialize(new { kind = "ping", at = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }));
                }

                await Task.Delay(1000, stopping.Token);
            }
            catch (OperationCanceledException) { break; }
            catch { if (socket.State != WebSocketState.Open) break; }
        }
    }, stopping.Token);

    // Read until the page closes: a token may arrive after the first frame.
    var buffer = new byte[2048];
    try
    {
        while (socket.State == WebSocketState.Open && !stopping.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(buffer, stopping.Token);
            if (result.MessageType == WebSocketMessageType.Close) break;
            if (result.MessageType != WebSocketMessageType.Text) continue;
            var text = System.Text.Encoding.UTF8.GetString(buffer, 0, result.Count);
            try
            {
                using var message = JsonDocument.Parse(text);
                if (message.RootElement.TryGetProperty("token", out var next))
                    token = next.GetString();
            }
            catch { }
        }
    }
    catch { }
    finally
    {
        stopping.Cancel();
        try { await loop; } catch { }
    }
});

app.MapGet("/health", () => Results.Json(new { gateway = "ok", lobby, relayAllow }));

var bind = Environment.GetEnvironmentVariable("VERA_BIND") ?? "127.0.0.1:8788";
app.Urls.Clear();
app.Urls.Add($"http://{bind}");
Console.WriteLine($"VERA20k gateway listening on {bind}; lobby {lobby}; relays {string.Join(",", relayAllow)}");
app.Run();

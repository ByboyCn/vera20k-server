//! The browser gateway: a WebSocket that carries the relay's datagrams and
//! proxies the lobby's HTTP so the page talks to one origin.

using System.Net;
using System.Net.WebSockets;
using System.Text;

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

app.MapGet("/health", () => Results.Json(new { gateway = "ok", lobby, relayAllow }));

var bind = Environment.GetEnvironmentVariable("VERA_BIND") ?? "127.0.0.1:8788";
app.Urls.Clear();
app.Urls.Add($"http://{bind}");
Console.WriteLine($"VERA20k gateway listening on {bind}; lobby {lobby}; relays {string.Join(",", relayAllow)}");
app.Run();

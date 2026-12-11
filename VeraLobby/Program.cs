//! The lobby's host: one SQLite file for accounts, the live state in memory,
//! and the protocol the game already speaks.

using Microsoft.EntityFrameworkCore;
using VeraLobby.Data;
using VeraLobby.Endpoints;
using VeraLobby.Services;

var builder = WebApplication.CreateBuilder(args);

var dbPath = Environment.GetEnvironmentVariable("VERA_ACCOUNTS_DB")
    ?? "/var/lib/vera-lobby/accounts.db";
Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);

builder.Services.AddDbContextFactory<LobbyDbContext>(options =>
    options.UseSqlite($"Data Source={dbPath}"));
builder.Services.AddSingleton<LobbyState>();
builder.Services.AddSingleton(_ => TicketService.FromEnvironment());
builder.Services.AddScoped<AccountService>();

// The web platform page is a different origin and the page is cross-origin
// isolated, so the lobby must answer both CORS and CORP.
var origin = Environment.GetEnvironmentVariable("VERA_WEB_ORIGIN") ?? "http://localhost:8080";
builder.Services.AddCors(options => options.AddDefaultPolicy(policy => policy
    .WithOrigins(origin)
    .AllowAnyHeader()
    .AllowAnyMethod()
    .WithExposedHeaders("Content-Length")));

var app = builder.Build();

// Create the schema on first start; the app owns this file.
using (var scope = app.Services.CreateScope())
{
    var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<LobbyDbContext>>();
    using var db = factory.CreateDbContext();
    db.Database.EnsureCreated();
}

app.UseCors();
app.MapLobby();

var bind = Environment.GetEnvironmentVariable("VERA_BIND") ?? "127.0.0.1:8790";
app.Urls.Clear();
app.Urls.Add($"http://{bind}");
Console.WriteLine($"VERA20k lobby listening on {bind}, accounts at {dbPath}");
app.Run();

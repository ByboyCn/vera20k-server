//! The lobby protocol v4's request and response shapes.

using System.Text.Json.Serialization;

namespace VeraLobby.Models;

public record SignInRequest(
    [property: JsonPropertyName("nickname")] string Nickname,
    [property: JsonPropertyName("protocol")] int Protocol,
    [property: JsonPropertyName("password")] string? Password);

public record RegisterRequest(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("password")] string Password);

public record CommandRequest(
    [property: JsonPropertyName("request_id")] long RequestId,
    [property: JsonPropertyName("after")] long After,
    [property: JsonPropertyName("operation")] string Operation,
    [property: JsonPropertyName("payload")] System.Text.Json.JsonElement Payload);

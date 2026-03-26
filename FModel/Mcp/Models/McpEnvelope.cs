#nullable enable
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FModel.Mcp.Models;

public sealed class McpRequest
{
    [JsonProperty("id")]
    public string? Id { get; set; }

    [JsonProperty("method")]
    public string? Method { get; set; }

    [JsonProperty("params")]
    public JObject? Params { get; set; }
}

public sealed class McpError
{
    [JsonProperty("code")]
    public required string Code { get; init; }

    [JsonProperty("message")]
    public required string Message { get; init; }
}

public sealed class McpMeta
{
    [JsonProperty("elapsed_ms")]
    public long ElapsedMs { get; set; }

    [JsonProperty("truncated")]
    public bool Truncated { get; set; }

    [JsonProperty("next_cursor")]
    public string? NextCursor { get; set; }

    [JsonProperty("request_id")]
    public string? RequestId { get; set; }
}

public sealed class McpResponse
{
    [JsonProperty("id")]
    public string? Id { get; set; }

    [JsonProperty("ok")]
    public bool Ok { get; set; }

    [JsonProperty("data")]
    public object? Data { get; set; }

    [JsonProperty("error")]
    public McpError? Error { get; set; }

    [JsonProperty("meta")]
    public McpMeta Meta { get; set; } = new();
}

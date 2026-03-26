#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FModel.Framework;
using FModel.Mcp.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace FModel.Mcp;

public sealed class McpHost
{
    private readonly McpRuntime _runtime;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _listenLoop;

    public McpHost(McpRuntime runtime, int port)
    {
        _runtime = runtime;
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    }

    public void Start()
    {
        _listener.Start();
        _listenLoop = Task.Run(ListenLoopAsync);
    }

    public async Task StopAsync()
    {
        _shutdown.Cancel();
        if (_listener.IsListening)
            _listener.Stop();

        if (_listenLoop is not null)
            await _listenLoop.ConfigureAwait(false);

        _listener.Close();
    }

    private async Task ListenLoopAsync()
    {
        while (!_shutdown.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => ProcessAsync(context), _shutdown.Token);
        }
    }

    private async Task ProcessAsync(HttpListenerContext context)
    {
        try
        {
            if (context.Request.HttpMethod != "POST" || context.Request.Url?.AbsolutePath != "/mcp")
            {
                context.Response.StatusCode = (int) HttpStatusCode.NotFound;
                await WriteJsonAsync(context.Response, new McpResponse
                {
                    Ok = false,
                    Error = new McpError { Code = "not_found", Message = "Endpoint not found." }
                }).ConfigureAwait(false);
                return;
            }

            if (!IsAuthorized(context.Request.Headers["Authorization"], _runtime.Token))
            {
                context.Response.StatusCode = (int) HttpStatusCode.Unauthorized;
                await WriteJsonAsync(context.Response, new McpResponse
                {
                    Ok = false,
                    Error = new McpError { Code = "unauthorized", Message = "Missing or invalid bearer token." }
                }).ConfigureAwait(false);
                return;
            }

            string body;
            using (var reader = new StreamReader(context.Request.InputStream, context.Request.ContentEncoding ?? Encoding.UTF8))
            {
                body = await reader.ReadToEndAsync().ConfigureAwait(false);
            }

            JToken payload;
            try
            {
                payload = JToken.Parse(body);
            }
            catch (JsonException)
            {
                context.Response.StatusCode = (int) HttpStatusCode.BadRequest;
                await WriteJsonAsync(context.Response, new McpResponse
                {
                    Ok = false,
                    Error = new McpError { Code = "invalid_params", Message = "Request body must be valid JSON." }
                }).ConfigureAwait(false);
                return;
            }

            if (payload is not JObject requestObject)
            {
                context.Response.StatusCode = (int) HttpStatusCode.BadRequest;
                await WriteJsonAsync(context.Response, new McpResponse
                {
                    Ok = false,
                    Error = new McpError { Code = "invalid_params", Message = "Request body must be a JSON object." }
                }).ConfigureAwait(false);
                return;
            }

            if (IsJsonRpcRequest(requestObject))
            {
                var jsonRpcResponse = await ProcessJsonRpcAsync(requestObject).ConfigureAwait(false);
                if (jsonRpcResponse is null)
                {
                    context.Response.StatusCode = (int) HttpStatusCode.Accepted;
                    context.Response.Close();
                    return;
                }

                context.Response.StatusCode = (int) HttpStatusCode.OK;
                await WriteJsonAsync(context.Response, jsonRpcResponse).ConfigureAwait(false);
                return;
            }

            var legacyRequest = requestObject.ToObject<McpRequest>(JsonSerializer.Create(JsonNetSerializer.SerializerSettings));
            if (legacyRequest is null || string.IsNullOrWhiteSpace(legacyRequest.Method))
            {
                context.Response.StatusCode = (int) HttpStatusCode.BadRequest;
                await WriteJsonAsync(context.Response, new McpResponse
                {
                    Ok = false,
                    Error = new McpError { Code = "invalid_params", Message = "Request must include a method." }
                }).ConfigureAwait(false);
                return;
            }

            var legacyResponse = await _runtime.ExecuteAsync(
                legacyRequest.Id ?? Guid.NewGuid().ToString("N"),
                legacyRequest.Method,
                legacyRequest.Params ?? new JObject(),
                _shutdown.Token).ConfigureAwait(false);

            context.Response.StatusCode = legacyResponse.Ok ? (int) HttpStatusCode.OK : MapStatus(legacyResponse.Error?.Code);
            await WriteJsonAsync(context.Response, legacyResponse).ConfigureAwait(false);
        }
        catch
        {
            if (!context.Response.OutputStream.CanWrite)
                return;

            context.Response.StatusCode = (int) HttpStatusCode.InternalServerError;
            await WriteJsonAsync(context.Response, new McpResponse
            {
                Ok = false,
                Error = new McpError { Code = "internal_error", Message = "Unexpected MCP host failure." }
            }).ConfigureAwait(false);
        }
    }

    private async Task<JObject?> ProcessJsonRpcAsync(JObject payload)
    {
        var method = payload.Value<string>("method");
        var idToken = payload["id"];
        var parameters = payload["params"] as JObject ?? new JObject();
        if (string.IsNullOrWhiteSpace(method))
            return CreateJsonRpcError(idToken, -32600, "Invalid Request: missing method.");

        switch (method)
        {
            case "initialize":
            {
                var protocolVersion = parameters.Value<string>("protocolVersion");
                if (string.IsNullOrWhiteSpace(protocolVersion))
                    protocolVersion = "2025-03-26";

                return CreateJsonRpcResult(idToken, new
                {
                    protocolVersion,
                    capabilities = new { tools = new { } },
                    serverInfo = new
                    {
                        name = "fmodel-mcp",
                        version = Constants.APP_VERSION
                    },
                    instructions = "Use tools/list to discover tools and tools/call to execute them."
                });
            }
            case "initialized":
            case "notifications/initialized":
                return null;
            case "ping":
                return CreateJsonRpcResult(idToken, new { });
            case "tools/list":
                return CreateJsonRpcResult(idToken, new
                {
                    tools = McpTools.ToolDescriptors.Select(descriptor => new
                    {
                        name = descriptor.Name,
                        description = descriptor.Description,
                        inputSchema = descriptor.InputSchema
                    }).ToArray()
                });
            case "tools/call":
            {
                var toolName = parameters.Value<string>("name");
                if (string.IsNullOrWhiteSpace(toolName))
                    return CreateJsonRpcError(idToken, -32602, "Invalid params: missing tool name.");

                var arguments = parameters["arguments"] as JObject ?? new JObject();
                return await ExecuteToolAsync(idToken, toolName, arguments).ConfigureAwait(false);
            }
        }

        if (McpTools.IsKnownTool(method))
            return await ExecuteToolAsync(idToken, method, parameters).ConfigureAwait(false);

        if (method.StartsWith("notifications/", StringComparison.Ordinal))
            return null;

        return CreateJsonRpcError(idToken, -32601, $"Method '{method}' not found.");
    }

    private async Task<JObject> ExecuteToolAsync(JToken? idToken, string toolName, JObject arguments)
    {
        var response = await _runtime.ExecuteAsync(
            BuildRequestId(idToken),
            toolName,
            arguments,
            _shutdown.Token).ConfigureAwait(false);

        if (response.Ok)
        {
            return CreateJsonRpcResult(idToken, new
            {
                content = new[]
                {
                    new
                    {
                        type = "text",
                        text = JsonConvert.SerializeObject(response.Data, Formatting.None, JsonNetSerializer.SerializerSettings)
                    }
                },
                structuredContent = response.Data,
                isError = false
            });
        }

        return CreateJsonRpcResult(idToken, new
        {
            content = new[]
            {
                new
                {
                    type = "text",
                    text = $"[{response.Error?.Code}] {response.Error?.Message}"
                }
            },
            structuredContent = new
            {
                error = response.Error,
                meta = response.Meta
            },
            isError = true
        });
    }

    private static bool IsJsonRpcRequest(JObject payload)
    {
        if (string.Equals(payload.Value<string>("jsonrpc"), "2.0", StringComparison.Ordinal))
            return true;

        var method = payload.Value<string>("method");
        return method is "initialize" or "initialized" or "ping" or "tools/list" or "tools/call" or "notifications/initialized";
    }

    private static JObject CreateJsonRpcResult(JToken? idToken, object result)
    {
        return new JObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idToken?.DeepClone() ?? JValue.CreateNull(),
            ["result"] = JToken.FromObject(result, JsonSerializer.Create(JsonNetSerializer.SerializerSettings))
        };
    }

    private static JObject CreateJsonRpcError(JToken? idToken, int code, string message)
    {
        return new JObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = idToken?.DeepClone() ?? JValue.CreateNull(),
            ["error"] = new JObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
    }

    private static string BuildRequestId(JToken? idToken)
    {
        if (idToken is null || idToken.Type == JTokenType.Null)
            return Guid.NewGuid().ToString("N");

        if (idToken.Type == JTokenType.String)
            return idToken.Value<string>() ?? Guid.NewGuid().ToString("N");

        return idToken.ToString(Formatting.None);
    }

    private static bool IsAuthorized(string? authorizationHeader, string expectedToken)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader))
            return false;

        var parts = authorizationHeader.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !string.Equals(parts[0], "Bearer", StringComparison.OrdinalIgnoreCase))
            return false;

        return string.Equals(parts[1], expectedToken, StringComparison.Ordinal);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse response, object payload)
    {
        response.ContentType = "application/json; charset=utf-8";
        await using var writer = new StreamWriter(response.OutputStream, new UTF8Encoding(false));
        await writer.WriteAsync(JsonConvert.SerializeObject(payload, Formatting.None, JsonNetSerializer.SerializerSettings)).ConfigureAwait(false);
    }

    private static int MapStatus(string? code) => code switch
    {
        "unauthorized" => (int) HttpStatusCode.Unauthorized,
        "invalid_params" => (int) HttpStatusCode.BadRequest,
        "not_found" => (int) HttpStatusCode.NotFound,
        "not_ready" => (int) HttpStatusCode.Conflict,
        "timeout" => 408,
        _ => (int) HttpStatusCode.InternalServerError
    };
}

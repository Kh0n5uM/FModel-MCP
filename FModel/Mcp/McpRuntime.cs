#nullable enable
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using CUE4Parse.FileProvider.Objects;
using FModel.Mcp.Models;
using FModel.Settings;
using FModel.ViewModels;
using Serilog;

namespace FModel.Mcp;

public sealed class McpRuntime
{
    public static McpRuntime Instance { get; } = new();

    private readonly object _stateLock = new();
    private SemaphoreSlim _requestSemaphore = new(2, 2);
    private SemaphoreSlim _packageSemaphore = new(1, 1);
    private McpHost? _host;
    private CUE4ParseViewModel? _cue4Parse;
    private McpState _state = McpState.NotStarted;
    private int _port;

    public McpState State
    {
        get
        {
            lock (_stateLock)
            {
                return _state;
            }
        }
    }

    public int Port
    {
        get
        {
            lock (_stateLock)
            {
                return _port;
            }
        }
    }

    public string Token => UserSettings.Default.McpToken;
    public CUE4ParseViewModel? CUE4Parse => _cue4Parse;
    public bool IsReady => State == McpState.Ready && _cue4Parse is not null;

    private McpRuntime()
    {
    }

    public void Start()
    {
        if (!UserSettings.Default.EnableMcp || _host is not null)
            return;

        UserSettings.Default.McpMaxConcurrentRequests = Math.Clamp(UserSettings.Default.McpMaxConcurrentRequests, 1, 4);
        if (string.IsNullOrWhiteSpace(UserSettings.Default.McpToken))
            UserSettings.Default.McpToken = Guid.NewGuid().ToString("N");

        _requestSemaphore.Dispose();
        _requestSemaphore = new SemaphoreSlim(UserSettings.Default.McpMaxConcurrentRequests, UserSettings.Default.McpMaxConcurrentRequests);

        var configuredPort = UserSettings.Default.McpPort is > 0 and <= 65535 ? UserSettings.Default.McpPort : 38493;
        var actualPort = configuredPort;
        try
        {
            _host = new McpHost(this, configuredPort);
            _host.Start();
        }
        catch (HttpListenerException)
        {
            actualPort = GetRandomLoopbackPort();
            _host = new McpHost(this, actualPort);
            _host.Start();
        }

        UserSettings.Default.McpPort = actualPort;
        SetState(McpState.Listening, actualPort);
        Log.Information("MCP listening on http://127.0.0.1:{Port}/mcp", actualPort);
        Log.Information("MCP token: {Token}", UserSettings.Default.McpToken);
    }

    public async Task StopAsync()
    {
        SetState(McpState.ShuttingDown, Port);
        if (_host is not null)
        {
            await _host.StopAsync().ConfigureAwait(false);
            _host = null;
        }

        _cue4Parse = null;
        SetState(McpState.NotStarted, 0);
    }

    public void MarkProviderInitializing()
    {
        if (!UserSettings.Default.EnableMcp)
            return;

        if (_host is null)
            Start();

        SetState(McpState.ProviderInitializing, Port);
    }

    public void Attach(CUE4ParseViewModel cue4Parse)
    {
        _cue4Parse = cue4Parse;
        SetState(McpState.Ready, Port);
    }

    public async Task<McpResponse> ExecuteAsync(string requestId, string method, Newtonsoft.Json.Linq.JObject parameters, CancellationToken cancellationToken)
    {
        var meta = new McpMeta { RequestId = requestId };
        var startedAt = Environment.TickCount64;

        await _requestSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var timeoutMs = Math.Clamp(parameters.Value<int?>("timeout_ms") ?? (method == "blueprint_decompile" ? 60000 : 30000), 1, 300000);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeoutMs);

            if (method is not "get_status" and not "get_capabilities" && !IsReady)
                throw new McpException("not_ready", "Provider is not ready yet.");

            var result = await McpTools.DispatchAsync(this, method, parameters, timeoutCts.Token).ConfigureAwait(false);
            meta.ElapsedMs = Environment.TickCount64 - startedAt;
            meta.Truncated = result.Truncated;
            meta.NextCursor = result.NextCursor;
            return new McpResponse
            {
                Id = requestId,
                Ok = true,
                Data = result.Data,
                Meta = meta
            };
        }
        catch (OperationCanceledException)
        {
            meta.ElapsedMs = Environment.TickCount64 - startedAt;
            return new McpResponse
            {
                Id = requestId,
                Ok = false,
                Error = new McpError { Code = "timeout", Message = "The request timed out." },
                Meta = meta
            };
        }
        catch (McpException ex)
        {
            meta.ElapsedMs = Environment.TickCount64 - startedAt;
            return new McpResponse
            {
                Id = requestId,
                Ok = false,
                Error = new McpError { Code = ex.Code, Message = ex.Message },
                Meta = meta
            };
        }
        catch (Exception ex)
        {
            meta.ElapsedMs = Environment.TickCount64 - startedAt;
            return new McpResponse
            {
                Id = requestId,
                Ok = false,
                Error = new McpError { Code = "internal_error", Message = ex.GetBaseException().Message },
                Meta = meta
            };
        }
        finally
        {
            _requestSemaphore.Release();
        }
    }

    public async Task<T> RunPackageTaskAsync<T>(Func<T> action, CancellationToken cancellationToken)
    {
        await _packageSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(action, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _packageSemaphore.Release();
        }
    }

    public GameFile ResolveGameFile(string path)
    {
        if (_cue4Parse?.Provider.TryGetGameFile(path, out var file) == true)
            return file;

        throw new McpException("not_found", $"Asset '{path}' was not found.");
    }

    private void SetState(McpState state, int port)
    {
        lock (_stateLock)
        {
            _state = state;
            _port = port;
        }
    }

    private static int GetRandomLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint) listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

public sealed class McpException : Exception
{
    public string Code { get; }

    public McpException(string code, string message) : base(message)
    {
        Code = code;
    }
}

public readonly record struct McpToolResult(object? Data, bool Truncated = false, string? NextCursor = null);

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mixamp.Core;

/// <summary>A small, single-connection Music Assistant WebSocket API client.</summary>
public sealed class AssistantClient(string url, string token) : IAssistantClient
{
    private const int MaxMessageBytes = 4 * 1024 * 1024;
    private const int MaxChunks = 1024;
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly SemaphoreSlim _connectGate = new(1, 1);
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly ConcurrentDictionary<string, PendingCall> _pending = new();
    private readonly object _stateGate = new();
    private ClientWebSocket? _socket;
    private CancellationTokenSource? _lifetime;
    private Task? _reader;
    private int _disposed;
    private int _authFailed;
    private string _status = "Disconnected";

    public bool Connected => _socket?.State == WebSocketState.Open && _reader is { IsCompleted: false };
    public string Status { get { lock (_stateGate) return _status; } }
    public event Action<AssistantEvent>? Changed;

    public async Task<JsonNode?> Call(string command, object args, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await EnsureConnected(ct).ConfigureAwait(false);
        var socket = _socket;
        if (socket?.State != WebSocketState.Open) throw new IOException("Music Assistant is unavailable.");
        var id = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, new PendingCall(socket, completion))) throw new InvalidOperationException();
        var json = JsonSerializer.Serialize(new { message_id = id, command, args });
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CommandTimeout);
        try
        {
            await _sendGate.WaitAsync(timeout.Token).ConfigureAwait(false);
            try
            {
                if (socket.State != WebSocketState.Open) throw new WebSocketException("Connection unavailable.");
                // Once SendAsync begins the command may have reached the server: never retry it.
                await socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, timeout.Token)
                    .ConfigureAwait(false);
            }
            finally { _sendGate.Release(); }
            return await completion.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Music Assistant command timed out.");
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or AssistantConnectionException)
        {
            SetStatus("Connection interrupted");
            throw new IOException("Music Assistant connection interrupted; command was not replayed.");
        }
        finally
        {
            _pending.TryRemove(id, out _);
            _chunks.TryRemove("chunk:" + id, out _);
        }
    }

    private async Task EnsureConnected(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        connectTimeout.CancelAfter(ConnectTimeout);
        CancellationToken connectCt = connectTimeout.Token;
        await _connectGate.WaitAsync(connectCt).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (Connected) return;
            if (Volatile.Read(ref _authFailed) != 0)
                throw new UnauthorizedAccessException("Music Assistant authentication failed.");
            await DropConnection().ConfigureAwait(false);
            var target = WebSocketUri(url);
            if (string.IsNullOrWhiteSpace(token))
            {
                Interlocked.Exchange(ref _authFailed, 1);
                throw new UnauthorizedAccessException("Music Assistant authentication failed.");
            }
            for (int attempt = 0; attempt < 4; attempt++)
            {
                connectCt.ThrowIfCancellationRequested();
                try
                {
                    var socket = new ClientWebSocket();
                    socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(25);
                    socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
                    var invoker = new HttpMessageInvoker(new HttpClientHandler { AllowAutoRedirect = false });
                    try { await socket.ConnectAsync(target, invoker, connectCt).ConfigureAwait(false); }
                    finally { invoker.Dispose(); }
                    if (Volatile.Read(ref _disposed) != 0) { socket.Dispose(); throw new ObjectDisposedException(nameof(AssistantClient)); }
                    _socket = socket;
                    var lifetime = new CancellationTokenSource();
                    _lifetime = lifetime;
                    var hello = await ReceiveJson(socket, connectCt).ConfigureAwait(false);
                    if (!hello.ContainsKey("server_version") || !hello.ContainsKey("server_id") ||
                        !hello.ContainsKey("schema_version") || !hello.ContainsKey("min_supported_schema_version"))
                        throw new IOException("Invalid Music Assistant server greeting.");
                    SetStatus("Authenticating");
                    string authId = Guid.NewGuid().ToString("N");
                    await socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        message_id = authId, command = "auth", args = new { token }
                    })), WebSocketMessageType.Text, true, connectCt).ConfigureAwait(false);
                    var auth = await ReadForResult(socket, authId, connectCt).ConfigureAwait(false);
                    if (IsError(auth) || !HasResult(auth) ||
                        auth["result"] is not JsonObject authResult ||
                        authResult["authenticated"]?.GetValue<bool>() != true)
                    {
                        Interlocked.Exchange(ref _authFailed, 1);
                        await DropConnection().ConfigureAwait(false);
                        SetStatus("Authentication failed");
                        throw new UnauthorizedAccessException("Music Assistant authentication failed.");
                    }
                    SetStatus("Connected");
                    _reader = Task.Run(() => ReadLoop(socket, lifetime.Token));
                    Changed?.Invoke(new("connected", ""));
                    return;
                }
                catch (UnauthorizedAccessException) { throw; }
                catch (ObjectDisposedException) { await DropConnection().ConfigureAwait(false); throw; }
                catch (OperationCanceledException)
                {
                    await DropConnection().ConfigureAwait(false);
                    if (Volatile.Read(ref _disposed) != 0) throw new ObjectDisposedException(nameof(AssistantClient));
                    if (ct.IsCancellationRequested) throw;
                    throw new TimeoutException("Music Assistant connection timed out.");
                }
                catch (Exception ex) when (ex is HttpRequestException or WebSocketException or IOException or JsonException)
                {
                    await DropConnection().ConfigureAwait(false);
                    if (attempt < 3)
                        await Task.Delay(TimeSpan.FromMilliseconds(150 * (1 << attempt)), connectCt).ConfigureAwait(false);
                }
            }
            SetStatus("Unavailable");
            throw new AssistantConnectionException("Music Assistant is unavailable.");
        }
        finally { _connectGate.Release(); }
    }

    private async Task ReadLoop(ClientWebSocket socket, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var message = await ReceiveJson(socket, ct).ConfigureAwait(false);
                Dispatch(socket, message);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { /* Notify the active session below, not a replacement socket. */ }
        finally
        {
            if (!ct.IsCancellationRequested && ReferenceEquals(_socket, socket))
            {
                socket.Abort();
                SetStatus("Disconnected");
                Changed?.Invoke(new("disconnected", ""));
            }
            foreach (var entry in _pending)
                if (ReferenceEquals(entry.Value.Socket, socket))
                    entry.Value.Completion.TrySetException(new AssistantConnectionException("Music Assistant connection interrupted; command was not replayed."));
        }
    }

    private void Dispatch(ClientWebSocket socket, JsonObject message)
    {
        string? id = message["message_id"]?.ToString();
        if (id is not null && _pending.TryGetValue(id, out var entry) && ReferenceEquals(entry.Socket, socket))
        {
            var pending = entry.Completion;
            if (IsError(message)) pending.TrySetException(new AssistantCommandException());
            else if (HasResult(message) && message["partial"]?.GetValue<bool>() == true)
            {
                // Bounded array accumulation, matching the official partial-result behavior.
                var accumulatorKey = "chunk:" + id;
                var accumulated = _chunks.GetOrAdd(accumulatorKey, _ => new List<JsonNode?>());
                if (message["result"] is JsonArray chunk)
                {
                    lock (accumulated)
                    {
                        if (accumulated.Count + chunk.Count > MaxChunks)
                        { _chunks.TryRemove(accumulatorKey, out _); pending.TrySetException(new AssistantCommandException()); }
                        else accumulated.AddRange(chunk.Select(x => x?.DeepClone()));
                    }
                }
                return;
            }
            else if (HasResult(message))
            {
                JsonNode? result = message["result"]?.DeepClone();
                if (_chunks.TryRemove("chunk:" + id, out var chunks))
                {
                    var array = new JsonArray();
                    foreach (var chunk in chunks) array.Add(chunk);
                    if (result is JsonArray tail) foreach (var chunk in tail) array.Add(chunk?.DeepClone());
                    result = array;
                }
                pending.TrySetResult(result);
            }
            return;
        }
        if (message.ContainsKey("event"))
        {
            string eventName = message["event"]?.ToString() ?? "";
            string objectId = message["object_id"]?.ToString() ?? "";
            var data = message["data"] as JsonObject;
            var update = new AssistantEvent(eventName, objectId);
            Changed?.Invoke(eventName switch {
                "player_updated" when data != null => update with { State = PlayerState(data, objectId) },
                "queue_updated" when data != null => update with {
                    State = data.Str("state"), Seconds = Seconds(data["elapsed_time"]),
                    ItemId = (data["current_item"] as JsonObject)?.Str("queue_item_id")
                },
                "queue_time_updated" => update with { Seconds = Seconds(message["data"]) },
                _ => update
            });
        }
    }

    internal static double? Seconds(JsonNode? value) =>
        value is JsonValue && double.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
        && double.IsFinite(seconds) && seconds >= 0 ? seconds : null;

    internal static string? PlayerState(JsonObject player, string queueId)
    {
        var data = player["state"] as JsonObject ?? player;
        var source = data.Str("active_source");
        if (source.Length > 0 && source != queueId) return "other_source";
        var state = data["playback_state"] ?? data["state"];
        return state is JsonValue value ? value.ToString() : null;
    }

    private readonly ConcurrentDictionary<string, List<JsonNode?>> _chunks = new();

    private static async Task<JsonObject> ReadForResult(ClientWebSocket socket, string id, CancellationToken ct)
    {
        while (true)
        {
            var obj = await ReceiveJson(socket, ct).ConfigureAwait(false);
            if (obj["message_id"]?.ToString() == id) return obj;
        }
    }

    private static bool IsError(JsonObject obj) => obj.ContainsKey("error_code");
    private static bool HasResult(JsonObject obj) => obj.ContainsKey("result");

    private static async Task<JsonObject> ReceiveJson(ClientWebSocket socket, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (part.MessageType == WebSocketMessageType.Close) throw new AssistantConnectionException("Connection closed.");
            if (part.MessageType != WebSocketMessageType.Text) throw new IOException("Invalid server message.");
            if (output.Length + part.Count > MaxMessageBytes) throw new IOException("Response too large.");
            output.Write(buffer, 0, part.Count);
            if (part.EndOfMessage) break;
        }
        return JsonNode.Parse(output.ToArray()) as JsonObject ?? throw new JsonException();
    }

    private static Uri WebSocketUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "ws" or "wss") ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new IOException("Invalid Music Assistant address.");
        var builder = new UriBuilder(uri)
        {
            Scheme = uri.Scheme is "https" or "wss" ? "wss" : "ws",
            Port = uri.IsDefaultPort ? -1 : uri.Port
        };
        string path = builder.Path.TrimEnd('/');
        if (!path.EndsWith("/ws", StringComparison.Ordinal)) path += "/ws";
        builder.Path = path;
        builder.Query = ""; builder.Fragment = "";
        return builder.Uri;
    }

    private async Task DropConnection()
    {
        _lifetime?.Cancel();
        if (_socket is { } socket)
        {
            try
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    using (var closeTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
                        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", closeTimeout.Token).ConfigureAwait(false);
            }
            catch { }
            socket.Dispose();
        }
        _socket = null;
        _lifetime?.Dispose(); _lifetime = null;
        _reader = null;
    }

    private void SetStatus(string value) { lock (_stateGate) _status = value; }

    private sealed class AssistantConnectionException(string message) : IOException(message) { }
    private sealed class AssistantCommandException() : IOException("Music Assistant rejected the command.");
    private sealed record PendingCall(ClientWebSocket Socket, TaskCompletionSource<JsonNode?> Completion);
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _disposeCts.Cancel();
        _lifetime?.Cancel();
        _socket?.Dispose();
        foreach (var item in _pending.Values) item.Completion.TrySetCanceled();
        SetStatus("Disconnected");
    }
}

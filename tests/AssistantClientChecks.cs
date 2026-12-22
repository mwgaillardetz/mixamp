using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Collections.Concurrent;
using Mixamp.Core;

public static class AssistantClientChecks
{
    private const string Token = "do-not-echo-this-token";

    public static async Task Run(Action<bool, string> check)
    {
        await SuccessAndEvents(check);
        await LatePlaybackReply(check);
        await InvalidAuthDoesNotRetry(check);
        await CommandRejection(check);
        await Unavailable(check);
        await InterruptThenReconnectWithoutReplay(check);
        await UrlValidation(check);
    }

    private static async Task LatePlaybackReply(Action<bool, string> check)
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await WithServer(async (ws, _, _) =>
        {
            await Hello(ws);
            var auth = await ReadObject(ws);
            await Result(ws, auth["message_id"]!.ToString(), new JsonObject { ["authenticated"] = true });
            var play = await ReadObject(ws);
            received.TrySetResult();
            var stop = await ReadObject(ws);
            await Result(ws, play["message_id"]!.ToString(), new JsonObject { ["state"] = "playing" });
            await Result(ws, stop["message_id"]!.ToString(), new JsonObject { ["state"] = "idle" });
            return play["command"]?.ToString() == "player_queues/play_index" &&
                stop["command"]?.ToString() == "player_queues/stop";
        }, async url =>
        {
            using var client = new AssistantClient(url, Token);
            using var waiting = new CancellationTokenSource();
            var play = client.Call("player_queues/play_index", new { queue_id = "group", index = "item" }, waiting.Token);
            await received.Task.WaitAsync(TimeSpan.FromSeconds(3));
            waiting.Cancel();
            try { await play; } catch (OperationCanceledException) { }
            var stop = await client.Call("player_queues/stop", new { queue_id = "group" }, CancellationToken.None);
            check(play.IsCanceled && stop?["state"]?.ToString() == "idle",
                "A late start reply cannot satisfy the next control on the same connection");
        }, check, "Cancelling a playback wait allows Stop without reconnecting or replaying");
    }

    private static async Task CommandRejection(Action<bool, string> check)
    {
        await WithServer(async (ws, _, _) =>
        {
            await Hello(ws);
            var auth = await ReadObject(ws);
            await Result(ws, auth["message_id"]!.ToString(), new JsonObject { ["authenticated"] = true });
            var cmd = await ReadObject(ws);
            await Send(ws, $$"""{"message_id":"{{cmd["message_id"]}}","error_code":400,"details":"rejected {{Token}}"}""");
            await Task.Delay(200);
            return auth["command"]?.ToString() == "auth" &&
                auth["args"]?["token"]?.ToString() == Token && cmd["command"]?.ToString() == "not/a/command";
        }, async url =>
        {
            using var client = new AssistantClient(url, Token);
            try { await client.Call("not/a/command", new { }, CancellationToken.None); check(false, "command rejection remains distinct from disconnect"); }
            catch (IOException ex)
            {
                check(client.Status == "Connected", "command rejection is not classified as connection interruption");
                check(!ex.ToString().Contains(Token, StringComparison.Ordinal) &&
                    !client.Status.Contains(Token, StringComparison.Ordinal), "command rejection details redact echoed secrets");
            }
        }, check, "command error response fixture");
    }

    private static async Task SuccessAndEvents(Action<bool, string> check)
    {
        await WithServer(async (ws, _, path) =>
        {
            await Hello(ws);
            var auth = await ReadObject(ws);
            bool valid = auth["command"]?.ToString() == "auth" &&
                auth["args"]?["token"]?.ToString() == Token && auth["message_id"] is not null;
            await Result(ws, auth["message_id"]!.ToString(), new JsonObject { ["authenticated"] = true });
            var command = await ReadObject(ws);
            await Result(ws, command["message_id"]!.ToString(), new JsonObject { ["answer"] = 42 });
            await Send(ws, """{"event":"player_updated","object_id":"player.test","data":{"playback_state":"paused"}}""");
            await Send(ws, """{"event":"player_updated","object_id":"player.test","data":{"state":{"playback_state":"playing","active_source":"player.test"}}}""");
            await Send(ws, """{"event":"queue_updated","object_id":"player.test","data":{"state":"paused","elapsed_time":42,"current_item":{"queue_item_id":"item7"}}}""");
            await Send(ws, """{"event":"queue_time_updated","object_id":"player.test","data":35.25}""");
            await Task.Delay(500);
            return valid && path == "/prefix/ws";
        }, async url =>
        {
            using var client = new AssistantClient(url, Token);
            var changed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var resumed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var paused = new TaskCompletionSource<AssistantEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            var correction = new TaskCompletionSource<AssistantEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Changed += e => {
                if (e.Name == "player_updated" && e.State == "paused") changed.TrySetResult(e.Id);
                if (e.Name == "player_updated" && e.State == "playing") resumed.TrySetResult(e.Id);
                if (e.Name == "queue_updated") paused.TrySetResult(e);
                if (e.Name == "queue_time_updated") correction.TrySetResult(e);
            };
            var result = await client.Call("players/get", new { player_id = "player.test" }, CancellationToken.None);
            check(result?["answer"]?.GetValue<int>() == 42, "Music Assistant result presence carries command response");
            check(await changed.Task.WaitAsync(TimeSpan.FromSeconds(3)) == "player.test", "Music Assistant event is parsed by event presence");
            check(await resumed.Task.WaitAsync(TimeSpan.FromSeconds(3)) == "player.test", "Nested player state is parsed without relaying a raw event");
            check(await paused.Task.WaitAsync(TimeSpan.FromSeconds(3)) == new AssistantEvent("queue_updated","player.test","paused",42,"item7")
                && await correction.Task.WaitAsync(TimeSpan.FromSeconds(3)) == new AssistantEvent("queue_time_updated","player.test",Seconds:35.25),
                "Music Assistant queue events carry the paused position and numeric time corrections");
            check(client.Connected && !client.Status.Contains(Token, StringComparison.Ordinal), "server_info validation and auth status do not expose token");
        }, check, "auth arguments match official server protocol and /prefix/ws path", "/prefix");
    }

    private static async Task InvalidAuthDoesNotRetry(Action<bool, string> check)
    {
        int accepted = 0;
        await WithServer(async (ws, _, _) =>
        {
            Interlocked.Increment(ref accepted);
            await Hello(ws);
            var auth = await ReadObject(ws);
            await Send(ws, $$"""{"message_id":"{{auth["message_id"]}}","error_code":401,"details":"bad token"}""");
            return auth["command"]?.ToString() == "auth" &&
                auth["args"]?["token"]?.ToString() == "invalid" && auth["message_id"] is not null;
        }, async url =>
        {
            using var client = new AssistantClient(url, "invalid");
            try { await client.Call("players", new { }, CancellationToken.None); check(false, "invalid token rejected"); }
            catch (UnauthorizedAccessException) { check(true, "invalid token rejected without secret details"); }
            try { await client.Call("players", new { }, CancellationToken.None); check(false, "invalid auth is cached"); }
            catch (UnauthorizedAccessException) { check(true, "invalid auth is cached across later calls"); }
            await Task.Delay(200);
            check(accepted == 1 && client.Status == "Authentication failed", "invalid auth is not retried on later calls");
        }, check, "invalid auth response uses error_code without a type field");
    }

    private static async Task Unavailable(Action<bool, string> check)
    {
        int port;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; }
        using var client = new AssistantClient($"http://127.0.0.1:{port}", Token);
        try { await client.Call("players", new { }, CancellationToken.None); check(false, "unavailable server is bounded"); }
        catch (IOException) { check(client.Status == "Unavailable", "unavailable server is bounded and sanitized"); }
    }

    private static async Task InterruptThenReconnectWithoutReplay(Action<bool, string> check)
    {
        var commandIds = new List<string>();
        await WithServer(async (ws, connection, _) =>
        {
            await Hello(ws);
            var auth = await ReadObject(ws);
            await Result(ws, auth["message_id"]!.ToString(), new JsonObject { ["authenticated"] = true });
            var cmd = await ReadObject(ws);
            lock (commandIds) commandIds.Add(cmd["message_id"]!.ToString());
            if (connection == 1) { ws.Abort(); return true; }
            await Result(ws, cmd["message_id"]!.ToString(), new JsonObject { ["ok"] = true });
            return true;
        }, async url =>
        {
            using var client = new AssistantClient(url, Token);
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Changed += e => { if (e.Name == "disconnected") disconnected.TrySetResult(); };
            try { await client.Call("players/play", new { player_id = "p" }, CancellationToken.None); check(false, "interrupted command is not replayed"); }
            catch (IOException) { check(true, "interrupted command is not replayed"); }
            await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(2));
            check(!client.Connected, "Unexpected WebSocket loss wakes the playback watcher");
            var answer = await client.Call("players/pause", new { player_id = "p" }, CancellationToken.None);
            check(answer?["ok"]?.GetValue<bool>() == true, "next call reconnects after interruption");
            lock (commandIds) check(commandIds.Count == 2 && commandIds[0] != commandIds[1], "reconnect sends only the new command");
        }, check, "connection interruption/reconnect fixture");
    }

    private static async Task UrlValidation(Action<bool, string> check)
    {
        using var client = new AssistantClient("http://user:pass@127.0.0.1/ws?token=secret#frag", Token);
        try { await client.Call("players", new { }, CancellationToken.None); check(false, "reject URL credentials/query/fragment"); }
        catch (IOException) { check(true, "reject URL credentials/query/fragment"); }
    }

    private static async Task WithServer(Func<WebSocket, int, string, Task<bool>> handler,
        Func<string, Task> clientChecks, Action<bool, string> check, string label, string basePath = "")
    {
        int port;
        using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
        { probe.Start(); port = ((IPEndPoint)probe.LocalEndpoint).Port; }
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        int number = 0;
        var sockets = new ConcurrentBag<WebSocket>();
        using var stopping = new CancellationTokenSource();
        var server = Task.Run(async () =>
        {
            bool valid = true;
            while (true)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); }
                catch (HttpListenerException) when (stopping.IsCancellationRequested) { break; }
                catch (ObjectDisposedException) when (stopping.IsCancellationRequested) { break; }
                int n = Interlocked.Increment(ref number);
                var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
                sockets.Add(socket);
                try { valid &= await handler(socket, n, context.Request.Url?.AbsolutePath ?? ""); }
                finally
                {
                    if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    {
                        try
                        {
                            using var closeTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
                            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", closeTimeout.Token);
                        }
                        catch (OperationCanceledException) { socket.Abort(); }
                        catch (WebSocketException) { socket.Abort(); }
                    }
                    socket.Dispose();
                }
            }
            return valid;
        });
        Exception? clientFailure = null;
        bool serverResult;
        try { await clientChecks($"http://127.0.0.1:{port}{basePath}"); }
        catch (Exception ex) { clientFailure = ex; }
        finally
        {
            stopping.Cancel();
            listener.Close();
            foreach (var socket in sockets) socket.Abort();
        }
        try { serverResult = await server.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (Exception serverFailure)
        {
            if (clientFailure is not null)
                throw new AggregateException($"{label}: client and server fixture failed", clientFailure, serverFailure);
            throw new InvalidOperationException($"{label}: server fixture failed", serverFailure);
        }
        check(serverResult, label);
        if (clientFailure is not null) throw new InvalidOperationException($"{label}: client assertions failed", clientFailure);
    }

    private static async Task Hello(WebSocket socket) =>
        await Send(socket, """{"server_id":"fixture","server_version":"2.10.13","schema_version":39,"min_supported_schema_version":1}""");

    private static async Task Result(WebSocket socket, string id, JsonNode? result) =>
        await Send(socket, new JsonObject { ["message_id"] = id, ["result"] = result?.DeepClone() }.ToJsonString());

    private static async Task Send(WebSocket socket, string text) =>
        await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonObject> ReadObject(WebSocket socket)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer, CancellationToken.None);
            if (part.MessageType == WebSocketMessageType.Close) throw new IOException("closed");
            ms.Write(buffer, 0, part.Count);
            if (part.EndOfMessage) break;
        }
        return JsonNode.Parse(ms.ToArray())!.AsObject();
    }
}

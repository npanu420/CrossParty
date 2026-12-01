using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PsApp.Core.Signaling;

/// <summary>
/// Client for the "protoo" (mediasoup) signaling used by the PSN screen share SFU. Message shapes:
///   request      : {"data":{...},"destination":"&lt;sfuId&gt;","id":N,"method":"mediasoup-request","request":true}
///   response     : {"data":{...},"id":N,"ok":true,"response":true,"name":"...","eventCode":"..."}
///   notification : {"data":{...},"id":M,"method":"mediasoup-notification","request":true}  (must be acked)
/// </summary>
public sealed class ProtooClient : IAsyncDisposable
{
    private readonly ClientWebSocket _ws = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode>> _pending = new();
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    /// <summary>Server notifications (full message).</summary>
    public event Action<JsonNode>? Notification;

    /// <summary>Every raw message in both directions (">> " / "<< ").</summary>
    public event Action<string>? Trace;

    public async Task ConnectAsync(Uri url, CancellationToken ct = default)
    {
        _ws.Options.AddSubProtocol("protoo");
        await _ws.ConnectAsync(url, ct);
        _loop = Task.Run(ReceiveLoopAsync);
    }

    public async Task<JsonNode> RequestAsync(
        string destination, JsonObject data, TimeSpan timeout, CancellationToken ct = default,
        string outerMethod = "mediasoup-request")
    {
        long id = Random.Shared.NextInt64(1_000_000_000, 4_000_000_000);
        var tcs = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        var msg = new JsonObject
        {
            ["data"] = data,
            ["destination"] = destination,
            ["id"] = id,
            ["method"] = outerMethod,
            ["request"] = true,
        };
        await SendAsync(msg.ToJsonString(), ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        using var reg = timeoutCts.Token.Register(() => tcs.TrySetCanceled());
        try
        {
            return await tcs.Task;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task SendAsync(string text, CancellationToken ct)
    {
        Trace?.Invoke(">> " + text);
        var bytes = Encoding.UTF8.GetBytes(text);
        await _ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (!_cts.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = await _ws.ReceiveAsync(buffer, _cts.Token);
                    if (r.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buffer, 0, r.Count);
                } while (!r.EndOfMessage);

                var text = Encoding.UTF8.GetString(ms.ToArray());
                Trace?.Invoke("<< " + text);
                await HandleAsync(text);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            foreach (var p in _pending.Values) p.TrySetCanceled();
        }
    }

    private async Task HandleAsync(string text)
    {
        JsonNode? msg;
        try { msg = JsonNode.Parse(text); } catch (JsonException) { return; }
        if (msg is null) return;

        bool isResponse = msg["response"]?.GetValue<bool>() == true;
        bool isRequest = msg["request"]?.GetValue<bool>() == true;
        long id = msg["id"]?.GetValue<long>() ?? 0;

        if (isResponse && _pending.TryGetValue(id, out var tcs))
        {
            if (msg["ok"]?.GetValue<bool>() == false)
                tcs.TrySetException(new InvalidOperationException("Errore dal server: " + text));
            else
                tcs.TrySetResult(msg);
            return;
        }

        if (isRequest)
        {
            // mediasoup notifications must be acked right away
            var ack = new JsonObject
            {
                ["data"] = new JsonObject(),
                ["id"] = id,
                ["method"] = msg["method"]?.GetValue<string>() ?? "mediasoup-notification",
                ["ok"] = true,
                ["response"] = true,
            };
            await SendAsync(ack.ToJsonString(), _cts.Token);
            Notification?.Invoke(msg);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            if (_ws.State == WebSocketState.Open)
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        }
        catch { }
        _ws.Dispose();
        if (_loop is not null) { try { await _loop; } catch { } }
    }
}

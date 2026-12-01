using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace PsApp.Core.Push;

/// <summary>
/// Client for the PSN push channel ("np-pushpacket", protocol 3.0), modelled on the mobile app's client.
/// First GET /np/serveraddr returns the server fqdn and keep-alive interval, then a WebSocket is opened to
/// wss://{fqdn}/np/pushNotification with the np-pushpacket subprotocol, X-PSN-* headers and a Bearer token.
/// Useful messages are JSON: {"version":"3.0","method":3001,"dataType":"psn:...","body":{...}}.
/// </summary>
public sealed class PushClient : IAsyncDisposable
{
    private const string ServerAddrBase = "https://mobile-pushcl.np.communication.playstation.net";
    private const string ProtocolVersion = "3.0";
    private const string KeepAliveStatusType = "3"; // most responsive (ping every 10 s), what the mobile app uses during voice chat

    private readonly HttpClient _http = new();
    private readonly CancellationTokenSource _cts = new();
    private ClientWebSocket? _ws;
    private Task? _loop;

    public event Action<JsonNode>? Message;
    public event Action<string>? Log;

    public async Task ConnectAsync(string accessToken, CancellationToken ct = default)
    {
        // 1) push server address
        using var req = new HttpRequestMessage(HttpMethod.Get,
            $"{ServerAddrBase}/np/serveraddr?version={ProtocolVersion}&fields=keepAliveStatus&keepAliveStatusType={KeepAliveStatusType}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        req.Headers.TryAddWithoutValidation("X-PSN-APP-TYPE", "MOBILE_APP.PSAPP");
        req.Headers.TryAddWithoutValidation("X-PSN-APP-VER", "26.11.1");
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"serveraddr -> {(int)resp.StatusCode}: {body}");
        var info = JsonNode.Parse(body)!;
        var fqdn = info["fqdn"]!.GetValue<string>();
        var keepAliveMs = info["keepAliveStatus"]?["clientKeepAliveInterval"]?.GetValue<int>() ?? 10000;
        Log?.Invoke($"server push: {fqdn} (keep-alive {keepAliveMs} ms)");

        // 2) WebSocket
        _ws = new ClientWebSocket();
        _ws.Options.AddSubProtocol("np-pushpacket");
        _ws.Options.SetRequestHeader("X-PSN-PROTOCOL-VERSION", ProtocolVersion);
        _ws.Options.SetRequestHeader("Authorization", "Bearer " + accessToken);
        _ws.Options.SetRequestHeader("X-PSN-RECONNECTION", "false");
        _ws.Options.SetRequestHeader("X-PSN-KEEP-ALIVE-STATUS-TYPE", KeepAliveStatusType);
        _ws.Options.SetRequestHeader("X-PSN-APP-TYPE", "MOBILE_APP.PSAPP");
        _ws.Options.SetRequestHeader("X-PSN-APP-VER", "26.11.1");
        _ws.Options.SetRequestHeader("X-PSN-OS-VER", "14");
        _ws.Options.KeepAliveInterval = TimeSpan.FromMilliseconds(keepAliveMs);
        await _ws.ConnectAsync(new Uri($"wss://{fqdn}/np/pushNotification"), ct);
        Log?.Invoke("WebSocket push connesso");
        _loop = Task.Run(ReceiveLoopAsync);
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (!_cts.IsCancellationRequested && _ws is { State: WebSocketState.Open })
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult r;
                do
                {
                    r = await _ws.ReceiveAsync(buffer, _cts.Token);
                    if (r.MessageType == WebSocketMessageType.Close)
                    {
                        Log?.Invoke($"chiuso dal server: {r.CloseStatus} {r.CloseStatusDescription}");
                        return;
                    }
                    ms.Write(buffer, 0, r.Count);
                } while (!r.EndOfMessage);

                var text = Encoding.UTF8.GetString(ms.ToArray());
                try
                {
                    var node = JsonNode.Parse(text);
                    if (node is not null) Message?.Invoke(node);
                }
                catch (System.Text.Json.JsonException) { Log?.Invoke("messaggio non JSON: " + text); }
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException ex) { Log?.Invoke("errore WebSocket: " + ex.Message); }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try
        {
            if (_ws is { State: WebSocketState.Open })
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        }
        catch { }
        _ws?.Dispose();
        if (_loop is not null) { try { await _loop; } catch { } }
        _http.Dispose();
    }
}

using PsApp.Core.Api;

namespace PsApp.Core.ShareScreen;

/// <summary>Watching a share end to end: viewer session, authorization, then starting the receiver.</summary>
public static class ShareWatcher
{
    /// <summary>
    /// Authorizes viewing and starts a <see cref="ShareScreenViewer"/>. Use <paramref name="configure"/> to
    /// subscribe to events (VideoFrame, Log) <b>before</b> <c>StartAsync</c> runs.
    /// </summary>
    public static async Task<ShareScreenViewer> StartAsync(
        BroadcastInfo info, string partySessionId, string accessToken,
        Action<ShareScreenViewer>? configure = null, Action<string>? log = null, CancellationToken ct = default,
        string? preferredLayer = null)
    {
        var api = new ShareScreenApi();
        var viewerId = await api.GetViewerSessionIdAsync(ct);
        log?.Invoke($"viewer sessionId = {viewerId}");
        var data = await api.AuthorizeViewAsync(info, partySessionId, viewerId, accessToken, ct);
        log?.Invoke($"authorize OK (sessionData {data.Length} caratteri)");

        var p = new ViewerParameters(info.SignalingServerAddress, int.Parse(info.SignalingServerPort),
            data, info.SfuID, info.SessionID, viewerId, preferredLayer);
        var viewer = new ShareScreenViewer(p);
        configure?.Invoke(viewer);
        try
        {
            await viewer.StartAsync(ct);
        }
        catch
        {
            await viewer.DisposeAsync();
            throw;
        }
        return viewer;
    }

    /// <summary>Reads the party session and starts the viewer if someone is sharing.</summary>
    public static async Task<ShareScreenViewer> StartFromPartyAsync(
        string partySessionId, string accessToken,
        Action<ShareScreenViewer>? configure = null, Action<string>? log = null, CancellationToken ct = default)
    {
        var raw = await new PartySessionClient(accessToken).GetSessionRawAsync(partySessionId, ct);
        var info = PartySessionClient.FindBroadcastInfo(raw);
        if (info is null)
        {
            // Fallback for when we are not a party member and so never get the customData1 push:
            // use a broadcastInfo saved in secrets/broadcast_live.json, if present.
            var fallback = Path.Combine(Auth.LocalStore.RepoRoot(), "secrets", "broadcast_live.json");
            if (File.Exists(fallback))
            {
                info = System.Text.Json.JsonSerializer.Deserialize<BroadcastInfo>(File.ReadAllText(fallback));
                log?.Invoke("broadcastInfo non nel party: uso quello catturato in secrets/broadcast_live.json (temporaneo)");
            }
        }
        if (info is null) throw new InvalidOperationException("Nessuna condivisione attiva trovata in questo party.");
        return await StartAsync(info, partySessionId, accessToken, configure, log, ct);
    }
}

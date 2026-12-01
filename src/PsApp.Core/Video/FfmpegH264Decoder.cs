using System.Collections.Concurrent;
using System.Diagnostics;

namespace PsApp.Core.Video;

/// <summary>
/// H.264 (Annex B) decoder that delegates to an <c>ffmpeg</c> process over pipes: stdin gets the H.264 stream,
/// stdout returns raw BGRA frames. Dimensions come from the SPS; if they change (e.g. a simulcast layer switch)
/// the process is restarted.
/// </summary>
public sealed class FfmpegH264Decoder : IDisposable
{
    private const int MaxQueuedFrames = 90;

    private readonly string _ffmpegPath;
    private readonly BlockingCollection<byte[]> _queue = new(MaxQueuedFrames);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pump;

    private Process? _proc;
    private Task? _reader;
    private int _width, _height;
    private volatile bool _waitKeyframe = true;

    /// <summary>BGRA frame (width*height*4 bytes). The buffer is only valid during the callback, so copy it.</summary>
    public event Action<byte[], int, int>? FrameDecoded;
    public event Action<string>? Log;

    public long FramesDecoded { get; private set; }

    public FfmpegH264Decoder(string? ffmpegPath = null)
    {
        _ffmpegPath = ffmpegPath ?? FindFfmpeg()
            ?? throw new FileNotFoundException(
                "ffmpeg non trovato. Installalo (es. 'winget install Gyan.FFmpeg') o imposta PSAPP_FFMPEG col percorso di ffmpeg.exe.");
        _pump = Task.Run(PumpAsync);
    }

    public static string? FindFfmpeg()
    {
        var env = Environment.GetEnvironmentVariable("PSAPP_FFMPEG");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        var local = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(local)) return local;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            try
            {
                var p = Path.Combine(dir.Trim('"'), "ffmpeg.exe");
                if (File.Exists(p)) return p;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    /// <summary>Queues an H.264 Annex B frame. Never blocks: if the decoder falls behind, frames are dropped until the next keyframe.</summary>
    public void Feed(byte[] annexB)
    {
        if (_cts.IsCancellationRequested) return;
        if (_waitKeyframe && !H264Sps.ContainsKeyframe(annexB)) return;
        if (_waitKeyframe) _waitKeyframe = false;

        if (!_queue.TryAdd(annexB))
        {
            // falling behind: flush and restart from the next keyframe (a skip is better than growing latency)
            while (_queue.TryTake(out _)) { }
            _waitKeyframe = true;
            Log?.Invoke("decoder in ritardo: scarto i frame fino al prossimo keyframe");
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            foreach (var data in _queue.GetConsumingEnumerable(_cts.Token))
            {
                if (H264Sps.TryGetDimensions(data, out var w, out var h) && (w != _width || h != _height))
                    Restart(w, h);
                var proc = _proc;
                if (proc is null) continue; // SPS not seen yet
                try
                {
                    await proc.StandardInput.BaseStream.WriteAsync(data, _cts.Token);
                    await proc.StandardInput.BaseStream.FlushAsync(_cts.Token);
                }
                catch (IOException) { /* ffmpeg exited: it will be restarted on the next SPS */ _width = _height = 0; }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Restart(int w, int h)
    {
        StopProcess();
        _width = w; _height = h;
        Log?.Invoke($"decoder avviato: {w}x{h}");
        var psi = new ProcessStartInfo(_ffmpegPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in new[]
                 {
                     "-hide_banner", "-loglevel", "error", "-flags", "low_delay",
                     "-probesize", "4096", "-analyzeduration", "0", "-f", "h264", "-i", "pipe:0",
                     "-f", "rawvideo", "-pix_fmt", "bgra", "pipe:1",
                 })
            psi.ArgumentList.Add(a);

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("impossibile avviare ffmpeg");
        proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log?.Invoke("ffmpeg: " + e.Data); };
        proc.BeginErrorReadLine();
        _proc = proc;
        _reader = Task.Run(() => ReadFramesAsync(proc, w, h));
    }

    private async Task ReadFramesAsync(Process proc, int w, int h)
    {
        var size = w * h * 4;
        var buf = new byte[size];
        var stream = proc.StandardOutput.BaseStream;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                int read = 0;
                while (read < size)
                {
                    int n = await stream.ReadAsync(buf.AsMemory(read, size - read), _cts.Token);
                    if (n == 0) return;
                    read += n;
                }
                FramesDecoded++;
                FrameDecoded?.Invoke(buf, w, h);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
    }

    private void StopProcess()
    {
        var p = _proc;
        _proc = null;
        if (p is null) return;
        try { p.StandardInput.Close(); } catch { }
        try { if (!p.WaitForExit(500)) p.Kill(true); } catch { }
        try { _reader?.Wait(500); } catch { }
        p.Dispose();
    }

    public void Dispose()
    {
        _cts.Cancel();
        _queue.CompleteAdding();
        try { _pump.Wait(1000); } catch { }
        StopProcess();
        _cts.Dispose();
    }
}

using Concentus;
using Concentus.Enums;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace PsApp.Core.Voice;

/// <summary>
/// Voice chat audio: microphone -> Opus (16 kHz mono, 40 ms frames, 40 kbps like the PS App) and
/// received Opus packets -> one decoder per voice (SSRC) -> mixer -> speakers.
/// </summary>
public sealed class VoiceAudio : IDisposable
{
    public const int SampleRate = 16000;
    public const int FrameMs = 40;
    public const int FrameSamples = SampleRate * FrameMs / 1000; // 640
    private const int MaxDecodeSamples = SampleRate * 120 / 1000; // largest Opus frame (120 ms)

    private readonly IOpusEncoder _encoder;
    private readonly WaveInEvent _mic;
    private readonly WaveOutEvent _speaker;
    private readonly MixingSampleProvider _mixer;
    private readonly Dictionary<uint, Voice> _voices = [];
    private readonly short[] _pending = new short[FrameSamples];
    private int _pendingCount;
    private bool _started;

    /// <summary>Opus frame ready to send (RTP payload) and its duration in RTP units (16 kHz clock).</summary>
    public event Action<byte[], uint>? EncodedFrame;

    /// <summary>Microphone level 0..1 (for the "you are talking" indicator).</summary>
    public event Action<float>? MicLevel;

    /// <summary>A remote voice started or stopped talking: SSRC, level 0..1.</summary>
    public event Action<uint, float>? RemoteLevel;

    public bool Muted { get; set; }

    public float OutputVolume
    {
        get => _speaker.Volume;
        set => _speaker.Volume = Math.Clamp(value, 0f, 1f);
    }

    /// <summary>Available microphones (WinMM index, name). Pass the index to the constructor.</summary>
    public static List<(int Index, string Name)> GetInputDevices()
    {
        var list = new List<(int, string)>();
        for (int i = 0; i < WaveInEvent.DeviceCount; i++)
            list.Add((i, WaveInEvent.GetCapabilities(i).ProductName));
        return list;
    }

    /// <summary>Available audio outputs (WinMM index, name). -1 is the Windows default device.</summary>
    public static List<(int Index, string Name)> GetOutputDevices()
    {
        var list = new List<(int, string)>();
        int count = waveOutGetNumDevs();
        var size = System.Runtime.InteropServices.Marshal.SizeOf<WaveOutCapabilities>();
        for (int i = 0; i < count; i++)
            if (waveOutGetDevCaps((IntPtr)i, out var caps, size) == 0) list.Add((i, caps.ProductName));
        return list;
    }

    // NAudio.WinMM does not expose output enumeration (it lives in NAudio.WinForms), so call WinMM directly.
    [System.Runtime.InteropServices.DllImport("winmm.dll")]
    private static extern int waveOutGetNumDevs();

    [System.Runtime.InteropServices.DllImport("winmm.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
    private static extern int waveOutGetDevCaps(IntPtr deviceId, out WaveOutCapabilities caps, int size);

    public VoiceAudio(int micDevice = 0, int speakerDevice = -1)
    {
        _encoder = OpusCodecFactory.CreateEncoder(SampleRate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
        _encoder.Bitrate = 40000;
        _encoder.UseInbandFEC = true;
        _encoder.PacketLossPercent = 5;

        _mic = new WaveInEvent
        {
            DeviceNumber = micDevice,
            WaveFormat = new WaveFormat(SampleRate, 16, 1),
            BufferMilliseconds = 20,
            NumberOfBuffers = 4,
        };
        _mic.DataAvailable += OnMicData;

        _mixer = new MixingSampleProvider(WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 1)) { ReadFully = true };
        _speaker = new WaveOutEvent { DeviceNumber = speakerDevice, DesiredLatency = 120, NumberOfBuffers = 3 };
        _speaker.Init(_mixer);
    }

    public void Start()
    {
        if (_started) return;
        _started = true;
        _speaker.Play();
        _mic.StartRecording();
    }

    // ---------------------------------------------------------------- sending

    private void OnMicData(object? sender, WaveInEventArgs e)
    {
        int samples = e.BytesRecorded / 2;
        double sumSquares = 0;
        for (int i = 0; i < samples; i++)
        {
            short s = (short)(e.Buffer[2 * i] | (e.Buffer[2 * i + 1] << 8));
            sumSquares += (double)s * s;
            _pending[_pendingCount++] = Muted ? (short)0 : s;
            if (_pendingCount == FrameSamples)
            {
                _pendingCount = 0;
                EncodeAndSend();
            }
        }
        if (samples > 0) MicLevel?.Invoke(Muted ? 0f : Level(sumSquares, samples));
    }

    private void EncodeAndSend()
    {
        Span<byte> packet = stackalloc byte[1275];
        int len = _encoder.Encode(_pending, FrameSamples, packet, packet.Length);
        if (len > 0) EncodedFrame?.Invoke(packet[..len].ToArray(), FrameSamples);
    }

    // ---------------------------------------------------------------- receiving

    /// <summary>Opus payload received from a remote voice (identified by the RTP packet's SSRC).</summary>
    public void OnRemotePacket(uint ssrc, byte[] opus)
    {
        if (opus.Length == 0) return;
        Voice voice;
        lock (_voices)
        {
            if (!_voices.TryGetValue(ssrc, out voice!))
            {
                voice = new Voice();
                _voices[ssrc] = voice;
                _mixer.AddMixerInput(voice.Buffer.ToSampleProvider());
            }
        }

        Span<short> pcm = stackalloc short[MaxDecodeSamples];
        int n;
        try { n = voice.Decoder.Decode(opus, pcm, MaxDecodeSamples, false); }
        catch (Exception) { return; } // corrupt packet: skip it
        if (n <= 0) return;

        var bytes = new byte[n * 2];
        double sumSquares = 0;
        for (int i = 0; i < n; i++)
        {
            bytes[2 * i] = (byte)pcm[i];
            bytes[2 * i + 1] = (byte)(pcm[i] >> 8);
            sumSquares += (double)pcm[i] * pcm[i];
        }
        voice.Buffer.AddSamples(bytes, 0, bytes.Length);
        RemoteLevel?.Invoke(ssrc, Level(sumSquares, n));
    }

    private static float Level(double sumSquares, int samples)
    {
        var rms = Math.Sqrt(sumSquares / samples) / short.MaxValue;
        return (float)Math.Clamp(rms * 4, 0, 1); // rough perceptual scaling
    }

    public void Dispose()
    {
        try { _mic.StopRecording(); } catch { }
        _mic.Dispose();
        try { _speaker.Stop(); } catch { }
        _speaker.Dispose();
    }

    private sealed class Voice
    {
        public IOpusDecoder Decoder { get; } = OpusCodecFactory.CreateDecoder(SampleRate, 1);

        public BufferedWaveProvider Buffer { get; } = new(new WaveFormat(SampleRate, 16, 1))
        {
            BufferDuration = TimeSpan.FromMilliseconds(600),
            DiscardOnBufferOverflow = true,
            ReadFully = true,
        };
    }
}

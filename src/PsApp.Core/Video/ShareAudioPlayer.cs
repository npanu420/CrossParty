using Concentus;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace PsApp.Core.Video;

/// <summary>
/// Screen share audio (the game sound): Opus 48 kHz stereo packets from the SFU
/// (SDP: opus/48000/2) -> PCM -> selected audio output.
/// </summary>
public sealed class ShareAudioPlayer : IDisposable
{
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int MaxFrame = SampleRate * 120 / 1000; // 120 ms, the longest possible Opus frame
    private static readonly string[] CaptureOutputNames =
    [
        "Steam Streaming Speakers", "VB-Audio", "Virtual Audio Cable", "VoiceMeeter", "Sonar - Stream",
    ];

    private readonly IOpusDecoder _decoder = OpusCodecFactory.CreateDecoder(SampleRate, Channels);
    private readonly BufferedWaveProvider _buffer = new(new WaveFormat(SampleRate, 16, Channels))
    {
        BufferDuration = TimeSpan.FromMilliseconds(800),
        DiscardOnBufferOverflow = true,
    };
    private readonly VolumeWaveProvider16 _gain;
    private readonly short[] _pcm = new short[MaxFrame * Channels];
    private readonly byte[] _pcmBytes = new byte[MaxFrame * Channels * sizeof(short)];
    private readonly object _lock = new();
    private IWavePlayer? _out;
    private MMDevice? _captureDevice;
    private float _volume = 1f;
    private bool _muted;

    public event Action<Exception>? PlaybackFailed;

    public ShareAudioPlayer() => _gain = new VolumeWaveProvider16(_buffer);

    public static List<(string Id, string Name)> GetCaptureOutputs()
    {
        using var devices = new MMDeviceEnumerator();
        var outputs = new List<(string Id, string Name)>();
        foreach (var endpoint in devices.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (endpoint)
                if (IsCaptureOutput(endpoint)) outputs.Add((endpoint.ID, endpoint.FriendlyName));
        }
        return outputs;
    }

    private static bool IsCaptureOutput(MMDevice endpoint) => CaptureOutputNames.Any(name =>
        endpoint.DeviceFriendlyName.Contains(name, StringComparison.OrdinalIgnoreCase) ||
        endpoint.FriendlyName.Contains(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Switches the output on the same stream. If the virtual output is missing, audio stays stopped.</summary>
    public void SetOutput(int outputDevice, string? captureDeviceId = null)
    {
        lock (_lock)
        {
            CloseOutput();
            try
            {
                if (captureDeviceId is not null)
                {
                    using var devices = new MMDeviceEnumerator();
                    _captureDevice = devices.GetDevice(captureDeviceId);
                    if (_captureDevice.State != DeviceState.Active || _captureDevice.DataFlow != DataFlow.Render ||
                        !IsCaptureOutput(_captureDevice))
                        throw new InvalidOperationException("Capture device unavailable.");
                    _out = new WasapiOut(_captureDevice, AudioClientShareMode.Shared, true, 120);
                }
                else
                {
                    _out = new WaveOutEvent { DeviceNumber = outputDevice, DesiredLatency = 150, NumberOfBuffers = 3 };
                }
                _out.PlaybackStopped += OnPlaybackStopped;
                _out.Init(_gain);
                _out.Play();
            }
            catch
            {
                CloseOutput();
                throw;
            }
        }
    }

    public float Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0f, 1f);
            _gain.Volume = _muted ? 0f : _volume;
        }
    }

    public bool Muted
    {
        get => _muted;
        set
        {
            _muted = value;
            _gain.Volume = _muted ? 0f : _volume;
        }
    }

    /// <summary>Opus payload of an RTP audio packet.</summary>
    public void Feed(byte[] opus)
    {
        if (opus.Length == 0) return;
        lock (_lock)
        {
            if (_out is null) return;
            int samplesPerChannel;
            try { samplesPerChannel = _decoder.Decode(opus, _pcm, MaxFrame, false); }
            catch (Exception) { return; } // corrupt packet: skip it
            if (samplesPerChannel <= 0) return;
            var total = samplesPerChannel * Channels;
            var length = total * sizeof(short);
            Buffer.BlockCopy(_pcm, 0, _pcmBytes, 0, length);
            _buffer.AddSamples(_pcmBytes, 0, length);
        }
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is { } error && ReferenceEquals(sender, Volatile.Read(ref _out)))
            PlaybackFailed?.Invoke(error);
    }

    private void CloseOutput()
    {
        var output = _out;
        _out = null;
        try
        {
            if (output is not null)
            {
                output.PlaybackStopped -= OnPlaybackStopped;
                output.Dispose();
            }
        }
        finally
        {
            _captureDevice?.Dispose();
            _captureDevice = null;
            _buffer.ClearBuffer();
        }
    }

    public void Dispose()
    {
        lock (_lock) CloseOutput();
    }
}

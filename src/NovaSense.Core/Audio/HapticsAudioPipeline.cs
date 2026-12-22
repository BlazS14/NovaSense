using Concentus;
using Concentus.Enums;
using NovaSense.Core.Logging;

namespace NovaSense.Core.Audio;

/// <summary>
/// Splits 48 kHz 4-channel 16-bit interleaved USB PCM ([spkL, spkR, hapL, hapR]) into:
/// - 3000 Hz stereo signed-byte DualSense Bluetooth haptics (16:1 boxcar averaging)
/// - 48 kHz stereo 10 ms 200-byte CELT Opus speaker frames via Concentus
/// Optional gentle 60 Hz / 160 Hz rumble hum synthesis mixes legacy motor rumble while streaming.
/// </summary>
public sealed class HapticsAudioPipeline
{
    public const int FramesPerTwoBlock = 1024; // 21.333 ms @ 48 kHz
    public const int OpusChunkFrames = 480;    // 10 ms @ 48 kHz
    public const int OpusPacketBytes = 200;
    public const int HapticsSamplesBytes = 128; // 64 stereo sbyte pairs
    private const int RingCapacityFrames = 48000 / 2; // 500 ms buffer

    private readonly object _lock = new();
    private readonly short[] _spkRing = new short[RingCapacityFrames * 2];
    private readonly short[] _hapRing = new short[RingCapacityFrames * 2];
    private int _spkWrite;
    private int _spkRead;
    private int _spkCount;
    private int _hapWrite;
    private int _hapRead;
    private int _hapCount;

    private readonly short[] _opusAccum = new short[OpusChunkFrames * 2 * 4];
    private int _opusAccumFrames;

    private readonly IOpusEncoder? _encoder;
    private long _lastAudioTicks;
    private long _lastSpeakerTicks;
    private double _rumblePhaseL;
    private double _rumblePhaseR;

    private volatile int _rumbleHeavy;
    private volatile int _rumbleLight;

    // Live 0..1 peak meters for Diagnostics VU bars and Audio-Reactive Lightbar
    private volatile float _hapPeakL;
    private volatile float _hapPeakR;
    private volatile float _spkPeakL;
    private volatile float _spkPeakR;

    public float HapticsPeakLeft => IsAudioActive ? _hapPeakL : 0f;
    public float HapticsPeakRight => IsAudioActive ? _hapPeakR : 0f;
    public float SpeakerPeakLeft => IsSpeakerActive ? _spkPeakL : 0f;
    public float SpeakerPeakRight => IsSpeakerActive ? _spkPeakR : 0f;
    public float CombinedEnergy => Math.Clamp(Math.Max((HapticsPeakLeft + HapticsPeakRight) * 0.5f, (SpeakerPeakLeft + SpeakerPeakRight) * 0.5f), 0f, 1f);

    public HapticsAudioPipeline()
    {
        try
        {
            _encoder = OpusCodecFactory.CreateEncoder(48000, 2, OpusApplication.OPUS_APPLICATION_RESTRICTED_LOWDELAY);
            _encoder.Bitrate = 160000;
            _encoder.UseVBR = false;
            _encoder.Complexity = 2;
        }
        catch (Exception ex)
        {
            NovaLog.Warn($"Opus encoder init failed (haptics-only mode): {ex.Message}");
            _encoder = null;
        }
    }

    public bool IsAudioActive =>
        Environment.TickCount64 - Interlocked.Read(ref _lastAudioTicks) < 280;

    public bool IsSpeakerActive =>
        _encoder != null &&
        Environment.TickCount64 - Interlocked.Read(ref _lastSpeakerTicks) < 180;

    public void SetLegacyRumble(byte heavy, byte light)
    {
        _rumbleHeavy = heavy;
        _rumbleLight = light;
    }

    public void PushInterleaved4ChPcm(ReadOnlySpan<byte> pcmBytes)
    {
        // Each 4-channel 16-bit frame is 8 bytes: [spkL, spkR, hapL, hapR].
        int frames = pcmBytes.Length / 8;
        if (frames <= 0)
            return;

        bool anyHap = false;
        bool anySpk = false;
        int maxSpkL = 0, maxSpkR = 0, maxHapL = 0, maxHapR = 0;

        lock (_lock)
        {
            for (int i = 0; i < frames; i++)
            {
                int off = i * 8;
                short spkL = BitConverter.ToInt16(pcmBytes.Slice(off, 2));
                short spkR = BitConverter.ToInt16(pcmBytes.Slice(off + 2, 2));
                short hapL = BitConverter.ToInt16(pcmBytes.Slice(off + 4, 2));
                short hapR = BitConverter.ToInt16(pcmBytes.Slice(off + 6, 2));

                if (spkL != 0 || spkR != 0) anySpk = true;
                if (hapL != 0 || hapR != 0) anyHap = true;

                int aSL = Math.Abs((int)spkL);
                int aSR = Math.Abs((int)spkR);
                int aHL = Math.Abs((int)hapL);
                int aHR = Math.Abs((int)hapR);
                if (aSL > maxSpkL) maxSpkL = aSL;
                if (aSR > maxSpkR) maxSpkR = aSR;
                if (aHL > maxHapL) maxHapL = aHL;
                if (aHR > maxHapR) maxHapR = aHR;

                PushSample(_spkRing, ref _spkWrite, ref _spkRead, ref _spkCount, spkL, spkR);
                PushSample(_hapRing, ref _hapWrite, ref _hapRead, ref _hapCount, hapL, hapR);
            }

            // Cap backlog to ~64 ms so wireless haptics stay snappy.
            const int maxBacklog = 3072;
            while (_hapCount > maxBacklog)
            {
                _hapRead = (_hapRead + 1) % RingCapacityFrames;
                _hapCount--;
            }
            while (_spkCount > maxBacklog)
            {
                _spkRead = (_spkRead + 1) % RingCapacityFrames;
                _spkCount--;
            }
        }

        _spkPeakL = MathF.Min(1f, maxSpkL / 26000f) * 0.45f + _spkPeakL * 0.55f;
        _spkPeakR = MathF.Min(1f, maxSpkR / 26000f) * 0.45f + _spkPeakR * 0.55f;
        _hapPeakL = MathF.Min(1f, maxHapL / 26000f) * 0.45f + _hapPeakL * 0.55f;
        _hapPeakR = MathF.Min(1f, maxHapR / 26000f) * 0.45f + _hapPeakR * 0.55f;

        long now = Environment.TickCount64;
        if (anyHap || anySpk)
            Interlocked.Exchange(ref _lastAudioTicks, now);
        if (anySpk)
            Interlocked.Exchange(ref _lastSpeakerTicks, now);
    }

    private static void PushSample(short[] ring, ref int write, ref int read, ref int count, short l, short r)
    {
        int idx = write * 2;
        ring[idx] = l;
        ring[idx + 1] = r;
        write = (write + 1) % RingCapacityFrames;
        if (count == RingCapacityFrames)
            read = (read + 1) % RingCapacityFrames;
        else
            count++;
    }

    public bool TryDequeueTwoBlockPacket(
        bool enableRumbleSynth,
        Span<sbyte> haptics128,
        Span<byte> opus1,
        Span<byte> opus2,
        out bool hasSpeaker)
    {
        hasSpeaker = false;
        haptics128[..HapticsSamplesBytes].Clear();

        int heavy = _rumbleHeavy;
        int light = _rumbleLight;
        bool needSynth = enableRumbleSynth && (heavy > 0 || light > 0);
        bool active = IsAudioActive;

        if (!active && !needSynth)
            return false;

        // Read 1024 stereo frames for haptics and speaker.
        Span<short> hapBlock = stackalloc short[FramesPerTwoBlock * 2];
        Span<short> spkBlock = stackalloc short[FramesPerTwoBlock * 2];
        hapBlock.Clear();
        spkBlock.Clear();

        int hapGot = 0;
        int spkGot = 0;

        lock (_lock)
        {
            while (hapGot < FramesPerTwoBlock && _hapCount > 0)
            {
                int idx = _hapRead * 2;
                hapBlock[hapGot * 2] = _hapRing[idx];
                hapBlock[hapGot * 2 + 1] = _hapRing[idx + 1];
                _hapRead = (_hapRead + 1) % RingCapacityFrames;
                _hapCount--;
                hapGot++;
            }
            while (spkGot < FramesPerTwoBlock && _spkCount > 0)
            {
                int idx = _spkRead * 2;
                spkBlock[spkGot * 2] = _spkRing[idx];
                spkBlock[spkGot * 2 + 1] = _spkRing[idx + 1];
                _spkRead = (_spkRead + 1) % RingCapacityFrames;
                _spkCount--;
                spkGot++;
            }
        }

        // Downsample 1024 stereo 48 kHz frames -> 64 stereo 3 kHz signed bytes (16:1 boxcar avg).
        double ampL = needSynth ? (heavy / 255.0) * 0.45 : 0.0;
        double ampR = needSynth ? (light / 255.0) * 0.45 : 0.0;
        const double stepL = 2.0 * Math.PI * 60.0 / 3000.0;
        const double stepR = 2.0 * Math.PI * 160.0 / 3000.0;

        for (int i = 0; i < 64; i++)
        {
            int sumL = 0;
            int sumR = 0;
            int baseFrame = i * 16;
            for (int j = 0; j < 16; j++)
            {
                sumL += hapBlock[(baseFrame + j) * 2];
                sumR += hapBlock[(baseFrame + j) * 2 + 1];
            }

            float fL = (sumL / (16.0f * 32768.0f)) * 1.15f;
            float fR = (sumR / (16.0f * 32768.0f)) * 1.15f;

            if (needSynth)
            {
                fL += (float)(Math.Sin(_rumblePhaseL) * ampL);
                fR += (float)(Math.Sin(_rumblePhaseR) * ampR);
                _rumblePhaseL = (_rumblePhaseL + stepL) % (2.0 * Math.PI);
                _rumblePhaseR = (_rumblePhaseR + stepR) % (2.0 * Math.PI);
            }

            haptics128[i * 2] = FloatToSByte(fL);
            haptics128[i * 2 + 1] = FloatToSByte(fR);
        }

        // Encode speaker PCM into two exact 200-byte CELT Opus frames (480 stereo samples each).
        if (IsSpeakerActive && _encoder != null)
        {
            for (int i = 0; i < FramesPerTwoBlock; i++)
            {
                int dst = (_opusAccumFrames + i) * 2;
                if (dst + 1 < _opusAccum.Length)
                {
                    _opusAccum[dst] = spkBlock[i * 2];
                    _opusAccum[dst + 1] = spkBlock[i * 2 + 1];
                }
            }
            _opusAccumFrames = Math.Min(_opusAccumFrames + FramesPerTwoBlock, _opusAccum.Length / 2);

            if (_opusAccumFrames >= OpusChunkFrames * 2)
            {
                bool ok1 = EncodeFixed200(_encoder, _opusAccum.AsSpan(0, OpusChunkFrames * 2), opus1);
                bool ok2 = EncodeFixed200(_encoder, _opusAccum.AsSpan(OpusChunkFrames * 2, OpusChunkFrames * 2), opus2);

                int remaining = _opusAccumFrames - OpusChunkFrames * 2;
                if (remaining > 0)
                {
                    Array.Copy(_opusAccum, OpusChunkFrames * 4, _opusAccum, 0, remaining * 2);
                }
                _opusAccumFrames = remaining;

                hasSpeaker = ok1 && ok2;
            }
        }
        else
        {
            _opusAccumFrames = 0;
        }

        return true;
    }

    private static bool EncodeFixed200(IOpusEncoder encoder, ReadOnlySpan<short> pcm480Stereo, Span<byte> outBuf)
    {
        try
        {
            outBuf[..OpusPacketBytes].Clear();
            // Concentus API encodes 480 stereo frames (960 shorts) directly into outBuf.
            int written = encoder.Encode(pcm480Stereo, OpusChunkFrames, outBuf, OpusPacketBytes);
            return written > 0 && written <= OpusPacketBytes;
        }
        catch
        {
            return false;
        }
    }

    private static sbyte FloatToSByte(float sample)
    {
        // Gentle tanh soft-clip prevents harsh digital wrapping on heavy dual haptics + rumble.
        float clipped = MathF.Tanh(sample);
        int q = (int)MathF.Round(clipped * 127.0f);
        return (sbyte)Math.Clamp(q, -127, 127);
    }
}

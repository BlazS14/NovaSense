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
    public const int SpeakerPrimeFrames = FramesPerTwoBlock + 512; // 1536 frames (32 ms) = 10.67 ms jitter cushion above 21.33 ms packet
    public const int OpusChunkFrames = 480;    // 10 ms @ 48 kHz
    public const int OpusPacketBytes = 200;
    public const int HapticsSamplesBytes = 128; // 64 stereo sbyte pairs
    /// <summary>
    /// 16-bit PCM silence gate (~-66 dBFS): ignores inaudible Windows WASAPI mixer dither (±1..±8 LSB)
    /// so Bluetooth radio TX drops completely to 0 kbps during idle menus/silence (prevents wireless mouse lag!).
    /// </summary>
    public const int SilenceThreshold = 16;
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
    private bool _spkPrimed;

    private readonly float[] _opusResampled = new float[OpusChunkFrames * 2 * 2]; // 960 stereo float frames (2 x 480)
    // Continuous 2-frame boundary history for click-free Catmull-Rom cubic 1024->960 resampling across packets
    private float _prevSpkL0, _prevSpkL1, _prevSpkR0, _prevSpkR1;
    private bool _hasPrevSpk;
    private long _lastSpkLeftSignalTicks;
    private long _lastSpkRightSignalTicks;

    private readonly IOpusEncoder? _encoder;
    private readonly IOpusDecoder? _micDecoder;
    private readonly object _micLock = new();
    private readonly short[] _micRing = new short[48000 / 2]; // 500 ms mono 48 kHz decoded BT mic ring
    private readonly short[] _micDecodeScratch = new short[OpusChunkFrames]; // 480 mono samples (10 ms)
    private int _micWrite;
    private int _micRead;
    private int _micCount;
    private bool _micPrimed;
    private long _lastMicPacketTicks;
    private volatile float _micPeak;
    public string? LastMicDecodeError { get; private set; }

    public float MicPeak => IsMicReceiving ? _micPeak : 0f;
    public bool IsMicReceiving => Environment.TickCount64 - Interlocked.Read(ref _lastMicPacketTicks) < 350;

    public void ResetMicBuffer()
    {
        lock (_micLock)
        {
            _micWrite = 0;
            _micRead = 0;
            _micCount = 0;
            _micPrimed = false;
        }
        _micPeak = 0f;
    }
    private long _lastAudioTicks;
    private long _lastNativeAudioTicks;
    private long _lastPushTicks;
    private long _lastSpeakerTicks;
    private long _testPulseStartTicks;
    private long _testPulseUntilTicks;
    private double _rumblePhaseL;
    private double _rumblePhaseR;
    private double _testPhase;

    private volatile int _rumbleHeavy;
    private volatile int _rumbleLight;

    // Live 0..1 peak meters for Diagnostics VU bars and Audio-Reactive Lightbar
    private volatile float _hapPeakL;
    private volatile float _hapPeakR;
    private volatile float _spkPeakL;
    private volatile float _spkPeakR;

    public float HapticsPeakLeft => IsAudioActive || IsTestPulseActive ? _hapPeakL : 0f;
    public float HapticsPeakRight => IsAudioActive || IsTestPulseActive ? _hapPeakR : 0f;
    public float SpeakerPeakLeft => IsSpeakerActive ? _spkPeakL : 0f;
    public float SpeakerPeakRight => IsSpeakerActive ? _spkPeakR : 0f;
    public float CombinedEnergy => Math.Clamp(Math.Max((HapticsPeakLeft + HapticsPeakRight) * 0.5f, (SpeakerPeakLeft + SpeakerPeakRight) * 0.5f), 0f, 1f);

    public bool IsTestPulseActive => Environment.TickCount64 < Interlocked.Read(ref _testPulseUntilTicks);

    public void TriggerTestPulse(int durationMs = 450)
    {
        long now = Environment.TickCount64;
        Interlocked.Exchange(ref _testPulseStartTicks, now);
        Interlocked.Exchange(ref _testPulseUntilTicks, now + Math.Clamp(durationMs, 100, 2000));
    }

    public HapticsAudioPipeline()
    {
        try
        {
            _encoder = OpusCodecFactory.CreateEncoder(48000, 2, OpusApplication.OPUS_APPLICATION_RESTRICTED_LOWDELAY);
            _encoder.ExpertFrameDuration = OpusFramesize.OPUS_FRAMESIZE_10_MS;
            _encoder.Bitrate = OpusPacketBytes * 8 * 100; // Exact 160 kbps -> 200 bytes per 10 ms frame
            _encoder.UseVBR = false;
            _encoder.UseConstrainedVBR = false;
            _encoder.ForceMode = OpusMode.MODE_CELT_ONLY;
            _encoder.Bandwidth = OpusBandwidth.OPUS_BANDWIDTH_FULLBAND;
            _encoder.Complexity = 5; // Clean PC-grade CELT speech quality (<0.1% CPU)
        }
        catch (Exception ex)
        {
            NovaLog.Warn($"Opus encoder init failed (haptics-only mode): {ex.Message}");
            _encoder = null;
        }

        try
        {
            _micDecoder = OpusCodecFactory.CreateDecoder(48000, 1);
        }
        catch (Exception ex)
        {
            NovaLog.Warn($"Opus mic decoder init failed: {ex.Message}");
            _micDecoder = null;
        }
    }

    public bool IsAudioActive =>
        Environment.TickCount64 - Interlocked.Read(ref _lastAudioTicks) < 400;

    public bool HasLegacyRumble => _rumbleHeavy > 0 || _rumbleLight > 0;

    /// <summary>
    /// True while a game is actively streaming native 4-channel USB DualSense haptics/speaker audio
    /// (used to auto-pause WASAPI loopback Audio-to-Haptics so native DualSense games are never mixed).
    /// </summary>
    public bool IsNativeAudioActive =>
        Environment.TickCount64 - Interlocked.Read(ref _lastNativeAudioTicks) < 500;

    public bool IsSpeakerActive =>
        _encoder != null &&
        Environment.TickCount64 - Interlocked.Read(ref _lastSpeakerTicks) < 1800;

    public void SetLegacyRumble(byte heavy, byte light)
    {
        _rumbleHeavy = heavy;
        _rumbleLight = light;
    }

    /// <summary>
    /// Decodes a 71-byte Bluetooth 0x31 Opus microphone frame (48 kHz mono, 10 ms = 480 samples)
    /// into the wireless microphone ring buffer for USB ISO IN (EP 0x82) capture.
    /// </summary>
    public bool PushBluetoothMicOpus(ReadOnlySpan<byte> opusFrame71)
    {
        if (_micDecoder == null || opusFrame71.IsEmpty)
            return false;

        try
        {
            int decoded;
            int maxAbs = 0;
            lock (_micLock)
            {
                decoded = _micDecoder.Decode(opusFrame71, _micDecodeScratch, OpusChunkFrames, false);
                if (decoded <= 0)
                    return false;

                int cap = _micRing.Length;
                for (int i = 0; i < decoded; i++)
                {
                    short s = _micDecodeScratch[i];
                    int a = Math.Abs((int)s);
                    if (a > maxAbs) maxAbs = a;
                    _micRing[_micWrite] = s;
                    _micWrite = (_micWrite + 1) % cap;
                    if (_micCount == cap)
                        _micRead = (_micRead + 1) % cap;
                    else
                        _micCount++;
                }

                // Cap mic backlog to ~80 ms (3840 samples) for crisp low-latency voice chat
                const int maxMicBacklog = 3840;
                while (_micCount > maxMicBacklog)
                {
                    _micRead = (_micRead + 1) % cap;
                    _micCount--;
                }
                if (!_micPrimed && _micCount >= OpusChunkFrames * 2) // 20 ms jitter cushion before playout starts
                    _micPrimed = true;
            }

            _micPeak = MathF.Min(1f, maxAbs / 24000f) * 0.45f + _micPeak * 0.55f;
            Interlocked.Exchange(ref _lastMicPacketTicks, Environment.TickCount64);
            return true;
        }
        catch (Exception ex)
        {
            LastMicDecodeError = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Fills a USB ISO IN (EP 0x82) 2-channel 16-bit 48 kHz PCM buffer from decoded Bluetooth DualSense mic frames.
    /// Outputs clean silence when muted or when no microphone frames are queued.
    /// </summary>
    public void ReadMicPcmStereo16(Span<byte> dstStereo16, bool muted)
    {
        dstStereo16.Clear();
        if (muted || dstStereo16.Length < 4)
            return;

        int frames = dstStereo16.Length / 4;
        lock (_micLock)
        {
            if (!_micPrimed || _micCount <= 0)
            {
                if (_micCount == 0 && !IsMicReceiving)
                    _micPrimed = false;
                return;
            }

            int cap = _micRing.Length;
            int take = Math.Min(frames, _micCount);
            for (int i = 0; i < take; i++)
            {
                short sample = _micRing[_micRead];
                _micRead = (_micRead + 1) % cap;
                _micCount--;
                int off = i * 4;
                System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(dstStereo16.Slice(off, 2), sample);
                System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(dstStereo16.Slice(off + 2, 2), sample);
            }
        }
    }

    public void FlushPlaybackOnUsbClose()
    {
        lock (_lock)
        {
            _hapCount = 0;
            _hapRead = _hapWrite;
            _spkCount = 0;
            _spkRead = _spkWrite;
            _spkPrimed = false;
            _hasPrevSpk = false;
        }
        _spkPeakL = 0f;
        _spkPeakR = 0f;
        _hapPeakL = 0f;
        _hapPeakR = 0f;
        Interlocked.Exchange(ref _lastSpeakerTicks, 0);
        Interlocked.Exchange(ref _lastSpkLeftSignalTicks, 0);
        Interlocked.Exchange(ref _lastSpkRightSignalTicks, 0);
        Interlocked.Exchange(ref _lastAudioTicks, 0);
        Interlocked.Exchange(ref _lastNativeAudioTicks, 0);
    }

    /// <summary>
    /// Converts a 0..100% controller speaker volume setting into a smooth perceptual linear multiplier (0.0..1.0).
    /// </summary>
    public static float SpeakerVolumePercentToLinear(int speakerVolumePercent)
    {
        int clamped = Math.Clamp(speakerVolumePercent, 0, 100);
        if (clamped <= 0) return 0f;
        if (clamped >= 100) return 1f;
        return MathF.Pow(clamped / 100f, 1.4f);
    }

    public void PushInterleaved4ChPcm(ReadOnlySpan<byte> pcmBytes, float speakerGainLinear = 1.0f)
    {
        // Each 4-channel 16-bit frame is 8 bytes: [spkL, spkR, hapL, hapR].
        // Windows UAC1 Unit 2 playback volume/mute scales ONLY Channels 0-1 (Speaker/Headset)
        // and NEVER touches Channels 2-3 (HD Haptics), so lowering Windows speaker volume never weakens haptics!
        int frames = pcmBytes.Length / 8;
        if (frames <= 0)
            return;

        float spkGain = Math.Clamp(speakerGainLinear, 0f, 1f);
        bool scaleSpk = spkGain < 0.999f;

        bool anyHap = false;
        bool anySpk = false;
        int maxSpkL = 0, maxSpkR = 0, maxHapL = 0, maxHapR = 0;

        // Fast pre-scan: while audio is idle, do NOT fill the ring buffer with 80ms of dead zeros
        // from silent Windows usbaudio.sys URBs (otherwise real impacts get queued behind 80ms of stale silence!).
        for (int i = 0; i < frames; i++)
        {
            int off = i * 8;
            short spkL = BitConverter.ToInt16(pcmBytes.Slice(off, 2));
            short spkR = BitConverter.ToInt16(pcmBytes.Slice(off + 2, 2));
            short hapL = BitConverter.ToInt16(pcmBytes.Slice(off + 4, 2));
            short hapR = BitConverter.ToInt16(pcmBytes.Slice(off + 6, 2));

            if (scaleSpk)
            {
                spkL = (short)Math.Clamp((int)MathF.Round(spkL * spkGain), short.MinValue, short.MaxValue);
                spkR = (short)Math.Clamp((int)MathF.Round(spkR * spkGain), short.MinValue, short.MaxValue);
            }

            int aSL = Math.Abs((int)spkL);
            int aSR = Math.Abs((int)spkR);
            int aHL = Math.Abs((int)hapL);
            int aHR = Math.Abs((int)hapR);
            if (aSL >= SilenceThreshold || aSR >= SilenceThreshold) anySpk = true;
            if (aHL >= SilenceThreshold || aHR >= SilenceThreshold) anyHap = true;
            if (aSL > maxSpkL) maxSpkL = aSL;
            if (aSR > maxSpkR) maxSpkR = aSR;
            if (aHL > maxHapL) maxHapL = aHL;
            if (aHR > maxHapR) maxHapR = aHR;
        }

        if (!anyHap && !anySpk && !IsAudioActive)
        {
            lock (_lock)
            {
                _hapCount = 0;
                _hapRead = _hapWrite;
                _spkCount = 0;
                _spkRead = _spkWrite;
                _spkPrimed = false;
                _hasPrevSpk = false;
            }
            _spkPeakL *= 0.5f;
            _spkPeakR *= 0.5f;
            _hapPeakL *= 0.5f;
            _hapPeakR *= 0.5f;
            return;
        }

        lock (_lock)
        {
            for (int i = 0; i < frames; i++)
            {
                int off = i * 8;
                short spkL = BitConverter.ToInt16(pcmBytes.Slice(off, 2));
                short spkR = BitConverter.ToInt16(pcmBytes.Slice(off + 2, 2));
                short hapL = BitConverter.ToInt16(pcmBytes.Slice(off + 4, 2));
                short hapR = BitConverter.ToInt16(pcmBytes.Slice(off + 6, 2));

                if (scaleSpk)
                {
                    spkL = (short)Math.Clamp((int)MathF.Round(spkL * spkGain), short.MinValue, short.MaxValue);
                    spkR = (short)Math.Clamp((int)MathF.Round(spkR * spkGain), short.MinValue, short.MaxValue);
                }

                PushSample(_spkRing, ref _spkWrite, ref _spkRead, ref _spkCount, spkL, spkR);
                PushSample(_hapRing, ref _hapWrite, ref _hapRead, ref _hapCount, hapL, hapR);
            }

            // Cap backlog to ~85 ms (~4 two-block packets) so OS jitter never drops audio while staying snappy.
            const int maxBacklog = 4096;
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
        Interlocked.Exchange(ref _lastPushTicks, now);
        if (anyHap || anySpk)
        {
            Interlocked.Exchange(ref _lastAudioTicks, now);
            Interlocked.Exchange(ref _lastNativeAudioTicks, now);
        }
        if (anySpk)
            Interlocked.Exchange(ref _lastSpeakerTicks, now);
        if (maxSpkL >= 24)
            Interlocked.Exchange(ref _lastSpkLeftSignalTicks, now);
        if (maxSpkR >= 24)
            Interlocked.Exchange(ref _lastSpkRightSignalTicks, now);
    }

    /// <summary>
    /// Feeds stereo 48 kHz bass/impact frames from WASAPI Loopback Audio-to-Haptics mode.
    /// Automatically yields whenever a game streams native 4-channel DualSense USB audio!
    /// </summary>
    public void PushLoopbackHapticsStereo(ReadOnlySpan<short> stereo48k, int frameCount, float loopbackGain = 1.0f)
    {
        if (frameCount <= 0 || IsNativeAudioActive)
            return;

        float g = Math.Clamp(loopbackGain, 0.25f, 3.0f);
        bool anyHap = false;
        int maxL = 0, maxR = 0;

        lock (_lock)
        {
            for (int i = 0; i < frameCount; i++)
            {
                short l = (short)Math.Clamp((int)MathF.Round(stereo48k[i * 2] * g), short.MinValue, short.MaxValue);
                short r = (short)Math.Clamp((int)MathF.Round(stereo48k[i * 2 + 1] * g), short.MinValue, short.MaxValue);
                int aL = Math.Abs((int)l);
                int aR = Math.Abs((int)r);
                if (aL > 90 || aR > 90) anyHap = true;
                if (aL > maxL) maxL = aL;
                if (aR > maxR) maxR = aR;
                PushSample(_hapRing, ref _hapWrite, ref _hapRead, ref _hapCount, l, r);
            }

            const int maxBacklog = 3840;
            while (_hapCount > maxBacklog)
            {
                _hapRead = (_hapRead + 1) % RingCapacityFrames;
                _hapCount--;
            }
        }

        _hapPeakL = MathF.Min(1f, maxL / 26000f) * 0.45f + _hapPeakL * 0.55f;
        _hapPeakR = MathF.Min(1f, maxR / 26000f) * 0.45f + _hapPeakR * 0.55f;

        long now = Environment.TickCount64;
        Interlocked.Exchange(ref _lastPushTicks, now);
        if (anyHap)
            Interlocked.Exchange(ref _lastAudioTicks, now);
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
        out bool hasSpeaker,
        float hapticsGain = 1.00f,
        bool headphonesPlugged = false)
    {
        hasSpeaker = false;
        haptics128[..HapticsSamplesBytes].Clear();

        long now = Environment.TickCount64;
        int heavy = _rumbleHeavy;
        int light = _rumbleLight;
        bool needSynth = enableRumbleSynth && (heavy > 0 || light > 0);
        bool testActive = now < Interlocked.Read(ref _testPulseUntilTicks);
        bool active = IsAudioActive;

        if (!active && !needSynth && !testActive)
            return false;

        // Read 1024 stereo frames for haptics and speaker.
        Span<short> hapBlock = stackalloc short[FramesPerTwoBlock * 2];
        Span<short> spkBlock = stackalloc short[FramesPerTwoBlock * 2];
        hapBlock.Clear();
        spkBlock.Clear();

        int hapGot = 0;
        int spkGot = 0;
        bool speakerWanted = IsSpeakerActive && _encoder != null;
        bool spkReadyForEncode = false;
        bool spkWasTailFlush = false;
        float nextSpkL0 = 0f, nextSpkR0 = 0f, nextSpkL1 = 0f, nextSpkR1 = 0f;
        bool hasLookahead = false;

        lock (_lock)
        {
            long sincePushMs = now - Interlocked.Read(ref _lastPushTicks);
            // When streaming real USB audio (and not generating synth/test pulses), wait until a full
            // 1024-frame (21.33 ms) block has buffered — and when speaker audio starts from idle, prime
            // to 1536 frames (32 ms = 10.67 ms jitter cushion) so 10 ms USB URBs NEVER run the speaker dry!
            // Only tail-flush when the game truly stopped pushing URBs (>= 45 ms for speaker, >= 28 ms haptics-only).
            if (active && !needSynth && !testActive)
            {
                bool spkTailFlush = sincePushMs >= 45;
                bool hapTailFlush = sincePushMs >= (speakerWanted ? 45 : 28);

                if (speakerWanted)
                {
                    if (!_spkPrimed)
                    {
                        if (_spkCount < SpeakerPrimeFrames && !spkTailFlush)
                            return false;
                        if (_spkCount > 0)
                            _spkPrimed = true;
                    }
                    else if (_spkCount < FramesPerTwoBlock && !spkTailFlush)
                    {
                        // Never pad half a speaker block with hard zeros mid-stream! Wait briefly for the next URB.
                        if (_hapCount < FramesPerTwoBlock)
                            return false;
                    }
                }
                else
                {
                    _spkPrimed = false;
                    if (_hapCount < FramesPerTwoBlock && (!hapTailFlush || _hapCount == 0))
                        return false;
                }
            }

            while (hapGot < FramesPerTwoBlock && _hapCount > 0)
            {
                int idx = _hapRead * 2;
                hapBlock[hapGot * 2] = _hapRing[idx];
                hapBlock[hapGot * 2 + 1] = _hapRing[idx + 1];
                _hapRead = (_hapRead + 1) % RingCapacityFrames;
                _hapCount--;
                hapGot++;
            }

            if (speakerWanted)
            {
                bool spkTailFlush = sincePushMs >= 45;
                if (_spkCount >= FramesPerTwoBlock)
                {
                    while (spkGot < FramesPerTwoBlock && _spkCount > 0)
                    {
                        int idx = _spkRead * 2;
                        spkBlock[spkGot * 2] = _spkRing[idx];
                        spkBlock[spkGot * 2 + 1] = _spkRing[idx + 1];
                        _spkRead = (_spkRead + 1) % RingCapacityFrames;
                        _spkCount--;
                        spkGot++;
                    }
                    spkReadyForEncode = true;
                    // Peek 2 lookahead frames from _spkRing so Catmull-Rom interpolation across the
                    // 1024->960 block boundary is 100% mathematically continuous with ZERO edge clamping!
                    if (_spkCount >= 1)
                    {
                        int la0 = _spkRead * 2;
                        nextSpkL0 = _spkRing[la0] * (1f / 32768f);
                        nextSpkR0 = _spkRing[la0 + 1] * (1f / 32768f);
                        int la1 = ((_spkRead + (_spkCount >= 2 ? 1 : 0)) % RingCapacityFrames) * 2;
                        nextSpkL1 = _spkRing[la1] * (1f / 32768f);
                        nextSpkR1 = _spkRing[la1 + 1] * (1f / 32768f);
                        hasLookahead = true;
                    }
                }
                else if (spkTailFlush && _spkCount > 0)
                {
                    while (spkGot < FramesPerTwoBlock && _spkCount > 0)
                    {
                        int idx = _spkRead * 2;
                        spkBlock[spkGot * 2] = _spkRing[idx];
                        spkBlock[spkGot * 2 + 1] = _spkRing[idx + 1];
                        _spkRead = (_spkRead + 1) % RingCapacityFrames;
                        _spkCount--;
                        spkGot++;
                    }
                    spkReadyForEncode = true;
                    spkWasTailFlush = true;
                    _spkPrimed = false;
                }
                else
                {
                    // Brief speaker starvation while haptics is still streaming: re-prime cleanly instead of emitting zeros!
                    _spkPrimed = false;
                }
            }
            else
            {
                // Keep _spkRing drained in sync while speaker is idle so stale silence never builds up
                int drop = Math.Min(_spkCount, FramesPerTwoBlock);
                _spkRead = (_spkRead + drop) % RingCapacityFrames;
                _spkCount -= drop;
                _spkPrimed = false;
            }
        }

        float gain = Math.Clamp(hapticsGain, 0.25f, 3.0f);
        float synthScale = Math.Clamp(gain, 0.5f, 1.8f);

        // Downsample 1024 stereo 48 kHz frames -> 64 stereo 3 kHz signed bytes (16:1 transient-preserving):
        // Blends 70% boxcar average with 30% signed peak per 16-sample window so sharp gunshots, footsteps,
        // and road textures retain crisp punch instead of being softened by pure boxcar low-pass droop.
        double ampL = needSynth ? (heavy / 255.0) * 0.82 * synthScale : 0.0;
        double ampR = needSynth ? (light / 255.0) * 0.82 * synthScale : 0.0;
        const double stepL = 2.0 * Math.PI * 58.0 / 3000.0;
        const double stepR = 2.0 * Math.PI * 155.0 / 3000.0;

        long testStart = Interlocked.Read(ref _testPulseStartTicks);
        long testEnd = Interlocked.Read(ref _testPulseUntilTicks);
        double testProgress = testActive && testEnd > testStart
            ? Math.Clamp((double)(now - testStart) / (testEnd - testStart), 0.0, 1.0)
            : 0.0;

        for (int i = 0; i < 64; i++)
        {
            int sumL = 0;
            int sumR = 0;
            int peakL = 0;
            int peakR = 0;
            int baseFrame = i * 16;
            for (int j = 0; j < 16; j++)
            {
                int sL = hapBlock[(baseFrame + j) * 2];
                int sR = hapBlock[(baseFrame + j) * 2 + 1];
                sumL += sL;
                sumR += sR;
                if (Math.Abs(sL) > Math.Abs(peakL)) peakL = sL;
                if (Math.Abs(sR) > Math.Abs(peakR)) peakR = sR;
            }

            float avgL = sumL / (16.0f * 32768.0f);
            float avgR = sumR / (16.0f * 32768.0f);
            float fL = (avgL * 0.70f + (peakL / 32768.0f) * 0.30f) * gain;
            float fR = (avgR * 0.70f + (peakR / 32768.0f) * 0.30f) * gain;

            if (needSynth)
            {
                // Dual-harmonic heavy punch (58 Hz + 116 Hz) on Left, crisp 155 Hz buzz on Right
                double waveL = Math.Sin(_rumblePhaseL) * 0.78 + Math.Sin(_rumblePhaseL * 2.0) * 0.22;
                fL += (float)(waveL * ampL);
                fR += (float)(Math.Sin(_rumblePhaseR) * ampR);
                _rumblePhaseL = (_rumblePhaseL + stepL) % (2.0 * Math.PI);
                _rumblePhaseR = (_rumblePhaseR + stepR) % (2.0 * Math.PI);
            }

            if (testActive)
            {
                // Punchy Left -> Right -> Both LRA test sweep scaled by user's HapticsGain
                double env = Math.Sin(testProgress * Math.PI);
                double freqHz = 125.0 - testProgress * 65.0; // 125 Hz -> 60 Hz visceral sweep
                _testPhase = (_testPhase + 2.0 * Math.PI * freqHz / 3000.0) % (2.0 * Math.PI);
                float pulse = (float)(Math.Sin(_testPhase) * env * 0.62 * gain);
                if (testProgress < 0.35) fL += pulse;
                else if (testProgress < 0.70) fR += pulse;
                else { fL += pulse; fR += pulse; }
                _hapPeakL = MathF.Min(1f, MathF.Abs(fL));
                _hapPeakR = MathF.Min(1f, MathF.Abs(fR));
            }

            haptics128[i * 2] = FloatToSByte(fL);
            haptics128[i * 2 + 1] = FloatToSByte(fR);
        }

        // Encode speaker PCM into two exact 200-byte CELT Fullband CBR Opus frames (480 stereo float samples each).
        // DualSense Bluetooth 0x39 packets carry 1024 USB 48kHz input frames (21.333 ms) paired with 960 Opus
        // samples (2 x 480) played at 45 kHz across that exact 21.333 ms slot! Continuous lookahead Catmull-Rom
        // cubic interpolation in float32 locks speaker audio 1:1 to the hardware clock with ZERO edge clicks.
        if (spkReadyForEncode && _encoder != null)
        {
            // Smooth 32-sample linear fade-out on genuine end-of-stream tail flush so the speaker never clicks!
            if (spkWasTailFlush && spkGot > 0 && spkGot < FramesPerTwoBlock)
            {
                int fadeLen = Math.Min(32, spkGot);
                int start = spkGot - fadeLen;
                for (int i = 0; i < fadeLen; i++)
                {
                    float g = 1.0f - (float)(i + 1) / (fadeLen + 1);
                    int idx = (start + i) * 2;
                    spkBlock[idx] = (short)MathF.Round(spkBlock[idx] * g);
                    spkBlock[idx + 1] = (short)MathF.Round(spkBlock[idx + 1] * g);
                }
            }

            // Convert to float32 [-1, 1] and apply hysteresis-stable mono mirroring ONLY when a game sends
            // exclusively single-channel mono speaker audio (e.g. Ch 1 only) for > 600 ms on the internal speaker.
            Span<float> spkFloat = stackalloc float[FramesPerTwoBlock * 2];
            bool leftRecentlyActive = (now - Interlocked.Read(ref _lastSpkLeftSignalTicks)) < 600;
            bool rightRecentlyActive = (now - Interlocked.Read(ref _lastSpkRightSignalTicks)) < 600;
            bool mirrorRtoL = !headphonesPlugged && !leftRecentlyActive && rightRecentlyActive;
            bool mirrorLtoR = !headphonesPlugged && !rightRecentlyActive && leftRecentlyActive;

            const float inv32768 = 1f / 32768f;
            for (int i = 0; i < FramesPerTwoBlock; i++)
            {
                float l = spkBlock[i * 2] * inv32768;
                float r = spkBlock[i * 2 + 1] * inv32768;
                if (mirrorRtoL) l = r;
                else if (mirrorLtoR) r = l;
                spkFloat[i * 2] = l;
                spkFloat[i * 2 + 1] = r;
            }
            if (hasLookahead)
            {
                if (mirrorRtoL) { nextSpkL0 = nextSpkR0; nextSpkL1 = nextSpkR1; }
                else if (mirrorLtoR) { nextSpkR0 = nextSpkL0; nextSpkR1 = nextSpkL1; }
            }
            else
            {
                nextSpkL0 = nextSpkL1 = spkFloat[(FramesPerTwoBlock - 1) * 2];
                nextSpkR0 = nextSpkR1 = spkFloat[(FramesPerTwoBlock - 1) * 2 + 1];
            }

            const int outFrames = OpusChunkFrames * 2; // 960
            const double ratio = (double)FramesPerTwoBlock / outFrames; // 1024 / 960 = 16 / 15

            float pL0 = _hasPrevSpk ? _prevSpkL0 : spkFloat[0];
            float pL1 = _hasPrevSpk ? _prevSpkL1 : spkFloat[0];
            float pR0 = _hasPrevSpk ? _prevSpkR0 : spkFloat[1];
            float pR1 = _hasPrevSpk ? _prevSpkR1 : spkFloat[1];

            for (int o = 0; o < outFrames; o++)
            {
                double srcPos = o * ratio;
                int idx = (int)srcPos;
                float t = (float)(srcPos - idx);

                float l0 = GetSpkSample(spkFloat, idx - 1, 0, pL0, pL1, nextSpkL0, nextSpkL1);
                float l1 = GetSpkSample(spkFloat, idx,     0, pL0, pL1, nextSpkL0, nextSpkL1);
                float l2 = GetSpkSample(spkFloat, idx + 1, 0, pL0, pL1, nextSpkL0, nextSpkL1);
                float l3 = GetSpkSample(spkFloat, idx + 2, 0, pL0, pL1, nextSpkL0, nextSpkL1);

                float r0 = GetSpkSample(spkFloat, idx - 1, 1, pR0, pR1, nextSpkR0, nextSpkR1);
                float r1 = GetSpkSample(spkFloat, idx,     1, pR0, pR1, nextSpkR0, nextSpkR1);
                float r2 = GetSpkSample(spkFloat, idx + 1, 1, pR0, pR1, nextSpkR0, nextSpkR1);
                float r3 = GetSpkSample(spkFloat, idx + 2, 1, pR0, pR1, nextSpkR0, nextSpkR1);

                _opusResampled[o * 2] = CatmullRomFloat(l0, l1, l2, l3, t);
                _opusResampled[o * 2 + 1] = CatmullRomFloat(r0, r1, r2, r3, t);
            }

            _prevSpkL0 = spkFloat[(FramesPerTwoBlock - 2) * 2];
            _prevSpkR0 = spkFloat[(FramesPerTwoBlock - 2) * 2 + 1];
            _prevSpkL1 = spkFloat[(FramesPerTwoBlock - 1) * 2];
            _prevSpkR1 = spkFloat[(FramesPerTwoBlock - 1) * 2 + 1];
            _hasPrevSpk = !spkWasTailFlush;

            bool ok1 = EncodeFixed200(_encoder, _opusResampled.AsSpan(0, OpusChunkFrames * 2), opus1);
            bool ok2 = EncodeFixed200(_encoder, _opusResampled.AsSpan(OpusChunkFrames * 2, OpusChunkFrames * 2), opus2);
            hasSpeaker = ok1 && ok2;
        }
        else if (!speakerWanted)
        {
            _hasPrevSpk = false;
        }

        return true;
    }

    private static float GetSpkSample(ReadOnlySpan<float> spkBlock, int frameIdx, int ch, float prev0, float prev1, float next0, float next1)
    {
        if (frameIdx == -2) return prev0;
        if (frameIdx == -1) return prev1;
        if (frameIdx < 0) return spkBlock[ch];
        if (frameIdx == FramesPerTwoBlock) return next0;
        if (frameIdx >= FramesPerTwoBlock + 1) return next1;
        return spkBlock[frameIdx * 2 + ch];
    }

    private static float CatmullRomFloat(float y0, float y1, float y2, float y3, float t)
    {
        float t2 = t * t;
        float t3 = t2 * t;
        float v = 0.5f * (
            (2f * y1) +
            (-y0 + y2) * t +
            (2f * y0 - 5f * y1 + 4f * y2 - y3) * t2 +
            (-y0 + 3f * y1 - 3f * y2 + y3) * t3);
        return float.IsFinite(v) ? Math.Clamp(v, -1f, 1f) : 0f;
    }

    private static bool EncodeFixed200(IOpusEncoder encoder, ReadOnlySpan<float> pcm480Stereo, Span<byte> outBuf)
    {
        try
        {
            outBuf[..OpusPacketBytes].Clear();
            // Concentus API encodes 480 stereo float frames (960 floats) directly into an exact 200-byte CBR Opus frame.
            int written = encoder.Encode(pcm480Stereo, OpusChunkFrames, outBuf, OpusPacketBytes);
            return written == OpusPacketBytes;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Linear-core soft-knee limiter: 100% transparent up to ±0.85 so normal and strong haptic
    /// impacts deliver full voice-coil energy (no global tanh attenuation), then smoothly saturates
    /// peaks above 0.85 up to ±127 without digital wraparound.
    /// </summary>
    public static sbyte FloatToSByte(float sample)
    {
        float abs = MathF.Abs(sample);
        float limited;
        if (abs <= 0.85f)
        {
            limited = sample;
        }
        else
        {
            float sign = sample < 0f ? -1f : 1f;
            limited = sign * (0.85f + 0.15f * MathF.Tanh((abs - 0.85f) / 0.15f));
        }
        int q = (int)MathF.Round(limited * 127.0f);
        return (sbyte)Math.Clamp(q, -127, 127);
    }
}

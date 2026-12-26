namespace NovaSense.Core.Protocol;

/// <summary>
/// Builds Sony DualSense Bluetooth output reports with CRC-32 seed 0xA2:
/// - 0x31 (78B): state report (triggers, lightbar, player LEDs, mute LED, audio routing, rumble)
/// - 0x32 (142B): initial Bluetooth lightbar unlock state sub-block (tag 0x90, len 0x3F)
/// - 0x33 (206B): compact 2-block HD haptics-only report (saves 62% Bluetooth airtime for multi-pad!)
/// - 0x39 (547B): full 2-block HD haptics (128B @ 3 kHz) + 2x200B CELT Opus speaker frames
/// </summary>
public static class DualSenseBtPackets
{
    public const int BtStateReportLength = 78;
    public const int BtUnlock32Length = 142;
    public const int BtHapticsOnly32Length = 142;
    public const int BtCompactHaptics33Length = 206;
    public const int BtAudio39Length = 547;
    public const int HapticsBlockBytes = 64;     // 32 stereo sbyte pairs @ 3 kHz (10.666 ms)
    public const int HapticsTwoBlockBytes = 128; // 64 stereo sbyte pairs @ 3 kHz (21.333 ms)
    public const int OpusFrameBytes = 200;       // 10 ms CELT @ 160 kbps
    /// <summary>
    /// Maximum valid 7-bit controller-side audio buffer length (127 / 0x7F ≈ 32 ms) so Windows PC
    /// Bluetooth HCI/L2CAP jitter never starves the DualSense's internal Opus/haptics playback buffer.
    /// </summary>
    public const byte DefaultAudioBufferLength = 127;

    /// <summary>
    /// Builds a 142-byte Bluetooth 0x32 lightbar unlock packet (sub-block tag 0x90, len 0x3F).
    /// Sends valid_flag2 = 0x02 (LIGHTBAR_SETUP_CONTROL_ENABLE) and lightbar_setup = 0x02 (fade out
    /// default Bluetooth pairing blue) alongside the initial RGB and player LED mask so custom
    /// lightbar colors apply immediately after Bluetooth connection.
    /// </summary>
    public static byte[] BuildBt32LightbarUnlockReport(
        ref byte sequence,
        byte lightR,
        byte lightG,
        byte lightB,
        byte playerLedMask)
    {
        var pkt = new byte[BtUnlock32Length];
        pkt[0] = 0x32;
        pkt[1] = (byte)((sequence++ & 0x0F) << 4);
        pkt[2] = 0x90; // State sub-block tag
        pkt[3] = 0x3F; // Sub-block length (63 bytes)

        // Common DualSense state payload starts at pkt[4]:
        // NEVER set audio_control2 bit 0x08 or mic bits here (0x08 enables 100 Hz BT mic return packets!).
        // Explicitly write audio_control2 = 0x00 so any previously latched 0x08 bit is cleared on connect.
        pkt[4 + 0] = 0x00;          // valid_flag0
        pkt[4 + 1] = 0xD6;          // valid_flag1: 0x02 (power save) | 0x04 (lightbar RGB) | 0x10 (player LEDs) | 0x40 (full motor power) | 0x80 (audio_control2 reset)
        pkt[4 + 9] = 0x00;          // power_save_control: unmute haptics & audio
        pkt[4 + 36] = 0x00;         // reduce_motor_power: 0 dB (100% full actuator & trigger force)
        pkt[4 + 37] = 0x00;         // audio_control2: stock default (bit 0x08 explicitly 0!)
        pkt[4 + 38] = 0x02;         // valid_flag2: LIGHTBAR_SETUP_CONTROL_ENABLE
        pkt[4 + 41] = 0x02;         // lightbar_setup: fade out default BT blue / unlock host RGB
        pkt[4 + 42] = 0x00;         // led_brightness: high
        pkt[4 + 43] = playerLedMask;
        pkt[4 + 44] = lightR;
        pkt[4 + 45] = lightG;
        pkt[4 + 46] = lightB;

        Crc32DualSense.WriteOutputCrc(pkt);
        return pkt;
    }

    /// <summary>
    /// Computes DualSense output byte 36 (reduce_motor_power): low nibble (0..10) reduces body rumble,
    /// high nibble (0..10) reduces adaptive trigger force in 10% steps. Never touches body rumble nibble.
    /// </summary>
    public static byte ComputeTriggerMotorPowerByte(byte existingMotorPower, int triggerIntensityPercent)
    {
        int clamped = Math.Clamp(triggerIntensityPercent, 0, 100);
        int lowNibble = existingMotorPower & 0x0F;
        int gameTrigReduction = Math.Min((existingMotorPower >> 4) & 0x0F, 10);
        int userTrigReduction = clamped >= 100 ? 0 : Math.Min(((100 - clamped) * 10 + 50) / 100, 10);

        int combined = clamped >= 100
            ? gameTrigReduction
            : gameTrigReduction == 0
                ? userTrigReduction
                : Math.Min(((100 - clamped) * 10 + gameTrigReduction * clamped + 50) / 100, 10);

        return (byte)(lowNibble | (combined << 4));
    }

    /// <summary>
    /// Sends a silent speaker-route primer (audio_control=0x30, speaker_volume=0x00) immediately before
    /// switching onto the 3.5mm headphone jack route (0x00 + headphone_volume=0x7F) so DualSense BT firmware
    /// reliably re-arms the headphone DAC after plug-in or idle standby.
    /// </summary>
    public static byte[] BuildBt31HeadphonesPrimerReport(ref byte sequence)
    {
        var pkt = new byte[BtStateReportLength];
        pkt[0] = 0x31;
        pkt[1] = (byte)((sequence++ & 0x0F) << 4);
        pkt[2] = 0x10;
        pkt[3 + 0] = 0xA0; // valid_flag0: SPEAKER_VOLUME (0x20) | AUDIO_CONTROL (0x80)
        pkt[3 + 5] = 0x00; // speaker_volume = 0 (silent primer!)
        pkt[3 + 7] = 0x30; // audio_control = speaker path leg of re-arm toggle
        Crc32DualSense.WriteOutputCrc(pkt);
        return pkt;
    }

    /// <summary>
    /// Builds a 78-byte Bluetooth 0x31 state report from a 47-byte USB 0x02 payload (bytes 1..47).
    /// Supports lightbar RGB, player LEDs, Mute button orange LED (0=off, 1=solid, 2=pulse),
    /// adaptive trigger overrides, hardware trigger strength scaling, 3.5mm headset jack routing,
    /// Auto/Manual speaker amp gain, and voice-coil haptics unmuting while streaming.
    /// </summary>
    public static byte[] BuildBt31StateReport(
        ReadOnlySpan<byte> usbPayload47,
        ref byte sequence,
        bool hapticsStreaming,
        bool speakerActive,
        bool headphonesPlugged,
        byte lightR,
        byte lightG,
        byte lightB,
        byte playerLedMask,
        bool applyCustomLights,
        bool unlockLightbarSetup = false,
        byte? muteLedMode = null,
        byte playerLedBrightness = 0,
        bool updatePlayerLeds = true,
        bool updatePlayerLedBrightness = false,
        bool instantPlayerLeds = false,
        bool unlockAudioPower = true,
        bool micCaptureActive = false,
        int micVolumePercent = 100,
        bool headsetMicPlugged = false,
        bool headphonesOnlyAudio = false,
        bool speakerGainAuto = false,
        byte? gameSpeakerVolume = null,
        byte? gameAudioControl2 = null,
        int speakerManualGain = 2,
        int speakerVolumePercent = 100,
        bool closeSpeakerRoute = false,
        int adaptiveTriggerIntensityPercent = 100,
        bool updateTriggerMotorPower = false,
        bool updateEdgeProfileLock = false,
        bool blockEdgeProfileSwitching = false)
    {
        var pkt = new byte[BtStateReportLength];
        pkt[0] = 0x31;
        pkt[1] = (byte)((sequence++ & 0x0F) << 4);
        pkt[2] = 0x10;

        int copyLen = Math.Min(usbPayload47.Length, 63);
        usbPayload47[..copyLen].CopyTo(pkt.AsSpan(3));
        // Mask Bluetooth-unsafe microphone/audio-return bits from USB 0x02 payloads (0x40 mic vol, audio_control mic
        // routing bits 0..2, and audio_control2 bit 0x08).
        pkt[3 + 0] &= unchecked((byte)~0x40);
        pkt[3 + 7] &= unchecked((byte)~0x07);
        pkt[3 + 37] &= unchecked((byte)~0x08);

        // Ensure payload offsets match DualSense state struct starting at pkt[3]:
        // Assert power-save / motor power on unlock, stream transitions, or trigger intensity updates.
        if (unlockAudioPower || unlockLightbarSetup)
        {
            pkt[3 + 1] |= 0x42; // valid_flag1: POWER_SAVE (0x02) | MOTOR_POWER (0x40)
            pkt[3 + 9] &= unchecked((byte)~0x8C); // Clear HAPTICS(0x04)|AUDIO(0x08)|MUTE(0x80)
            pkt[3 + 36] = ComputeTriggerMotorPowerByte(0x00, adaptiveTriggerIntensityPercent);
        }
        else if (updateTriggerMotorPower)
        {
            pkt[3 + 1] &= unchecked((byte)~0x02);
            pkt[3 + 1] |= 0x40; // MOTOR_POWER_ENABLE
            pkt[3 + 36] = ComputeTriggerMotorPowerByte(pkt[3 + 36], adaptiveTriggerIntensityPercent);
        }
        else
        {
            // Never let a game's raw 0x02 payload re-enable power_save mute or clobber motor attenuation mid-stream
            pkt[3 + 1] &= unchecked((byte)~0x42);
        }

        if (hapticsStreaming)
        {
            // Clear compatible vibration / rumble emulation flags so voice-coil haptics + speaker stay unmuted.
            pkt[3 + 0] &= unchecked((byte)~0x03);
            pkt[3 + 38] &= unchecked((byte)~0x04);
            pkt[3 + 2] = 0; // light motor
            pkt[3 + 3] = 0; // heavy motor
        }

        if (speakerActive)
        {
            if (headphonesPlugged)
            {
                // Route stereo audio to 3.5mm headset jack with full headphone DAC volume (0x7F)!
                pkt[3 + 0] |= 0x90; // valid_flag0: HEADPHONE_VOLUME (0x10) | AUDIO_CONTROL (0x80)
                pkt[3 + 4] = 0x7F;  // headphone_volume = max (0x7F)
                pkt[3 + 7] = (byte)(pkt[3 + 7] & ~0x38); // output path 0x00 = headphones
                if (headphonesOnlyAudio)
                {
                    pkt[3 + 0] |= 0x20;
                    pkt[3 + 5] = 0x00; // keep internal speaker muted
                }
            }
            else if (headphonesOnlyAudio || speakerVolumePercent <= 0)
            {
                // Headphones-Only mode (while unplugged) or Speaker Volume set to 0%: keep internal speaker strictly silent!
                pkt[3 + 0] |= 0xA0;
                pkt[3 + 5] = 0x00;
                pkt[3 + 7] = (byte)(pkt[3 + 7] & ~0x38);
            }
            else
            {
                // Route audio to internal DualSense speaker (0x38 = speaker path + noise-cancel flag matching USB/DS5Dongle)
                // with Auto (honor game's speaker volume & preamp, falling back to Sony's clean +6 dB stock gain 0x02)
                // or Manual (1..7) gain!
                pkt[3 + 0] |= 0xA0; // valid_flag0: SPEAKER_VOLUME (0x20) | AUDIO_CONTROL (0x80)
                pkt[3 + 7] = (byte)((pkt[3 + 7] & ~0x38) | 0x38); // internal speaker path
                if (speakerGainAuto)
                {
                    pkt[3 + 5] = gameSpeakerVolume ?? (byte)0x64;
                    pkt[3 + 1] |= 0x80; // AUDIO_CONTROL2_ENABLE
                    byte autoPreGain = gameAudioControl2.HasValue
                        ? (byte)(gameAudioControl2.Value & ~0x08)
                        : (byte)0x02; // Clean +6 dB Sony stock default when game omits AUDIO_CONTROL2
                    pkt[3 + 37] = autoPreGain;
                }
                else
                {
                    pkt[3 + 5] = 0x64; // full speaker volume
                    pkt[3 + 1] |= 0x80; // AUDIO_CONTROL2_ENABLE
                    byte clampedGain = (byte)Math.Clamp(speakerManualGain, 1, 7);
                    pkt[3 + 37] = (byte)((pkt[3 + 37] & ~0x0F) | clampedGain);
                }
            }
        }
        else if (closeSpeakerRoute)
        {
            // Cleanly close internal speaker amp route when playback stops so the speaker doesn't stay biased open.
            pkt[3 + 0] |= 0xA0; // SPEAKER_VOLUME | AUDIO_CONTROL
            pkt[3 + 5] = 0x00;
            pkt[3 + 7] = (byte)(pkt[3 + 7] & ~0x38);
        }

        if (micCaptureActive)
        {
            // Enable DualSense Bluetooth microphone capture (48 kHz Opus frames arrive on BT 0x31 with byte1 bit 0x02,
            // safely isolated from HID controller input!). Select headset mic (0x02) ONLY when a TRRS headset mic is
            // actually detected (status bit 0x02), so TRS headphone-only plugs keep the built-in mic array active!
            int clampedPct = Math.Clamp(micVolumePercent, 0, 100);
            byte hwMicVol = (byte)((clampedPct * 0x30 + 50) / 100);
            pkt[3 + 0] |= 0xC0; // valid_flag0: MIC_VOLUME (0x40) | AUDIO_CONTROL (0x80)
            pkt[3 + 1] |= 0x02; // valid_flag1: POWER_SAVE_CONTROL (0x02)
            pkt[3 + 6] = hwMicVol;
            pkt[3 + 7] = (byte)((pkt[3 + 7] & ~0x03) | (headsetMicPlugged ? 0x02 : 0x01)); // 0x01=internal mic, 0x02=TRRS headset mic
            pkt[3 + 9] &= unchecked((byte)~0x9C); // ensure mic (0x10), audio (0x08), haptics (0x04), mute (0x80) stay unmuted
        }
        else if (unlockAudioPower)
        {
            // Explicitly mute controller mic in power_save_control when mic capture is inactive so BT duplex stays off cleanly.
            pkt[3 + 1] |= 0x02;
            pkt[3 + 6] = 0x00;
            pkt[3 + 9] |= 0x10; // MUTE_MICROPHONE
        }

        if (updateEdgeProfileLock)
        {
            // DualSense Edge (0x0DF2): valid_flag2 bit 0x40 enables profile-switching control;
            // byte 40 = 0x80 locks onboard Fn+Face profile switching, 0x00 allows normal switching.
            pkt[3 + 38] |= 0x40;
            pkt[3 + 40] = blockEdgeProfileSwitching ? (byte)0x80 : (byte)0x00;
        }

        if (muteLedMode.HasValue)
        {
            pkt[3 + 1] |= 0x01; // valid_flag1 bit 0 = MIC_MUTE_LED_CONTROL_ENABLE
            pkt[3 + 8] = muteLedMode.Value; // 0 = off, 1 = solid orange, 2 = pulsing orange
        }

        if (applyCustomLights)
        {
            // Flag byte 1 (pkt[4]): bit 2 (0x04) = RGB lightbar valid, bit 4 (0x10) = 5-LED player bar valid.
            // Explicitly clear bit 3 (0x08 = RESET_LEDS) so custom RGB is never reset.
            // Only assert bit 4 (0x10) on actual changes or slow heartbeat (with bit 0x20 instant flag set
            // so DualSense never restarts its fade-in blink animation!).
            byte f1 = (byte)((pkt[3 + 1] & ~0x18) | 0x04);
            if (updatePlayerLeds)
                f1 |= 0x10;
            pkt[3 + 1] = f1;

            if (unlockLightbarSetup)
            {
                pkt[3 + 38] |= 0x02; // valid_flag2: LIGHTBAR_SETUP_CONTROL_ENABLE
                pkt[3 + 41] = 0x02;  // lightbar_setup: fade out default BT blue / unlock host RGB
            }
            else
            {
                pkt[3 + 38] &= unchecked((byte)~0x02);
            }

            if (updatePlayerLedBrightness)
            {
                pkt[3 + 38] |= 0x01; // valid_flag2 bit 0: LED_BRIGHTNESS_CONTROL_ENABLE (hardware dimmer 0=High, 1=Med, 2=Low)
            }
            else
            {
                pkt[3 + 38] &= unchecked((byte)~0x01);
            }

            pkt[3 + 42] = (byte)Math.Clamp((int)playerLedBrightness, 0, 2);
            pkt[3 + 43] = (byte)((playerLedMask & 0x1F) | (instantPlayerLeds ? 0x20 : 0x00));
            pkt[3 + 44] = lightR;
            pkt[3 + 45] = lightG;
            pkt[3 + 46] = lightB;
        }

        Crc32DualSense.WriteOutputCrc(pkt);
        return pkt;
    }

    /// <summary>
    /// Builds a 142-byte Bluetooth 0x32 2-block HD haptics-only report (no Opus speaker bytes).
    /// Uses 74% LESS Bluetooth radio airtime than 547-byte 0x39 (53 kbps vs 205 kbps!), keeping
    /// Bluetooth &amp; 2.4 GHz wireless mice lag-free whenever only haptics are playing.
    /// </summary>
    public static byte[] BuildBt32HapticsOnlyReport(
        ref byte sequence,
        ref byte blockCounter,
        ReadOnlySpan<sbyte> haptics128,
        byte audioBufferLength = DefaultAudioBufferLength,
        bool micCaptureActive = false)
    {
        var pkt = new byte[BtHapticsOnly32Length];
        pkt[0] = 0x32;
        pkt[1] = (byte)((sequence++ & 0x0F) << 4);
        pkt[2] = 0x91; // audio control sub-packet (0x11 | 1<<7)
        pkt[3] = 0x04; // popcount(0x66)
        pkt[4] = micCaptureActive ? (byte)0x67 : (byte)0x66; // bit 0 = BT mic uplink
        byte bufLen = Math.Clamp(audioBufferLength, (byte)16, (byte)127);
        pkt[5] = bufLen;
        pkt[6] = bufLen;

        blockCounter = unchecked((byte)(blockCounter + 2));
        pkt[7] = blockCounter;

        // Haptics sub-block header: 0xD2 0x40 (2 blocks = 64 stereo samples = 128 bytes)
        pkt[8] = 0xD2;
        pkt[9] = 0x40;
        int hapLen = Math.Min(haptics128.Length, HapticsTwoBlockBytes);
        for (int i = 0; i < hapLen; i++)
            pkt[10 + i] = unchecked((byte)haptics128[i]);

        Crc32DualSense.WriteOutputCrc(pkt);
        return pkt;
    }

    /// <summary>
    /// Builds a compact 206-byte Bluetooth 0x33 2-block HD haptics-only report (no Opus speaker bytes).
    /// Reduces Bluetooth airtime by 62.4% compared to 0x39 (547B), enabling up to 5 simultaneous
    /// wireless DualSense controllers on a single Bluetooth adapter without input latency spikes.
    /// </summary>
    public static byte[] BuildBt33CompactHapticsReport(
        ref byte sequence,
        ref byte blockCounter,
        ReadOnlySpan<sbyte> haptics128,
        byte audioBufferLength = DefaultAudioBufferLength,
        bool micCaptureActive = false)
    {
        var pkt = new byte[BtCompactHaptics33Length];
        pkt[0] = 0x33;
        pkt[1] = (byte)((sequence++ & 0x0F) << 4);
        pkt[2] = 0x91;
        pkt[3] = 0x06;
        // Bit 0 (0x01) of DualSense 0x91 section mask controls Bluetooth microphone capture uplink (0x7F=ON, 0x7E=OFF)!
        pkt[4] = micCaptureActive ? (byte)0x7F : (byte)0x7E;
        byte bufLen = Math.Clamp(audioBufferLength, (byte)16, (byte)127);
        pkt[5] = bufLen;
        pkt[6] = bufLen;
        pkt[7] = bufLen;
        pkt[8] = bufLen;

        blockCounter = unchecked((byte)(blockCounter + 2));
        pkt[9] = blockCounter;

        // Haptics sub-block header: 0xD2 0x40 (64 stereo samples = 128 bytes)
        pkt[10] = 0xD2;
        pkt[11] = 0x40;
        int hapLen = Math.Min(haptics128.Length, HapticsTwoBlockBytes);
        for (int i = 0; i < hapLen; i++)
            pkt[12 + i] = unchecked((byte)haptics128[i]);

        Crc32DualSense.WriteOutputCrc(pkt);
        return pkt;
    }

    /// <summary>
    /// Builds a 547-byte Bluetooth 0x39 dual-block haptics + optional Opus speaker packet.
    /// Uses AudioBufferLength = 127 (0x7F, valid range 16..127) in pkt[5..8]
    /// so the controller's internal Opus &amp; haptics jitter buffer absorbs Windows PC BT jitter without static.
    /// </summary>
    public static byte[] BuildBt39AudioReport(
        ref byte sequence,
        ref byte blockCounter,
        ReadOnlySpan<sbyte> haptics128,
        ReadOnlySpan<byte> opusFrame1,
        ReadOnlySpan<byte> opusFrame2,
        bool speakerActive,
        bool headphonesPlugged,
        byte audioBufferLength = DefaultAudioBufferLength,
        bool micCaptureActive = false)
    {
        var pkt = new byte[BtAudio39Length];
        pkt[0] = 0x39;
        pkt[1] = (byte)((sequence++ & 0x0F) << 4);
        pkt[2] = 0x91;
        pkt[3] = 0x06;
        // Bit 0 (0x01) of DualSense 0x91 section mask controls Bluetooth microphone capture uplink (0x7F=ON, 0x7E=OFF).
        // Speaker and haptics both work cleanly with 0x7E; asserting 0x7F activates 100 Hz BT 0x31 Opus mic frames!
        pkt[4] = micCaptureActive ? (byte)0x7F : (byte)0x7E;
        byte bufLen = Math.Clamp(audioBufferLength, (byte)16, (byte)127);
        pkt[5] = bufLen;
        pkt[6] = bufLen;
        pkt[7] = bufLen;
        pkt[8] = bufLen;

        blockCounter = unchecked((byte)(blockCounter + 2));
        pkt[9] = blockCounter;

        // Haptics sub-block header: 0xD2 0x40 (64 stereo samples = 128 bytes)
        pkt[10] = 0xD2;
        pkt[11] = 0x40;
        int hapLen = Math.Min(haptics128.Length, HapticsTwoBlockBytes);
        for (int i = 0; i < hapLen; i++)
            pkt[12 + i] = unchecked((byte)haptics128[i]);

        if (speakerActive && !opusFrame1.IsEmpty && !opusFrame2.IsEmpty)
        {
            // Speaker sub-block tag: 0xD3 (internal speaker) or 0xD6 (3.5mm headset jack)
            pkt[140] = headphonesPlugged ? (byte)0xD6 : (byte)0xD3;
            pkt[141] = OpusFrameBytes;
            opusFrame1[..Math.Min(opusFrame1.Length, OpusFrameBytes)].CopyTo(pkt.AsSpan(142));
            opusFrame2[..Math.Min(opusFrame2.Length, OpusFrameBytes)].CopyTo(pkt.AsSpan(342));
        }

        Crc32DualSense.WriteOutputCrc(pkt);
        return pkt;
    }
}

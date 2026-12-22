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
    public const int BtCompactHaptics33Length = 206;
    public const int BtAudio39Length = 547;
    public const int HapticsBlockBytes = 64;     // 32 stereo sbyte pairs @ 3 kHz (10.666 ms)
    public const int HapticsTwoBlockBytes = 128; // 64 stereo sbyte pairs @ 3 kHz (21.333 ms)
    public const int OpusFrameBytes = 200;       // 10 ms CELT @ 160 kbps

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
        // valid_flag0 = 0xBD (bit 0=1, bit 1=0 exits legacy rumble emulation; sets headphone/speaker vol & audio_control; keeps BT mic OFF!)
        // valid_flag1 = 0xF7 (power_save + lightbar + player LEDs + haptics LPF + 0 dB motor power + audio_control2!)
        pkt[4 + 0] = 0xBD;          // valid_flag0 (no 0x40 mic vol)
        pkt[4 + 1] = 0xF7;          // valid_flag1
        pkt[4 + 2] = 0x00;          // motor_right
        pkt[4 + 3] = 0x00;          // motor_left
        pkt[4 + 4] = 0x64;          // headphone_volume: 100
        pkt[4 + 5] = 0x64;          // speaker_volume: 100
        pkt[4 + 6] = 0x00;          // mic_volume: off
        pkt[4 + 7] = 0x30;          // audio_control: speaker/haptics output routing only (mic bits 0..3 = 0 so BT mic doesn't flood 0x31!)
        pkt[4 + 8] = 0x00;          // mute_button_led
        pkt[4 + 9] = 0x10;          // power_save_control: unmute haptics & audio (bits 2,3=0), keep BT mic stream disabled (bit 4=1)
        pkt[4 + 36] = 0x00;         // reduce_motor_power: 0 dB (100% full actuator & trigger force)
        pkt[4 + 37] = 0x0A;         // audio_control2: 0x08 (haptics/speaker amp enable) | 0x02 (+6 dB preamp)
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
    /// Builds a 78-byte Bluetooth 0x31 state report from a 47-byte USB 0x02 payload (bytes 1..47).
    /// Supports lightbar RGB, player LEDs, Mute button orange LED (0=off, 1=solid, 2=pulse),
    /// adaptive trigger overrides, and voice-coil haptics unmuting while streaming.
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
        bool unlockAudioPower = true)
    {
        var pkt = new byte[BtStateReportLength];
        pkt[0] = 0x31;
        pkt[1] = (byte)((sequence++ & 0x0F) << 4);
        pkt[2] = 0x10;

        int copyLen = Math.Min(usbPayload47.Length, 47);
        usbPayload47[..copyLen].CopyTo(pkt.AsSpan(3));

        // Ensure payload offsets match DualSense state struct starting at pkt[3]:
        // Assert full audio/haptics DSP unlock (valid_flag0 audio bits, valid_flag1 0xE2 incl. AUDIO_CONTROL2,
        // audio_control=0x09, audio_control2=0x0A, power_save=0x00, reduce_motor_power=0x00) on unlock & stream transitions.
        if (unlockAudioPower || unlockLightbarSetup)
        {
            pkt[3 + 0] |= 0xB0; // valid_flag0: headphone vol (0x10) | speaker vol (0x20) | audio_control (0x80) — never 0x40 mic!
            pkt[3 + 1] |= 0xE2; // valid_flag1: POWER_SAVE (0x02) | HAPTICS_LPF (0x20) | MOTOR_POWER (0x40) | AUDIO_CONTROL2 (0x80)
            pkt[3 + 4] = 0x64;  // headphone_volume: 100
            pkt[3 + 5] = 0x64;  // speaker_volume: 100
            pkt[3 + 7] = headphonesPlugged ? (byte)0x00 : (byte)0x30; // audio_control: output routing only, mic bits = 0!
            pkt[3 + 9] = (byte)((pkt[3 + 9] & ~0x8C) | 0x10); // Clear HAPTICS(0x04)|AUDIO(0x08)|MUTE(0x80), keep DISABLE_MIC(0x10)
            pkt[3 + 36] = 0x00; // reduce_motor_power: 0 = full 100% rumble/haptics & trigger strength
            pkt[3 + 37] = 0x0A; // audio_control2: 0x08 (amp enable) | 0x02 (+6 dB preamp)
        }
        else
        {
            // Never let a game's raw 0x02 payload re-enable power_save mute or motor attenuation mid-stream
            pkt[3 + 1] &= unchecked((byte)~0x42);
        }

        if (hapticsStreaming)
        {
            // Set bit 0 (0x01) with bit 1 (0x02) = 0 and motors = 0 so DualSense firmware stays in voice-coil
            // audio haptics mode (0x39) instead of legacy rumble emulation!
            pkt[3 + 0] = (byte)((pkt[3 + 0] & ~0x02) | 0x01);
            pkt[3 + 38] &= unchecked((byte)~0x04);
            pkt[3 + 2] = 0; // light motor
            pkt[3 + 3] = 0; // heavy motor
        }

        if (speakerActive)
        {
            // Keep speaker volume maxed & route output cleanly (0x30 = internal speaker, 0x00 = headset jack, mic bits = 0).
            pkt[3 + 0] |= 0xB0; // valid headphone/speaker vol + audio control flags
            pkt[3 + 1] |= 0x80; // valid_flag1: AUDIO_CONTROL2_ENABLE
            pkt[3 + 4] = 0x64;
            pkt[3 + 5] = 0x64;
            pkt[3 + 7] = headphonesPlugged ? (byte)0x00 : (byte)0x30;
            pkt[3 + 37] = 0x0A;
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
    /// Builds a compact 206-byte Bluetooth 0x33 2-block HD haptics-only report (no Opus speaker bytes).
    /// Reduces Bluetooth airtime by 62.4% compared to 0x39 (547B), enabling up to 5 simultaneous
    /// wireless DualSense controllers on a single Bluetooth adapter without input latency spikes.
    /// </summary>
    public static byte[] BuildBt33CompactHapticsReport(
        ref byte sequence,
        ref byte blockCounter,
        ReadOnlySpan<sbyte> haptics128,
        byte audioGain = 0x80)
    {
        var pkt = new byte[BtCompactHaptics33Length];
        pkt[0] = 0x33;
        pkt[1] = (byte)((sequence++ & 0x0F) << 4);
        pkt[2] = 0x91;
        pkt[3] = 0x06;
        pkt[4] = 0x7E; // Haptics only, speaker disabled
        pkt[5] = audioGain;
        pkt[6] = audioGain;
        pkt[7] = audioGain;
        pkt[8] = audioGain;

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
    /// </summary>
    public static byte[] BuildBt39AudioReport(
        ref byte sequence,
        ref byte blockCounter,
        ReadOnlySpan<sbyte> haptics128,
        ReadOnlySpan<byte> opusFrame1,
        ReadOnlySpan<byte> opusFrame2,
        bool speakerActive,
        bool headphonesPlugged,
        byte audioGain = 0x80)
    {
        var pkt = new byte[BtAudio39Length];
        pkt[0] = 0x39;
        pkt[1] = (byte)((sequence++ & 0x0F) << 4);
        pkt[2] = 0x91;
        pkt[3] = 0x06;
        pkt[4] = speakerActive ? (byte)0x7F : (byte)0x7E;
        pkt[5] = audioGain;
        pkt[6] = audioGain;
        pkt[7] = audioGain;
        pkt[8] = audioGain;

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

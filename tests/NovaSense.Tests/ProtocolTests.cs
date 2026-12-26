using Concentus;
using Concentus.Enums;
using NovaSense.Core.Audio;
using NovaSense.Core.Calibration;
using NovaSense.Core.Config;
using NovaSense.Core.Features;
using NovaSense.Core.Protocol;
using Xunit;

namespace NovaSense.Tests;

public sealed class ProtocolTests
{
    [Fact]
    public void Descriptors_HaveExactHardwareByteLengths()
    {
        var dev = DualSenseDescriptors.BuildDeviceDescriptor(DualSenseDescriptors.PidDualSense);
        Assert.Equal(18, dev.Length);
        Assert.Equal(0x054C, BitConverter.ToUInt16(dev, 8));
        Assert.Equal(0x0CE6, BitConverter.ToUInt16(dev, 10));

        var cfg = DualSenseDescriptors.BuildConfigDescriptor(DualSenseDescriptors.PidDualSense, false);
        Assert.Equal(227, cfg.Length);
        Assert.Equal(227, BitConverter.ToUInt16(cfg, 2)); // wTotalLength matches 227
        Assert.Equal(0x09, cfg[204]); // HID Class Descriptor bLength
        Assert.Equal(0x21, cfg[205]); // HID Class Descriptor bDescriptorType
        Assert.Equal(0x22, cfg[210]); // Report Descriptor type (MUST stay 0x22!)
        Assert.Equal(289, BitConverter.ToUInt16(cfg, 211)); // wDescriptorLength for standard DualSense

        var repDs5 = DualSenseDescriptors.GetHidReportDescriptor(DualSenseDescriptors.PidDualSense);
        Assert.Equal(289, repDs5.Length);

        var repEdge = DualSenseDescriptors.GetHidReportDescriptor(DualSenseDescriptors.PidDualSenseEdge);
        Assert.Equal(437, repEdge.Length);

        var cfgEdge = DualSenseDescriptors.BuildConfigDescriptor(DualSenseDescriptors.PidDualSenseEdge, true);
        Assert.Equal(0x09, cfgEdge[204]);
        Assert.Equal(0x21, cfgEdge[205]);
        Assert.Equal(0x22, cfgEdge[210]); // Regression guard against Code 10 STATUS_DEVICE_DATA_ERROR on DualSense Edge!
        Assert.Equal(437, BitConverter.ToUInt16(cfgEdge, 211));
        Assert.Equal(0x04, cfgEdge[219]); // 1000 Hz HS bInterval
    }

    [Fact]
    public void Crc32DualSense_WritesValidOutputChecksum()
    {
        var pkt = new byte[78];
        pkt[0] = 0x31;
        pkt[1] = 0x02;
        pkt[2] = 0x10;
        Crc32DualSense.WriteOutputCrc(pkt);

        uint expected = Crc32DualSense.Compute(Crc32DualSense.OutputSeed, pkt.AsSpan(0, 74));
        uint actual = BitConverter.ToUInt32(pkt, 74);
        Assert.Equal(expected, actual);
        Assert.NotEqual(0u, actual);

        // Input CRC-32 (seed 0xA1) accepts valid 78-byte BT 0x31 input reports and rejects corrupted/non-HID packets
        var btIn = new byte[78];
        btIn[0] = 0x31;
        btIn[2 + 52] = 0x07;
        uint inCrc = Crc32DualSense.Compute(Crc32DualSense.InputSeed, btIn.AsSpan(0, 74));
        BitConverter.TryWriteBytes(btIn.AsSpan(74, 4), inCrc);
        Assert.True(Crc32DualSense.VerifyInputCrc(btIn));
        btIn[2 + 9] = 0xFF; // corrupt button byte
        Assert.False(Crc32DualSense.VerifyInputCrc(btIn));
    }

    [Fact]
    public void InputState_ParsesBatteryChargingAndTouchpadCoordinates()
    {
        var bt = new byte[78];
        bt[0] = 0x31;
        int p = 2;

        // Touch0 active, id=7, x=1500 (0x5DC), y=620 (0x26C)
        bt[p + 32] = 0x07;
        bt[p + 33] = 0xDC;
        bt[p + 34] = (byte)((0x05) | ((0x26C & 0x0F) << 4));
        bt[p + 35] = (byte)(0x26C >> 4);

        // Touch1 inactive
        bt[p + 36] = 0x80;

        // Battery raw level 6, charging bit set (0x10) -> 75% charging (DualSense 0..8 curve)
        bt[p + 52] = 0x16;
        // Headphones jack plugged
        bt[p + 53] = 0x01;
        // Touchpad + Mute pressed
        bt[p + 9] = 0x06;

        Assert.True(DualSenseInputState.TryParse(bt, out var st));
        Assert.True(st.Touch0.Active);
        Assert.Equal(7, st.Touch0.Id);
        Assert.Equal(1500, st.Touch0.X);
        Assert.Equal(620, st.Touch0.Y);
        Assert.False(st.Touch1.Active);
        Assert.Equal(75, st.BatteryPercent);
        Assert.True(st.IsCharging);
        Assert.False(st.IsBatteryFull);
        Assert.False(st.IsChargeFault);
        Assert.True(st.HeadphonesPlugged);
        Assert.True(st.TouchpadButton);
        Assert.True(st.MuteButton);

        // Status enum 0xA / 0xB (voltage/temp fault) MUST NOT be misread as 100% Full
        bt[p + 52] = 0xA6; // Fault at raw level 6 (75%)
        Assert.True(DualSenseInputState.TryParse(bt, out var fault));
        Assert.Equal(75, fault.BatteryPercent);
        Assert.False(fault.IsBatteryFull);
        Assert.False(fault.IsCharging);
        Assert.True(fault.IsChargeFault);

        // Zero jump across plug/unplug at level 7 (0x07 <-> 0x27 both 90%) and level 8 (0x08 <-> 0x28 both 100%)!
        bt[p + 52] = 0x07;
        Assert.True(DualSenseInputState.TryParse(bt, out var unpl7));
        Assert.Equal(90, unpl7.BatteryPercent);
        Assert.False(unpl7.IsBatteryFull);

        bt[p + 52] = 0x27; // Plugged-in battery care hold at level 7 -> stays 90% PLUGGED IN (no jump!)
        Assert.True(DualSenseInputState.TryParse(bt, out var hold7));
        Assert.Equal(90, hold7.BatteryPercent);
        Assert.False(hold7.IsBatteryFull);
        Assert.True(hold7.IsPluggedInHold);

        bt[p + 52] = 0x18; // Topping off at level 8 -> 95% CHARGING
        Assert.True(DualSenseInputState.TryParse(bt, out var chg8));
        Assert.Equal(95, chg8.BatteryPercent);
        Assert.True(chg8.IsCharging);

        bt[p + 52] = 0x28; // Hardware Full at max level 8 -> 100% FULL
        Assert.True(DualSenseInputState.TryParse(bt, out var full8));
        Assert.Equal(100, full8.BatteryPercent);
        Assert.True(full8.IsBatteryFull);
        Assert.False(full8.IsPluggedInHold);

        bt[p + 52] = 0x08; // Unplugged right after full charge -> stays 100% (no fake drop!)
        Assert.True(DualSenseInputState.TryParse(bt, out var unpl8));
        Assert.Equal(100, unpl8.BatteryPercent);
        Assert.False(unpl8.IsCharging);
    }

    [Fact]
    public void TranslateBtToUsb01_MasksTouchpadWhenRequested()
    {
        var bt = new byte[78];
        bt[0] = 0x31;
        bt[2 + 9] = 0x03; // PS + Touchpad button
        bt[2 + 32] = 0x05; // Touch0 active
        bt[2 + 33] = 100;

        var usb = new byte[64];
        int len = DualSenseInputState.TranslateBtToUsb01(bt, usb, maskTouchpad: true);
        Assert.Equal(64, len);
        Assert.Equal(0x01, usb[0]);
        Assert.Equal(0x01, usb[10]); // PS preserved, Touchpad cleared
        Assert.Equal(0x80, usb[33]); // Touch0 marked inactive
        Assert.Equal(0x80, usb[37]); // Touch1 marked inactive
    }

    [Fact]
    public void Bt31Packet_ClearsRumbleFlagsWhileHapticsStream()
    {
        var usb47 = new byte[47];
        usb47[0] = 0x0F; // vibration + triggers
        usb47[2] = 200;  // light motor
        usb47[3] = 250;  // heavy motor
        usb47[38] = 0x04; // rumble v2

        byte seq = 3;
        var pkt = DualSenseBtPackets.BuildBt31StateReport(
            usb47, ref seq, hapticsStreaming: true, speakerActive: true, headphonesPlugged: false,
            lightR: 10, lightG: 20, lightB: 30, playerLedMask: 0x07, applyCustomLights: true);

        Assert.Equal(78, pkt.Length);
        Assert.Equal(0x31, pkt[0]);
        Assert.Equal((byte)(3 << 4), pkt[1]);
        Assert.Equal(0x10, pkt[2]);
        Assert.Equal(0x00, pkt[3] & 0x03);     // Rumble flags cleared while voice-coil audio haptics stream
        Assert.Equal(0x00, pkt[3 + 38] & 0x04);
        Assert.Equal(0, pkt[3 + 2]);
        Assert.Equal(0, pkt[3 + 3]);
        Assert.Equal(0x42, pkt[3 + 1] & 0x42); // Power save & vibration attenuation unlocked
        Assert.Equal(0x00, pkt[3 + 36]);       // reduce_motor_power = 0 (100% full actuator strength)
        Assert.Equal(0x14, pkt[3 + 1] & 0x1C); // 0x04 RGB + 0x10 Player LEDs set, 0x08 reset cleared
        Assert.Equal(0x00, pkt[3 + 42]);       // LED brightness high
        Assert.Equal(0x07, pkt[3 + 43]);       // Player LEDs (bit 0x20 = 0 enables smooth hardware fade)
        Assert.Equal(10, pkt[3 + 44]);         // R
        Assert.Equal(20, pkt[3 + 45]);         // G
        Assert.Equal(30, pkt[3 + 46]);         // B
        Assert.Equal(Crc32DualSense.Compute(Crc32DualSense.OutputSeed, pkt.AsSpan(0, 74)), BitConverter.ToUInt32(pkt, 74));

        byte unlockSeq = 5;
        var unlock = DualSenseBtPackets.BuildBt32LightbarUnlockReport(ref unlockSeq, 10, 20, 30, 0x07);
        Assert.Equal(142, unlock.Length);
        Assert.Equal(0x32, unlock[0]);
        Assert.Equal((byte)(5 << 4), unlock[1]);
        Assert.Equal(0x90, unlock[2]);
        Assert.Equal(0x3F, unlock[3]);
        Assert.Equal(0xD6, unlock[5]); // 0x14 lights + 0x42 power unlock + 0x80 audio_control2 reset (clears any latched bit 0x08!)
        Assert.Equal(0x00, unlock[41]); // audio_control2 = 0x00 (bit 0x08 MUST stay 0!)
        Assert.Equal(0x02, unlock[42]);
        Assert.Equal(0x02, unlock[45]);
        Assert.Equal(0x07, unlock[47]);
        Assert.Equal(10, unlock[48]);
        Assert.Equal(20, unlock[49]);
        Assert.Equal(30, unlock[50]);
        Assert.Equal(Crc32DualSense.Compute(Crc32DualSense.OutputSeed, unlock.AsSpan(0, 138)), BitConverter.ToUInt32(unlock, 138));

        // Game USB 0x02 report attempting to set audio_control2 bit 0x08 MUST be masked out on Bluetooth!
        var gamePayload = new byte[47];
        gamePayload[1] = 0x80;
        gamePayload[37] = 0x0A;
        byte seq2 = 2;
        var safeBt31 = DualSenseBtPackets.BuildBt31StateReport(
            gamePayload, ref seq2, hapticsStreaming: true, speakerActive: false, headphonesPlugged: false,
            10, 20, 30, 0x07, applyCustomLights: false);
        Assert.Equal(0, safeBt31[3 + 37] & 0x08);
    }

    [Fact]
    public void Bt39AndAudioPipeline_ProducesValid547BytePacket()
    {
        var pipeline = new HapticsAudioPipeline();
        // Push 1600 frames (~33.3 ms) of 4ch 48 kHz sine tone to satisfy the 32 ms speaker jitter priming cushion
        var pcm = new byte[1600 * 8];
        for (int i = 0; i < 1600; i++)
        {
            short spk = (short)(Math.Sin(i * 0.1) * 12000);
            short hap = (short)(Math.Sin(i * 0.05) * 20000);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 8 + 0, 2), spk);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 8 + 2, 2), spk);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 8 + 4, 2), hap);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 8 + 6, 2), hap);
        }
        pipeline.PushInterleaved4ChPcm(pcm);

        var hap128 = new sbyte[128];
        var opus1 = new byte[200];
        var opus2 = new byte[200];
        bool ok = pipeline.TryDequeueTwoBlockPacket(false, hap128, opus1, opus2, out bool hasSpeaker);

        Assert.True(ok);
        Assert.True(hasSpeaker);
        Assert.Contains(hap128, v => v != 0);

        byte seq = 1;
        byte blk = 0;
        var pkt = DualSenseBtPackets.BuildBt39AudioReport(ref seq, ref blk, hap128, opus1, opus2, hasSpeaker, false, micCaptureActive: false);
        Assert.Equal(547, pkt.Length);
        Assert.Equal(0x39, pkt[0]);
        Assert.Equal(0x7E, pkt[4]); // Bit 0 = 0 (mic duplex OFF) even while speaker plays -> zero unwanted BT mic traffic!
        Assert.Equal(127, pkt[5]);  // Maximum valid 7-bit controller AudioBufferLength (127 / 0x7F ≈ 32 ms)
        Assert.Equal(127, pkt[6]);
        Assert.Equal(127, pkt[7]);
        Assert.Equal(127, pkt[8]);
        Assert.Equal(0xD2, pkt[10]);
        Assert.Equal(0x40, pkt[11]);
        Assert.Equal(0xD3, pkt[140]);
        Assert.Equal(200, pkt[141]);
        Assert.Equal(Crc32DualSense.Compute(Crc32DualSense.OutputSeed, pkt.AsSpan(0, 543)), BitConverter.ToUInt32(pkt, 543));

        // When micCaptureActive is true (even without speaker), bit 0 MUST be 1 (0x7F) to activate 100 Hz BT Opus mic uplink!
        var pktMic = DualSenseBtPackets.BuildBt39AudioReport(ref seq, ref blk, hap128, opus1, opus2, speakerActive: false, headphonesPlugged: false, micCaptureActive: true);
        Assert.Equal(0x7F, pktMic[4]);
        Assert.Equal(Crc32DualSense.Compute(Crc32DualSense.OutputSeed, pktMic.AsSpan(0, 543)), BitConverter.ToUInt32(pktMic, 543));
    }

    [Fact]
    public void LightbarEngine_BatteryBarAndYieldToGame()
    {
        var lb = new LightbarEngine();
        var s = new NovaSettings
        {
            LightbarMode = LightbarMode.BatteryGradient,
            PlayerLedMode = PlayerLedMode.BatteryBar,
            YieldToGameLightbar = true,
            LightbarBrightness = 100
        };

        Assert.Equal(0x04, LightbarEngine.ComputePlayerLeds(PlayerLedMode.BatteryBar, 15));
        Assert.Equal(0x0A, LightbarEngine.ComputePlayerLeds(PlayerLedMode.BatteryBar, 35));
        Assert.Equal(0x0E, LightbarEngine.ComputePlayerLeds(PlayerLedMode.BatteryBar, 55));
        Assert.Equal(0x1B, LightbarEngine.ComputePlayerLeds(PlayerLedMode.BatteryBar, 65));
        Assert.Equal(0x1F, LightbarEngine.ComputePlayerLeds(PlayerLedMode.BatteryBar, 95));

        var low = lb.Compute(s, 10, false, 0.25);
        Assert.True(low.R > low.G); // Red when low

        var game = new byte[47];
        game[1] = 0x14;
        game[43] = 0x0A;
        game[44] = 255;
        game[45] = 0;
        game[46] = 200;
        lb.ObserveGameOutputReport(game);

        // Default: YieldToGameLightbar=true, YieldToGamePlayerLeds=false -> game controls RGB, BatteryBar stays on 5 LEDs!
        var yieldedRgbOnly = lb.Compute(s, 65, false, 0.5);
        Assert.False(yieldedRgbOnly.OverrideGame);
        Assert.Equal((byte)255, yieldedRgbOnly.R);
        Assert.Equal((byte)200, yieldedRgbOnly.B);
        Assert.Equal((byte)0x1B, yieldedRgbOnly.PlayerLedMask); // 65% BatteryBar preserved!

        // When YieldToGamePlayerLeds=true -> game controls 5-LED segment too
        s.YieldToGamePlayerLeds = true;
        var yieldedBoth = lb.Compute(s, 65, false, 0.5);
        Assert.Equal((byte)0x0A, yieldedBoth.PlayerLedMask);

        // When YieldToGameLightbar=false, YieldToGamePlayerLeds=true -> NovaSense controls RGB, game controls 5-LED segment!
        s.YieldToGameLightbar = false;
        var yieldedLedsOnly = lb.Compute(s, 10, false, 0.5);
        Assert.True(yieldedLedsOnly.OverrideGame);
        Assert.Equal((byte)0x0A, yieldedLedsOnly.PlayerLedMask);

        // BatteryBar charging breathes the next charging segment smoothly every 1.25s with symmetrical masks
        Assert.Equal((byte)0x1B, LightbarEngine.ComputeChargingBatteryBarMask(75, 0.2));
        Assert.Equal((byte)0x1F, LightbarEngine.ComputeChargingBatteryBarMask(75, 1.5));
        Assert.Equal((byte)0x04, LightbarEngine.ComputeChargingBatteryBarMask(35, 0.2));
        Assert.Equal((byte)0x0A, LightbarEngine.ComputeChargingBatteryBarMask(35, 1.5));

        // Unchanged player LEDs clear flag 0x10 and valid_flag2 bit 0x01 so 60 Hz game traffic never flickers LEDs!
        byte seq = 1;
        var noFlickerPkt = DualSenseBtPackets.BuildBt31StateReport(
            new byte[47] { 0, 0x14, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 },
            ref seq, false, false, false, 255, 0, 0, 0x1B, applyCustomLights: true,
            playerLedBrightness: 0, updatePlayerLeds: false, updatePlayerLedBrightness: false);
        Assert.Equal(0x00, noFlickerPkt[3 + 1] & 0x10);  // 0x10 cleared when mask unchanged!
        Assert.Equal(0x00, noFlickerPkt[3 + 38] & 0x01); // 0x01 never toggled!
    }

    [Fact]
    public void UsbIpServer_ParsesStaleLoopbackPortsByExactPortAndBusId()
    {
        const string sample = """
            Imported USB devices
            ====================
            Port 01: device in use at High Speed(480Mbps)
                     Sony Corp. : DualSense wireless controller (PS5) (054c:0ce6)
                       -> usbip://127.0.0.1:3241/1-1
            Port 02: device in use at High Speed(480Mbps)
                     Sony Corp. : DualSense wireless controller (PS5) (054c:0ce6)
                       -> usbip://127.0.0.1:3241/1-1
            Port 03: device in use at High Speed(480Mbps)
                     Sony Corp. : DualSense wireless controller (PS5) (054c:0ce6)
                       -> usbip://127.0.0.1:3242/1-2
            """;

        var slot1 = NovaSense.Core.UsbIp.UsbIpServer.ParseLoopbackPortNumbers(sample, 3241, "1-1");
        Assert.Equal([1, 2], slot1);

        var slot2 = NovaSense.Core.UsbIp.UsbIpServer.ParseLoopbackPortNumbers(sample, 3242, "1-2");
        Assert.Equal([3], slot2);

        // DualSense Feature Report 0x09 stores 6-byte controller Bluetooth MAC in little-endian at bytes 1..6
        byte[] feat09 = [0x09, 0x7D, 0x3B, 0x9B, 0x3F, 0x6F, 0x34, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        ulong mac = NovaSense.Core.Native.Win32Hid.ParseFeature09Mac(feat09);
        Assert.Equal("34:6F:3F:9B:3B:7D", NovaSense.Core.Native.BluetoothPowerOff.FormatMac(mac));

        // HidHideService defaults to clean uncloak on exit and allows preserving cloaks across seamless restarts
        using var hh = new NovaSense.Core.Hiding.HidHideService();
        Assert.False(hh.PreserveCloaksOnDispose);
        hh.PreserveCloaksOnDispose = true;
        Assert.True(hh.PreserveCloaksOnDispose);

        // ExtractIsoOutPayload strips wMaxPacketSize=392 padding gaps when packet lengths are 384 bytes
        var rawIso = new byte[784]; // 2 x 392 stride
        rawIso[0] = 0x11; rawIso[383] = 0x22;
        rawIso[392] = 0x33; rawIso[392 + 383] = 0x44;
        var descs = new byte[32];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(descs.AsSpan(0, 4), 0);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(descs.AsSpan(4, 4), 384);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(descs.AsSpan(16, 4), 392);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(descs.AsSpan(20, 4), 384);
        var packed = NovaSense.Core.UsbIp.UsbIpServer.ExtractIsoOutPayload(rawIso, descs);
        Assert.Equal(768, packed.Length);
        Assert.Equal(0x11, packed[0]);
        Assert.Equal(0x22, packed[383]);
        Assert.Equal(0x33, packed[384]);
        Assert.Equal(0x44, packed[767]);

        // Linear-core soft-knee limiter preserves full amplitude up to 0.85 and reaches +-127 on peaks
        Assert.Equal((sbyte)102, HapticsAudioPipeline.FloatToSByte(0.80f));
        Assert.Equal((sbyte)-102, HapticsAudioPipeline.FloatToSByte(-0.80f));
        Assert.True(HapticsAudioPipeline.FloatToSByte(1.65f) >= 126);
        Assert.True(HapticsAudioPipeline.FloatToSByte(-1.65f) <= -126);
    }

    [Fact]
    public void DualSenseEdge_FeatureReportsAndStandardSpoofMode()
    {
        // Fallback 0x09 preserves exact 6-byte LE Bluetooth MAC
        ulong mac = 0x346F3F9B3B7DUL;
        var feat09 = DualSenseDescriptors.BuildFallbackFeature09(mac);
        Assert.Equal(20, feat09.Length);
        Assert.Equal(0x09, feat09[0]);
        Assert.Equal(mac, NovaSense.Core.Native.Win32Hid.ParseFeature09Mac(feat09));

        // Edge-only feature reports (0x60..0x7B, 0xF6..0xF9, 53B 0xF2) are declared for Edge, not standard DualSense
        Assert.Equal(64, DualSenseDescriptors.GetFeatureReportLength(0x70, isEdge: true));
        Assert.Equal(0, DualSenseDescriptors.GetFeatureReportLength(0x70, isEdge: false));
        Assert.Equal(53, DualSenseDescriptors.GetFeatureReportLength(0xF2, isEdge: true));
        Assert.Equal(16, DualSenseDescriptors.GetFeatureReportLength(0xF2, isEdge: false));

        // UsbIpServer resolves seeded 0x09, live-fetched Edge 0x70 (cached), zero-fallback Edge 0x71 (no STALL!), and STALLs unknown 0xFE
        int liveCalls = 0;
        using var edgeServer = new NovaSense.Core.UsbIp.UsbIpServer(
            tcpPort: 3991,
            pid: DualSenseDescriptors.PidDualSenseEdge,
            realtime1000Hz: false,
            bluetoothMac: mac,
            liveFeatureProvider: id =>
            {
                liveCalls++;
                if (id == 0x70)
                {
                    var live = new byte[64];
                    live[0] = 0x70;
                    live[1] = 0xAB;
                    return live;
                }
                return null;
            });

        var resolved09 = edgeServer.ResolveFeatureReport(0x09);
        Assert.NotNull(resolved09);
        Assert.Equal(mac, NovaSense.Core.Native.Win32Hid.ParseFeature09Mac(resolved09!));

        var resolved70a = edgeServer.ResolveFeatureReport(0x70);
        var resolved70b = edgeServer.ResolveFeatureReport(0x70);
        Assert.NotNull(resolved70a);
        Assert.Equal(0xAB, resolved70a![1]);
        Assert.Same(resolved70a, resolved70b);
        Assert.Equal(1, liveCalls); // Cached after first live BT fetch!

        var resolved71 = edgeServer.ResolveFeatureReport(0x71);
        Assert.NotNull(resolved71);
        Assert.Equal(64, resolved71!.Length);
        Assert.Equal(0x71, resolved71[0]);

        Assert.Null(edgeServer.ResolveFeatureReport(0xFE)); // Undeclared ID still STALLs

        // Standard DualSense spoof mode serves FallbackFeature20DualSense (never Edge board revision)
        using var spoofServer = new NovaSense.Core.UsbIp.UsbIpServer(
            tcpPort: 3992,
            pid: DualSenseDescriptors.PidDualSense,
            realtime1000Hz: false,
            bluetoothMac: mac);
        var feat20 = spoofServer.ResolveFeatureReport(0x20);
        Assert.NotNull(feat20);
        Assert.Equal(DualSenseDescriptors.FallbackFeature20DualSense, feat20);
    }

    [Fact]
    public void HapticsPipeline_DropsIdleSilenceSoRealImpactsPlayImmediatelyWithoutDelay()
    {
        var pipeline = new HapticsAudioPipeline();
        // Feed 100ms (4800 frames) of idle silent URBs while inactive (must NOT build an 80ms zero backlog!)
        var silentUrb = new byte[480 * 8];
        for (int u = 0; u < 10; u++)
            pipeline.PushInterleaved4ChPcm(silentUrb);

        Assert.False(pipeline.IsAudioActive);

        // Now feed a real haptic impact (1024 frames = 21.3ms)
        var impact = new byte[1024 * 8];
        for (int i = 0; i < 1024; i++)
        {
            short v = 24000;
            BitConverter.TryWriteBytes(impact.AsSpan(i * 8 + 4, 2), v);
            BitConverter.TryWriteBytes(impact.AsSpan(i * 8 + 6, 2), v);
        }
        pipeline.PushInterleaved4ChPcm(impact);
        Assert.True(pipeline.IsAudioActive);

        // The VERY FIRST dequeued block must contain the real impact immediately (not stale zeros!)
        var hap128 = new sbyte[128];
        var opus1 = new byte[200];
        var opus2 = new byte[200];
        Assert.True(pipeline.TryDequeueTwoBlockPacket(false, hap128, opus1, opus2, out _));
        Assert.True(hap128[0] > 50, $"Expected immediate impact sample > 50, got {hap128[0]}");
        Assert.True(hap128[1] > 50, $"Expected immediate impact sample > 50, got {hap128[1]}");
    }

    [Fact]
    public void Bt31Forwarding_PreservesEdge63BytesMasksBtUnsafeMicBitsAndDedupesIdleTriggers()
    {
        var edgePayload = new byte[63];
        edgePayload[0] = 0xFF; // includes 0x40 mic vol
        edgePayload[7] = 0x3F; // includes mic routing bits 0..2
        edgePayload[37] = 0x0A; // includes bit 0x08 BT audio-return
        edgePayload[52] = 0xAB; // Edge extended byte > 47

        byte seq = 1;
        var bt31 = DualSenseBtPackets.BuildBt31StateReport(
            edgePayload, ref seq, hapticsStreaming: false, speakerActive: false, headphonesPlugged: false,
            0, 0, 0, 0, applyCustomLights: false);

        Assert.Equal(0, bt31[3 + 0] & 0x40);   // mic vol flag masked
        Assert.Equal(0, bt31[3 + 7] & 0x07);   // mic routing bits masked
        Assert.Equal(0, bt31[3 + 37] & 0x08);  // BT audio-return bit masked
        Assert.Equal(0xAB, bt31[3 + 52]);      // Edge extended byte preserved!

        // Feature CRC-32 uses seed 0xA3
        var feat = new byte[24];
        feat[0] = 0x80;
        feat[1] = 0x55;
        Crc32DualSense.WriteFeatureCrc(feat);
        Assert.Equal(Crc32DualSense.Compute(Crc32DualSense.FeatureSeed, feat.AsSpan(0, 20)), BitConverter.ToUInt32(feat, 20));

        // DualSenseTriggers.ApplyToPayload(onlyIfChanged: true) skips redundant unchanged heartbeat writes
        var triggers = new DualSenseTriggers();
        var s = new NovaSettings { YieldToGameTriggers = true, LeftTriggerPreset = TriggerEffectPreset.Off, RightTriggerPreset = TriggerEffectPreset.Off };
        var game = new byte[47];
        game[0] = 0x0C;
        game[10] = 0x21;
        game[21] = 0x21;
        triggers.ObserveGameOutputReport(game);

        var p1 = new byte[47];
        triggers.ApplyToPayload(p1, s, forcePreview: false, onlyIfChanged: false);
        Assert.Equal(0x0C, p1[0] & 0x0C);

        var p2 = new byte[47];
        triggers.ApplyToPayload(p2, s, forcePreview: false, onlyIfChanged: true);
        Assert.Equal(0x00, p2[0] & 0x0C); // Unchanged idle heartbeat suppresses redundant trigger write!
    }

    [Fact]
    public void Bt31InputParser_RejectsBluetoothOpusAudioReturnPackets()
    {
        // Standard BT 0x31 HID input report has (buf[1] & 0x02) == 0 -> accepted!
        var hidPkt = new byte[78];
        hidPkt[0] = 0x31;
        hidPkt[1] = 0x01; // bit 1 = 0 -> HID controller state
        hidPkt[2 + 0] = 128;
        hidPkt[2 + 1] = 128;
        hidPkt[2 + 52] = 0x07; // 90% battery
        Assert.True(DualSenseInputState.TryParse(hidPkt, out var parsed));
        Assert.Equal(90, parsed.BatteryPercent);

        var usbOut = new byte[64];
        Assert.Equal(64, DualSenseInputState.TranslateBtToUsb01(hidPkt, usbOut, maskTouchpad: false));

        // 100 Hz BT 0x31 Opus microphone audio return packet has (buf[1] & 0x02) != 0 -> MUST BE REJECTED!
        var micPkt = new byte[78];
        micPkt[0] = 0x31;
        micPkt[1] = 0x02; // bit 1 = 1 -> Opus audio return frame!
        micPkt[2 + 9] = 0x01;  // would look like PS button
        micPkt[2 + 8] = 0x01;  // would look like L1
        micPkt[2 + 52] = 0xF9; // random Opus byte
        Assert.False(DualSenseInputState.TryParse(micPkt, out _));
        Assert.Equal(0, DualSenseInputState.TranslateBtToUsb01(micPkt, usbOut, maskTouchpad: false));

        micPkt[1] = 0x13; // bit 1 still set (0x02) -> still rejected!
        Assert.False(DualSenseInputState.TryParse(micPkt, out _));
        Assert.Equal(0, DualSenseInputState.TranslateBtToUsb01(micPkt, usbOut, maskTouchpad: false));
    }

    [Fact]
    public void SpeakerOpusPipeline_Resamples1024To960ContinuouslyAsCeltFullband200B()
    {
        var pipeline = new HapticsAudioPipeline();
        var hap128 = new sbyte[128];
        var opus1 = new byte[200];
        var opus2 = new byte[200];

        // Stream 40 consecutive 1024-frame blocks (~0.85s) of single-channel right-only mono voice tone (like USB speaker calls!)
        var block = new byte[1024 * 8];
        int sampleIdx = 0;
        // First 1024 frames alone wait for the 32 ms (1536-frame) jitter priming cushion!
        for (int i = 0; i < 1024; i++, sampleIdx++)
        {
            short voice = (short)(Math.Sin(2.0 * Math.PI * 440.0 * sampleIdx / 48000.0) * 14000);
            BitConverter.TryWriteBytes(block.AsSpan(i * 8 + 0, 2), (short)0);
            BitConverter.TryWriteBytes(block.AsSpan(i * 8 + 2, 2), voice);
            BitConverter.TryWriteBytes(block.AsSpan(i * 8 + 4, 2), (short)0);
            BitConverter.TryWriteBytes(block.AsSpan(i * 8 + 6, 2), (short)0);
        }
        pipeline.PushInterleaved4ChPcm(block);
        Assert.False(pipeline.TryDequeueTwoBlockPacket(false, hap128, opus1, opus2, out _, 1.0f, headphonesPlugged: false));

        for (int p = 0; p < 40; p++)
        {
            for (int i = 0; i < 1024; i++, sampleIdx++)
            {
                short voice = (short)(Math.Sin(2.0 * Math.PI * 440.0 * sampleIdx / 48000.0) * 14000);
                BitConverter.TryWriteBytes(block.AsSpan(i * 8 + 0, 2), (short)0); // Ch0 silent
                BitConverter.TryWriteBytes(block.AsSpan(i * 8 + 2, 2), voice);    // Ch1 mono speaker voice
                BitConverter.TryWriteBytes(block.AsSpan(i * 8 + 4, 2), (short)0);
                BitConverter.TryWriteBytes(block.AsSpan(i * 8 + 6, 2), (short)0);
            }
            pipeline.PushInterleaved4ChPcm(block);
            Assert.True(pipeline.TryDequeueTwoBlockPacket(false, hap128, opus1, opus2, out bool hasSpeaker, 1.0f, headphonesPlugged: false));
            Assert.True(hasSpeaker);
            // RFC 6716 Table 2: Config 30 (CELT-only Fullband 10ms = 0xF0) | Stereo (0x04) | 1 frame (0x00) = 0xF4!
            Assert.Equal(0xF4, opus1[0]);
            Assert.Equal(0xF4, opus2[0]);
            // CBR 160 kbps 10ms frame fills out to 200 bytes (non-zero tail / active payload)
            Assert.Contains(opus1, b => b != 0);
            Assert.Contains(opus2, b => b != 0);
        }
    }

    [Fact]
    public void BluetoothMicPipeline_DecodesOpusFrameToStereo48kAndRespectsMute()
    {
        var pipeline = new HapticsAudioPipeline();
        // Match real DualSense BT hardware mic Opus format: TOC 0xD4 (CELT-only Super-Wideband 10ms stereo, 71B)!
        var enc = OpusCodecFactory.CreateEncoder(48000, 2, OpusApplication.OPUS_APPLICATION_RESTRICTED_LOWDELAY);
        enc.ForceMode = OpusMode.MODE_CELT_ONLY;
        enc.Bandwidth = OpusBandwidth.OPUS_BANDWIDTH_SUPERWIDEBAND;
        enc.UseVBR = false;
        enc.Bitrate = 71 * 8 * 100; // 56.8 kbps CBR -> exact 71-byte frames

        var stereo480 = new short[480 * 2];
        var opus71 = new byte[71];
        for (int frame = 0; frame < 4; frame++)
        {
            for (int i = 0; i < 480; i++)
            {
                short sample = (short)(Math.Sin(2.0 * Math.PI * 600.0 * (frame * 480 + i) / 48000.0) * 16000);
                stereo480[i * 2] = sample;
                stereo480[i * 2 + 1] = sample;
            }
            int encoded = enc.Encode(stereo480.AsSpan(), 480, opus71.AsSpan(), opus71.Length);
            Assert.Equal(71, encoded);
            Assert.Equal(0xD4, opus71[0]); // Verify exact DualSense hardware Opus TOC byte 0xD4!
            Assert.True(pipeline.PushBluetoothMicOpus(opus71.AsSpan(0, encoded)));
        }

        Assert.True(pipeline.IsMicReceiving);
        Assert.True(pipeline.MicPeak > 0.05f);

        // Unmuted USB Audio IN (48 kHz 16-bit 2ch stereo: 192 bytes per 1 ms USB frame)
        var usbStereo = new byte[192 * 4];
        pipeline.ReadMicPcmStereo16(usbStereo, muted: false);
        bool anyNonZero = false;
        for (int i = 0; i < usbStereo.Length; i += 4)
        {
            short l = BitConverter.ToInt16(usbStereo, i);
            short r = BitConverter.ToInt16(usbStereo, i + 2);
            Assert.Equal(l, r); // Decoded mic duplicated cleanly to L & R stereo channels
            if (l != 0) anyNonZero = true;
        }
        Assert.True(anyNonZero);

        // Muted USB Audio IN MUST output exact digital silence
        var usbMuted = new byte[192 * 4];
        pipeline.ReadMicPcmStereo16(usbMuted, muted: true);
        Assert.All(usbMuted, b => Assert.Equal(0, b));
    }

    [Fact]
    public void Bt31Packet_EnablesAndDisablesMicCaptureFlagsCleanly()
    {
        var empty47 = new byte[47];
        byte seq = 1;

        var micOn = DualSenseBtPackets.BuildBt31StateReport(
            empty47, ref seq, hapticsStreaming: false, speakerActive: false, headphonesPlugged: false,
            lightR: 0, lightG: 128, lightB: 255, playerLedMask: 0x04, applyCustomLights: true,
            unlockAudioPower: true, micCaptureActive: true, micVolumePercent: 100);
        Assert.Equal(0xC0, micOn[3 + 0] & 0xC0); // MIC_VOLUME | AUDIO_CONTROL
        Assert.Equal(0x30, micOn[3 + 6]);        // Sony DualSense 100% hardware mic_volume = 0x30
        Assert.Equal(0x01, micOn[3 + 7] & 0x03); // internal mic array selected
        Assert.Equal(0x00, micOn[3 + 9] & 0x10); // MUTE_MICROPHONE cleared

        // Existing test updated for HeadsetMicPlugged (TRRS) vs HeadphonesPlugged (TRS)
        var micHalf = DualSenseBtPackets.BuildBt31StateReport(
            empty47, ref seq, hapticsStreaming: false, speakerActive: false, headphonesPlugged: true,
            lightR: 0, lightG: 128, lightB: 255, playerLedMask: 0x04, applyCustomLights: true,
            unlockAudioPower: true, micCaptureActive: true, micVolumePercent: 50, headsetMicPlugged: true);
        Assert.Equal(0x18, micHalf[3 + 6]);        // 50% of 0x30 = 0x18
        Assert.Equal(0x02, micHalf[3 + 7] & 0x03); // TRRS headset mic selected when mic pin detected

        // TRS headphone-only plug (headphonesPlugged=true, headsetMicPlugged=false) MUST keep built-in mic array (0x01)!
        var micTrs = DualSenseBtPackets.BuildBt31StateReport(
            empty47, ref seq, hapticsStreaming: false, speakerActive: false, headphonesPlugged: true,
            lightR: 0, lightG: 128, lightB: 255, playerLedMask: 0x04, applyCustomLights: true,
            unlockAudioPower: true, micCaptureActive: true, micVolumePercent: 100, headsetMicPlugged: false);
        Assert.Equal(0x01, micTrs[3 + 7] & 0x03);

        var micOff = DualSenseBtPackets.BuildBt31StateReport(
            empty47, ref seq, hapticsStreaming: false, speakerActive: false, headphonesPlugged: false,
            lightR: 0, lightG: 128, lightB: 255, playerLedMask: 0x04, applyCustomLights: true,
            unlockAudioPower: true, micCaptureActive: false);
        Assert.Equal(0x00, micOff[3 + 6]);         // mic_volume zeroed
        Assert.Equal(0x10, micOff[3 + 9] & 0x10);  // MUTE_MICROPHONE asserted on standby
    }

    [Fact]
    public void StickCenterCalibration_AppliesOffsetBeforeDeadzoneAndCurve()
    {
        var bt = new byte[78];
        bt[0] = 0x31;
        bt[1] = 0x01;
        bt[2 + 0] = 132; // Left X resting drift +4
        bt[2 + 1] = 125; // Left Y resting drift -3
        bt[2 + 2] = 122; // Right X resting drift -6
        bt[2 + 3] = 134; // Right Y resting drift +6

        var s = new NovaSettings
        {
            LeftStickDeadzone = 0.0,
            RightStickDeadzone = 0.0,
            LeftStickCenterOffsetX = 4,
            LeftStickCenterOffsetY = -3,
            RightStickCenterOffsetX = -6,
            RightStickCenterOffsetY = 6
        };

        var usb = new byte[64];
        Assert.Equal(64, DualSenseInputState.TranslateBtToUsb01(bt, usb, maskTouchpad: false, shapingSettings: s));
        Assert.Equal(128, usb[1]);
        Assert.Equal(128, usb[2]);
        Assert.Equal(128, usb[3]);
        Assert.Equal(128, usb[4]);
    }

    [Fact]
    public void StickRangeAndCircularityCalibration_NormalizesAsymmetricEdgesAndClampsDiagonal()
    {
        var cal = new StickCalibration
        {
            CenterX = 134.0,
            CenterY = 124.0,
            MinX = 10.0,
            MaxX = 248.0,
            MinY = 8.0,
            MaxY = 246.0,
            OuterScaleX = 1.0,
            OuterScaleY = 1.0,
            CircularityClamp = true
        };

        // 1. Resting center (134, 124) -> exact (0.0, 0.0) -> byte (128, 128)
        var (cx, cy) = DualSenseInputState.CalibrateAndShapeStick(134, 124, cal, 0, 0, 0.0, 0.0, StickResponseCurve.Linear);
        Assert.Equal(128, cx);
        Assert.Equal(128, cy);

        // 2. Asymmetric outer edges (10 = full left, 248 = full right) -> BOTH reach exact 0 and 255!
        var (leftX, _) = DualSenseInputState.CalibrateAndShapeStick(10, 124, cal, 0, 0, 0.0, 0.0, StickResponseCurve.Linear);
        var (rightX, _) = DualSenseInputState.CalibrateAndShapeStick(248, 124, cal, 0, 0, 0.0, 0.0, StickResponseCurve.Linear);
        Assert.Equal(0, leftX);
        Assert.Equal(255, rightX);

        // 3. Full diagonal corner (248, 246) with CircularityClamp=true -> clamped cleanly onto unit circle (r == 1.0)!
        var (dx, dy) = DualSenseInputState.CalibrateStickNormalized(248, 246, cal);
        double r = Math.Sqrt(dx * dx + dy * dy);
        Assert.InRange(r, 0.999, 1.001);
        Assert.InRange(dx, 0.70, 0.72);
        Assert.InRange(dy, 0.70, 0.72);

        // 4. Fine-tune center trim shifts neutral cleanly
        cal.FineCenterX = 2.0; // effective center = 136.0
        var (tx, _) = DualSenseInputState.CalibrateStickNormalized(136, 124, cal);
        Assert.InRange(tx, -0.001, 0.001);
    }

    [Fact]
    public void HeadsetJackAudio_SetsHeadphoneVolumePrimerAndRouteClose()
    {
        var empty47 = new byte[47];
        byte seq = 2;

        // 1. HeadphonesPrimer toggles speaker route at 0 volume to wake headphone DAC
        var primer = DualSenseBtPackets.BuildBt31HeadphonesPrimerReport(ref seq);
        Assert.Equal(0x31, primer[0]);
        Assert.Equal(0xA0, primer[3 + 0]);
        Assert.Equal(0x00, primer[3 + 5]);
        Assert.Equal(0x30, primer[3 + 7]);

        // 2. 3.5mm Headphones route sets HEADPHONE_VOLUME_ENABLE (0x10) + headphone_volume=0x7F + path=0x00
        var hp = DualSenseBtPackets.BuildBt31StateReport(
            empty47, ref seq, hapticsStreaming: true, speakerActive: true, headphonesPlugged: true,
            0, 0, 0, 0, applyCustomLights: false, headphonesOnlyAudio: true);
        Assert.Equal(0x90, hp[3 + 0] & 0x90); // HEADPHONE_VOLUME | AUDIO_CONTROL
        Assert.Equal(0x7F, hp[3 + 4]);        // max headphone DAC volume
        Assert.Equal(0x00, hp[3 + 7] & 0x38); // headphone output path
        Assert.Equal(0x00, hp[3 + 5]);        // speaker volume muted

        // 3. Auto Speaker Gain honors game's speaker volume & preamp gain (masking bit 0x08!),
        //    and falls back to clean +6 dB (0x02) when the game omits AUDIO_CONTROL2.
        var spkAuto = DualSenseBtPackets.BuildBt31StateReport(
            empty47, ref seq, hapticsStreaming: true, speakerActive: true, headphonesPlugged: false,
            0, 0, 0, 0, applyCustomLights: false, speakerGainAuto: true, gameSpeakerVolume: 0x42, gameAudioControl2: 0x0D);
        Assert.Equal(0x42, spkAuto[3 + 5]);
        Assert.Equal(0x05, spkAuto[3 + 37]); // 0x0D & ~0x08 == 0x05

        var spkAutoDefault = DualSenseBtPackets.BuildBt31StateReport(
            empty47, ref seq, hapticsStreaming: true, speakerActive: true, headphonesPlugged: false,
            0, 0, 0, 0, applyCustomLights: false, speakerGainAuto: true, gameSpeakerVolume: null, gameAudioControl2: null);
        Assert.Equal(0x64, spkAutoDefault[3 + 5]);
        Assert.Equal(0x80, spkAutoDefault[3 + 1] & 0x80);
        Assert.Equal(0x02, spkAutoDefault[3 + 37]); // Clean Sony stock +6 dB preamp gain

        // 4. Clean speaker route close when playback stops
        var closed = DualSenseBtPackets.BuildBt31StateReport(
            empty47, ref seq, hapticsStreaming: false, speakerActive: false, headphonesPlugged: false,
            0, 0, 0, 0, applyCustomLights: false, closeSpeakerRoute: true);
        Assert.Equal(0xA0, closed[3 + 0] & 0xA0);
        Assert.Equal(0x00, closed[3 + 5]);
        Assert.Equal(0x00, closed[3 + 7] & 0x38);
    }

    [Fact]
    public void UacSpeakerGain_ScalesOnlySpeakerChannelsNeverHaptics()
    {
        var pipeline = new HapticsAudioPipeline();
        var pcm = new byte[1024 * 8];
        for (int i = 0; i < 1024; i++)
        {
            short spk = 20000;
            short hap = 24000;
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 8 + 0, 2), spk);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 8 + 2, 2), spk);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 8 + 4, 2), hap);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 8 + 6, 2), hap);
        }

        // Muting Windows UAC1 speaker slider (gain=0.0) MUST zero speaker while keeping HD haptics at full strength!
        pipeline.PushInterleaved4ChPcm(pcm, speakerGainLinear: 0.0f);
        Assert.False(pipeline.IsSpeakerActive);
        Assert.True(pipeline.IsAudioActive);
        Assert.True(pipeline.HapticsPeakLeft > 0.3f);
        Assert.Equal(0f, pipeline.SpeakerPeakLeft);
    }

    [Fact]
    public void TriggerMotorPowerEdgeButtonsAndImuSanityCheck_WorkAccurately()
    {
        // High nibble scales adaptive triggers (60% -> 40% reduction = 4 << 4 = 0x40), preserving low nibble (0x03)
        Assert.Equal((byte)0x43, DualSenseBtPackets.ComputeTriggerMotorPowerByte(0x03, 60));
        Assert.Equal((byte)0x05, DualSenseBtPackets.ComputeTriggerMotorPowerByte(0x05, 100));
        Assert.Equal((byte)0xA2, DualSenseBtPackets.ComputeTriggerMotorPowerByte(0x02, 0));

        // DualSense Edge USB device descriptor reports authentic bcdDevice = 0x0101
        var edgeDev = DualSenseDescriptors.BuildDeviceDescriptor(DualSenseDescriptors.PidDualSenseEdge);
        Assert.Equal(0x0101, BitConverter.ToUInt16(edgeDev, 12));

        // DualSense Edge extra buttons (FnL/FnR/L4/R4) & TRRS mic status bits parse cleanly
        var bt = new byte[78];
        bt[0] = 0x31;
        bt[2 + 9] = 0xF0;  // FnLeft | FnRight | LeftPaddle | RightPaddle
        bt[2 + 53] = 0x07; // Headphones | HeadsetMic | HardwareMicMuted
        Assert.True(DualSenseInputState.TryParse(bt, out var st));
        Assert.True(st.FnLeft && st.FnRight && st.LeftPaddle && st.RightPaddle);
        Assert.True(st.HeadphonesPlugged && st.HeadsetMicPlugged && st.HardwareMicMuted);
        Assert.True(st.HasAnyUserActivity());

        // Factory 0x05 IMU calibration rejects corrupt excessive bias (> 1024 LSB)
        var bad05 = new byte[41];
        bad05[0] = 0x05;
        BitConverter.TryWriteBytes(bad05.AsSpan(1, 2), (short)5000); // corrupt pitch bias
        BitConverter.TryWriteBytes(bad05.AsSpan(7, 2), (short)10000);
        BitConverter.TryWriteBytes(bad05.AsSpan(9, 2), (short)-10000);
        BitConverter.TryWriteBytes(bad05.AsSpan(11, 2), (short)10000);
        BitConverter.TryWriteBytes(bad05.AsSpan(13, 2), (short)-10000);
        BitConverter.TryWriteBytes(bad05.AsSpan(15, 2), (short)10000);
        BitConverter.TryWriteBytes(bad05.AsSpan(17, 2), (short)-10000);
        BitConverter.TryWriteBytes(bad05.AsSpan(19, 2), (short)540);
        BitConverter.TryWriteBytes(bad05.AsSpan(21, 2), (short)540);
        var imu = new ImuCalibration();
        Assert.False(imu.LoadFromFeature05(bad05));
    }

    [Fact]
    public void EdgeProfileLockFirmware20ParserAndUsbNvsFraming_MatchHardwareSpec()
    {
        // 1. DualSense Edge Profile-Switch Lock sets valid_flag2 bit 0x40 and byte 40 = 0x80 (locked) / 0x00 (unlocked)
        var empty47 = new byte[47];
        byte seq = 1;
        var locked = DualSenseBtPackets.BuildBt31StateReport(
            empty47, ref seq, hapticsStreaming: false, speakerActive: false, headphonesPlugged: false,
            0, 0, 0, 0, applyCustomLights: false, updateEdgeProfileLock: true, blockEdgeProfileSwitching: true);
        Assert.Equal(0x40, locked[3 + 38] & 0x40);
        Assert.Equal(0x80, locked[3 + 40]);

        var unlocked = DualSenseBtPackets.BuildBt31StateReport(
            empty47, ref seq, hapticsStreaming: false, speakerActive: false, headphonesPlugged: false,
            0, 0, 0, 0, applyCustomLights: false, updateEdgeProfileLock: true, blockEdgeProfileSwitching: false);
        Assert.Equal(0x40, unlocked[3 + 38] & 0x40);
        Assert.Equal(0x00, unlocked[3 + 40]);

        // 2. Feature 0x20 parser decodes board model (BDM-010..060X), build date, and update version
        var fwDs5 = DualSenseFirmwareInfo.ParseFeature20(DualSenseDescriptors.FallbackFeature20DualSense, isEdge: false);
        Assert.NotNull(fwDs5);
        Assert.Equal("BDM-040", DualSenseFirmwareInfo.DecodeBoardModel(0x00000600));
        Assert.Equal("BDM-050", DualSenseFirmwareInfo.DecodeBoardModel(0x00000700));
        Assert.False(string.IsNullOrEmpty(fwDs5!.BuildDate));

        var fwEdge = DualSenseFirmwareInfo.ParseFeature20(DualSenseDescriptors.FallbackFeature20Edge, isEdge: true);
        Assert.NotNull(fwEdge);
        Assert.Equal("DualSense Edge", fwEdge!.BoardModel);
        Assert.Contains("Sep 19 2025", fwEdge.BuildDate);

        // 3. USB NVS calibration command packets & response header verifier
        var nvsBeginCenter = DualSenseUsbNvsCalibrator.BuildNvsCommandReport(0x82, 1, 1, 1);
        Assert.Equal(64, nvsBeginCenter.Length);
        Assert.Equal(0x82, nvsBeginCenter[0]);
        Assert.Equal(1, nvsBeginCenter[1]);
        Assert.Equal(1, nvsBeginCenter[2]);
        Assert.Equal(1, nvsBeginCenter[3]);

        Assert.True(DualSenseUsbNvsCalibrator.MatchesCalibrationResponse([0x83, 0x01, 0x01, 0x01], 0x83010101));
        Assert.True(DualSenseUsbNvsCalibrator.MatchesCalibrationResponse([0x83, 0x01, 0x02, 0x02], 0x83010202));
        Assert.False(DualSenseUsbNvsCalibrator.MatchesCalibrationResponse([0x83, 0x01, 0x01, 0xFF], 0x83010102));
    }

    [Fact]
    public void CompactBt32HapticsOnly_AndWasapiDitherSilenceGate_PreventBtRadioFlooding()
    {
        // 1. 142-byte 0x32 haptics-only packet matches DS5Dongle layout with valid CRC32 (74% less BT airtime than 0x39!)
        var hap = new sbyte[128];
        hap[0] = 42;
        hap[127] = -42;
        byte seq = 3;
        byte blk = 10;

        var pkt = DualSenseBtPackets.BuildBt32HapticsOnlyReport(ref seq, ref blk, hap, micCaptureActive: false);
        Assert.Equal(142, pkt.Length);
        Assert.Equal(0x32, pkt[0]);
        Assert.Equal((byte)(3 << 4), pkt[1]);
        Assert.Equal(0x91, pkt[2]);
        Assert.Equal(0x04, pkt[3]);
        Assert.Equal(0x66, pkt[4]);
        Assert.Equal(127, pkt[5]);
        Assert.Equal(127, pkt[6]);
        Assert.Equal(12, pkt[7]);
        Assert.Equal(0xD2, pkt[8]);
        Assert.Equal(0x40, pkt[9]);
        Assert.Equal(42, unchecked((sbyte)pkt[10]));
        Assert.Equal(-42, unchecked((sbyte)pkt[137]));
        Assert.Equal(Crc32DualSense.Compute(Crc32DualSense.OutputSeed, pkt.AsSpan(0, 138)), BitConverter.ToUInt32(pkt, 138));

        // Mic uplink sets bit 0 (0x67)
        var pktMic = DualSenseBtPackets.BuildBt32HapticsOnlyReport(ref seq, ref blk, hap, micCaptureActive: true);
        Assert.Equal(0x67, pktMic[4]);

        // 2. Windows WASAPI mixer ±8 LSB dither MUST stay gated off (0 kbps idle BT TX!)
        var pipeline = new HapticsAudioPipeline();
        var ditherPcm = new byte[480 * 8];
        for (int i = 0; i < 480; i++)
        {
            short d = (short)((i % 2 == 0) ? 5 : -5);
            BitConverter.TryWriteBytes(ditherPcm.AsSpan(i * 8 + 0, 2), d);
            BitConverter.TryWriteBytes(ditherPcm.AsSpan(i * 8 + 2, 2), d);
            BitConverter.TryWriteBytes(ditherPcm.AsSpan(i * 8 + 4, 2), d);
            BitConverter.TryWriteBytes(ditherPcm.AsSpan(i * 8 + 6, 2), d);
        }
        pipeline.PushInterleaved4ChPcm(ditherPcm);
        Assert.False(pipeline.IsAudioActive);
        Assert.False(pipeline.IsSpeakerActive);

        // 3. Controller Speaker Volume (0..100%) smooth perceptual curve & 0% hardware mute (headphones unaffected)
        Assert.Equal(0f, HapticsAudioPipeline.SpeakerVolumePercentToLinear(0));
        Assert.Equal(1f, HapticsAudioPipeline.SpeakerVolumePercentToLinear(100));
        float halfVol = HapticsAudioPipeline.SpeakerVolumePercentToLinear(50);
        Assert.InRange(halfVol, 0.30f, 0.45f);

        var empty47 = new byte[47];
        var mutedSpk = DualSenseBtPackets.BuildBt31StateReport(
            empty47, ref seq, hapticsStreaming: true, speakerActive: true, headphonesPlugged: false,
            0, 0, 0, 0, applyCustomLights: false, speakerVolumePercent: 0);
        Assert.Equal(0x00, mutedSpk[3 + 5]);
        Assert.Equal(0x00, mutedSpk[3 + 7] & 0x38);

        var hpWithZeroSpk = DualSenseBtPackets.BuildBt31StateReport(
            empty47, ref seq, hapticsStreaming: true, speakerActive: true, headphonesPlugged: true,
            0, 0, 0, 0, applyCustomLights: false, speakerVolumePercent: 0);
        Assert.Equal(0x7F, hpWithZeroSpk[3 + 4]); // 3.5mm headphones remain full volume
    }
}

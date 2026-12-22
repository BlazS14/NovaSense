using NovaSense.Core.Config;

namespace NovaSense.Core.Protocol;

/// <summary>
/// Encodes authentic 11-byte Sony DualSense adaptive trigger effect blocks (L2 &amp; R2)
/// and detects native game trigger commands so Yield-to-Game keeps native game effects intact.
/// </summary>
public sealed class DualSenseTriggers
{
    public const int TriggerBlockLength = 11;

    private readonly object _lock = new();
    private long _lastGameLeftTicks;
    private long _lastGameRightTicks;
    private readonly byte[] _lastGameLeft = new byte[TriggerBlockLength];
    private readonly byte[] _lastGameRight = new byte[TriggerBlockLength];
    private bool _gameLeftActive;
    private bool _gameRightActive;

    private long _testPulseUntilTicks;

    public void TriggerTestPulse(int durationMs = 1500)
    {
        lock (_lock)
        {
            _testPulseUntilTicks = Environment.TickCount64 + durationMs;
        }
    }

    public void ObserveGameOutputReport(ReadOnlySpan<byte> usbPayload47)
    {
        if (usbPayload47.Length < 32)
            return;

        byte flags0 = usbPayload47[0];
        bool hasRight = (flags0 & 0x04) != 0;
        bool hasLeft = (flags0 & 0x08) != 0;
        if (!hasRight && !hasLeft)
            return;

        long now = Environment.TickCount64;
        lock (_lock)
        {
            if (hasRight)
            {
                var rSlice = usbPayload47.Slice(10, TriggerBlockLength);
                rSlice.CopyTo(_lastGameRight);
                // Mode 0x05 = Off/No Resistance, 0x00 = Off
                _gameRightActive = rSlice[0] is not (0x00 or 0x05);
                if (_gameRightActive)
                    _lastGameRightTicks = now;
            }
            if (hasLeft)
            {
                var lSlice = usbPayload47.Slice(21, TriggerBlockLength);
                lSlice.CopyTo(_lastGameLeft);
                _gameLeftActive = lSlice[0] is not (0x00 or 0x05);
                if (_gameLeftActive)
                    _lastGameLeftTicks = now;
            }
        }
    }

    public void ApplyToPayload(Span<byte> payload47, NovaSettings settings)
    {
        if (payload47.Length < 32)
            return;

        long now = Environment.TickCount64;
        bool testing;
        bool yieldLeft;
        bool yieldRight;

        lock (_lock)
        {
            testing = now < _testPulseUntilTicks;
            yieldLeft = !testing && settings.YieldToGameTriggers && _gameLeftActive && (now - _lastGameLeftTicks) < 4000;
            yieldRight = !testing && settings.YieldToGameTriggers && _gameRightActive && (now - _lastGameRightTicks) < 4000;

            if (yieldRight)
            {
                payload47[0] |= 0x04;
                _lastGameRight.CopyTo(payload47.Slice(10, TriggerBlockLength));
            }
            if (yieldLeft)
            {
                payload47[0] |= 0x08;
                _lastGameLeft.CopyTo(payload47.Slice(21, TriggerBlockLength));
            }
        }

        var leftPreset = settings.LeftTriggerPreset;
        var rightPreset = settings.LinkTriggers ? settings.LeftTriggerPreset : settings.RightTriggerPreset;
        int leftStart = settings.LeftTriggerStart;
        int leftStrength = settings.LeftTriggerStrength;
        int rightStart = settings.LinkTriggers ? settings.LeftTriggerStart : settings.RightTriggerStart;
        int rightStrength = settings.LinkTriggers ? settings.LeftTriggerStrength : settings.RightTriggerStrength;

        if (!yieldRight && (rightPreset != TriggerEffectPreset.Off || testing))
        {
            payload47[0] |= 0x04;
            EncodeEffect(payload47.Slice(10, TriggerBlockLength),
                rightPreset == TriggerEffectPreset.Off ? TriggerEffectPreset.Weapon : rightPreset,
                rightStart, rightStrength, settings.TriggerVibrationHz);
        }

        if (!yieldLeft && (leftPreset != TriggerEffectPreset.Off || testing))
        {
            payload47[0] |= 0x08;
            EncodeEffect(payload47.Slice(21, TriggerBlockLength),
                leftPreset == TriggerEffectPreset.Off ? TriggerEffectPreset.Weapon : leftPreset,
                leftStart, leftStrength, settings.TriggerVibrationHz);
        }
    }

    /// <summary>
    /// Encodes a DualSense hardware trigger effect into an 11-byte trigger block.
    /// Hardware modes: 0x05 = Off, 0x01 = Continuous Resistance, 0x02 = Section/Weapon,
    /// 0x06 = Vibration, 0x22 = Bow, 0x26 = Machine/Rapid Pulse.
    /// </summary>
    public static void EncodeEffect(
        Span<byte> block11,
        TriggerEffectPreset preset,
        int startZone,
        int strength,
        int vibrationHz = 28)
    {
        block11[..TriggerBlockLength].Clear();
        int start = Math.Clamp(startZone, 0, 8);
        int str = Math.Clamp(strength, 1, 8);
        byte startByte = (byte)(start * 28); // 0..224
        byte forceByte = (byte)Math.Clamp(str * 31, 16, 255);
        byte hz = (byte)Math.Clamp(vibrationHz, 5, 60);

        switch (preset)
        {
            case TriggerEffectPreset.Off:
                block11[0] = 0x05; // Clean release
                break;

            case TriggerEffectPreset.HairTrigger:
                // Sharp early digital click-wall right near the top of pull (Section mode 0x02)
                block11[0] = 0x02;
                block11[1] = 0x18; // Start very early
                block11[2] = 0x30; // Short crisp snap break
                block11[3] = forceByte;
                break;

            case TriggerEffectPreset.Rigid:
                // Continuous smooth resistance from startZone to bottom (Mode 0x01)
                block11[0] = 0x01;
                block11[1] = startByte;
                block11[2] = forceByte;
                break;

            case TriggerEffectPreset.Weapon:
                // Classic two-stage firearm trigger wall + clean snap break (Mode 0x02)
                block11[0] = 0x02;
                block11[1] = (byte)Math.Clamp(start * 26 + 32, 32, 160);
                block11[2] = (byte)Math.Clamp(start * 26 + 115, 96, 235);
                block11[3] = forceByte;
                break;

            case TriggerEffectPreset.Bow:
                // Progressive tension build + snapback (Mode 0x22)
                block11[0] = 0x22;
                ushort bowMask = (ushort)((1 << Math.Clamp(start + 1, 1, 8)) | (1 << Math.Clamp(start + 4, 3, 9)));
                block11[1] = (byte)(bowMask & 0xFF);
                block11[2] = (byte)((bowMask >> 8) & 0x03);
                block11[3] = (byte)(((Math.Clamp(str - 1, 0, 7)) & 0x07) | ((Math.Clamp(str - 1, 0, 7) & 0x07) << 3));
                break;

            case TriggerEffectPreset.MachineGun:
                // Rapid recoil oscillation across active pull zone (Mode 0x26)
                block11[0] = 0x26;
                ushort mgMask = (ushort)((1 << Math.Clamp(start + 1, 1, 7)) | (1 << 9));
                block11[1] = (byte)(mgMask & 0xFF);
                block11[2] = (byte)((mgMask >> 8) & 0x03);
                block11[3] = (byte)((Math.Clamp(str - 1, 0, 7) & 0x07) | ((Math.Clamp(str / 2, 0, 7) & 0x07) << 3));
                block11[4] = hz;
                block11[5] = 0x00;
                break;

            case TriggerEffectPreset.Vibration:
                // Engine / continuous hum vibration from startZone onward (Mode 0x06)
                block11[0] = 0x06;
                block11[1] = hz;
                block11[2] = forceByte;
                block11[3] = startByte;
                break;
        }
    }
}

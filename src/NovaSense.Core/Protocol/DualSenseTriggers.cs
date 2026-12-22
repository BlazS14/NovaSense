using NovaSense.Core.Config;

namespace NovaSense.Core.Protocol;

/// <summary>
/// Encodes authentic 11-byte Sony DualSense adaptive trigger effect blocks (L2 &amp; R2)
/// using official PS5 hardware opcodes:
/// - 0x05 = Off (explicitly releases latched motor tension!)
/// - 0x21 = Feedback / Rigid continuous resistance across zones
/// - 0x22 = Bow (progressive tension + crisp snapback)
/// - 0x25 = Weapon / HairTrigger (tactile wall + sharp snap break)
/// - 0x26 = Vibration (continuous multi-zone high-frequency rumble)
/// - 0x27 = Machine / MachineGun (rhythmic mechanical kickback pushing your finger back!)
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

    public void TriggerTestPulse(int durationMs = 2000)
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

        // Always write R2 (including 0x05 Off) when not yielding to a game so changing to Off releases the motor!
        if (!yieldRight)
        {
            payload47[0] |= 0x04;
            var preset = (testing && rightPreset == TriggerEffectPreset.Off) ? TriggerEffectPreset.Weapon : rightPreset;
            EncodeEffect(payload47.Slice(10, TriggerBlockLength), preset, rightStart, rightStrength, settings.TriggerVibrationHz);
        }

        // Always write L2 (including 0x05 Off) when not yielding to a game so changing to Off releases the motor!
        if (!yieldLeft)
        {
            payload47[0] |= 0x08;
            var preset = (testing && leftPreset == TriggerEffectPreset.Off) ? TriggerEffectPreset.Weapon : leftPreset;
            EncodeEffect(payload47.Slice(21, TriggerBlockLength), preset, leftStart, leftStrength, settings.TriggerVibrationHz);
        }
    }

    public static void EncodeEffect(
        Span<byte> block11,
        TriggerEffectPreset preset,
        int startZone,
        int strength,
        int vibrationHz = 16)
    {
        block11[..TriggerBlockLength].Clear();
        int start = Math.Clamp(startZone, 0, 8);
        int str = Math.Clamp(strength, 1, 8);
        byte str3 = (byte)((str - 1) & 0x07); // 3-bit hardware force 0..7
        byte hz = (byte)Math.Clamp(vibrationHz, 4, 60);

        switch (preset)
        {
            case TriggerEffectPreset.Off:
                block11[0] = 0x05; // Explicit hardware release (clears latched resistance)
                break;

            case TriggerEffectPreset.HairTrigger:
            {
                // Ultra-early tactile click-wall right near the top of pull (Weapon 0x25, zones 1..2)
                block11[0] = 0x25;
                ushort mask = (1 << 1) | (1 << 2);
                block11[1] = (byte)(mask & 0xFF);
                block11[2] = (byte)((mask >> 8) & 0x03);
                block11[3] = str3;
                break;
            }

            case TriggerEffectPreset.Rigid:
            {
                // Official Feedback mode (0x21): smooth constant resistance across all zones start..9
                block11[0] = 0x21;
                ushort activeZones = 0;
                uint forceZones = 0;
                for (int z = start; z < 10; z++)
                {
                    activeZones |= (ushort)(1 << z);
                    forceZones |= (uint)str3 << (3 * z);
                }
                block11[1] = (byte)(activeZones & 0xFF);
                block11[2] = (byte)((activeZones >> 8) & 0x03);
                block11[3] = (byte)(forceZones & 0xFF);
                block11[4] = (byte)((forceZones >> 8) & 0xFF);
                block11[5] = (byte)((forceZones >> 16) & 0xFF);
                block11[6] = (byte)((forceZones >> 24) & 0xFF);
                break;
            }

            case TriggerEffectPreset.Weapon:
            {
                // Official Weapon mode (0x25): crisp two-stage wall from start..end then snap release
                block11[0] = 0x25;
                int sPos = Math.Clamp(start, 2, 7);
                int ePos = Math.Clamp(sPos + 2, 3, 8);
                ushort mask = (ushort)((1 << sPos) | (1 << ePos));
                block11[1] = (byte)(mask & 0xFF);
                block11[2] = (byte)((mask >> 8) & 0x03);
                block11[3] = str3;
                break;
            }

            case TriggerEffectPreset.Bow:
            {
                // Official Bow mode (0x22): progressive tension build + forceful snapback
                block11[0] = 0x22;
                int sPos = Math.Clamp(start, 1, 6);
                int ePos = Math.Clamp(sPos + 3, 4, 8);
                ushort mask = (ushort)((1 << sPos) | (1 << ePos));
                block11[1] = (byte)(mask & 0xFF);
                block11[2] = (byte)((mask >> 8) & 0x03);
                byte snap = (byte)Math.Clamp((int)str3, 1, 7);
                block11[3] = (byte)((str3 & 0x07) | ((snap & 0x07) << 3));
                break;
            }

            case TriggerEffectPreset.MachineGun:
            {
                // Official Machine mode (0x27): forceful rhythmic kickback pushing finger back & forth!
                // Requires period >= 1 and distinct ampA/ampB (e.g. max kick vs low recoil reset).
                block11[0] = 0x27;
                int sPos = Math.Clamp(start, 1, 7);
                int ePos = 9;
                ushort mask = (ushort)((1 << sPos) | (1 << ePos));
                byte ampA = (byte)Math.Clamp((int)str3, 2, 7);      // Strong kickback peak
                byte ampB = (byte)Math.Clamp(str3 / 2, 1, 5);       // Distinct second pulse phase
                block11[1] = (byte)(mask & 0xFF);
                block11[2] = (byte)((mask >> 8) & 0x03);
                block11[3] = (byte)((ampA & 0x07) | ((ampB & 0x07) << 3));
                block11[4] = (byte)Math.Clamp((int)hz, 6, 40);      // Rapid mechanical kick frequency (Hz)
                block11[5] = 2;                                // Non-zero cycle period (required for oscillation!)
                break;
            }

            case TriggerEffectPreset.Vibration:
            {
                // Official Multi-Zone Vibration mode (0x26): buzzes continuously across zones start..9
                block11[0] = 0x26;
                ushort activeZones = 0;
                uint ampZones = 0;
                for (int z = start; z < 10; z++)
                {
                    activeZones |= (ushort)(1 << z);
                    ampZones |= (uint)str3 << (3 * z);
                }
                block11[1] = (byte)(activeZones & 0xFF);
                block11[2] = (byte)((activeZones >> 8) & 0x03);
                block11[3] = (byte)(ampZones & 0xFF);
                block11[4] = (byte)((ampZones >> 8) & 0xFF);
                block11[5] = (byte)((ampZones >> 16) & 0xFF);
                block11[6] = (byte)((ampZones >> 24) & 0xFF);
                block11[9] = hz; // Hardware vibration frequency byte for 0x26!
                break;
            }
        }
    }
}

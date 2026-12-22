using NovaSense.Core.Config;
using NovaSense.Core.Logging;

namespace NovaSense.Core.Protocol;

/// <summary>
/// Encodes authentic 11-byte Sony DualSense adaptive trigger effect blocks (L2 &amp; R2)
/// using official PS5 hardware opcodes:
/// - 0x05 = Off (explicitly releases latched motor tension!)
/// - 0x21 = Feedback / Rigid continuous resistance across zones
/// - 0x22 = Bow (progressive tension + crisp snapback)
/// - 0x25 = Weapon / HairTrigger (tactile wall + sharp snap break; start >= 2)
/// - 0x26 = Vibration (continuous multi-zone high-frequency rumble)
/// - 0x27 = Machine / MachineGun (rhythmic mechanical kickback pushing your finger back!)
///
/// Faithfully preserves latched native game triggers:
/// - Treats game opcode 0x00 as hardware NO-OP (never clears latched game trigger!)
/// - Keeps latched game triggers alive while the game is active (no 4-second wipeout!)
/// - Automatically switches to live NovaSense preview while NovaSense is the foreground window
///   or during Test Pulse, then restores the game's triggers when returning to the game.
/// </summary>
public sealed class DualSenseTriggers
{
    public const int TriggerBlockLength = 11;
    private const long GameIdleTimeoutMs = 30_000;

    private readonly object _lock = new();
    private long _lastAnyGameReportTicks;
    private readonly byte[] _lastGameLeft = new byte[TriggerBlockLength];
    private readonly byte[] _lastGameRight = new byte[TriggerBlockLength];
    private bool _gameLeftActive;
    private bool _gameRightActive;
    private bool _gameLeftPendingOff;
    private bool _gameRightPendingOff;

    private bool _novaLeftWasActive;
    private bool _novaRightWasActive;
    private readonly byte[] _lastAppliedLeft = new byte[TriggerBlockLength];
    private readonly byte[] _lastAppliedRight = new byte[TriggerBlockLength];
    private bool _hasAppliedLeft;
    private bool _hasAppliedRight;
    private byte _lastLoggedGameL;
    private byte _lastLoggedGameR;

    private long _testPulseUntilTicks;
    private string _activeSourceLabel = "Idle";

    public string ActiveSourceLabel
    {
        get { lock (_lock) return _activeSourceLabel; }
    }

    public void TriggerTestPulse(int durationMs = 5000)
    {
        lock (_lock)
        {
            _testPulseUntilTicks = Environment.TickCount64 + durationMs;
            _hasAppliedLeft = false;
            _hasAppliedRight = false;
        }
    }

    public void ObserveGameOutputReport(ReadOnlySpan<byte> usbPayload47, int slotIndex = 0)
    {
        if (usbPayload47.Length < 32)
            return;

        long now = Environment.TickCount64;
        byte flags0 = usbPayload47[0];
        bool hasRight = (flags0 & 0x04) != 0;
        bool hasLeft = (flags0 & 0x08) != 0;

        byte logL = 0, logR = 0;
        bool shouldLog = false;

        lock (_lock)
        {
            _lastAnyGameReportTicks = now;

            if (hasRight)
            {
                var rSlice = usbPayload47.Slice(10, TriggerBlockLength);
                byte mode = rSlice[0];
                if (mode == 0x05)
                {
                    // Explicit hardware Off from the game
                    _gameRightActive = false;
                    _gameRightPendingOff = true;
                    rSlice.CopyTo(_lastGameRight);
                }
                else if (mode != 0x00)
                {
                    // Active game trigger effect (0x01, 0x02, 0x06, 0x21..0x27, 0xFC, etc.)
                    // NOTE: 0x00 is hardware NO-OP — intentionally ignored so rumble/LED packets
                    // with flags0=0xFF and zeroed trigger blocks never kill latched game triggers!
                    _gameRightActive = true;
                    _gameRightPendingOff = false;
                    rSlice.CopyTo(_lastGameRight);
                }
            }

            if (hasLeft)
            {
                var lSlice = usbPayload47.Slice(21, TriggerBlockLength);
                byte mode = lSlice[0];
                if (mode == 0x05)
                {
                    _gameLeftActive = false;
                    _gameLeftPendingOff = true;
                    lSlice.CopyTo(_lastGameLeft);
                }
                else if (mode != 0x00)
                {
                    _gameLeftActive = true;
                    _gameLeftPendingOff = false;
                    lSlice.CopyTo(_lastGameLeft);
                }
            }

            byte curL = _gameLeftActive ? _lastGameLeft[0] : (byte)0x05;
            byte curR = _gameRightActive ? _lastGameRight[0] : (byte)0x05;
            if ((hasLeft || hasRight) && (curL != _lastLoggedGameL || curR != _lastLoggedGameR))
            {
                _lastLoggedGameL = curL;
                _lastLoggedGameR = curR;
                logL = curL;
                logR = curR;
                shouldLog = true;
            }
        }

        if (shouldLog)
        {
            NovaLog.Info($"[P{slotIndex + 1}] Game adaptive triggers updated (L2=0x{logL:X2}, R2=0x{logR:X2})");
        }
    }

    public void ApplyToPayload(Span<byte> payload47, NovaSettings settings, bool forcePreview = false, bool onlyIfChanged = false)
    {
        if (payload47.Length < 32)
            return;

        long now = Environment.TickCount64;
        var leftPreset = settings.LeftTriggerPreset;
        var rightPreset = settings.LinkTriggers ? settings.LeftTriggerPreset : settings.RightTriggerPreset;
        int leftStart = settings.LeftTriggerStart;
        int leftStrength = settings.LeftTriggerStrength;
        int rightStart = settings.LinkTriggers ? settings.LeftTriggerStart : settings.RightTriggerStart;
        int rightStrength = settings.LinkTriggers ? settings.LeftTriggerStrength : settings.RightTriggerStrength;

        bool testing;
        bool gameStillAlive;
        bool gameRightActive;
        bool gameLeftActive;
        bool gameRightPendingOff;
        bool gameLeftPendingOff;
        byte[] gameRightCopy = new byte[TriggerBlockLength];
        byte[] gameLeftCopy = new byte[TriggerBlockLength];
        bool novaLeftWasActive;
        bool novaRightWasActive;

        lock (_lock)
        {
            testing = now < _testPulseUntilTicks;
            gameStillAlive = _lastAnyGameReportTicks != 0 && (now - _lastAnyGameReportTicks) < GameIdleTimeoutMs;
            if (!gameStillAlive)
            {
                _gameLeftActive = false;
                _gameRightActive = false;
            }

            gameRightActive = _gameRightActive;
            gameLeftActive = _gameLeftActive;
            gameRightPendingOff = _gameRightPendingOff;
            gameLeftPendingOff = _gameLeftPendingOff;
            _gameRightPendingOff = false;
            _gameLeftPendingOff = false;

            Array.Copy(_lastGameRight, gameRightCopy, TriggerBlockLength);
            Array.Copy(_lastGameLeft, gameLeftCopy, TriggerBlockLength);

            novaLeftWasActive = _novaLeftWasActive;
            novaRightWasActive = _novaRightWasActive;
        }

        bool novaOverride = testing || forcePreview || !settings.YieldToGameTriggers;

        // Clear raw trigger bits first so stale/zeroed blocks from unrelated game packets never leak in.
        payload47[0] &= unchecked((byte)~0x0C);

        bool appliedGameR = false, appliedGameL = false;
        bool appliedNovaR = false, appliedNovaL = false;

        // --- RIGHT TRIGGER (R2) ---
        if (!novaOverride && gameRightActive)
        {
            payload47[0] |= 0x04;
            gameRightCopy.CopyTo(payload47.Slice(10, TriggerBlockLength));
            appliedGameR = true;
            novaRightWasActive = false;
        }
        else if (testing || rightPreset != TriggerEffectPreset.Off)
        {
            var preset = (testing && rightPreset == TriggerEffectPreset.Off) ? TriggerEffectPreset.Weapon : rightPreset;
            payload47[0] |= 0x04;
            EncodeEffect(payload47.Slice(10, TriggerBlockLength), preset, rightStart, rightStrength, settings.TriggerVibrationHz);
            appliedNovaR = true;
            novaRightWasActive = true;
        }
        else if (novaRightWasActive || gameRightPendingOff || (forcePreview && gameRightActive))
        {
            // Explicitly release hardware tension once when transitioning to Off (or previewing Off over a background game)
            payload47[0] |= 0x04;
            EncodeEffect(payload47.Slice(10, TriggerBlockLength), TriggerEffectPreset.Off, 0, 1);
            novaRightWasActive = false;
        }

        // --- LEFT TRIGGER (L2) ---
        if (!novaOverride && gameLeftActive)
        {
            payload47[0] |= 0x08;
            gameLeftCopy.CopyTo(payload47.Slice(21, TriggerBlockLength));
            appliedGameL = true;
            novaLeftWasActive = false;
        }
        else if (testing || leftPreset != TriggerEffectPreset.Off)
        {
            var preset = (testing && leftPreset == TriggerEffectPreset.Off) ? TriggerEffectPreset.Weapon : leftPreset;
            payload47[0] |= 0x08;
            EncodeEffect(payload47.Slice(21, TriggerBlockLength), preset, leftStart, leftStrength, settings.TriggerVibrationHz);
            appliedNovaL = true;
            novaLeftWasActive = true;
        }
        else if (novaLeftWasActive || gameLeftPendingOff || (forcePreview && gameLeftActive))
        {
            payload47[0] |= 0x08;
            EncodeEffect(payload47.Slice(21, TriggerBlockLength), TriggerEffectPreset.Off, 0, 1);
            novaLeftWasActive = false;
        }

        // If called from an idle LED heartbeat (onlyIfChanged=true), suppress redundant trigger valid bits
        // when the 11-byte trigger command is byte-for-byte identical to what the controller already received.
        if ((payload47[0] & 0x04) != 0)
        {
            var rBlock = payload47.Slice(10, TriggerBlockLength);
            lock (_lock)
            {
                if (onlyIfChanged && _hasAppliedRight && rBlock.SequenceEqual(_lastAppliedRight))
                {
                    payload47[0] &= unchecked((byte)~0x04);
                }
                else
                {
                    rBlock.CopyTo(_lastAppliedRight);
                    _hasAppliedRight = true;
                }
            }
        }
        if ((payload47[0] & 0x08) != 0)
        {
            var lBlock = payload47.Slice(21, TriggerBlockLength);
            lock (_lock)
            {
                if (onlyIfChanged && _hasAppliedLeft && lBlock.SequenceEqual(_lastAppliedLeft))
                {
                    payload47[0] &= unchecked((byte)~0x08);
                }
                else
                {
                    lBlock.CopyTo(_lastAppliedLeft);
                    _hasAppliedLeft = true;
                }
            }
        }

        string sourceLabel = (appliedGameL || appliedGameR)
            ? $"Native Game (L2: 0x{(appliedGameL ? gameLeftCopy[0] : 5):X2}, R2: 0x{(appliedGameR ? gameRightCopy[0] : 5):X2})"
            : testing
                ? "NovaSense Test Pulse"
                : (appliedNovaL || appliedNovaR)
                    ? (forcePreview ? $"NovaSense Preview ({leftPreset})" : $"NovaSense ({leftPreset})")
                    : "Standby (Off)";

        lock (_lock)
        {
            _novaLeftWasActive = novaLeftWasActive;
            _novaRightWasActive = novaRightWasActive;
            _activeSourceLabel = sourceLabel;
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
                // Earliest firmware-valid Weapon click-wall (opcode 0x25 requires start >= 2, end > start).
                // Zones 2..3 produce an immediate, crisp micro-switch snap right at the top of trigger travel!
                block11[0] = 0x25;
                ushort mask = (1 << 2) | (1 << 3);
                block11[1] = (byte)(mask & 0xFF);
                block11[2] = (byte)((mask >> 8) & 0x03);
                block11[3] = (byte)Math.Clamp((int)str3, 3, 7);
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
                block11[0] = 0x27;
                int sPos = Math.Clamp(start, 1, 7);
                int ePos = 9;
                ushort mask = (ushort)((1 << sPos) | (1 << ePos));
                byte ampA = (byte)Math.Clamp((int)str3, 2, 7);
                byte ampB = (byte)Math.Clamp(str3 / 2, 1, 5);
                block11[1] = (byte)(mask & 0xFF);
                block11[2] = (byte)((mask >> 8) & 0x03);
                block11[3] = (byte)((ampA & 0x07) | ((ampB & 0x07) << 3));
                block11[4] = (byte)Math.Clamp((int)hz, 6, 40);
                block11[5] = 2;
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
                block11[9] = hz;
                break;
            }
        }
    }
}

using NovaSense.Core.Config;

namespace NovaSense.Core.Features;

public readonly record struct LightOutput(
    byte R,
    byte G,
    byte B,
    byte PlayerLedMask,
    bool OverrideGame,
    byte PlayerLedBrightness = 0); // 0=High, 1=Medium, 2=Low (hardware dimmer)

/// <summary>
/// Computes DualSense lightbar RGB and 5-LED player indicator state with smooth animations,
/// battery gradient, audio/haptics reactivity, multi-pad player colors, temporary flash feedback,
/// and smart Yield-to-Game passthrough.
/// </summary>
public sealed class LightbarEngine
{
    private static readonly (byte R, byte G, byte B)[] PlayerSlotColors =
    [
        (0, 118, 255),   // Player 1: PlayStation Blue
        (255, 52, 78),   // Player 2: Crimson Red
        (36, 214, 122),  // Player 3: Emerald Green
        (235, 62, 212),  // Player 4: Neon Magenta
        (255, 178, 24)   // Player 5: Solar Gold
    ];

    private readonly object _lock = new();
    private long _lastGameColorTicks;
    private long _lastGamePlayerTicks;
    private byte _gameR;
    private byte _gameG;
    private byte _gameB;
    private byte _gamePlayerLed;
    private bool _gameSetColor;
    private bool _gameSetPlayer;

    private long _flashUntilTicks;
    private byte _flashR;
    private byte _flashG;
    private byte _flashB;

    private readonly DateTime _epoch = DateTime.UtcNow;

    public void ObserveGameOutputReport(ReadOnlySpan<byte> usbPayload47)
    {
        if (usbPayload47.Length < 47)
            return;

        byte flags1 = usbPayload47[1];
        bool hasColor = (flags1 & 0x04) != 0;
        bool hasPlayer = (flags1 & 0x10) != 0;

        if (!hasColor && !hasPlayer)
            return;

        long now = Environment.TickCount64;
        lock (_lock)
        {
            if (hasColor)
            {
                _gameR = usbPayload47[44];
                _gameG = usbPayload47[45];
                _gameB = usbPayload47[46];
                _gameSetColor = (_gameR | _gameG | _gameB) != 0;
                if (_gameSetColor)
                    _lastGameColorTicks = now;
            }
            if (hasPlayer)
            {
                _gamePlayerLed = (byte)(usbPayload47[43] & 0x1F);
                _gameSetPlayer = _gamePlayerLed != 0;
                if (_gameSetPlayer)
                    _lastGamePlayerTicks = now;
            }
        }
    }

    public void TriggerFlash(byte r, byte g, byte b, int durationMs = 350)
    {
        lock (_lock)
        {
            _flashR = r;
            _flashG = g;
            _flashB = b;
            _flashUntilTicks = Environment.TickCount64 + durationMs;
        }
    }

    public LightOutput Compute(
        NovaSettings settings,
        int batteryPercent,
        bool isCharging,
        double? elapsedSecondsOverride = null,
        int playerSlotIndex = 0,
        float audioEnergy = 0f,
        bool forcePreview = false)
    {
        long now = Environment.TickCount64;
        double t = elapsedSecondsOverride ?? (DateTime.UtcNow - _epoch).TotalSeconds;
        byte computedLeds = ComputePlayerLeds(settings.PlayerLedMode, batteryPercent, playerSlotIndex);

        byte finalPlayerLeds = computedLeds;
        bool yieldedPlayerLeds = false;
        bool yieldColor = false;
        byte gameR = 0, gameG = 0, gameB = 0;

        lock (_lock)
        {
            if (!forcePreview && settings.YieldToGamePlayerLeds && _gameSetPlayer && (now - _lastGamePlayerTicks) < 15000)
            {
                finalPlayerLeds = _gamePlayerLed;
                yieldedPlayerLeds = true;
            }

            if (now < _flashUntilTicks)
            {
                return new LightOutput(_flashR, _flashG, _flashB, finalPlayerLeds, true, 0);
            }

            // Independent RGB lightbar yield (does not force-yield the 5-LED segment!)
            if (!forcePreview && settings.YieldToGameLightbar && _gameSetColor && (now - _lastGameColorTicks) < 15000)
            {
                yieldColor = true;
                gameR = _gameR;
                gameG = _gameG;
                gameB = _gameB;
            }
        }

        // Smooth hardware-faded charging breath for the 5-LED Battery Bar while actively charging:
        // Uses Sony's built-in LED fade (player_leds bit 0x20 = 0) with strictly symmetrical masks,
        // pulsing the next charging segment cleanly every 1.25s without touching valid_flag2/led_brightness!
        if (!yieldedPlayerLeds && settings.PlayerLedMode == PlayerLedMode.BatteryBar && isCharging)
        {
            finalPlayerLeds = ComputeChargingBatteryBarMask(batteryPercent, t);
        }

        if (yieldColor)
        {
            return new LightOutput(gameR, gameG, gameB, finalPlayerLeds, false, 0);
        }

        double brightness = Math.Clamp(settings.LightbarBrightness / 100.0, 0.0, 1.0);
        byte r, g, b;

        switch (settings.LightbarMode)
        {
            case LightbarMode.Off:
                r = g = b = 0;
                break;

            case LightbarMode.Solid:
                r = Scale(settings.LightbarR, brightness);
                g = Scale(settings.LightbarG, brightness);
                b = Scale(settings.LightbarB, brightness);
                break;

            case LightbarMode.PlayerSlotColor:
            {
                var c = GetSlotColor(playerSlotIndex);
                r = Scale(c.R, brightness);
                g = Scale(c.G, brightness);
                b = Scale(c.B, brightness);
                break;
            }

            case LightbarMode.BatteryGradient:
            {
                double norm = Math.Clamp((batteryPercent - 10.0) / 90.0, 0.0, 1.0);
                double hue = isCharging ? 185.0 - norm * 45.0 : norm * 130.0;
                double pulse = 1.0;
                if (isCharging)
                    pulse = 0.35 + 0.65 * (0.5 - 0.5 * Math.Cos(t * 2.0 * Math.PI * 0.30));
                else if (batteryPercent <= 10)
                    pulse = 0.25 + 0.75 * (0.5 - 0.5 * Math.Cos(t * 2.0 * Math.PI * 1.1));
                (r, g, b) = HsvToRgb(hue, 1.0, brightness * pulse);
                break;
            }

            case LightbarMode.Breathing:
            {
                double wave = 0.08 + 0.92 * (0.5 + 0.5 * Math.Sin(t * 2.0 * Math.PI * settings.BreathingSpeedHz));
                r = Scale(settings.LightbarR, brightness * wave);
                g = Scale(settings.LightbarG, brightness * wave);
                b = Scale(settings.LightbarB, brightness * wave);
                break;
            }

            case LightbarMode.Rainbow:
            {
                double hue = (t * settings.RainbowSpeedHz * 360.0) % 360.0;
                (r, g, b) = HsvToRgb(hue, 1.0, brightness);
                break;
            }

            case LightbarMode.AudioReactive:
            {
                // Ambient base glow + bright responsive surge on haptics/speaker hits
                double energy = Math.Clamp(audioEnergy, 0.0, 1.0);
                double factor = brightness * (0.20 + 0.80 * Math.Pow(energy, 0.75));
                byte baseR = settings.LightbarR;
                byte baseG = settings.LightbarG;
                byte baseB = settings.LightbarB;
                if ((baseR | baseG | baseB) == 0)
                    (baseR, baseG, baseB) = (0, 170, 255);
                // Shift subtly toward hot white/cyan on intense peaks
                r = Scale((byte)Math.Clamp(baseR + (int)(energy * 85), 0, 255), factor);
                g = Scale((byte)Math.Clamp(baseG + (int)(energy * 65), 0, 255), factor);
                b = Scale((byte)Math.Clamp(baseB + (int)(energy * 85), 0, 255), factor);
                break;
            }

            default:
                r = g = b = 0;
                break;
        }

        return new LightOutput(r, g, b, finalPlayerLeds, true, 0);
    }

    /// <summary>
    /// Computes a strictly symmetrical, firmware-0282+-safe charging animation mask for the 5-LED Battery Bar.
    /// Alternates smoothly every 1.25s using DualSense's native hardware LED fader (never toggling valid_flag2).
    /// Example at 75%: 4 outer LEDs (0x1B) stay solid while the center 5th LED (0x1F) smoothly breathes in and out.
    /// </summary>
    public static byte ComputeChargingBatteryBarMask(int batteryPercent, double elapsedSeconds)
    {
        bool highPhase = (((int)Math.Floor(elapsedSeconds / 1.25)) & 1) == 1;
        return batteryPercent switch
        {
            <= 20 => highPhase ? (byte)0x04 : (byte)0x00, // 0 <-> 1 LED
            <= 40 => highPhase ? (byte)0x0A : (byte)0x04, // 1 <-> 2 LEDs
            <= 60 => highPhase ? (byte)0x0E : (byte)0x0A, // 2 <-> 3 LEDs
            <= 80 => highPhase ? (byte)0x1F : (byte)0x1B, // 4 <-> 5 LEDs (center LED breathes!)
            _ => highPhase ? (byte)0x1F : (byte)0x1B      // 4 <-> 5 LEDs while topping off
        };
    }

    public static (byte R, byte G, byte B) GetSlotColor(int playerSlotIndex) =>
        PlayerSlotColors[Math.Clamp(playerSlotIndex, 0, PlayerSlotColors.Length - 1)];

    public static byte ComputePlayerLeds(PlayerLedMode mode, int batteryPercent, int playerSlotIndex = 0) => mode switch
    {
        PlayerLedMode.Off => 0x00,
        PlayerLedMode.Player1 => 0x04, // Center LED
        PlayerLedMode.Player2 => 0x0A, // Inner pair
        PlayerLedMode.Player3 => 0x15, // Outer + center
        PlayerLedMode.Player4 => 0x1B, // Four outer
        PlayerLedMode.All5 => 0x1F,
        PlayerLedMode.AutoPlayerSlot => playerSlotIndex switch
        {
            0 => 0x04, // P1
            1 => 0x0A, // P2
            2 => 0x15, // P3
            3 => 0x1B, // P4
            _ => 0x1F  // P5
        },
        // DualSense firmware 0282+ mirrors asymmetrical player LED bits (e.g. 0x0F -> 0x1F all 5 LEDs).
        // Use strictly symmetrical 1..5 LED patterns so every DualSense firmware renders the exact LED count.
        PlayerLedMode.BatteryBar => batteryPercent switch
        {
            <= 20 => 0x04, // 1 LED:  · · ● · ·
            <= 40 => 0x0A, // 2 LEDs: · ● · ● ·
            <= 60 => 0x0E, // 3 LEDs: · ● ● ● ·
            <= 80 => 0x1B, // 4 LEDs: ● ● · ● ●
            _ => 0x1F      // 5 LEDs: ● ● ● ● ●
        },
        _ => 0x04
    };

    public static (byte R, byte G, byte B) CalibrateForHardwareLed(byte r, byte g, byte b, bool enabled)
    {
        if (!enabled)
            return (r, g, b);

        // DualSense RGB LEDs are linear PWM with stronger green/blue diodes than red.
        // Apply sRGB -> linear gamma (2.1) and mild G/B balance so red looks pure red,
        // orange looks warm orange, and white looks crisp neutral white on hardware.
        return (
            GammaCorrect(r, 1.00),
            GammaCorrect(g, 0.86),
            GammaCorrect(b, 0.78)
        );
    }

    private static byte GammaCorrect(byte channel, double balance)
    {
        if (channel == 0) return 0;
        double linear = Math.Pow(channel / 255.0, 2.1) * balance;
        int v = (int)Math.Round(linear * 255.0);
        return (byte)Math.Clamp(v, 1, 255);
    }

    private static byte Scale(byte channel, double factor) =>
        (byte)Math.Clamp((int)Math.Round(channel * factor), 0, 255);

    public static (byte R, byte G, byte B) HsvToRgb(double hueDeg, double sat, double val)
    {
        hueDeg = ((hueDeg % 360.0) + 360.0) % 360.0;
        double c = val * sat;
        double x = c * (1.0 - Math.Abs(((hueDeg / 60.0) % 2.0) - 1.0));
        double m = val - c;

        (double r1, double g1, double b1) = hueDeg switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x)
        };

        return (
            (byte)Math.Clamp((int)Math.Round((r1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round((g1 + m) * 255.0), 0, 255),
            (byte)Math.Clamp((int)Math.Round((b1 + m) * 255.0), 0, 255)
        );
    }
}

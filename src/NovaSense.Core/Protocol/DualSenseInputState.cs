using System.Buffers.Binary;
using NovaSense.Core.Config;

namespace NovaSense.Core.Protocol;

public readonly record struct TouchPoint(bool Active, byte Id, ushort X, ushort Y);

public sealed record DualSenseInputState
{
    public const ushort TouchpadMaxX = 1919;
    public const ushort TouchpadMaxY = 1079;

    public byte LeftStickX { get; init; } = 128;
    public byte LeftStickY { get; init; } = 128;
    public byte RightStickX { get; init; } = 128;
    public byte RightStickY { get; init; } = 128;
    public byte LeftTrigger { get; init; }
    public byte RightTrigger { get; init; }

    // D-Pad (hat switch 0..7, 8 = neutral)
    public byte DpadHat { get; init; } = 8;
    public bool DpadUp => DpadHat is 0 or 1 or 7;
    public bool DpadRight => DpadHat is 1 or 2 or 3;
    public bool DpadDown => DpadHat is 3 or 4 or 5;
    public bool DpadLeft => DpadHat is 5 or 6 or 7;

    // Face & Shoulder Buttons
    public bool Square { get; init; }
    public bool Cross { get; init; }
    public bool Circle { get; init; }
    public bool Triangle { get; init; }
    public bool L1 { get; init; }
    public bool R1 { get; init; }
    public bool L2Digital { get; init; }
    public bool R2Digital { get; init; }
    public bool Create { get; init; }
    public bool Options { get; init; }
    public bool L3 { get; init; }
    public bool R3 { get; init; }

    public bool PsButton { get; init; }
    public bool TouchpadButton { get; init; }
    public bool MuteButton { get; init; }
    // DualSense Edge extra buttons (btn2 bits 4..7)
    public bool FnLeft { get; init; }
    public bool FnRight { get; init; }
    public bool LeftPaddle { get; init; }
    public bool RightPaddle { get; init; }

    // 6-Axis IMU (signed 16-bit LE)
    public short GyroX { get; init; }  // Pitch
    public short GyroY { get; init; }  // Yaw
    public short GyroZ { get; init; }  // Roll
    public short AccelX { get; init; }
    public short AccelY { get; init; }
    public short AccelZ { get; init; }

    public TouchPoint Touch0 { get; init; } = new(false, 0, 0, 0);
    public TouchPoint Touch1 { get; init; } = new(false, 0, 0, 0);

    public int BatteryRawLevel { get; init; }
    public byte BatteryRawStatusByte { get; init; }
    public int BatteryPercent { get; init; }
    public bool IsCharging { get; init; }
    public bool IsBatteryFull { get; init; }
    public bool IsPluggedInHold { get; init; }
    public bool IsChargeFault { get; init; }
    public bool HeadphonesPlugged { get; init; }
    public bool HeadsetMicPlugged { get; init; }
    public bool HardwareMicMuted { get; init; }

    public bool HasAnyUserActivity()
    {
        if (DpadHat != 8 || Square || Cross || Circle || Triangle ||
            L1 || R1 || L2Digital || R2Digital || Create || Options ||
            L3 || R3 || PsButton || TouchpadButton || MuteButton ||
            FnLeft || FnRight || LeftPaddle || RightPaddle ||
            Touch0.Active || Touch1.Active || LeftTrigger > 12 || RightTrigger > 12)
        {
            return true;
        }

        const int stickThreshold = 20;
        return Math.Abs(LeftStickX - 128) > stickThreshold ||
               Math.Abs(LeftStickY - 128) > stickThreshold ||
               Math.Abs(RightStickX - 128) > stickThreshold ||
               Math.Abs(RightStickY - 128) > stickThreshold;
    }

    /// <summary>
    /// Parses a Bluetooth DualSense 0x31 (78B) or USB 0x01 (64B) input report.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> report, out DualSenseInputState state)
    {
        state = default!;
        int p;
        if (report.Length >= 78 && report[0] == 0x31)
        {
            // Bit 1 (0x02) of byte 1 marks a 100 Hz Bluetooth Opus microphone audio return packet (not HID controller input!).
            if ((report[1] & 0x02) != 0)
                return false;
            p = 2; // Bluetooth 0x31 has 1 header byte after report ID
        }
        else if (report.Length >= 64 && report[0] == 0x01)
            p = 1; // USB 0x01 payload starts right after report ID
        else
            return false;

        byte btn0 = report[p + 7];
        byte btn1 = report[p + 8];
        byte btn2 = report[p + 9];

        short gx = BinaryPrimitives.ReadInt16LittleEndian(report.Slice(p + 15, 2));
        short gy = BinaryPrimitives.ReadInt16LittleEndian(report.Slice(p + 17, 2));
        short gz = BinaryPrimitives.ReadInt16LittleEndian(report.Slice(p + 19, 2));
        short ax = BinaryPrimitives.ReadInt16LittleEndian(report.Slice(p + 21, 2));
        short ay = BinaryPrimitives.ReadInt16LittleEndian(report.Slice(p + 23, 2));
        short az = BinaryPrimitives.ReadInt16LittleEndian(report.Slice(p + 25, 2));

        var t0 = ParseTouch(report.Slice(p + 32, 4));
        var t1 = ParseTouch(report.Slice(p + 36, 4));

        byte batByte = report[p + 52];
        int rawLevel = batByte & 0x0F;            // DualSense hardware fuel gauge scales 0..8 in practice (rarely 9..10)
        int chargeStatus = (batByte >> 4) & 0x0F; // 4-bit enum: 0=discharging, 1=charging, 2=full/idle-plugged, A/B=fault
        bool isCharging = chargeStatus == 0x1;
        // Sony's DualSense charger stops at level 8 (0x28) as 100% Full, and also reports status 0x2 at level 7 (0x27, ~90%)
        // when plugged in above its Li-Ion recharge threshold (battery care hold). Using DualSense's real 0..8 curve ensures
        // 0x08/0x28 both read 100% and 0x07/0x27 both read 90% with ZERO jarring jump when plugging or unplugging USB-C!
        bool isFull = chargeStatus == 0x2 && rawLevel >= 8;
        bool isPluggedInHold = chargeStatus == 0x2 && rawLevel < 8;
        bool isChargeFault = chargeStatus is 0xA or 0xB;
        int percent = rawLevel switch
        {
            0 => 5,
            1 => 15,
            2 => 25,
            3 => 40,
            4 => 50,
            5 => 65,
            6 => 75,
            7 => 90,
            8 => isCharging ? 95 : 100,
            _ => 100
        };

        bool headphonesPlugged = (report[p + 53] & 0x01) != 0;
        bool headsetMicPlugged = (report[p + 53] & 0x02) != 0;
        bool hardwareMicMuted = (report[p + 53] & 0x04) != 0;

        state = new DualSenseInputState
        {
            LeftStickX = report[p + 0],
            LeftStickY = report[p + 1],
            RightStickX = report[p + 2],
            RightStickY = report[p + 3],
            LeftTrigger = report[p + 4],
            RightTrigger = report[p + 5],
            DpadHat = (byte)(btn0 & 0x0F),
            Square = (btn0 & 0x10) != 0,
            Cross = (btn0 & 0x20) != 0,
            Circle = (btn0 & 0x40) != 0,
            Triangle = (btn0 & 0x80) != 0,
            L1 = (btn1 & 0x01) != 0,
            R1 = (btn1 & 0x02) != 0,
            L2Digital = (btn1 & 0x04) != 0,
            R2Digital = (btn1 & 0x08) != 0,
            Create = (btn1 & 0x10) != 0,
            Options = (btn1 & 0x20) != 0,
            L3 = (btn1 & 0x40) != 0,
            R3 = (btn1 & 0x80) != 0,
            PsButton = (btn2 & 0x01) != 0,
            TouchpadButton = (btn2 & 0x02) != 0,
            MuteButton = (btn2 & 0x04) != 0,
            FnLeft = (btn2 & 0x10) != 0,
            FnRight = (btn2 & 0x20) != 0,
            LeftPaddle = (btn2 & 0x40) != 0,
            RightPaddle = (btn2 & 0x80) != 0,
            GyroX = gx,
            GyroY = gy,
            GyroZ = gz,
            AccelX = ax,
            AccelY = ay,
            AccelZ = az,
            Touch0 = t0,
            Touch1 = t1,
            BatteryRawLevel = rawLevel,
            BatteryRawStatusByte = batByte,
            BatteryPercent = percent,
            IsCharging = isCharging,
            IsBatteryFull = isFull,
            IsPluggedInHold = isPluggedInHold,
            IsChargeFault = isChargeFault,
            HeadphonesPlugged = headphonesPlugged,
            HeadsetMicPlugged = headsetMicPlugged,
            HardwareMicMuted = hardwareMicMuted
        };
        return true;
    }

    private static TouchPoint ParseTouch(ReadOnlySpan<byte> slice)
    {
        bool active = (slice[0] & 0x80) == 0;
        byte id = (byte)(slice[0] & 0x7F);
        ushort x = (ushort)(slice[1] | ((slice[2] & 0x0F) << 8));
        ushort y = (ushort)((slice[2] >> 4) | (slice[3] << 4));
        return new TouchPoint(active, id, x, y);
    }

    /// <summary>
    /// Translates a Bluetooth 0x31 report (78B) into a USB 0x01 report (64B).
    /// Optionally masks touchpad inputs when trackpad mode is active, suppresses PS-chord buttons
    /// so couch shortcuts never leak into games/overlays, and applies stick curves + seamless gyro aiming.
    /// </summary>
    public static int TranslateBtToUsb01(
        ReadOnlySpan<byte> btReport,
        Span<byte> usbOut,
        bool maskTouchpad,
        NovaSettings? shapingSettings = null,
        double gyroStickX = 0.0,
        double gyroStickY = 0.0,
        bool maskPsChordButtons = false)
    {
        if (usbOut.Length < 64)
            throw new ArgumentException("USB input buffer must be at least 64 bytes.", nameof(usbOut));

        usbOut[..64].Clear();
        usbOut[0] = 0x01;

        if (btReport.Length >= 65 && btReport[0] == 0x31)
        {
            // Never translate a Bluetooth 0x31 Opus microphone audio packet ((btReport[1] & 0x02) != 0) into USB HID input!
            if ((btReport[1] & 0x02) != 0)
                return 0;
            btReport.Slice(2, 63).CopyTo(usbOut.Slice(1, 63));
        }
        else if (btReport.Length >= 64 && btReport[0] == 0x01)
        {
            btReport.Slice(1, 63).CopyTo(usbOut.Slice(1, 63));
        }
        else
        {
            return 0;
        }

        if (shapingSettings != null)
        {
            (usbOut[1], usbOut[2]) = CalibrateAndShapeStick(
                usbOut[1], usbOut[2],
                shapingSettings.LeftStickCalibration,
                shapingSettings.LeftStickCenterOffsetX,
                shapingSettings.LeftStickCenterOffsetY,
                shapingSettings.LeftStickDeadzone,
                shapingSettings.LeftStickAntiDeadzone,
                shapingSettings.LeftStickCurve);

            (usbOut[3], usbOut[4]) = CalibrateAndShapeStick(
                usbOut[3], usbOut[4],
                shapingSettings.RightStickCalibration,
                shapingSettings.RightStickCenterOffsetX,
                shapingSettings.RightStickCenterOffsetY,
                shapingSettings.RightStickDeadzone,
                shapingSettings.RightStickAntiDeadzone,
                shapingSettings.RightStickCurve);
        }

        if (gyroStickX != 0.0 || gyroStickY != 0.0)
        {
            // Combine physical right stick + raw gyro delta FIRST, then apply anti-deadzone ONLY to the
            // combined vector so thumb + gyro aiming never produces a sudden step jump!
            double physX = (usbOut[3] - 128.0) / 127.5;
            double physY = (usbOut[4] - 128.0) / 127.5;
            double rx = physX + gyroStickX;
            double ry = physY + gyroStickY;
            double mag = Math.Sqrt(rx * rx + ry * ry);
            double adz = shapingSettings != null
                ? Math.Clamp(shapingSettings.GyroStickAntiDeadzone, 0.0, 0.40)
                : 0.0;
            if (adz > 0.001 && mag > 0.002)
            {
                double physMag = Math.Sqrt(physX * physX + physY * physY);
                if (physMag < adz)
                {
                    // Smoothly boost out of the game's internal stick deadzone when thumb isn't already past it
                    double clampedMag = Math.Min(1.0, mag);
                    double boostedMag = adz + clampedMag * (1.0 - adz);
                    double scale = boostedMag / mag;
                    rx *= scale;
                    ry *= scale;
                }
            }
            usbOut[3] = (byte)Math.Clamp((int)Math.Round(128.0 + Math.Clamp(rx, -1.0, 1.0) * 127.5), 0, 255);
            usbOut[4] = (byte)Math.Clamp((int)Math.Round(128.0 + Math.Clamp(ry, -1.0, 1.0) * 127.5), 0, 255);
        }

        if (maskPsChordButtons)
        {
            // Suppress PS button (usb[10] bit 0x01) + chord partner buttons (D-Pad neutral=8, face buttons, L1/R1/Create/Options)
            // so couch shortcuts (PS+L1 Alt+Tab, PS+D-Pad volume, PS+Options power-off) never leak into games or overlays!
            usbOut[8] = 0x08;                          // Neutral D-Pad (8) + clear Square/Cross/Circle/Triangle
            usbOut[9] &= unchecked((byte)~0x33);       // Clear L1(0x01), R1(0x02), Create(0x10), Options(0x20)
            usbOut[10] &= unchecked((byte)~0x01);      // Clear PS button (0x01)
        }

        if (maskTouchpad)
        {
            // Clear touchpad click bit at payload offset 9 (usb[10]).
            usbOut[10] &= unchecked((byte)~0x02);
            // Reset touch0 and touch1 (payload offset 32..39 -> usb[33..40]) to inactive.
            usbOut[33] = 0x80;
            usbOut[34] = 0;
            usbOut[35] = 0;
            usbOut[36] = 0;
            usbOut[37] = 0x80;
            usbOut[38] = 0;
            usbOut[39] = 0;
            usbOut[40] = 0;
        }

        return 64;
    }

    /// <summary>
    /// Applies high-precision floating-point stick center, asymmetric per-half-axis outer range,
    /// fine-tune trim, horizontal/vertical scaling, and optional radial circularity clamping.
    /// </summary>
    public static (double X, double Y) CalibrateStickNormalized(
        byte rawX,
        byte rawY,
        StickCalibration? cal,
        int legacyOffsetX = 0,
        int legacyOffsetY = 0)
    {
        if (cal == null || cal.IsDefault)
        {
            double lx = ((rawX - legacyOffsetX) - 128.0) / 127.5;
            double ly = ((rawY - legacyOffsetY) - 128.0) / 127.5;
            return (Math.Clamp(lx, -1.0, 1.0), Math.Clamp(ly, -1.0, 1.0));
        }

        double cx = cal.CenterX + cal.FineCenterX;
        double cy = cal.CenterY + cal.FineCenterY;
        double dx = rawX - cx;
        double dy = rawY - cy;

        double negSpanX = Math.Max(20.0, cx - cal.MinX);
        double posSpanX = Math.Max(20.0, cal.MaxX - cx);
        double negSpanY = Math.Max(20.0, cy - cal.MinY);
        double posSpanY = Math.Max(20.0, cal.MaxY - cy);

        double nx = (dx >= 0.0 ? dx / posSpanX : dx / negSpanX) * cal.OuterScaleX;
        double ny = (dy >= 0.0 ? dy / posSpanY : dy / negSpanY) * cal.OuterScaleY;

        if (cal.CircularityClamp)
        {
            double r = Math.Sqrt(nx * nx + ny * ny);
            if (r > 1.0)
            {
                nx /= r;
                ny /= r;
            }
        }
        else
        {
            nx = Math.Clamp(nx, -1.0, 1.0);
            ny = Math.Clamp(ny, -1.0, 1.0);
        }

        return (nx, ny);
    }

    public static (byte X, byte Y) CalibrateAndShapeStick(
        byte rawX,
        byte rawY,
        StickCalibration? cal,
        int legacyOffsetX,
        int legacyOffsetY,
        double deadzone,
        double antiDeadzone,
        StickResponseCurve curve)
    {
        bool noCal = (cal == null || cal.IsDefault) && legacyOffsetX == 0 && legacyOffsetY == 0;
        if (noCal && deadzone <= 0.001 && antiDeadzone <= 0.001 && curve == StickResponseCurve.Linear)
            return (rawX, rawY);

        var (nx, ny) = CalibrateStickNormalized(rawX, rawY, cal, legacyOffsetX, legacyOffsetY);
        return ShapeNormalizedStick(nx, ny, deadzone, antiDeadzone, curve);
    }

    public static (byte X, byte Y) ShapeStick(
        byte rawX,
        byte rawY,
        double deadzone,
        double antiDeadzone,
        StickResponseCurve curve)
    {
        if (deadzone <= 0.001 && antiDeadzone <= 0.001 && curve == StickResponseCurve.Linear)
            return (rawX, rawY);

        double nx = (rawX - 128.0) / 127.5;
        double ny = (rawY - 128.0) / 127.5;
        return ShapeNormalizedStick(nx, ny, deadzone, antiDeadzone, curve);
    }

    public static (byte X, byte Y) ShapeNormalizedStick(
        double nx,
        double ny,
        double deadzone,
        double antiDeadzone,
        StickResponseCurve curve)
    {
        if (deadzone <= 0.001 && antiDeadzone <= 0.001 && curve == StickResponseCurve.Linear)
        {
            return (
                (byte)Math.Clamp((int)Math.Round(128.0 + nx * 127.5), 0, 255),
                (byte)Math.Clamp((int)Math.Round(128.0 + ny * 127.5), 0, 255));
        }

        double mag = Math.Sqrt(nx * nx + ny * ny);
        if (mag <= deadzone || mag < 1e-6)
            return (128, 128);

        double scaled = Math.Clamp((mag - deadzone) / Math.Max(0.05, 1.0 - deadzone), 0.0, 1.0);
        double curved = curve switch
        {
            StickResponseCurve.Precision => Math.Pow(scaled, 1.65),
            StickResponseCurve.Dynamic => Math.Pow(scaled, 0.72),
            _ => scaled
        };

        double finalMag = Math.Clamp(antiDeadzone + curved * (1.0 - antiDeadzone), 0.0, 1.0);
        double ratio = finalMag / mag;
        byte outX = (byte)Math.Clamp((int)Math.Round(128.0 + nx * ratio * 127.5), 0, 255);
        byte outY = (byte)Math.Clamp((int)Math.Round(128.0 + ny * ratio * 127.5), 0, 255);
        return (outX, outY);
    }
}

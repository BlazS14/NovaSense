using NovaSense.Core.Config;
using NovaSense.Core.Protocol;

namespace NovaSense.Core.Features;

/// <summary>
/// Maps DualSense 6-axis IMU (gyro + gravity-aligned player-space yaw) to either:
/// - Virtual DualSense Right Stick (<see cref="GyroOutputMode.RightStick"/>): injected directly into
///   the virtual USB HID report with circular anti-deadzone so it works in 100% of controller games
///   without mouse/gamepad conflicts, HUD flickering, or Windows UIPI restrictions.
/// - Windows Mouse (<see cref="GyroOutputMode.Mouse"/>): dt-normalized sub-pixel relative cursor motion
///   for desktop navigation and raw-mouse FPS aiming.
/// </summary>
public sealed class GyroMouseEngine
{
    private readonly IMouseInjector _mouse;
    private double _smoothX;
    private double _smoothY;
    private double _fracX;
    private double _fracY;
    private long _lastTickMs;
    private bool _wasActive;

    public GyroMouseEngine(IMouseInjector? mouseInjector = null)
    {
        _mouse = mouseInjector ?? new Win32MouseInjector();
    }

    public bool IsCurrentlyActive { get; private set; }

    /// <summary>
    /// Normalized right-stick X offset (-1..+1) produced when <see cref="GyroOutputMode.RightStick"/> is active.
    /// </summary>
    public double OutputStickX { get; private set; }

    /// <summary>
    /// Normalized right-stick Y offset (-1..+1) produced when <see cref="GyroOutputMode.RightStick"/> is active.
    /// </summary>
    public double OutputStickY { get; private set; }

    public bool Process(DualSenseInputState input, NovaSettings settings, long? nowMs = null, ImuCalibration? calibration = null)
    {
        long ts = nowMs ?? Environment.TickCount64;

        // Always feed calibration (so 1-second desk zeroing completes even if gyro activation trigger isn't held!)
        double gx = input.GyroX;
        double gy = input.GyroY;
        double gz = input.GyroZ;
        if (calibration != null)
        {
            (gx, gy, gz) = calibration.Apply(input.GyroX, input.GyroY, input.GyroZ, ts);
        }

        if (!settings.GyroMouseEnabled)
        {
            Reset();
            return false;
        }

        bool active = settings.GyroActivation switch
        {
            GyroActivationMode.HoldL2 => input.LeftTrigger > 60 || input.L2Digital,
            GyroActivationMode.TouchTouchpad => input.Touch0.Active || input.Touch1.Active,
            GyroActivationMode.HoldMute => input.MuteButton,
            GyroActivationMode.AlwaysOn => true,
            _ => false
        };

        if (!active)
        {
            Reset();
            return false;
        }

        if (!_wasActive)
        {
            _smoothX = 0;
            _smoothY = 0;
            _fracX = 0;
            _fracY = 0;
            _lastTickMs = ts;
            _wasActive = true;
        }

        double dtMs = Math.Clamp(ts - _lastTickMs, 1.0, 25.0);
        _lastTickMs = ts;

        IsCurrentlyActive = true;

        // DualSense right-handed IMU frame: +X right, +Y up out of touchpad, +Z toward player.
        // Turning right around world UP equals -(Gyro · normalize(Accel)) at any hand tilt angle!
        double rawX;
        if (settings.GyroWorldSpaceYaw)
        {
            double ax = input.AccelX;
            double ay = input.AccelY;
            double az = input.AccelZ;
            double aMag = Math.Sqrt(ax * ax + ay * ay + az * az);
            if (aMag > 500.0)
            {
                double inv = 1.0 / aMag;
                rawX = -(gx * ax * inv + gy * ay * inv + gz * az * inv);
            }
            else
            {
                rawX = -gy;
            }
        }
        else
        {
            rawX = -gy;
        }

        double rawY = -gx; // Pitch up (+GyroX) -> aim up (negative Y)

        double dz = settings.GyroDeadzone;
        double mag = Math.Sqrt(rawX * rawX + rawY * rawY);
        if (mag <= dz)
        {
            rawX = 0;
            rawY = 0;
        }
        else if (dz > 0)
        {
            double scale = (mag - dz) / mag;
            rawX *= scale;
            rawY *= scale;
        }

        // dt-normalized exponential smoothing (consistent feel across 250 Hz, 500 Hz, and 800 Hz BT polling!)
        double smooth = Math.Clamp(settings.GyroSmoothing, 0.0, 0.85);
        double alpha = smooth <= 0.001
            ? 1.0
            : 1.0 - Math.Pow(smooth, nowMs.HasValue ? (dtMs / 4.0) : 1.0);
        _smoothX += alpha * (rawX - _smoothX);
        _smoothY += alpha * (rawY - _smoothY);

        if (settings.GyroOutputMode == GyroOutputMode.RightStick)
        {
            // Output pure gyro right-stick delta [-1..+1]; TranslateBtToUsb01 blends it with the physical
            // right stick FIRST and applies anti-deadzone to the combined vector so thumb + gyro aiming has zero jump!
            const double stickScale = 1.0 / 1450.0;
            double sx = _smoothX * stickScale * settings.GyroSensitivityX;
            double sy = _smoothY * stickScale * settings.GyroSensitivityY;
            double sMag = Math.Sqrt(sx * sx + sy * sy);

            if (sMag > 0.002)
            {
                OutputStickX = Math.Clamp(sx, -1.0, 1.0);
                OutputStickY = Math.Clamp(sy, -1.0, 1.0);
            }
            else
            {
                OutputStickX = 0;
                OutputStickY = 0;
            }
        }
        else
        {
            OutputStickX = 0;
            OutputStickY = 0;

            // Normalize relative mouse pixels to 250 Hz nominal cadence (4 ms/report)
            const double baseScale = 0.0085;
            double dtFactor = nowMs.HasValue ? (dtMs / 4.0) : 1.0;
            _fracX += _smoothX * baseScale * settings.GyroSensitivityX * dtFactor;
            _fracY += _smoothY * baseScale * settings.GyroSensitivityY * dtFactor;

            int mx = (int)Math.Truncate(_fracX);
            int my = (int)Math.Truncate(_fracY);
            if (mx != 0 || my != 0)
            {
                _fracX -= mx;
                _fracY -= my;
                _mouse.Move(mx, my);
            }
        }

        return true;
    }

    private void Reset()
    {
        _wasActive = false;
        IsCurrentlyActive = false;
        OutputStickX = 0;
        OutputStickY = 0;
        _smoothX = 0;
        _smoothY = 0;
        _fracX = 0;
        _fracY = 0;
    }
}

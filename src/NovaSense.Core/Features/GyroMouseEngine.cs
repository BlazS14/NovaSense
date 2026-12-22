using NovaSense.Core.Config;
using NovaSense.Core.Protocol;

namespace NovaSense.Core.Features;

/// <summary>
/// Maps DualSense 6-axis IMU (Yaw/Pitch gyro) to smooth sub-pixel desktop / aiming mouse movement
/// with configurable activation triggers (Hold L2, Touch Touchpad, Hold Mute, or Always On).
/// </summary>
public sealed class GyroMouseEngine
{
    private readonly IMouseInjector _mouse;
    private double _smoothX;
    private double _smoothY;
    private double _fracX;
    private double _fracY;
    private bool _wasActive;

    public GyroMouseEngine(IMouseInjector? mouseInjector = null)
    {
        _mouse = mouseInjector ?? new Win32MouseInjector();
    }

    public bool IsCurrentlyActive { get; private set; }

    public bool Process(DualSenseInputState input, NovaSettings settings)
    {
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
            _wasActive = true;
        }

        IsCurrentlyActive = true;

        // DualSense gyro axes: GyroY = horizontal yaw (left positive -> negate for right+), GyroX = vertical pitch (up positive -> negate for down+).
        double rawX = -input.GyroY;
        double rawY = -input.GyroX;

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

        double alpha = 1.0 - Math.Clamp(settings.GyroSmoothing, 0.0, 0.85);
        _smoothX = _smoothX + alpha * (rawX - _smoothX);
        _smoothY = _smoothY + alpha * (rawY - _smoothY);

        const double baseScale = 0.0085;
        _fracX += _smoothX * baseScale * settings.GyroSensitivityX;
        _fracY += _smoothY * baseScale * settings.GyroSensitivityY;

        int mx = (int)Math.Truncate(_fracX);
        int my = (int)Math.Truncate(_fracY);
        if (mx != 0 || my != 0)
        {
            _fracX -= mx;
            _fracY -= my;
            _mouse.Move(mx, my);
        }

        return true;
    }

    private void Reset()
    {
        _wasActive = false;
        IsCurrentlyActive = false;
        _smoothX = 0;
        _smoothY = 0;
        _fracX = 0;
        _fracY = 0;
    }
}

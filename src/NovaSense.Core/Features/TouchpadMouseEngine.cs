using System.Runtime.InteropServices;
using NovaSense.Core.Config;
using NovaSense.Core.Native;
using NovaSense.Core.Protocol;

namespace NovaSense.Core.Features;

public interface IMouseInjector
{
    void Move(int dx, int dy);
    void LeftDown();
    void LeftUp();
    void RightDown();
    void RightUp();
    void ScrollVertical(int wheelDelta);
    void ScrollHorizontal(int wheelDelta);
}

public sealed class Win32MouseInjector : IMouseInjector
{
    private static readonly int InputSize = Marshal.SizeOf<Win32Hid.INPUT>();

    public void Move(int dx, int dy) =>
        Send(new Win32Hid.MOUSEINPUT { dx = dx, dy = dy, dwFlags = Win32Hid.MOUSEEVENTF_MOVE });

    public void LeftDown() =>
        Send(new Win32Hid.MOUSEINPUT { dwFlags = Win32Hid.MOUSEEVENTF_LEFTDOWN });

    public void LeftUp() =>
        Send(new Win32Hid.MOUSEINPUT { dwFlags = Win32Hid.MOUSEEVENTF_LEFTUP });

    public void RightDown() =>
        Send(new Win32Hid.MOUSEINPUT { dwFlags = Win32Hid.MOUSEEVENTF_RIGHTDOWN });

    public void RightUp() =>
        Send(new Win32Hid.MOUSEINPUT { dwFlags = Win32Hid.MOUSEEVENTF_RIGHTUP });

    public void ScrollVertical(int wheelDelta) =>
        Send(new Win32Hid.MOUSEINPUT { mouseData = wheelDelta, dwFlags = Win32Hid.MOUSEEVENTF_WHEEL });

    public void ScrollHorizontal(int wheelDelta) =>
        Send(new Win32Hid.MOUSEINPUT { mouseData = wheelDelta, dwFlags = Win32Hid.MOUSEEVENTF_HWHEEL });

    private static void Send(Win32Hid.MOUSEINPUT mi)
    {
        var inputs = new[] { new Win32Hid.INPUT { type = Win32Hid.INPUT_MOUSE, u = new Win32Hid.INPUT_UNION { mi = mi } } };
        Win32Hid.SendInput(1, inputs, InputSize);
    }
}

/// <summary>
/// Laptop-style trackpad state machine for the DualSense touchpad:
/// - 1-finger cursor movement with velocity acceleration &amp; sub-pixel remainder tracking
/// - 1-finger tap-to-click &amp; double-tap-and-hold drag
/// - 2-finger tap for right-click
/// - 2-finger smooth vertical &amp; horizontal scrolling (natural or classic direction)
/// - Physical click left/right zones
/// - Mute + Touchpad Click toggle chord
/// </summary>
public sealed class TouchpadMouseEngine
{
    private const int TapMaxDurationMs = 190;
    private const double TapMaxTravel = 32.0;
    private const int DoubleTapWindowMs = 240;
    private const double TwoFingerScrollThreshold = 12.0;
    private const int RightPhysicalZoneX = 1350;

    private readonly IMouseInjector _mouse;

    // 1-finger state
    private bool _t0PrevActive;
    private byte _t0PrevId;
    private ushort _t0PrevX;
    private ushort _t0PrevY;
    private long _t0DownMs;
    private double _t0Travel;
    private double _remX;
    private double _remY;

    // Tap & double-tap drag state
    private long _lastTapUpMs;
    private bool _tapDragging;

    // 2-finger state
    private bool _twoActive;
    private long _twoDownMs;
    private double _twoPrevCx;
    private double _twoPrevCy;
    private double _twoTravel;
    private bool _scrolling;
    private double _scrollRemY;
    private double _scrollRemX;

    // Physical click state
    private bool _physPrev;
    private bool _physRightHeld;
    private bool _physLeftHeld;

    // Chord state
    private bool _chordArmed;

    public event Action<bool>? EnabledToggledByChord;

    public TouchpadMouseEngine(IMouseInjector? injector = null)
    {
        _mouse = injector ?? new Win32MouseInjector();
    }

    public bool Process(DualSenseInputState state, NovaSettings settings, long nowMs)
    {
        // Toggle chord: Mute + Touchpad Click together.
        bool chordDown = settings.EnableToggleChord && state.MuteButton && state.TouchpadButton;
        if (chordDown && !_chordArmed)
        {
            _chordArmed = true;
            bool next = !settings.TouchpadMouseEnabled;
            settings.TouchpadMouseEnabled = next;
            ReleaseHeldButtons();
            EnabledToggledByChord?.Invoke(next);
            return true;
        }
        if (!state.MuteButton || !state.TouchpadButton)
        {
            _chordArmed = false;
        }

        if (!settings.TouchpadMouseEnabled)
        {
            ResetGestureState();
            return false;
        }

        bool t0 = state.Touch0.Active;
        bool t1 = state.Touch1.Active;
        bool both = t0 && t1;

        // Handle physical touchpad click (left or right zone).
        if (state.TouchpadButton && !_physPrev)
        {
            if (settings.RightZonePhysicalClick && t0 && state.Touch0.X > RightPhysicalZoneX)
            {
                _physRightHeld = true;
                _mouse.RightDown();
            }
            else
            {
                _physLeftHeld = true;
                _mouse.LeftDown();
            }
        }
        else if (!state.TouchpadButton && _physPrev)
        {
            if (_physRightHeld) { _mouse.RightUp(); _physRightHeld = false; }
            if (_physLeftHeld) { _mouse.LeftUp(); _physLeftHeld = false; }
        }
        _physPrev = state.TouchpadButton;

        // 2-finger mode (right-click tap or smooth scroll)
        if (both)
        {
            double cx = (state.Touch0.X + state.Touch1.X) * 0.5;
            double cy = (state.Touch0.Y + state.Touch1.Y) * 0.5;

            if (!_twoActive)
            {
                _twoActive = true;
                _twoDownMs = nowMs;
                _twoPrevCx = cx;
                _twoPrevCy = cy;
                _twoTravel = 0;
                _scrolling = false;
                _scrollRemX = 0;
                _scrollRemY = 0;
                // Cancel any pending 1-finger tap
                _t0Travel = TapMaxTravel + 1;
            }
            else
            {
                double dx = cx - _twoPrevCx;
                double dy = cy - _twoPrevCy;
                _twoPrevCx = cx;
                _twoPrevCy = cy;
                _twoTravel += Math.Sqrt(dx * dx + dy * dy);

                if (!_scrolling && _twoTravel >= TwoFingerScrollThreshold)
                {
                    _scrolling = true;
                }

                if (_scrolling && settings.TwoFingerScroll)
                {
                    double dirV = settings.NaturalScroll ? 1.0 : -1.0;
                    double dirH = settings.NaturalScroll ? -1.0 : 1.0;

                    _scrollRemY += -dy * settings.ScrollSensitivity * 2.2 * dirV;
                    _scrollRemX += dx * settings.ScrollSensitivity * 2.2 * dirH;

                    int wy = (int)_scrollRemY;
                    int wx = (int)_scrollRemX;
                    if (wy != 0)
                    {
                        _scrollRemY -= wy;
                        _mouse.ScrollVertical(wy);
                    }
                    if (wx != 0)
                    {
                        _scrollRemX -= wx;
                        _mouse.ScrollHorizontal(wx);
                    }
                }
            }

            _t0PrevActive = t0;
            _t0PrevId = state.Touch0.Id;
            _t0PrevX = state.Touch0.X;
            _t0PrevY = state.Touch0.Y;
            return true;
        }

        // Exiting 2-finger mode
        if (_twoActive)
        {
            long heldMs = nowMs - _twoDownMs;
            if (settings.TwoFingerRightClick && !_scrolling && _twoTravel < TapMaxTravel && heldMs <= 240)
            {
                _mouse.RightDown();
                _mouse.RightUp();
            }
            _twoActive = false;
            _scrolling = false;
            // Require fresh 1-finger touch to avoid cursor jump on lifting one finger.
            _t0PrevActive = false;
            if (t0)
            {
                _t0PrevActive = true;
                _t0PrevId = state.Touch0.Id;
                _t0PrevX = state.Touch0.X;
                _t0PrevY = state.Touch0.Y;
                _t0Travel = TapMaxTravel + 1;
            }
            return true;
        }

        // 1-finger mode
        if (t0)
        {
            if (!_t0PrevActive || state.Touch0.Id != _t0PrevId)
            {
                _t0PrevActive = true;
                _t0PrevId = state.Touch0.Id;
                _t0PrevX = state.Touch0.X;
                _t0PrevY = state.Touch0.Y;
                _t0DownMs = nowMs;
                _t0Travel = 0;

                if (settings.TapAndDrag && _lastTapUpMs > 0 && (nowMs - _lastTapUpMs) <= DoubleTapWindowMs)
                {
                    _tapDragging = true;
                    _mouse.LeftDown();
                    _lastTapUpMs = 0;
                }
            }
            else
            {
                int rawDx = state.Touch0.X - _t0PrevX;
                int rawDy = state.Touch0.Y - _t0PrevY;
                _t0PrevX = state.Touch0.X;
                _t0PrevY = state.Touch0.Y;

                double dist = Math.Sqrt(rawDx * rawDx + rawDy * rawDy);
                _t0Travel += dist;

                // Suppress tiny micro-jitter right after finger touch so taps stay crisp.
                bool jitterSuppressed = (nowMs - _t0DownMs) < 85 && Math.Abs(rawDx) <= 1 && Math.Abs(rawDy) <= 1;
                if (!jitterSuppressed && (rawDx != 0 || rawDy != 0))
                {
                    double speedGain = settings.CursorSensitivity * (1.0 + 0.11 * Math.Min(dist, 24.0));
                    _remX += rawDx * speedGain;
                    _remY += rawDy * speedGain;

                    int mx = (int)_remX;
                    int my = (int)_remY;
                    if (mx != 0 || my != 0)
                    {
                        _remX -= mx;
                        _remY -= my;
                        _mouse.Move(mx, my);
                    }
                }
            }
        }
        else if (_t0PrevActive)
        {
            long heldMs = nowMs - _t0DownMs;
            if (_tapDragging)
            {
                _mouse.LeftUp();
                _tapDragging = false;
            }
            else if (settings.TapToClick && !_physPrev && heldMs <= TapMaxDurationMs && _t0Travel < TapMaxTravel)
            {
                _mouse.LeftDown();
                _mouse.LeftUp();
                _lastTapUpMs = nowMs;
            }

            _t0PrevActive = false;
            _remX = 0;
            _remY = 0;
        }

        return true;
    }

    private void ReleaseHeldButtons()
    {
        if (_physLeftHeld) { _mouse.LeftUp(); _physLeftHeld = false; }
        if (_physRightHeld) { _mouse.RightUp(); _physRightHeld = false; }
        if (_tapDragging) { _mouse.LeftUp(); _tapDragging = false; }
        _physPrev = false;
    }

    private void ResetGestureState()
    {
        ReleaseHeldButtons();
        _t0PrevActive = false;
        _twoActive = false;
        _scrolling = false;
        _remX = 0;
        _remY = 0;
        _scrollRemX = 0;
        _scrollRemY = 0;
    }
}

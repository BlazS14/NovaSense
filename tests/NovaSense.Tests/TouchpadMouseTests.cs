using NovaSense.Core.Config;
using NovaSense.Core.Features;
using NovaSense.Core.Protocol;
using Xunit;

namespace NovaSense.Tests;

public sealed class TouchpadMouseTests
{
    private sealed class FakeMouse : IMouseInjector
    {
        public int MoveX;
        public int MoveY;
        public int LeftClicks;
        public int RightClicks;
        public int ScrollV;
        public int ScrollH;

        public void Move(int dx, int dy) { MoveX += dx; MoveY += dy; }
        public void LeftDown() { }
        public void LeftUp() => LeftClicks++;
        public void RightDown() { }
        public void RightUp() => RightClicks++;
        public void ScrollVertical(int d) => ScrollV += d;
        public void ScrollHorizontal(int d) => ScrollH += d;
    }

    [Fact]
    public void OneFingerMove_ProducesRelativeCursorDelta()
    {
        var mouse = new FakeMouse();
        var engine = new TouchpadMouseEngine(mouse);
        var s = new NovaSettings { TouchpadMouseEnabled = true, CursorSensitivity = 1.0 };

        engine.Process(new DualSenseInputState { Touch0 = new(true, 1, 500, 500) }, s, 0);
        engine.Process(new DualSenseInputState { Touch0 = new(true, 1, 520, 490) }, s, 10);

        Assert.True(mouse.MoveX > 0);
        Assert.True(mouse.MoveY < 0);
    }

    [Fact]
    public void OneFingerQuickTap_ProducesLeftClick()
    {
        var mouse = new FakeMouse();
        var engine = new TouchpadMouseEngine(mouse);
        var s = new NovaSettings { TouchpadMouseEnabled = true, TapToClick = true };

        engine.Process(new DualSenseInputState { Touch0 = new(true, 2, 400, 400) }, s, 100);
        engine.Process(new DualSenseInputState { Touch0 = new(false, 2, 400, 400) }, s, 180);

        Assert.Equal(1, mouse.LeftClicks);
    }

    [Fact]
    public void TwoFingerTap_ProducesRightClick()
    {
        var mouse = new FakeMouse();
        var engine = new TouchpadMouseEngine(mouse);
        var s = new NovaSettings { TouchpadMouseEnabled = true, TwoFingerRightClick = true };

        engine.Process(new DualSenseInputState { Touch0 = new(true, 1, 400, 400), Touch1 = new(true, 2, 600, 400) }, s, 200);
        engine.Process(new DualSenseInputState { Touch0 = new(false, 1, 400, 400), Touch1 = new(false, 2, 600, 400) }, s, 290);

        Assert.Equal(1, mouse.RightClicks);
    }

    [Fact]
    public void TwoFingerSwipe_ProducesSmoothScroll()
    {
        var mouse = new FakeMouse();
        var engine = new TouchpadMouseEngine(mouse);
        var s = new NovaSettings { TouchpadMouseEnabled = true, TwoFingerScroll = true, NaturalScroll = true, ScrollSensitivity = 1.0 };

        engine.Process(new DualSenseInputState { Touch0 = new(true, 1, 400, 500), Touch1 = new(true, 2, 600, 500) }, s, 0);
        engine.Process(new DualSenseInputState { Touch0 = new(true, 1, 400, 460), Touch1 = new(true, 2, 600, 460) }, s, 15);
        engine.Process(new DualSenseInputState { Touch0 = new(true, 1, 400, 410), Touch1 = new(true, 2, 600, 410) }, s, 30);

        Assert.True(mouse.ScrollV > 0);
    }

    [Fact]
    public void MutePlusTouchpadChord_TogglesMouseMode()
    {
        var mouse = new FakeMouse();
        var engine = new TouchpadMouseEngine(mouse);
        var s = new NovaSettings { TouchpadMouseEnabled = false, EnableToggleChord = true };
        bool? lastEvent = null;
        engine.EnabledToggledByChord += v => lastEvent = v;

        engine.Process(new DualSenseInputState { MuteButton = true, TouchpadButton = true }, s, 0);
        Assert.True(s.TouchpadMouseEnabled);
        Assert.True(lastEvent);

        engine.Process(new DualSenseInputState { MuteButton = false, TouchpadButton = false }, s, 50);
        engine.Process(new DualSenseInputState { MuteButton = true, TouchpadButton = true }, s, 100);
        Assert.False(s.TouchpadMouseEnabled);
        Assert.False(lastEvent);
    }
}

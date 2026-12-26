using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using NovaSense.Core.Bridge;
using NovaSense.Core.Calibration;
using NovaSense.Core.Config;
using NovaSense.Core.Logging;
using NovaSense.Core.Native;
using NovaSense.Core.Protocol;

namespace NovaSense.App;

public partial class StickCalibrationWindow : Window
{
    private const int CircularitySectors = 72; // 5-degree angular resolution around 360 degrees
    private const double CanvasCenter = 95.0;
    private const double UnitRadiusPx = 76.0;

    private static readonly SolidColorBrush BrushGreen = Freeze(Color.FromRgb(52, 211, 153));
    private static readonly SolidColorBrush BrushCyan = Freeze(Color.FromRgb(34, 211, 238));
    private static readonly SolidColorBrush BrushAmber = Freeze(Color.FromRgb(251, 191, 36));
    private static readonly SolidColorBrush BrushRose = Freeze(Color.FromRgb(251, 113, 133));
    private static readonly SolidColorBrush BrushMuted = Freeze(Color.FromRgb(100, 114, 143));
    private static readonly SolidColorBrush BrushBadgeIdle = Freeze(Color.FromRgb(27, 34, 51));
    private static readonly SolidColorBrush BrushBadgeHit = Freeze(Color.FromRgb(20, 83, 65));

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private readonly NovaBridgeController _bridge;
    private readonly DispatcherTimer _renderTimer;
    private readonly object _sampleLock = new();

    private bool _loading;
    private bool _hasSample;
    private byte _rawLx = 128, _rawLy = 128, _rawRx = 128, _rawRy = 128;

    // 72-sector max radial reach per stick for circularity error % calculation
    private readonly double[] _leftSectors = new double[CircularitySectors];
    private readonly double[] _rightSectors = new double[CircularitySectors];

    // Guided 5-point multi-directional center wizard state
    private int _centerWizardStep; // 0 = idle, 1..5 = waiting for user capture
    private bool _capturingCenterBurst;
    private long _captureBurstUntilTicks;
    private double _burstSumLx, _burstSumLy, _burstSumRx, _burstSumRy;
    private int _burstCount;
    private readonly List<(double Lx, double Ly, double Rx, double Ry)> _centerPoints = [];
    private bool _quickNeutralSingleShot;

    // 360-degree outer range calibration state
    private bool _isRangeRecording;
    private double _recMinLx = 255, _recMaxLx = 0, _recMinLy = 255, _recMaxLy = 0;
    private double _recMinRx = 255, _recMaxRx = 0, _recMinRy = 255, _recMaxRy = 0;

    // Wired USB Hardware NVS Calibration state
    private WiredDualSenseDevice? _selectedWiredDevice;
    private int _nvsCenterSamplesTaken;

    private static readonly (string Glyph, string Title, string Instruction)[] CenterSteps =
    [
        ("●", "Step 1 of 5 — Resting Neutral", "Leave BOTH analog sticks completely untouched in the center, then click Capture (1/5)."),
        ("↖", "Step 2 of 5 — Release from Top-Left", "Gently push BOTH sticks to Top-Left (↖), let them return naturally to center, then click Capture (2/5)."),
        ("↗", "Step 3 of 5 — Release from Top-Right", "Gently push BOTH sticks to Top-Right (↗), let them return naturally to center, then click Capture (3/5)."),
        ("↙", "Step 4 of 5 — Release from Bottom-Left", "Gently push BOTH sticks to Bottom-Left (↙), let them return naturally to center, then click Capture (4/5)."),
        ("↘", "Step 5 of 5 — Release from Bottom-Right", "Gently push BOTH sticks to Bottom-Right (↘), let them return naturally to center, then click Capture & Apply (5/5).")
    ];

    public StickCalibrationWindow(NovaBridgeController bridge)
    {
        _bridge = bridge;
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Hid.EnableDarkTitleBar(hwnd);
        };

        SyncSlidersFromSettings();

        _bridge.RawInputSampled += OnRawInputSampled;

        _renderTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(16) // smooth 60 FPS visualizer while studio is open
        };
        _renderTimer.Tick += (_, _) => RenderFrame();
        _renderTimer.Start();
    }

    protected override void OnClosed(EventArgs e)
    {
        _renderTimer.Stop();
        _bridge.RawInputSampled -= OnRawInputSampled;
        base.OnClosed(e);
    }

    private void OnRawInputSampled(int slotIndex, DualSenseInputState st)
    {
        long now = Environment.TickCount64;
        var s = _bridge.Settings;

        lock (_sampleLock)
        {
            _hasSample = true;
            _rawLx = st.LeftStickX;
            _rawLy = st.LeftStickY;
            _rawRx = st.RightStickX;
            _rawRy = st.RightStickY;

            // Accumulate 350ms center-capture burst at full 250 Hz Bluetooth rate
            if (_capturingCenterBurst)
            {
                _burstSumLx += st.LeftStickX;
                _burstSumLy += st.LeftStickY;
                _burstSumRx += st.RightStickX;
                _burstSumRy += st.RightStickY;
                _burstCount++;
                if (now >= _captureBurstUntilTicks && _burstCount >= 12)
                {
                    _capturingCenterBurst = false;
                    double lx = _burstSumLx / _burstCount;
                    double ly = _burstSumLy / _burstCount;
                    double rx = _burstSumRx / _burstCount;
                    double ry = _burstSumRy / _burstCount;
                    Dispatcher.BeginInvoke(() => CompleteCenterCaptureBurst(lx, ly, rx, ry));
                }
            }

            // Track exact physical outer boundaries at full 250 Hz during Range Calibration
            if (_isRangeRecording)
            {
                if (st.LeftStickX < _recMinLx) _recMinLx = st.LeftStickX;
                if (st.LeftStickX > _recMaxLx) _recMaxLx = st.LeftStickX;
                if (st.LeftStickY < _recMinLy) _recMinLy = st.LeftStickY;
                if (st.LeftStickY > _recMaxLy) _recMaxLy = st.LeftStickY;

                if (st.RightStickX < _recMinRx) _recMinRx = st.RightStickX;
                if (st.RightStickX > _recMaxRx) _recMaxRx = st.RightStickX;
                if (st.RightStickY < _recMinRy) _recMinRy = st.RightStickY;
                if (st.RightStickY > _recMaxRy) _recMaxRy = st.RightStickY;
            }

            // Record calibrated circularity polar trace (outer-rim deflections r > 0.65)
            var (lnx, lny) = DualSenseInputState.CalibrateStickNormalized(
                st.LeftStickX, st.LeftStickY, s.LeftStickCalibration, s.LeftStickCenterOffsetX, s.LeftStickCenterOffsetY);
            RecordCircularitySector(_leftSectors, lnx, lny);

            var (rnx, rny) = DualSenseInputState.CalibrateStickNormalized(
                st.RightStickX, st.RightStickY, s.RightStickCalibration, s.RightStickCenterOffsetX, s.RightStickCenterOffsetY);
            RecordCircularitySector(_rightSectors, rnx, rny);
        }
    }

    private static void RecordCircularitySector(double[] sectors, double nx, double ny)
    {
        double r = Math.Sqrt(nx * nx + ny * ny);
        if (r < 0.65)
            return;
        double angle = Math.Atan2(ny, nx); // -PI..PI
        if (angle < 0) angle += Math.PI * 2.0;
        int idx = (int)Math.Floor(angle / (Math.PI * 2.0) * CircularitySectors) % CircularitySectors;
        if (r > sectors[idx])
            sectors[idx] = Math.Min(1.35, r);
    }

    private void RenderFrame()
    {
        var snap = _bridge.CurrentStatus;
        ConnDot.Fill = snap.IsConnected ? BrushGreen : BrushRose;
        ConnText.Text = snap.IsConnected
            ? $"{snap.ControllerName} • {snap.PollingRateHz} Hz"
            : "Controller Disconnected";

        byte rawLx, rawLy, rawRx, rawRy;
        bool hasSample;
        double[] lSec = new double[CircularitySectors];
        double[] rSec = new double[CircularitySectors];
        double recMinLx, recMaxLx, recMinLy, recMaxLy, recMinRx, recMaxRx, recMinRy, recMaxRy;
        bool rangeRec;

        lock (_sampleLock)
        {
            hasSample = _hasSample;
            rawLx = _rawLx;
            rawLy = _rawLy;
            rawRx = _rawRx;
            rawRy = _rawRy;
            Array.Copy(_leftSectors, lSec, CircularitySectors);
            Array.Copy(_rightSectors, rSec, CircularitySectors);
            rangeRec = _isRangeRecording;
            recMinLx = _recMinLx; recMaxLx = _recMaxLx; recMinLy = _recMinLy; recMaxLy = _recMaxLy;
            recMinRx = _recMinRx; recMaxRx = _recMaxRx; recMinRy = _recMinRy; recMaxRy = _recMaxRy;
        }

        if (!hasSample && snap.LiveInput != null)
        {
            rawLx = snap.LiveInput.LeftStickX;
            rawLy = snap.LiveInput.LeftStickY;
            rawRx = snap.LiveInput.RightStickX;
            rawRy = snap.LiveInput.RightStickY;
        }

        var s = _bridge.Settings;
        bool showTrace = TestCircularityCheck.IsChecked == true;
        bool showRaw = ShowRawOverlayCheck.IsChecked == true;

        RenderSingleStick(
            rawLx, rawLy, s.LeftStickCalibration, s.LeftStickCenterOffsetX, s.LeftStickCenterOffsetY, s.LeftStickDeadzone,
            lSec, showTrace, showRaw,
            LeftCalRawDot, LeftCalOutDot, LeftVecLine, LeftCalDzRing, LeftCircPoly,
            LeftCircErrorText, LeftCircCoverageText, LeftNormText, LeftRawText, LeftCenterReadout, LeftRangeReadout);

        RenderSingleStick(
            rawRx, rawRy, s.RightStickCalibration, s.RightStickCenterOffsetX, s.RightStickCenterOffsetY, s.RightStickDeadzone,
            rSec, showTrace, showRaw,
            RightCalRawDot, RightCalOutDot, RightVecLine, RightCalDzRing, RightCircPoly,
            RightCircErrorText, RightCircCoverageText, RightNormText, RightRawText, RightCenterReadout, RightRangeReadout);

        if (rangeRec)
        {
            bool ll = recMinLx <= 36, lr = recMaxLx >= 219, lu = recMinLy <= 36, ld = recMaxLy >= 219;
            bool rl = recMinRx <= 36, rr = recMaxRx >= 219, ru = recMinRy <= 36, rd = recMaxRy >= 219;
            BadgeLL.Background = ll ? BrushBadgeHit : BrushBadgeIdle;
            BadgeLR.Background = lr ? BrushBadgeHit : BrushBadgeIdle;
            BadgeLU.Background = lu ? BrushBadgeHit : BrushBadgeIdle;
            BadgeLD.Background = ld ? BrushBadgeHit : BrushBadgeIdle;
            BadgeRL.Background = rl ? BrushBadgeHit : BrushBadgeIdle;
            BadgeRR.Background = rr ? BrushBadgeHit : BrushBadgeIdle;
            BadgeRU.Background = ru ? BrushBadgeHit : BrushBadgeIdle;
            BadgeRD.Background = rd ? BrushBadgeHit : BrushBadgeIdle;

            bool ready = ll && lr && lu && ld && rl && rr && ru && rd;
            FinishRangeBtn.IsEnabled = ready;
            RangeLiveReadout.Text = ready
                ? $"All 8 physical edges captured!  L: X[{recMinLx:0}..{recMaxLx:0}] Y[{recMinLy:0}..{recMaxLy:0}]  •  R: X[{recMinRx:0}..{recMaxRx:0}] Y[{recMinRy:0}..{recMaxRy:0}] — click Finish & Save Range."
                : $"Keep rotating BOTH sticks slowly around the outer rim…  L: X[{recMinLx:0}..{recMaxLx:0}] Y[{recMinLy:0}..{recMaxLy:0}]  •  R: X[{recMinRx:0}..{recMaxRx:0}] Y[{recMinRy:0}..{recMaxRy:0}]";
        }
    }

    private static void RenderSingleStick(
        byte rawX, byte rawY,
        StickCalibration cal, int legacyOffX, int legacyOffY, double deadzone,
        double[] sectors, bool showTrace, bool showRaw,
        System.Windows.Shapes.Ellipse rawDot, System.Windows.Shapes.Ellipse outDot,
        System.Windows.Shapes.Line vecLine, System.Windows.Shapes.Ellipse dzRing,
        System.Windows.Shapes.Polygon circPoly,
        TextBlock errText, TextBlock covText, TextBlock normText, TextBlock rawText,
        TextBlock centerText, TextBlock rangeText)
    {
        var (nx, ny) = DualSenseInputState.CalibrateStickNormalized(rawX, rawY, cal, legacyOffX, legacyOffY);

        double outPxX = CanvasCenter + Math.Clamp(nx, -1.2, 1.2) * UnitRadiusPx;
        double outPxY = CanvasCenter + Math.Clamp(ny, -1.2, 1.2) * UnitRadiusPx;
        Canvas.SetLeft(outDot, outPxX - 6.0);
        Canvas.SetTop(outDot, outPxY - 6.0);
        vecLine.X2 = outPxX;
        vecLine.Y2 = outPxY;

        rawDot.Visibility = showRaw ? Visibility.Visible : Visibility.Collapsed;
        if (showRaw)
        {
            double rawNx = (rawX - 128.0) / 127.5;
            double rawNy = (rawY - 128.0) / 127.5;
            Canvas.SetLeft(rawDot, CanvasCenter + rawNx * UnitRadiusPx - 5.0);
            Canvas.SetTop(rawDot, CanvasCenter + rawNy * UnitRadiusPx - 5.0);
        }

        double dzDiameter = Math.Max(4.0, deadzone * UnitRadiusPx * 2.0);
        dzRing.Width = dzDiameter;
        dzRing.Height = dzDiameter;
        Canvas.SetLeft(dzRing, CanvasCenter - dzDiameter / 2.0);
        Canvas.SetTop(dzRing, CanvasCenter - dzDiameter / 2.0);

        normText.Text = $"X: {nx:+0.000;-0.000;+0.000}   Y: {ny:+0.000;-0.000;+0.000}";
        rawText.Text = $"Raw: {rawX,3}, {rawY,3}";
        double effCx = cal.CenterX + cal.FineCenterX;
        double effCy = cal.CenterY + cal.FineCenterY;
        centerText.Text = $"Center: {effCx:0.0}, {effCy:0.0}";
        rangeText.Text = $"Range: {cal.MinX:0}..{cal.MaxX:0} / {cal.MinY:0}..{cal.MaxY:0}";

        if (!showTrace)
        {
            circPoly.Points.Clear();
            errText.Text = "Circularity: Paused";
            errText.Foreground = BrushMuted;
            covText.Text = "Enable Test Circularity to plot";
            return;
        }

        int hitCount = 0;
        double errSum = 0.0;
        var pts = new PointCollection(CircularitySectors);
        for (int i = 0; i < CircularitySectors; i++)
        {
            double r = sectors[i];
            if (r > 0.0)
            {
                hitCount++;
                errSum += Math.Abs(r - 1.0);
                double ang = (i + 0.5) * (Math.PI * 2.0 / CircularitySectors);
                double pr = Math.Min(1.22, r) * UnitRadiusPx;
                pts.Add(new Point(CanvasCenter + Math.Cos(ang) * pr, CanvasCenter + Math.Sin(ang) * pr));
            }
        }

        circPoly.Points = hitCount >= 3 ? pts : new PointCollection();
        if (hitCount >= 8)
        {
            double avgErrPct = (errSum / hitCount) * 100.0;
            errText.Text = $"Avg Error: {avgErrPct:0.0}%";
            errText.Foreground = avgErrPct < 7.0 ? BrushGreen
                : avgErrPct < 11.0 ? BrushCyan
                : avgErrPct < 15.0 ? BrushAmber
                : BrushRose;
            int covPct = (int)Math.Round(hitCount * 100.0 / CircularitySectors);
            covText.Text = covPct >= 95 ? $"Full 360° circle measured" : $"Coverage: {covPct}% (keep rotating)";
        }
        else
        {
            errText.Text = "Circularity: --%";
            errText.Foreground = BrushMuted;
            covText.Text = "Rotate stick 360° along outer rim";
        }
    }

    private void SyncSlidersFromSettings()
    {
        _loading = true;
        try
        {
            var lc = _bridge.Settings.LeftStickCalibration;
            var rc = _bridge.Settings.RightStickCalibration;

            LFineXSlider.Value = lc.FineCenterX;
            LFineYSlider.Value = lc.FineCenterY;
            LScaleXSlider.Value = lc.OuterScaleX;
            LScaleYSlider.Value = lc.OuterScaleY;
            LCircClampCheck.IsChecked = lc.CircularityClamp;

            RFineXSlider.Value = rc.FineCenterX;
            RFineYSlider.Value = rc.FineCenterY;
            RScaleXSlider.Value = rc.OuterScaleX;
            RScaleYSlider.Value = rc.OuterScaleY;
            RCircClampCheck.IsChecked = rc.CircularityClamp;

            UpdateFineTuneLabels();
        }
        finally
        {
            _loading = false;
        }
    }

    private void UpdateFineTuneLabels()
    {
        LFineXVal.Text = $"{LFineXSlider.Value:+0.00;-0.00;0.00}";
        LFineYVal.Text = $"{LFineYSlider.Value:+0.00;-0.00;0.00}";
        LScaleXVal.Text = $"{(int)Math.Round(LScaleXSlider.Value * 100)}%";
        LScaleYVal.Text = $"{(int)Math.Round(LScaleYSlider.Value * 100)}%";

        RFineXVal.Text = $"{RFineXSlider.Value:+0.00;-0.00;0.00}";
        RFineYVal.Text = $"{RFineYSlider.Value:+0.00;-0.00;0.00}";
        RScaleXVal.Text = $"{(int)Math.Round(RScaleXSlider.Value * 100)}%";
        RScaleYVal.Text = $"{(int)Math.Round(RScaleYSlider.Value * 100)}%";
    }

    private void ClearCircularityTraces()
    {
        lock (_sampleLock)
        {
            Array.Clear(_leftSectors);
            Array.Clear(_rightSectors);
        }
    }

    private void OnClearTraceClick(object sender, RoutedEventArgs e) => ClearCircularityTraces();

    private void OnTabChanged(object sender, RoutedEventArgs e)
    {
        if (PanelCenter == null) return;
        PanelCenter.Visibility = TabCenterRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelRange.Visibility = TabRangeRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelFineTune.Visibility = TabFineTuneRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelUsbNvs.Visibility = TabUsbNvsRadio.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (TabUsbNvsRadio.IsChecked == true && _selectedWiredDevice == null)
            ScanWiredUsbDevices();
    }

    // ==================== TAB 1: GUIDED 5-POINT CENTER WIZARD ====================

    private void OnCenterActionClick(object sender, RoutedEventArgs e)
    {
        if (!_bridge.CurrentStatus.IsConnected)
        {
            CenterSummaryLog.Text = "Connect a DualSense controller first.";
            return;
        }
        if (_capturingCenterBurst)
            return;

        if (_centerWizardStep == 0)
        {
            // Begin step 1 of 5
            _centerPoints.Clear();
            _centerWizardStep = 1;
            _quickNeutralSingleShot = false;
            ShowCenterWizardStep();
            return;
        }

        // Start 350 ms 250 Hz capture burst for current step
        BeginCenterBurst(350);
    }

    private void OnQuickCenterClick(object sender, RoutedEventArgs e)
    {
        if (!_bridge.CurrentStatus.IsConnected)
        {
            CenterSummaryLog.Text = "Connect a DualSense controller first.";
            return;
        }
        if (_capturingCenterBurst)
            return;

        _centerPoints.Clear();
        _centerWizardStep = 0;
        _quickNeutralSingleShot = true;
        CenterSummaryLog.Text = "Sampling resting neutral position (0.5s)… keep sticks untouched.";
        BeginCenterBurst(500);
    }

    private void BeginCenterBurst(int durationMs)
    {
        CenterActionBtn.IsEnabled = false;
        QuickCenterBtn.IsEnabled = false;
        _bridge.FlashSlotLightbar(0, 200, 255, durationMs);
        lock (_sampleLock)
        {
            _burstSumLx = _burstSumLy = _burstSumRx = _burstSumRy = 0;
            _burstCount = 0;
            _captureBurstUntilTicks = Environment.TickCount64 + durationMs;
            _capturingCenterBurst = true;
        }
    }

    private void CompleteCenterCaptureBurst(double lx, double ly, double rx, double ry)
    {
        CenterActionBtn.IsEnabled = true;
        QuickCenterBtn.IsEnabled = true;

        if (_quickNeutralSingleShot)
        {
            _quickNeutralSingleShot = false;
            ApplyCenterResult(lx, ly, rx, ry, "Quick neutral calibration");
            return;
        }

        _centerPoints.Add((lx, ly, rx, ry));
        CenterStepProgress.Value = _centerPoints.Count;

        if (_centerWizardStep < CenterSteps.Length)
        {
            _centerWizardStep++;
            ShowCenterWizardStep();
            CenterSummaryLog.Text = $"Captured {_centerPoints.Count}/5  (last: L {lx:0.0},{ly:0.0} • R {rx:0.0},{ry:0.0}). Follow the next direction above.";
        }
        else
        {
            double avgLx = _centerPoints.Average(p => p.Lx);
            double avgLy = _centerPoints.Average(p => p.Ly);
            double avgRx = _centerPoints.Average(p => p.Rx);
            double avgRy = _centerPoints.Average(p => p.Ry);
            _centerWizardStep = 0;
            CenterDirGlyph.Text = "✓";
            CenterStepTitle.Text = "5-Point Center Calibration Complete!";
            CenterStepInstruction.Text = "Your hysteresis-balanced resting center has been saved. Now switch to Tab 2 (360° Outer Range Calibration) or rotate the sticks above to test circularity!";
            CenterActionBtn.Content = "Restart 5-Point Wizard";
            ApplyCenterResult(avgLx, avgLy, avgRx, avgRy, "5-point center calibration");
        }
    }

    private void ShowCenterWizardStep()
    {
        var step = CenterSteps[_centerWizardStep - 1];
        CenterDirGlyph.Text = step.Glyph;
        CenterStepTitle.Text = step.Title;
        CenterStepInstruction.Text = step.Instruction;
        CenterStepProgress.Value = _centerWizardStep - 1;
        CenterActionBtn.Content = _centerWizardStep == CenterSteps.Length
            ? "Capture & Apply (5/5)"
            : $"Capture Sample ({_centerWizardStep}/5)";
    }

    private void ApplyCenterResult(double lx, double ly, double rx, double ry, string label)
    {
        var s = _bridge.Settings;
        s.LeftStickCenterOffsetX = 0;
        s.LeftStickCenterOffsetY = 0;
        s.RightStickCenterOffsetX = 0;
        s.RightStickCenterOffsetY = 0;
        s.LeftStickCalibration.CenterX = Math.Round(Math.Clamp(lx, 96.0, 160.0), 2);
        s.LeftStickCalibration.CenterY = Math.Round(Math.Clamp(ly, 96.0, 160.0), 2);
        s.LeftStickCalibration.FineCenterX = 0;
        s.LeftStickCalibration.FineCenterY = 0;
        s.RightStickCalibration.CenterX = Math.Round(Math.Clamp(rx, 96.0, 160.0), 2);
        s.RightStickCalibration.CenterY = Math.Round(Math.Clamp(ry, 96.0, 160.0), 2);
        s.RightStickCalibration.FineCenterX = 0;
        s.RightStickCalibration.FineCenterY = 0;
        s.Save();
        _bridge.NotifySettingsChanged();
        _bridge.FlashSlotLightbar(52, 211, 153, 400);
        SyncSlidersFromSettings();
        ClearCircularityTraces();

        CenterSummaryLog.Text = $"{label} saved!  L Center: ({s.LeftStickCalibration.CenterX:0.00}, {s.LeftStickCalibration.CenterY:0.00})  •  R Center: ({s.RightStickCalibration.CenterX:0.00}, {s.RightStickCalibration.CenterY:0.00}).";
        NovaLog.Info($"Stick {label} complete (L: {s.LeftStickCalibration.CenterX:0.00},{s.LeftStickCalibration.CenterY:0.00} | R: {s.RightStickCalibration.CenterX:0.00},{s.RightStickCalibration.CenterY:0.00}).");
    }

    // ==================== TAB 2: 360° OUTER RANGE CALIBRATION ====================

    private void OnStartRangeClick(object sender, RoutedEventArgs e)
    {
        if (!_bridge.CurrentStatus.IsConnected)
        {
            RangeLiveReadout.Text = "Connect a DualSense controller first.";
            return;
        }

        lock (_sampleLock)
        {
            _recMinLx = 255; _recMaxLx = 0; _recMinLy = 255; _recMaxLy = 0;
            _recMinRx = 255; _recMaxRx = 0; _recMinRy = 255; _recMaxRy = 0;
            _isRangeRecording = true;
        }

        ClearCircularityTraces();
        StartRangeBtn.IsEnabled = false;
        FinishRangeBtn.IsEnabled = false;
        CancelRangeBtn.Visibility = Visibility.Visible;
        RangeStatusTitle.Text = "Recording Outer Range — Rotate Both Sticks 360°!";
        RangeStatusDesc.Text = "Slowly trace the physical outer plastic circle on BOTH sticks 2–3 full rotations clockwise & counter-clockwise until all 8 edge badges turn green.";
        _bridge.FlashSlotLightbar(0, 200, 255, 400);
    }

    private void OnFinishRangeClick(object sender, RoutedEventArgs e)
    {
        double minLx, maxLx, minLy, maxLy, minRx, maxRx, minRy, maxRy;
        lock (_sampleLock)
        {
            _isRangeRecording = false;
            minLx = _recMinLx; maxLx = _recMaxLx; minLy = _recMinLy; maxLy = _recMaxLy;
            minRx = _recMinRx; maxRx = _recMaxRx; minRy = _recMinRy; maxRy = _recMaxRy;
        }

        var s = _bridge.Settings;
        s.LeftStickCalibration.MinX = Math.Clamp(minLx, 0.0, 64.0);
        s.LeftStickCalibration.MaxX = Math.Clamp(maxLx, 191.0, 255.0);
        s.LeftStickCalibration.MinY = Math.Clamp(minLy, 0.0, 64.0);
        s.LeftStickCalibration.MaxY = Math.Clamp(maxLy, 191.0, 255.0);
        s.RightStickCalibration.MinX = Math.Clamp(minRx, 0.0, 64.0);
        s.RightStickCalibration.MaxX = Math.Clamp(maxRx, 191.0, 255.0);
        s.RightStickCalibration.MinY = Math.Clamp(minRy, 0.0, 64.0);
        s.RightStickCalibration.MaxY = Math.Clamp(maxRy, 191.0, 255.0);
        s.Save();
        _bridge.NotifySettingsChanged();
        _bridge.FlashSlotLightbar(52, 211, 153, 450);

        StartRangeBtn.IsEnabled = true;
        FinishRangeBtn.IsEnabled = false;
        CancelRangeBtn.Visibility = Visibility.Collapsed;
        RangeStatusTitle.Text = "360° Outer Range Calibration Saved!";
        RangeStatusDesc.Text = "Now rotate both sticks 360° above to inspect your new circularity error %, or switch to Tab 3 (Fine-Tune & Circularity) to dial in scale/clamping.";
        RangeLiveReadout.Text = $"Saved!  L: X[{minLx:0}..{maxLx:0}] Y[{minLy:0}..{maxLy:0}]  •  R: X[{minRx:0}..{maxRx:0}] Y[{minRy:0}..{maxRy:0}].";
        ClearCircularityTraces();
        NovaLog.Info($"360° stick range calibration saved (L: X[{minLx:0}..{maxLx:0}] Y[{minLy:0}..{maxLy:0}] | R: X[{minRx:0}..{maxRx:0}] Y[{minRy:0}..{maxRy:0}]).");
    }

    private void OnCancelRangeClick(object sender, RoutedEventArgs e)
    {
        lock (_sampleLock) { _isRangeRecording = false; }
        StartRangeBtn.IsEnabled = true;
        FinishRangeBtn.IsEnabled = false;
        CancelRangeBtn.Visibility = Visibility.Collapsed;
        BadgeLL.Background = BadgeLR.Background = BadgeLU.Background = BadgeLD.Background = BrushBadgeIdle;
        BadgeRL.Background = BadgeRR.Background = BadgeRU.Background = BadgeRD.Background = BrushBadgeIdle;
        RangeStatusTitle.Text = "360° Stick Outer Range & Edge Calibration";
        RangeStatusDesc.Text = "Measures the exact physical min/max boundaries of both analog sticks so every direction reaches 100% cleanly without dead edges or asymmetric reach.";
        RangeLiveReadout.Text = "Range calibration cancelled.";
    }

    // ==================== TAB 3: FINE-TUNE & CIRCULARITY ====================

    private void OnFineTuneChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        ApplyFineTuneFromUi();
    }

    private void OnFineTuneCheckChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        ApplyFineTuneFromUi();
    }

    private void ApplyFineTuneFromUi()
    {
        var s = _bridge.Settings;
        s.LeftStickCalibration.FineCenterX = Math.Round(LFineXSlider.Value, 2);
        s.LeftStickCalibration.FineCenterY = Math.Round(LFineYSlider.Value, 2);
        s.LeftStickCalibration.OuterScaleX = Math.Round(LScaleXSlider.Value, 2);
        s.LeftStickCalibration.OuterScaleY = Math.Round(LScaleYSlider.Value, 2);
        s.LeftStickCalibration.CircularityClamp = LCircClampCheck.IsChecked == true;

        s.RightStickCalibration.FineCenterX = Math.Round(RFineXSlider.Value, 2);
        s.RightStickCalibration.FineCenterY = Math.Round(RFineYSlider.Value, 2);
        s.RightStickCalibration.OuterScaleX = Math.Round(RScaleXSlider.Value, 2);
        s.RightStickCalibration.OuterScaleY = Math.Round(RScaleYSlider.Value, 2);
        s.RightStickCalibration.CircularityClamp = RCircClampCheck.IsChecked == true;

        UpdateFineTuneLabels();
        s.Save();
        _bridge.NotifySettingsChanged();
        ClearCircularityTraces();
    }

    private void OnResetLeftClick(object sender, RoutedEventArgs e)
    {
        _bridge.Settings.LeftStickCenterOffsetX = 0;
        _bridge.Settings.LeftStickCenterOffsetY = 0;
        _bridge.Settings.LeftStickCalibration.Reset();
        _bridge.Settings.Save();
        _bridge.NotifySettingsChanged();
        SyncSlidersFromSettings();
        ClearCircularityTraces();
    }

    private void OnResetRightClick(object sender, RoutedEventArgs e)
    {
        _bridge.Settings.RightStickCenterOffsetX = 0;
        _bridge.Settings.RightStickCenterOffsetY = 0;
        _bridge.Settings.RightStickCalibration.Reset();
        _bridge.Settings.Save();
        _bridge.NotifySettingsChanged();
        SyncSlidersFromSettings();
        ClearCircularityTraces();
    }

    private void OnResetAllClick(object sender, RoutedEventArgs e)
    {
        _bridge.ResetStickCenterCalibration();
        SyncSlidersFromSettings();
        ClearCircularityTraces();
        CenterSummaryLog.Text = "All stick center, range, and circularity settings reset to factory defaults.";
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        _bridge.Settings.Save();
        Close();
    }

    // ==================== TAB 4: WIRED USB HARDWARE NVS CALIBRATION ====================

    private void OnScanWiredUsbClick(object sender, RoutedEventArgs e) => ScanWiredUsbDevices();

    private void ScanWiredUsbDevices()
    {
        var exclude = _bridge.GetActiveVirtualSerials();
        var wired = DualSenseUsbNvsCalibrator.FindPhysicalWiredDualSenses(exclude);
        if (wired.Count == 0)
        {
            _selectedWiredDevice = null;
            NvsEdgeWarnBanner.Visibility = Visibility.Collapsed;
            NvsDeviceStatusText.Text = "No physical USB-C DualSense detected. Plug your controller into a USB port (not just Bluetooth) and click Scan Wired USB.";
            SetNvsButtonsState(connected: false, isEdge: false);
            return;
        }

        _selectedWiredDevice = wired[0];
        bool isEdge = _selectedWiredDevice.IsEdge;
        NvsEdgeWarnBanner.Visibility = isEdge ? Visibility.Visible : Visibility.Collapsed;

        string nvsNote = "";
        using (var sess = DualSenseUsbNvsCalibrator.TryOpen(_selectedWiredDevice.DevicePath, _selectedWiredDevice.ProductId))
        {
            if (sess != null)
            {
                var st = sess.QueryNvsStatus();
                if (st.Ok) nvsNote = $" • NVS: {st.Message}";
            }
        }

        NvsDeviceStatusText.Text = $"Found: {_selectedWiredDevice.DisplayName}{nvsNote}";
        SetNvsButtonsState(connected: true, isEdge: isEdge);
        NvsLogText.Text = isEdge
            ? "Edge detected: temporary RAM tests can be triggered, but permanent flash writes are locked by Sony hardware. Use Tabs 1–3 for permanent wireless calibration!"
            : "Ready! Run HW Center (Begin → Sample 4–5x → Commit) and/or HW 360° Range (Start → rotate both sticks → Finish), then click Save Permanently to Flash.";
    }

    private void SetNvsButtonsState(bool connected, bool isEdge)
    {
        NvsCenterBeginBtn.IsEnabled = connected;
        NvsCenterSampleBtn.IsEnabled = false;
        NvsCenterEndBtn.IsEnabled = false;
        NvsRangeBeginBtn.IsEnabled = connected;
        NvsRangeEndBtn.IsEnabled = false;
        NvsSaveFlashBtn.IsEnabled = connected && !isEdge;
    }

    private void RunNvsAction(Func<DualSenseUsbNvsSession, NvsOpResult> action, Action<NvsOpResult>? onResult = null)
    {
        if (_selectedWiredDevice == null)
        {
            NvsLogText.Text = "No wired USB-C DualSense selected. Click Scan Wired USB first.";
            return;
        }
        using var sess = DualSenseUsbNvsCalibrator.TryOpen(_selectedWiredDevice.DevicePath, _selectedWiredDevice.ProductId);
        if (sess == null)
        {
            NvsLogText.Text = "Could not open wired USB DualSense handle. Unplug/replug USB-C or close other controller tools and retry.";
            return;
        }
        var res = action(sess);
        NvsLogText.Text = res.Ok ? $"✓ {res.Message}" : $"⚠ {res.Message}";
        onResult?.Invoke(res);
    }

    private void OnNvsCenterBeginClick(object sender, RoutedEventArgs e)
    {
        _nvsCenterSamplesTaken = 0;
        RunNvsAction(s => s.BeginCenterCalibration(), res =>
        {
            if (res.Ok)
            {
                NvsCenterSampleBtn.IsEnabled = true;
                NvsCenterEndBtn.IsEnabled = false;
            }
        });
    }

    private void OnNvsCenterSampleClick(object sender, RoutedEventArgs e)
    {
        RunNvsAction(s => s.SampleCenterCalibration(), res =>
        {
            if (res.Ok)
            {
                _nvsCenterSamplesTaken++;
                NvsLogText.Text = $"✓ Hardware center sample #{_nvsCenterSamplesTaken} captured! Move sticks to another corner, release gently, and Sample again (or click Commit Center).";
                NvsCenterEndBtn.IsEnabled = true;
            }
        });
    }

    private void OnNvsCenterEndClick(object sender, RoutedEventArgs e)
    {
        RunNvsAction(s => s.EndCenterCalibration(), res =>
        {
            if (res.Ok)
            {
                NvsCenterSampleBtn.IsEnabled = false;
                NvsCenterEndBtn.IsEnabled = false;
                ClearCircularityTraces();
            }
        });
    }

    private void OnNvsRangeBeginClick(object sender, RoutedEventArgs e)
    {
        ClearCircularityTraces();
        RunNvsAction(s => s.BeginRangeCalibration(), res =>
        {
            if (res.Ok)
                NvsRangeEndBtn.IsEnabled = true;
        });
    }

    private void OnNvsRangeEndClick(object sender, RoutedEventArgs e)
    {
        RunNvsAction(s => s.EndRangeCalibration(), res =>
        {
            if (res.Ok)
            {
                NvsRangeEndBtn.IsEnabled = false;
                ClearCircularityTraces();
            }
        });
    }

    private void OnNvsSaveFlashClick(object sender, RoutedEventArgs e)
    {
        var confirm = System.Windows.MessageBox.Show(
            this,
            "Write the current hardware stick calibration permanently into your Standard DualSense controller's internal NVS flash memory?\n\nMake sure you completed Center and/or 360° Range calibration cleanly first.",
            "Confirm Permanent Hardware NVS Save",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
            return;

        RunNvsAction(s => s.SavePermanentlyToNvs());
    }
}

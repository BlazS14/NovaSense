using System.Buffers.Binary;

namespace NovaSense.Core.Protocol;

/// <summary>
/// DualSense 6-axis IMU calibration parsed from Sony's 41-byte Feature Report 0x05
/// plus optional 1-second stationary desk bias zeroing to eliminate resting gyro drift.
/// </summary>
public sealed class ImuCalibration
{
    private readonly object _lock = new();
    private double _factoryBiasX;
    private double _factoryBiasY;
    private double _factoryBiasZ;
    private double _scaleX = 1.0;
    private double _scaleY = 1.0;
    private double _scaleZ = 1.0;

    private double _deskBiasX;
    private double _deskBiasY;
    private double _deskBiasZ;

    private bool _calibrating;
    private long _calEndTicks;
    private double _sumX, _sumY, _sumZ;
    private int _samples;

    public bool HasFactoryCalibration { get; private set; }
    public bool HasDeskZeroing { get; private set; }
    public bool IsDeskCalibrating { get { lock (_lock) return _calibrating; } }

    public event Action? DeskCalibrationCompleted;

    /// <summary>
    /// Parses Sony DualSense Feature Report 0x05 (41 bytes) into per-axis gyro bias and sensitivity scale
    /// normalized to DualSense's nominal ~16.4 LSB/(deg/s) frame so existing user sensitivities stay consistent.
    /// </summary>
    public bool LoadFromFeature05(ReadOnlySpan<byte> feat05)
    {
        if (feat05.Length < 23 || feat05[0] != 0x05)
            return false;

        short pitchBias = BinaryPrimitives.ReadInt16LittleEndian(feat05.Slice(1, 2));
        short yawBias = BinaryPrimitives.ReadInt16LittleEndian(feat05.Slice(3, 2));
        short rollBias = BinaryPrimitives.ReadInt16LittleEndian(feat05.Slice(5, 2));

        short pitchPlus = BinaryPrimitives.ReadInt16LittleEndian(feat05.Slice(7, 2));
        short pitchMinus = BinaryPrimitives.ReadInt16LittleEndian(feat05.Slice(9, 2));
        short yawPlus = BinaryPrimitives.ReadInt16LittleEndian(feat05.Slice(11, 2));
        short yawMinus = BinaryPrimitives.ReadInt16LittleEndian(feat05.Slice(13, 2));
        short rollPlus = BinaryPrimitives.ReadInt16LittleEndian(feat05.Slice(15, 2));
        short rollMinus = BinaryPrimitives.ReadInt16LittleEndian(feat05.Slice(17, 2));

        short speedPlus = BinaryPrimitives.ReadInt16LittleEndian(feat05.Slice(19, 2));
        short speedMinus = BinaryPrimitives.ReadInt16LittleEndian(feat05.Slice(21, 2));

        double speed2x = speedPlus + speedMinus;
        double sensX = pitchPlus - pitchMinus;
        double sensY = yawPlus - yawMinus;
        double sensZ = rollPlus - rollMinus;

        // Validate against synthetic/fallback 0x05 blobs and corrupt factory tables (SDL3 bounds check):
        // reject excessive resting bias (>1024 LSB) or sensitivities off by more than ±50% from nominal!
        if (speed2x < 100.0 || sensX < 500.0 || sensY < 500.0 || sensZ < 500.0)
            return false;
        if (Math.Abs((int)pitchBias) > 1024 || Math.Abs((int)yawBias) > 1024 || Math.Abs((int)rollBias) > 1024)
            return false;

        // Nominal DualSense sensitivity is ~16.384 LSB per deg/s (1024 / 62.5)
        const double nominalLsbPerDegSec = 16.384;
        double rawSx = (nominalLsbPerDegSec * speed2x) / sensX;
        double rawSy = (nominalLsbPerDegSec * speed2x) / sensY;
        double rawSz = (nominalLsbPerDegSec * speed2x) / sensZ;
        if (rawSx < 0.5 || rawSx > 1.5 || rawSy < 0.5 || rawSy > 1.5 || rawSz < 0.5 || rawSz > 1.5)
            return false;

        double sx = rawSx;
        double sy = rawSy;
        double sz = rawSz;

        lock (_lock)
        {
            _factoryBiasX = pitchBias;
            _factoryBiasY = yawBias;
            _factoryBiasZ = rollBias;
            _scaleX = sx;
            _scaleY = sy;
            _scaleZ = sz;
            HasFactoryCalibration = true;
        }
        return true;
    }

    /// <summary>
    /// Starts a brief stationary bias calibration pass (controller resting still on a desk).
    /// </summary>
    public void StartDeskZeroing(int durationMs = 1000)
    {
        lock (_lock)
        {
            _calibrating = true;
            _calEndTicks = Environment.TickCount64 + Math.Clamp(durationMs, 300, 3000);
            _sumX = _sumY = _sumZ = 0;
            _samples = 0;
        }
    }

    public (double Gx, double Gy, double Gz) Apply(short rawX, short rawY, short rawZ, long nowTicks)
    {
        bool completedNow = false;
        double cx, cy, cz;

        lock (_lock)
        {
            double fx = (rawX - _factoryBiasX) * _scaleX;
            double fy = (rawY - _factoryBiasY) * _scaleY;
            double fz = (rawZ - _factoryBiasZ) * _scaleZ;

            if (_calibrating)
            {
                _sumX += fx;
                _sumY += fy;
                _sumZ += fz;
                _samples++;
                if (nowTicks >= _calEndTicks && _samples >= 10)
                {
                    _deskBiasX = _sumX / _samples;
                    _deskBiasY = _sumY / _samples;
                    _deskBiasZ = _sumZ / _samples;
                    _calibrating = false;
                    HasDeskZeroing = true;
                    completedNow = true;
                }
            }

            cx = fx - _deskBiasX;
            cy = fy - _deskBiasY;
            cz = fz - _deskBiasZ;
        }

        if (completedNow)
        {
            try { DeskCalibrationCompleted?.Invoke(); } catch { }
        }

        return (cx, cy, cz);
    }
}

using System.ComponentModel;
using System.Diagnostics;
using PredatorHelper.Core.Hardware;
using PredatorHelper.Core.Hardware.Ec;

namespace PredatorHelper.Core.Services;

/// <summary>
/// Plays a <see cref="ModeLedCycle"/> on the Mode button by writing one colour frame at a time (page F281,
/// commit, 0xA0) without waiting for a quiet bus window. Frames are written only when the colour changes,
/// at most about 15 a second, so the keyboard's software effects keep most of the bus. A frame that fails
/// (it collides with the EC's own sensor reads about once a second) is skipped; the next one covers it, and
/// after repeated failures the shared bus backoff applies.
/// </summary>
public sealed class ModeLedCycleRunner : IDisposable
{
    public static readonly TimeSpan DefaultFramePeriod = TimeSpan.FromMilliseconds(66);

    private readonly ModeLedController _controller;
    private readonly IIt5570EcClient _ecClient;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _framePeriod;
    private readonly object _sync = new();

    // Held while a frame (or a full colour write from Show) is on the bus, so Stop can wait it out and
    // nothing from the cycle lands after the caller's next write.
    private readonly object _frameGate = new();

    private ITimer? _timer;
    private long _generation;
    private ModeLedCycle? _cycle;
    private long _startTimestamp;
    private RgbColor _lastColor;
    private long _backoffUntilTimestamp;
    private int _tickInProgress;
    private bool _disposed;

    public ModeLedCycleRunner(
        ModeLedController controller,
        IIt5570EcClient ecClient,
        TimeProvider? timeProvider = null,
        TimeSpan? framePeriod = null)
    {
        ArgumentNullException.ThrowIfNull(controller);
        ArgumentNullException.ThrowIfNull(ecClient);
        if (framePeriod.HasValue && framePeriod.Value <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(framePeriod), "Frame period must be positive.");
        }

        _controller = controller;
        _ecClient = ecClient;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _framePeriod = framePeriod ?? DefaultFramePeriod;
    }

    /// <summary>The cycle being played, or null when stopped.</summary>
    public ModeLedCycle? Current
    {
        get
        {
            lock (_sync)
            {
                return _cycle;
            }
        }
    }

    public bool IsRunning => Current is not null;

    /// <summary>
    /// Shows <paramref name="cycle"/> at <paramref name="brightness"/>. If that cycle is already playing, the
    /// brightness and the current colour are written again and the timing carries on: a mode change, or the
    /// app re-sending a mode, may have put a preset back, which also resets the brightness. Otherwise the
    /// first colour is written with the brightness and the cycle starts from there.
    /// </summary>
    public HardwareResult Show(ModeLedCycle cycle, byte brightness)
    {
        ArgumentNullException.ThrowIfNull(cycle);

        lock (_frameGate)
        {
            long generation;
            TimeSpan elapsed;
            lock (_sync)
            {
                if (_disposed)
                {
                    return HardwareResult.Fail(HardwareStatus.Unavailable, "Mode LED cycle runner has been disposed.");
                }

                bool same = _cycle is not null && _cycle.Equals(cycle);
                generation = same ? _generation : StopTimerLocked();
                elapsed = same ? _timeProvider.GetElapsedTime(_startTimestamp) : TimeSpan.Zero;
            }

            RgbColor color = cycle.ColorAt(elapsed);
            HardwareResult result = _controller.ApplyColor(color, brightness, ModeLedEffect.Static);

            lock (_sync)
            {
                if (_disposed || generation != _generation)
                {
                    return result;
                }

                if (_cycle is null)
                {
                    if (!result.IsOk)
                    {
                        return result;
                    }

                    long next = ++_generation;
                    _cycle = cycle;
                    _startTimestamp = _timeProvider.GetTimestamp();
                    _backoffUntilTimestamp = 0;
                    _timer = _timeProvider.CreateTimer(OnTick, next, _framePeriod, _framePeriod);
                }

                if (result.IsOk)
                {
                    _lastColor = color;
                }
            }

            return result;
        }
    }

    /// <summary>Stops the cycle and waits for a frame that is being written. The LED keeps its last colour.</summary>
    public void Stop()
    {
        ITimer? timer;
        lock (_sync)
        {
            timer = DetachTimerLocked();
        }

        timer?.Dispose();
        lock (_frameGate)
        {
        }
    }

    public void Dispose()
    {
        ITimer? timer;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            timer = DetachTimerLocked();
        }

        timer?.Dispose();
        lock (_frameGate)
        {
        }
    }

    private long StopTimerLocked()
    {
        ITimer? timer = DetachTimerLocked();
        timer?.Dispose();
        return _generation;
    }

    private ITimer? DetachTimerLocked()
    {
        _generation++;
        _cycle = null;
        ITimer? timer = _timer;
        _timer = null;
        return timer;
    }

    private void OnTick(object? state)
    {
        if (state is not long generation || Interlocked.CompareExchange(ref _tickInProgress, 1, 0) != 0)
        {
            return;
        }

        try
        {
            lock (_frameGate)
            {
                RgbColor color;
                long now;
                lock (_sync)
                {
                    if (_disposed || generation != _generation || _cycle is null)
                    {
                        return;
                    }

                    now = _timeProvider.GetTimestamp();
                    if (now < _backoffUntilTimestamp)
                    {
                        return;
                    }

                    color = _cycle.ColorAt(_timeProvider.GetElapsedTime(_startTimestamp, now));
                    if (color == _lastColor)
                    {
                        return;
                    }
                }

                if (!_ecClient.IsAvailable)
                {
                    return;
                }

                HardwareResult result;
                try
                {
                    result = _controller.ApplyColorFrame(color);
                }
                catch (Exception ex) when (ex is TimeoutException or Win32Exception or IOException or InvalidOperationException or ObjectDisposedException)
                {
                    result = HardwareResult.Fail(HardwareStatus.TransportError, ex.Message);
                }

                lock (_sync)
                {
                    if (generation != _generation)
                    {
                        return;
                    }

                    if (result.IsOk)
                    {
                        _lastColor = color;
                        _backoffUntilTimestamp = 0;
                    }
                    else
                    {
                        TimeSpan backoff = _controller.RecommendedBackoffDelay;
                        _backoffUntilTimestamp = backoff > TimeSpan.Zero
                            ? now + (long)(backoff.TotalSeconds * _timeProvider.TimestampFrequency)
                            : 0;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine($"[ModeLedCycleRunner] Frame failed: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _tickInProgress, 0);
        }
    }
}

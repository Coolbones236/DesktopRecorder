namespace DesktopRecorder.Services;

/// <summary>
/// Coalesces rapid UI changes (such as dragging audio volume sliders) into a single delayed settings save,
/// while supporting an immediate synchronous flush before starting a recording or exiting.
/// </summary>
public sealed class SettingsSaveDebouncer : IDisposable
{
    private readonly object _lock = new();
    private readonly Action _saveAction;
    private readonly int _debounceMs;
    private Timer? _timer;
    private bool _isDirty;
    private bool _disposed;

    public SettingsSaveDebouncer(Action saveAction, int debounceMs = 400)
    {
        _saveAction = saveAction ?? throw new ArgumentNullException(nameof(saveAction));
        _debounceMs = Math.Max(50, debounceMs);
    }

    public void ScheduleSave()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _isDirty = true;
            if (_timer is null)
            {
                _timer = new Timer(OnTimerElapsed, null, _debounceMs, Timeout.Infinite);
            }
            else
            {
                _timer.Change(_debounceMs, Timeout.Infinite);
            }
        }
    }

    public void FlushNow()
    {
        bool shouldSave = false;
        lock (_lock)
        {
            if (_isDirty)
            {
                _isDirty = false;
                shouldSave = true;
                _timer?.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }

        if (shouldSave)
        {
            _saveAction();
        }
    }

    private void OnTimerElapsed(object? state)
    {
        FlushNow();
    }

    public void Dispose()
    {
        Timer? timerToDispose;
        bool shouldSave = false;

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            timerToDispose = _timer;
            _timer = null;
            if (_isDirty)
            {
                _isDirty = false;
                shouldSave = true;
            }
        }

        timerToDispose?.Dispose();

        if (shouldSave)
        {
            _saveAction();
        }
    }
}

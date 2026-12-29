using Microsoft.Win32;
using System.Windows.Threading;

namespace WinCenter.Core;

internal enum LayoutResult { Waiting, Pending, AlreadyPlaced, Moved, Failed, Skipped }

internal sealed class LayoutService : IDisposable
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly Native.WinEventDelegate _callback;
    private readonly List<IntPtr> _hooks = [];
    private readonly DispatcherTimer _scan = new(DispatcherPriority.Background);
    private readonly DispatcherTimer _display = new(DispatcherPriority.Background);
    private readonly Dictionary<string, IntPtr> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<IntPtr, CancellationTokenSource> _pending = [];
    private IReadOnlyList<SavedWindow> _rules = [];
    private bool _disposed;

    public LayoutMonitor[] Monitors { get; private set; } = LayoutMonitor.Read();
    public event Action? MonitorsChanged;
    public event Action<string, LayoutResult>? AutomaticResult;

    public LayoutService()
    {
        _callback = OnWindowEvent;
        _scan.Tick += (_, _) => Scan();
        _display.Interval = TimeSpan.FromMilliseconds(900);
        _display.Tick += (_, _) => RefreshMonitors();
        SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        SystemEvents.UserPreferenceChanged += OnPreferencesChanged;
    }

    private void OnPreferencesChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category == UserPreferenceCategory.Desktop) OnDisplayChanged(sender, e);
    }

    private void OnDisplayChanged(object? sender, EventArgs e) => _dispatcher.BeginInvoke(() =>
    {
        if (_disposed) return;
        _display.Stop();
        _display.Start();
    });

    public void RefreshMonitors()
    {
        _display.Stop();
        var next = LayoutMonitor.Read();
        if (Monitors.SequenceEqual(next)) return;
        foreach (var rule in _rules)
        {
            var old = rule.Find(Monitors);
            var current = rule.Find(next);
            if (old?.Work == current?.Work) continue;
            if (_known.Remove(rule.Exe, out var h)) Cancel(h);
            AutomaticResult?.Invoke(rule.Exe, LayoutResult.Waiting);
        }
        Monitors = next;
        MonitorsChanged?.Invoke();
        Schedule();
    }

    public void Configure(IReadOnlyList<SavedWindow> rules, bool active, bool rememberCurrent = false)
    {
        CancelAll();
        _scan.Stop();
        _known.Clear();
        _rules = active ? rules.Where(r => r.Enabled).ToArray() : [];
        if (_rules.Count == 0)
        {
            Unhook();
            return;
        }
        if (_hooks.Count == 0)
        {
            Hook(Native.EVENT_OBJECT_DESTROY, Native.EVENT_OBJECT_HIDE);
            Hook(Native.EVENT_SYSTEM_MOVESIZESTART, Native.EVENT_SYSTEM_MOVESIZEEND);
            Hook(Native.EVENT_SYSTEM_MINIMIZEEND, Native.EVENT_SYSTEM_MINIMIZEEND);
        }
        // После сохранения уже открытые окна остаются под управлением пользователя.
        if (rememberCurrent)
            foreach (var w in LayoutWindow.OpenWindows(_rules)) _known.TryAdd(w.Exe, w.Handle);
        Schedule();
    }

    private void Hook(uint first, uint last)
    {
        var handle = Native.SetWinEventHook(first, last, IntPtr.Zero, _callback, 0, 0,
            Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
        if (handle != IntPtr.Zero) _hooks.Add(handle);
        else ErrorLog.Write(new InvalidOperationException($"Не удалось подписаться на события окон {first}–{last}."));
    }

    private void Unhook()
    {
        foreach (var hook in _hooks) Native.UnhookWinEvent(hook);
        _hooks.Clear();
    }

    private void OnWindowEvent(IntPtr hook, uint type, IntPtr h, int obj, int child, uint thread, uint time)
    {
        if (_disposed || obj != Native.OBJID_WINDOW || child != 0 || h == IntPtr.Zero) return;
        if (type is Native.EVENT_SYSTEM_MOVESIZESTART or Native.EVENT_SYSTEM_MOVESIZEEND)
        {
            Cancel(h);
            if (LayoutWindow.Read(h) is { } w && _rules.Any(w.Matches)) _known.TryAdd(w.Exe, h);
            return;
        }
        if (type is Native.EVENT_OBJECT_HIDE or Native.EVENT_OBJECT_DESTROY)
        {
            if (!_known.ContainsValue(h) || type == Native.EVENT_OBJECT_HIDE && Native.IsIconic(h)) return;
            Cancel(h);
            var exe = _known.First(kv => kv.Value == h).Key;
            _known.Remove(exe);
            AutomaticResult?.Invoke(exe, LayoutResult.Waiting);
            Schedule();
        }
        else if (_known.Count < _rules.Count && Native.IsWindowVisible(h))
        {
            var cls = LayoutWindow.ClassKey(Native.GetClassName(h));
            if (_rules.Any(r => r.WindowClass == cls && !_known.ContainsKey(r.Exe))) Schedule();
        }
    }

    private void Schedule(int milliseconds = 200)
    {
        if (_disposed || _rules.Count == 0) return;
        if (_scan.IsEnabled && _scan.Interval.TotalMilliseconds <= milliseconds) return;
        _scan.Interval = TimeSpan.FromMilliseconds(milliseconds);
        _scan.Start();
    }

    private void Scan()
    {
        _scan.Stop();
        var missing = _rules.Where(r => !_known.ContainsKey(r.Exe) && r.Find(Monitors) != null).ToList();
        if (missing.Count == 0) return;
        var windows = LayoutWindow.OpenWindows(missing);
        foreach (var rule in missing)
        {
            if (windows.FirstOrDefault(w => w.Matches(rule)) is not { } window) continue;
            _known[rule.Exe] = window.Handle;
            _ = RestoreAsync(window.Handle, rule, automatic: true);
        }
        // При запуске окно может быть скрыто системой дольше, чем длится его создание.
        if (_known.Count < _rules.Count) Schedule(10000);
    }

    public LayoutWindow? Choose(SavedWindow rule, List<LayoutWindow> windows)
    {
        if (_known.TryGetValue(rule.Exe, out var h) && Native.IsWindow(h))
            return windows.FirstOrDefault(w => w.Handle == h && w.Matches(rule));
        return windows.FirstOrDefault(w => w.Matches(rule));
    }

    public async Task<int> RestoreNowAsync(IReadOnlyList<SavedWindow> rules)
    {
        RefreshMonitors();
        var windows = LayoutWindow.OpenWindows(rules);
        var tasks = new List<Task<bool>>();
        foreach (var rule in rules.Where(r => r.Enabled))
        {
            if (Choose(rule, windows) is not { } window || rule.Find(Monitors) == null) continue;
            if (_rules.Contains(rule)) _known[rule.Exe] = window.Handle;
            tasks.Add(RestoreAsync(window.Handle, rule, automatic: false));
        }
        return (await Task.WhenAll(tasks)).Count(ok => ok);
    }

    private async Task<bool> RestoreAsync(IntPtr h, SavedWindow rule, bool automatic)
    {
        Cancel(h);
        using var source = new CancellationTokenSource();
        _pending[h] = source;
        var result = LayoutResult.Failed;
        try
        {
            // Discord и другие приложения сначала восстанавливают свои размеры сами.
            if (automatic)
            {
                AutomaticResult?.Invoke(rule.Exe, LayoutResult.Pending);
                await Task.Delay(1300, source.Token);
            }
            var monitor = rule.Find(Monitors);
            if (monitor == null) return false;
            for (int attempt = 0; attempt <= 6; attempt++)
            {
                if (source.IsCancellationRequested || LayoutWindow.Read(h) is not { } window || !window.Matches(rule)
                    || rule.Find(Monitors) != monitor) return false;
                if (window.IsPlaced(rule, monitor))
                {
                    result = attempt == 0 ? LayoutResult.AlreadyPlaced : LayoutResult.Moved;
                    return true;
                }
                if (attempt == 6) break;
                if (automatic && Native.IsKeyDown(1) && Native.GetForegroundWindow() == h)
                {
                    result = LayoutResult.Skipped;
                    break;
                }
                window.Place(rule, monitor);
                // Как только окно встало точно, дальнейшие перемещения принадлежат пользователю.
                for (int poll = 0; poll < 6; poll++)
                {
                    await Task.Delay(30, source.Token);
                    if (LayoutWindow.Read(h) is not { } current || !current.Matches(rule)) return false;
                    if (current.IsPlaced(rule, monitor))
                    {
                        result = LayoutResult.Moved;
                        return true;
                    }
                    if (automatic && !rule.Maximized && !window.Maximized && current.Frame != window.Frame)
                    {
                        // Небольшая поправка нужна для рамок при смене DPI. Дальнее перемещение оставляем в силе.
                        var target = rule.Target(monitor);
                        if (Math.Abs(current.Frame.Left - target.Left) > 24 || Math.Abs(current.Frame.Top - target.Top) > 24)
                            return false;
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ErrorLog.Write(ex); }
        finally
        {
            if (_pending.GetValueOrDefault(h) == source)
            {
                _pending.Remove(h);
                if (automatic) AutomaticResult?.Invoke(rule.Exe, result);
            }
        }
        return false;
    }

    public void Cancel(IntPtr h)
    {
        if (!_pending.Remove(h, out var source)) return;
        source.Cancel();
        if (_known.FirstOrDefault(kv => kv.Value == h).Key is { } exe)
            AutomaticResult?.Invoke(exe, LayoutResult.Skipped);
    }

    private void CancelAll()
    {
        foreach (var h in _pending.Keys.ToArray()) Cancel(h);
    }

    public void Dispose()
    {
        _disposed = true;
        SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        SystemEvents.UserPreferenceChanged -= OnPreferencesChanged;
        _display.Stop();
        _scan.Stop();
        Unhook();
        CancelAll();
    }
}

using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Threading;
using WinCenter.Core;

namespace WinCenter.ViewModels;

public enum UpdateState { Unknown, Checking, UpToDate, Available, Failed }

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private const string ProjectPage = "https://github.com/Frezesov/WinCenter";
    private const string OriginalPage = "https://kamilszymborski.github.io/";

    private readonly AppSettings _settings;
    private readonly SettingsStore _store;
    private readonly HotkeyService _hotkeys;
    private readonly ForegroundWatcher _watcher;
    private readonly AutoCenterService _auto;
    private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(20);

    private readonly DispatcherTimer _saveTimer;
    private readonly DispatcherTimer _updateTimer;
    private bool _autostart;
    private UpdateState _updateState;
    private ReleaseInfo? _latest;

    public event Action? OpenSettingsRequested;
    public event Action? HideRequested;
    public event Action? ExitRequested;

    internal MainViewModel(AppSettings settings, SettingsStore store)
    {
        _settings = settings;
        _store = store;
        settings.WidthPercent = Math.Clamp(settings.WidthPercent, 10, 100);
        settings.HeightPercent = Math.Clamp(settings.HeightPercent, 10, 100);
        _autostart = AutostartService.IsEnabled;

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            _store.Save(_settings);
        };

        _hotkeys = new HotkeyService();
        _hotkeys.Pressed += () => CenterAsync(Native.GetForegroundWindow());
        _hotkeys.RestorePressed += RestoreLayoutNow;

        _auto = new AutoCenterService(() => CurrentOptions)
        {
            OnlyNewWindows = settings.OnlyNewWindows,
            SmartFilter = settings.SmartFilter,
            FastReaction = settings.FastReaction,
        };

        settings.ExcludedApps.RemoveAll(a => string.IsNullOrWhiteSpace(a.Exe));
        ExcludedApps = new ObservableCollection<ExcludedAppViewModel>(
            settings.ExcludedApps.Select(a => new ExcludedAppViewModel(a, RemoveExclusion)));
        InitializeLayout();

        _watcher = new ForegroundWatcher();
        _watcher.ForegroundChanged += _auto.OnForegroundChanged;
        _watcher.Start();

        OpenSettingsCommand = new RelayCommand(() => OpenSettingsRequested?.Invoke());
        OpenProjectPageCommand = new RelayCommand(() => OpenLink(ProjectPage));
        OpenOriginalCommand = new RelayCommand(() => OpenLink(OriginalPage));
        HideToTrayCommand = new RelayCommand(() => HideRequested?.Invoke());
        ExitCommand = new RelayCommand(() => ExitRequested?.Invoke());
        CheckUpdatesCommand = new RelayCommand(() => _ = CheckUpdatesAsync(automatic: false));
        DownloadUpdateCommand = new RelayCommand(() => OpenLink(_latest?.Url ?? UpdateChecker.ReleasesPage));

        // The first automatic check waits until startup is over, later ones look once an hour whether one is due.
        _updateTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(15) };
        _updateTimer.Tick += (_, _) =>
        {
            _updateTimer.Interval = TimeSpan.FromHours(1);
            if (_settings.CheckForUpdates && IsUpdateCheckDue)
                _ = CheckUpdatesAsync(automatic: true);
        };
        _updateTimer.Start();
        RestoreUpdateState();

        ApplyHotkey();
        _auto.SetActive(Enabled && AutoEnabled);
    }

    public RelayCommand OpenSettingsCommand { get; }
    public RelayCommand OpenProjectPageCommand { get; }
    public RelayCommand OpenOriginalCommand { get; }
    public RelayCommand HideToTrayCommand { get; }
    public RelayCommand ExitCommand { get; }
    public RelayCommand CheckUpdatesCommand { get; }
    public RelayCommand DownloadUpdateCommand { get; }

    public bool Enabled
    {
        get => _settings.Enabled;
        set
        {
            if (!Update(_settings.Enabled, value, v => _settings.Enabled = v))
                return;
            ApplyHotkey();
            _auto.SetActive(value && AutoEnabled);
            ConfigureLayout();
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(StatusTitle));
            OnPropertyChanged(nameof(StatusGlyph));
            OnPropertyChanged(nameof(StatusDetails));
        }
    }

    public bool HotkeyEnabled
    {
        get => _settings.HotkeyEnabled;
        set
        {
            if (!Update(_settings.HotkeyEnabled, value, v => _settings.HotkeyEnabled = v))
                return;
            ApplyHotkey();
            OnPropertyChanged(nameof(StatusDetails));
        }
    }

    public Hotkey Hotkey
    {
        get => new(_settings.HotkeyModifiers, _settings.HotkeyKey);
        set
        {
            if (Hotkey == value)
                return;
            _settings.HotkeyModifiers = value.Modifiers;
            _settings.HotkeyKey = value.Key;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HotkeyText));
            OnPropertyChanged(nameof(StatusDetails));
            ScheduleSave();
            ApplyHotkey();
        }
    }

    public bool IsCapturingHotkey
    {
        get;
        set
        {
            if (Set(ref field, value))
                ApplyHotkey();
        }
    }

    public string? HotkeyError
    {
        get;
        private set => Set(ref field, value);
    }

    public bool AutoEnabled
    {
        get => _settings.AutoEnabled;
        set
        {
            if (!Update(_settings.AutoEnabled, value, v => _settings.AutoEnabled = v))
                return;
            _auto.SetActive(Enabled && value);
            OnPropertyChanged(nameof(StatusDetails));
        }
    }

    public bool OnlyNewWindows
    {
        get => _settings.OnlyNewWindows;
        set
        {
            if (Update(_settings.OnlyNewWindows, value, v => _settings.OnlyNewWindows = v))
                _auto.OnlyNewWindows = value;
        }
    }

    public bool SmartFilter
    {
        get => _settings.SmartFilter;
        set
        {
            if (Update(_settings.SmartFilter, value, v => _settings.SmartFilter = v))
                _auto.SmartFilter = value;
        }
    }

    public bool FastReaction
    {
        get => _settings.FastReaction;
        set
        {
            if (Update(_settings.FastReaction, value, v => _settings.FastReaction = v))
                _auto.FastReaction = value;
        }
    }

    public ObservableCollection<ExcludedAppViewModel> ExcludedApps { get; }

    public bool HasExclusions => ExcludedApps.Count > 0;

    internal bool IsExcluded(string exe) =>
        ExcludedApps.Any(a => string.Equals(a.Exe, exe, StringComparison.OrdinalIgnoreCase));

    internal void AddExclusion(string path)
    {
        var exe = Path.GetFileName(path).ToLowerInvariant();
        if (exe.Length == 0 || IsExcluded(exe))
            return;
        var app = new ExcludedApp { Exe = exe, Path = path };
        _settings.ExcludedApps.Add(app);
        ExcludedApps.Add(new ExcludedAppViewModel(app, RemoveExclusion));
        ApplyExclusions();
        ScheduleSave();
    }

    private void RemoveExclusion(ExcludedAppViewModel item)
    {
        if (!ExcludedApps.Remove(item))
            return;
        _settings.ExcludedApps.Remove(item.App);
        ApplyExclusions();
        ScheduleSave();
    }

    private void ApplyExclusions()
    {
        var excluded = _settings.ExcludedApps.Select(a => a.Exe).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (RestoreLayout)
            excluded.UnionWith(_settings.Layout.Where(r => r.Enabled).Select(r => r.Exe));
        _auto.ExcludedExes = excluded;
        OnPropertyChanged(nameof(HasExclusions));
    }

    /// <summary>Programs with a window on screen right now that are not excluded yet, by name.</summary>
    internal IReadOnlyList<RunningProgram> GetRunningPrograms()
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Native.EnumWindows((hwnd, _) =>
        {
            if (WindowCenterer.IsCandidate(hwnd) && !WindowCenterer.IsToolWindow(hwnd) && !WindowCenterer.IsOwnWindow(hwnd)
                && WindowInfo.GetTitle(hwnd).Length > 0 && WindowInfo.GetProcessPath(hwnd) is { } path)
            {
                found.TryAdd(Path.GetFileName(path).ToLowerInvariant(), path);
            }
            return true;
        }, IntPtr.Zero);

        // Store apps all run in ApplicationFrameHost, so it cannot stand for one of them.
        return found
            .Where(p => p.Key != "applicationframehost.exe" && !IsExcluded(p.Key))
            .Select(p => new RunningProgram(p.Value, p.Key, WindowInfo.GetProgramName(p.Value)))
            .OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    public bool CustomWidth
    {
        get => _settings.CustomWidth;
        set
        {
            if (Update(_settings.CustomWidth, value, v => _settings.CustomWidth = v))
                OnPropertyChanged(nameof(SizeSummary));
        }
    }

    public int WidthPercent
    {
        get => _settings.WidthPercent;
        set
        {
            if (Update(_settings.WidthPercent, Math.Clamp(value, 10, 100), v => _settings.WidthPercent = v))
                OnPropertyChanged(nameof(SizeSummary));
        }
    }

    public bool CustomHeight
    {
        get => _settings.CustomHeight;
        set
        {
            if (Update(_settings.CustomHeight, value, v => _settings.CustomHeight = v))
                OnPropertyChanged(nameof(SizeSummary));
        }
    }

    public int HeightPercent
    {
        get => _settings.HeightPercent;
        set
        {
            if (Update(_settings.HeightPercent, Math.Clamp(value, 10, 100), v => _settings.HeightPercent = v))
                OnPropertyChanged(nameof(SizeSummary));
        }
    }

    public string SizeSummary => (CustomWidth, CustomHeight) switch
    {
        (true, true) => $"{WidthPercent} % × {HeightPercent} %",
        (true, false) => $"Ширина {WidthPercent} %",
        (false, true) => $"Высота {HeightPercent} %",
        _ => "Как есть",
    };

    public bool ForceResize
    {
        get => _settings.ForceResize;
        set => Update(_settings.ForceResize, value, v => _settings.ForceResize = v);
    }

    public bool SmoothMove
    {
        get => _settings.SmoothMove;
        set => Update(_settings.SmoothMove, value, v => _settings.SmoothMove = v);
    }

    public bool Autostart
    {
        get => _autostart;
        set
        {
            if (_autostart == value)
                return;
            try
            {
                AutostartService.Set(value);
                _autostart = value;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
            {
                ErrorLog.Write(ex);
                _autostart = AutostartService.IsEnabled;
            }
            OnPropertyChanged();
        }
    }

    public string StatusText => Enabled ? "Работает" : "Приостановлено";

    public string StatusTitle => Enabled ? "WinCenter работает" : "WinCenter на паузе";

    // Segoe Fluent Icons: Completed when running, Pause when paused.
    public string StatusGlyph => Enabled ? "\uE930" : "\uE769";

    public string VersionText { get; } = $"Версия {UpdateChecker.Current.ToString(3)}";

    public bool CheckForUpdates
    {
        get => _settings.CheckForUpdates;
        set
        {
            if (Update(_settings.CheckForUpdates, value, v => _settings.CheckForUpdates = v) && value && IsUpdateCheckDue)
                _ = CheckUpdatesAsync(automatic: true);
        }
    }

    public bool UpdateAvailable => _updateState == UpdateState.Available && _latest is not null;

    public bool CanCheckUpdates => _updateState != UpdateState.Checking;

    public string UpdateTitle => _updateState switch
    {
        UpdateState.Checking => "Проверяю обновления…",
        UpdateState.Available when _latest is not null => $"Доступна версия {_latest.Version.ToString(3)}",
        UpdateState.UpToDate => "Установлена последняя версия",
        UpdateState.Failed => "Не удалось проверить обновления",
        _ => "Обновления",
    };

    public string UpdateDetail => _updateState switch
    {
        UpdateState.Available => "Откроется страница выпуска на GitHub: скачайте новый exe и замените им старый",
        UpdateState.Failed => "Нет связи с GitHub. Проверьте подключение к интернету и попробуйте ещё раз",
        _ => _settings.LastUpdateCheck is { } last ? $"Последняя проверка: {FormatWhen(last)}" : "Ещё не проверялось",
    };

    public string DownloadUpdateText => _latest is null ? "Скачать" : $"Скачать {_latest.Version.ToString(3)}";

    public string UpdateMenuText => _latest is null ? "Доступно обновление…" : $"Доступно обновление {_latest.Version.ToString(3)}…";

    private bool IsUpdateCheckDue =>
        _settings.LastUpdateCheck is not { } last || DateTimeOffset.Now - last > UpdateCheckInterval;

    // What the last check found survives restarts, so a found update is shown right away.
    private void RestoreUpdateState()
    {
        if (!UpdateChecker.TryParseVersion(_settings.LatestVersion, out var known) || _settings.LastUpdateCheck is null)
            return;
        if (known > UpdateChecker.Current)
        {
            _latest = new ReleaseInfo(known, UpdateChecker.ReleasePage(known));
            _updateState = UpdateState.Available;
        }
        else
        {
            _updateState = UpdateState.UpToDate;
        }
    }

    private async Task CheckUpdatesAsync(bool automatic)
    {
        if (_updateState == UpdateState.Checking)
            return;
        var previous = _updateState;
        SetUpdateState(UpdateState.Checking);
        try
        {
            var latest = await UpdateChecker.GetLatestAsync(CancellationToken.None);
            _latest = latest;
            _settings.LastUpdateCheck = DateTimeOffset.Now;
            _settings.LatestVersion = latest.Version.ToString(3);
            ScheduleSave();
            SetUpdateState(latest.Version > UpdateChecker.Current ? UpdateState.Available : UpdateState.UpToDate);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Being offline is normal for a background check: keep what is known and try again later.
            SetUpdateState(automatic && previous != UpdateState.Unknown ? previous : UpdateState.Failed);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException)
        {
            ErrorLog.Write(ex);
            SetUpdateState(automatic && previous != UpdateState.Unknown ? previous : UpdateState.Failed);
        }
    }

    private void SetUpdateState(UpdateState state)
    {
        _updateState = state;
        OnPropertyChanged(nameof(UpdateAvailable));
        OnPropertyChanged(nameof(CanCheckUpdates));
        OnPropertyChanged(nameof(UpdateTitle));
        OnPropertyChanged(nameof(UpdateDetail));
        OnPropertyChanged(nameof(DownloadUpdateText));
        OnPropertyChanged(nameof(UpdateMenuText));
    }

    private static string FormatWhen(DateTimeOffset when)
    {
        var local = when.ToLocalTime();
        var today = DateTime.Today;
        if (local.Date == today)
            return $"сегодня в {local:HH:mm}";
        if (local.Date == today.AddDays(-1))
            return $"вчера в {local:HH:mm}";
        return local.ToString("d MMMM yyyy", new System.Globalization.CultureInfo("ru-RU"));
    }

    public string HotkeyText => Hotkey.ToString();

    public string StatusDetails
    {
        get
        {
            if (!Enabled)
                return "Автоматические действия и сочетания клавиш отключены";
            var parts = new List<string>(2);
            if (HotkeyEnabled && Hotkey.IsValid)
                parts.Add($"{Hotkey} — центрировать активное окно");
            if (AutoEnabled)
                parts.Add("автоцентрирование включено");
            if (RestoreLayout && HasActiveWindows)
                parts.Add("авторасстановка включена");
            return parts.Count == 0 ? "Автоматические действия выключены" : string.Join(" · ", parts);
        }
    }

    // Read on the UI thread: SystemParameters is not meant for the thread pool the centering runs on.
    internal CenterOptions CurrentOptions => new(CustomWidth, WidthPercent, CustomHeight, HeightPercent, ForceResize,
        Animate: SmoothMove && System.Windows.SystemParameters.ClientAreaAnimation);

    /// <summary>The window of another app the user was last in, or zero if it is gone.</summary>
    internal IntPtr LastWindow => WindowCenterer.IsCandidate(_watcher.LastWindow) ? _watcher.LastWindow : IntPtr.Zero;

    internal void CenterWindow(IntPtr hwnd) => CenterAsync(hwnd);

    internal bool WelcomeShown => _settings.WelcomeShown;

    internal void MarkWelcomeShown()
    {
        _settings.WelcomeShown = true;
        _store.Save(_settings);
    }

    private bool Update<T>(T current, T value, Action<T> assign, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(current, value))
            return false;
        assign(value);
        OnPropertyChanged(name);
        ScheduleSave();
        return true;
    }

    private void ApplyHotkey()
    {
        OnPropertyChanged(nameof(LayoutHotkeyError));
        OnPropertyChanged(nameof(LayoutHotkeyText));
        if (!Enabled || IsCapturingHotkey || IsCapturingLayout)
        {
            _hotkeys.Unregister();
            HotkeyError = HotkeyEnabled && !Hotkey.IsValid && !IsCapturingHotkey
                ? "Сочетание не задано — нажмите на поле и введите новое"
                : null;
            return;
        }
        _hotkeys.Register(HotkeyEnabled ? Hotkey : default, HasActiveWindows && LayoutHotkeyError == null ? LayoutHotkey : default);
        HotkeyError = HotkeyEnabled && !Hotkey.IsValid ? "Сочетание не задано — нажмите на поле и введите новое" : null;
    }

    private static void OpenLink(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ErrorLog.Write(ex);
        }
    }

    private void ScheduleSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private async void CenterAsync(IntPtr hwnd)
    {
        _layout.Cancel(hwnd);
        try
        {
            var options = CurrentOptions;
            await Task.Run(() => WindowCenterer.Center(hwnd, options));
        }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
        }
    }

    public void Dispose()
    {
        _layout.Dispose();
        _updateTimer.Stop();
        if (_saveTimer.IsEnabled)
        {
            _saveTimer.Stop();
            _store.Save(_settings);
        }
        _watcher.Dispose();
        _hotkeys.Dispose();
    }
}

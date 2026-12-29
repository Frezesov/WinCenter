using System.IO;
using System.Windows.Media;
using WinCenter.Core;

namespace WinCenter.ViewModels;

public sealed class LayoutItem : ObservableObject
{
    internal SavedWindow Rule { get; }
    internal LayoutMonitor? Monitor { get; }
    private readonly Action<bool> _toggle;
    public string Name { get; }
    public string Description { get; }
    public string Activity { get; internal set => Set(ref field, value); } = "";
    public ImageSource? Icon { get; }
    public RelayCommand RemoveCommand { get; }
    public bool Included
    {
        get => Rule.Enabled;
        set
        {
            if (value == Rule.Enabled) return;
            _toggle(value);
            OnPropertyChanged();
        }
    }

    internal LayoutItem(SavedWindow rule, LayoutMonitor? monitor, Action<bool> toggle, Action remove)
    {
        Rule = rule;
        Monitor = monitor;
        _toggle = toggle;
        Name = Path.GetFileNameWithoutExtension(rule.Exe);
        Icon = ProgramIcon.Load(rule.Path);
        RemoveCommand = new RelayCommand(remove);
        if (monitor == null)
            Description = $"Монитор отключён · {rule.Width} × {rule.Height}";
        else
        {
            var t = rule.Target(monitor);
            Description = $"Монитор {monitor.Number} · {t.Width} × {t.Height}" + (rule.Maximized ? " · Развёрнуто" : "");
        }
    }
}

public sealed partial class MainViewModel
{
    private readonly LayoutService _layout = new();
    private int _revision;

    public IReadOnlyList<LayoutItem> LayoutItems { get; private set; } = [];
    internal IReadOnlyList<LayoutMonitor> Monitors => _layout.Monitors;
    public bool HasLayout => _settings.Layout.Count > 0;
    public bool HasActiveWindows => _settings.Layout.Any(r => r.Enabled);
    public RelayCommand RestoreLayoutCommand { get; private set; } = null!;
    public RelayCommand SaveLayoutCommand { get; private set; } = null!;
    public string LayoutMessage { get; private set => Set(ref field, value); } = "";

    public bool RestoreLayout
    {
        get => _settings.RestoreLayout;
        set
        {
            if (!Update(_settings.RestoreLayout, value, v => _settings.RestoreLayout = v)) return;
            ConfigureLayout();
        }
    }

    public Hotkey LayoutHotkey
    {
        get => new(_settings.LayoutModifiers, _settings.LayoutKey);
        set
        {
            if (LayoutHotkey == value) return;
            _settings.LayoutModifiers = value.Modifiers;
            _settings.LayoutKey = value.Key;
            OnPropertyChanged();
            ScheduleSave();
            ApplyHotkey();
        }
    }

    public string LayoutHotkeyText => Enabled && LayoutHotkey.IsValid && LayoutHotkeyError == null ? LayoutHotkey.ToString() : "";
    public string? LayoutHotkeyError => HotkeyEnabled && Hotkey.IsValid && Hotkey == LayoutHotkey
        ? "Это сочетание уже центрирует окно. Выберите другое." : null;

    public bool IsCapturingLayout
    {
        get;
        set
        {
            if (Set(ref field, value)) ApplyHotkey();
        }
    }

    private void InitializeLayout()
    {
        _settings.Layout = (_settings.Layout ?? []).Where(r => r is { Valid: true })
            .DistinctBy(r => r.Exe, StringComparer.OrdinalIgnoreCase).ToList();
        RestoreLayoutCommand = new RelayCommand(RestoreLayoutNow);
        SaveLayoutCommand = new RelayCommand(SavePositions);
        _layout.MonitorsChanged += RefreshLayout;
        _layout.AutomaticResult += OnAutomaticResult;
        RefreshLayout();
        ConfigureLayout();
    }

    private void ConfigureLayout(bool rememberCurrent = false)
    {
        _revision++;
        LayoutMessage = "";
        _layout.Configure(_settings.Layout, Enabled && RestoreLayout, rememberCurrent);
        if (!rememberCurrent)
            foreach (var item in LayoutItems)
                OnAutomaticResult(item.Rule.Exe, LayoutResult.Waiting);
        ApplyExclusions();
        OnPropertyChanged(nameof(StatusDetails));
    }

    private void OnAutomaticResult(string exe, LayoutResult result)
    {
        var item = LayoutItems.FirstOrDefault(i => i.Rule.Exe == exe);
        if (item == null) return;
        item.Activity = !Enabled || !RestoreLayout || !item.Included || item.Monitor == null ? "" : result switch
        {
            LayoutResult.Waiting => "Жду открытия окна",
            LayoutResult.Pending => "Проверяю…",
            LayoutResult.AlreadyPlaced => $"Уже на месте в {DateTime.Now:HH:mm}",
            LayoutResult.Moved => $"Восстановлено в {DateTime.Now:HH:mm}",
            LayoutResult.Failed => $"Позиция не совпала в {DateTime.Now:HH:mm}",
            _ => ""
        };
    }

    private void RefreshLayout()
    {
        var old = LayoutItems;
        LayoutItems = _settings.Layout.Select(rule => new LayoutItem(rule, rule.Find(Monitors),
            toggle: value => StoreLayout(_settings.Layout.Select(r => r == rule ? r with { Enabled = value } : r).ToList(), ""),
            remove: () => StoreLayout(_settings.Layout.Where(r => r != rule).ToList(), "Окно убрано из раскладки."))).ToList();
        foreach (var item in LayoutItems)
            if (item.Monitor != null)
                item.Activity = old.FirstOrDefault(i => i.Rule == item.Rule && i.Monitor != null)?.Activity ?? "";
        OnPropertyChanged(nameof(LayoutItems));
        OnPropertyChanged(nameof(HasLayout));
        OnPropertyChanged(nameof(HasActiveWindows));
    }

    internal List<LayoutWindow> AvailableWindows()
    {
        _layout.RefreshMonitors();
        return LayoutWindow.OpenWindows()
            .Where(w => !_settings.Layout.Any(r => r.Exe.Equals(w.Exe, StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(w => w.Exe, StringComparer.OrdinalIgnoreCase)
            .OrderBy(w => w.Exe, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    internal void AddLayoutWindow(LayoutWindow selected)
    {
        if (LayoutWindow.Read(selected.Handle) is not { } window || window.Path != selected.Path
            || window.Capture(Monitors) is not { } rule)
        {
            LayoutMessage = "Окно недоступно. Откройте его и выберите снова.";
            return;
        }
        if (_settings.Layout.Any(r => r.Exe.Equals(rule.Exe, StringComparison.OrdinalIgnoreCase))) return;
        StoreLayout([.. _settings.Layout, rule], "Положение окна сохранено.");
    }

    private void SavePositions()
    {
        _layout.RefreshMonitors();
        var windows = LayoutWindow.OpenWindows(_settings.Layout);
        int updated = 0;
        var next = new List<SavedWindow>();
        foreach (var rule in _settings.Layout)
        {
            if (rule.Enabled && _layout.Choose(rule, windows)?.Capture(Monitors) is { } current)
            {
                next.Add(current);
                updated++;
            }
            else next.Add(rule);
        }
        int total = _settings.Layout.Count(r => r.Enabled);
        if (updated == 0)
        {
            LayoutMessage = "Откройте нужные окна. Прежняя раскладка сохранена.";
            return;
        }
        StoreLayout(next, updated == total ? "Расположение сохранено." :
            $"Сохранено {updated} из {total}. Для остальных окон остались прежние позиции.");
    }

    private void StoreLayout(List<SavedWindow> next, string message)
    {
        var previous = _settings.Layout;
        _settings.Layout = next;
        if (!_store.Save(_settings))
        {
            _settings.Layout = previous;
            LayoutMessage = "Не удалось записать settings.json. Проверьте права на папку.";
            return;
        }
        ConfigureLayout(rememberCurrent: true);
        RefreshLayout();
        ApplyHotkey();
        LayoutMessage = message;
    }

    private async void RestoreLayoutNow()
    {
        if (!HasActiveWindows) return;
        int revision = ++_revision;
        int total = _settings.Layout.Count(r => r.Enabled);
        LayoutMessage = "Восстанавливаю расположение…";
        int placed;
        try { placed = await _layout.RestoreNowAsync(_settings.Layout); }
        catch (Exception ex)
        {
            ErrorLog.Write(ex);
            LayoutMessage = "Не удалось восстановить окна. Повторите попытку.";
            return;
        }
        if (revision == _revision)
            LayoutMessage = placed == total ? "Окна на своих местах." :
                $"На месте {placed} из {total}. Проверьте, открыты ли окна и подключены ли мониторы.";
    }
}

using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using WinCenter.Core;
using WinCenter.ViewModels;
using Rectangle = System.Drawing.Rectangle;

internal static class Program
{
    private static void Check(bool ok, string step)
    {
        if (!ok) throw new InvalidOperationException(step);
        Console.WriteLine("OK  " + step);
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--fixture")) return Fixture();
        Geometry();
        if (!args.Contains("--desktop")) return 0;
        var dispatcher = Dispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
        var task = Desktop();
        task.GetAwaiter().OnCompleted(dispatcher.InvokeShutdown);
        Dispatcher.Run();
        task.GetAwaiter().GetResult();
        return 0;
    }

    private static void Geometry()
    {
        var top = new LayoutMonitor("top", @"\\.\DISPLAY1", new(320, -1080, 1920, 1080), new(320, -1080, 1920, 1080), false);
        var bottom = new LayoutMonitor("base", @"\\.\DISPLAY2", new(0, 0, 2560, 1440), new(0, 0, 2560, 1400), true);
        var a = new LayoutWindow(1, @"C:\A\A.exe", "ClassA", new(320, -1080, 641, 1080), false);
        var b = new LayoutWindow(2, @"C:\B\B.exe", "ClassB", new(961, -1080, 1279, 1080), false);
        var left = a.Capture([top, bottom])!;
        var right = b.Capture([top, bottom])!;
        Check(left.Target(top) == a.Frame && right.Target(top) == b.Frame, "Точные видимые границы");
        Check(left.Left == 0 && right.Left == 641 && right.Top == 0, "Координаты относительно монитора");
        Check(left.Find([bottom]) == null, "Отключённый экран не подменяется основным");
        var moved = top with { Device = bottom.Device, Work = new(-2560, 40, 2560, 1400) };
        Check(left.Find([bottom, moved]) == moved, "Смена номера монитора");
        Check(left.Target(moved).Right == right.Target(moved).Left && right.Target(moved).Right == 0
            && left.Target(moved).Bottom == 1440, "Смена разрешения без зазора");
        Check((left with { Maximized = true }).Target(bottom) == bottom.Work, "Учитывается панель задач");
        Check((left with { Left = -100, Top = 30, Height = 3000 }).Target(top) == a.Frame, "Защита от выхода за экран");
        Check((a with { Path = @"C:\A\app-2\A.exe" }).Matches(left) && !(b with { Path = a.Path }).Matches(left),
            "Обновление приложения и фильтр класса");
        Check(LayoutWindow.ClassKey("Qt515QWindowIcon") == LayoutWindow.ClassKey("Qt610QWindowIcon"), "Обновление Qt");
        Check(JsonSerializer.Deserialize<SavedWindow>(JsonSerializer.Serialize(left)) == left, "Запись и чтение JSON");
        Check(JsonSerializer.Deserialize<AppSettings>("{\"AutoEnabled\":true}") is { AutoEnabled: true, Layout.Count: 0 },
            "Совместимость со старыми настройками");
    }

    private static int Fixture()
    {
        var app = new Application();
        var w = new Window
        {
            Title = "WinCenter • Проверка расположения", Width = 480, Height = 360,
            Left = 80, Top = 120, ShowActivated = false, Opacity = 0.02
        };
        w.Loaded += (_, _) => Console.WriteLine(new System.Windows.Interop.WindowInteropHelper(w).Handle);
        var timeout = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        timeout.Tick += (_, _) => w.Close();
        timeout.Start();
        return app.Run(w);
    }

    private static async Task<(Process, IntPtr)> Launch()
    {
        var process = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--fixture")
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true
        })!;
        string? value = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8));
        var h = (IntPtr)long.Parse(value!);
        await Task.Delay(350);
        Native.GetWindowThreadProcessId(h, out uint pid);
        Check(pid == process.Id && LayoutWindow.Read(h) != null, "Запущено отдельное тестовое окно");
        return (process, h);
    }

    private static async Task WaitFor(Func<bool> test, string label, int ms = 5000)
    {
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < ms && !test()) await Task.Delay(100);
        Check(test(), label);
    }

    private static void Move(IntPtr h, Rectangle work)
    {
        Native.SetWindowPos(h, IntPtr.Zero, work.X + 100, work.Y + 90, 560, 400,
            Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_ASYNCWINDOWPOS);
    }

    private static async Task Desktop()
    {
        using var service = new LayoutService();
        var main = service.Monitors.First(m => m.Primary);
        var monitor = service.Monitors.FirstOrDefault(m => !m.Primary) ?? main;
        var (process, h) = await Launch();
        try
        {
            var initial = LayoutWindow.Read(h)!;
            var saved = initial.Capture(service.Monitors)!;
            var rule = saved with { MonitorId = monitor.Id, AreaWidth = monitor.Work.Width, AreaHeight = monitor.Work.Height,
                Top = 0, Left = 0, Width = 640, Height = monitor.Work.Height };
            bool AtTarget() => LayoutWindow.Read(h)?.IsPlaced(rule, monitor) == true;
            var status = LayoutResult.Waiting;
            service.AutomaticResult += (_, result) => status = result;
            service.Configure([rule], true);
            await WaitFor(() => AtTarget() && status == LayoutResult.Moved, "Авторасстановка после запуска на целевом экране");
            Move(h, main.Work);
            await Task.Delay(2100);
            Check(!AtTarget(), "Ручное перемещение не отменено");
            Check(await service.RestoreNowAsync([rule]) == 1 && AtTarget(), "Восстановление по кнопке");
            Check(await service.RestoreNowAsync([saved]) == 1 && LayoutWindow.Read(h)!.Frame == initial.Frame, "Возврат с другого DPI");
            Native.ShowWindowAsync(h, 0);
            await Task.Delay(400);
            Check(await service.RestoreNowAsync([rule]) == 0, "Скрытое окно остаётся скрытым");
            Native.ShowWindowAsync(h, Native.SW_SHOWNOACTIVATE);
            await WaitFor(AtTarget, "Повторное открытие из трея");
            Native.ShowWindowAsync(h, 7);
            await Task.Delay(500);
            Check(Native.IsIconic(h) && await service.RestoreNowAsync([rule]) == 0, "Свёрнутое окно остаётся свёрнутым");
            Native.ShowWindowAsync(h, Native.SW_SHOWNOACTIVATE);
            await Task.Delay(400);
            process.CloseMainWindow();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4));
            process.Dispose();
            (process, h) = await Launch();
            await WaitFor(AtTarget, "Повторный запуск приложения");
            service.Configure([rule], true);
            await WaitFor(() => status == LayoutResult.AlreadyPlaced, "Проверка уже расставленного окна");
            service.Configure([rule], false);
            Move(h, main.Work);
            await Task.Delay(2000);
            Check(!AtTarget(), "Пауза");
            Check(await service.RestoreNowAsync([rule with { MonitorId = "missing" }]) == 0 && !AtTarget(),
                "Ожидание отсутствующего монитора");
            Check(await service.RestoreNowAsync([rule with { Enabled = false }]) == 0 && !AtTarget(), "Снятая отметка");
            service.Configure([rule], true);
            await Task.Delay(500);
            service.Cancel(h);
            await Task.Delay(1800);
            Check(!AtTarget(), "Остановка отложенной расстановки при ручном действии");
            service.Configure([], false);
            Check(await service.RestoreNowAsync([rule with { Maximized = true }]) == 1, "Развёрнутое окно на выбранном экране");
            Check(await service.RestoreNowAsync([saved]) == 1, "Возврат из развёрнутого состояния");
            await CheckSettings(h, monitor, rule);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.CloseMainWindow();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4));
            }
            process.Dispose();
        }
    }

    private static async Task CheckSettings(IntPtr h, LayoutMonitor monitor, SavedWindow rule)
    {
        var path = Path.Combine(Path.GetTempPath(), $"WinCenter-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SettingsStore(path);
            var settings = new AppSettings { HotkeyEnabled = false, RestoreLayout = false, CheckForUpdates = false };
            using var vm = new MainViewModel(settings, store);
            var window = vm.AvailableWindows().Single(w => w.Handle == h);
            vm.AddLayoutWindow(window);
            Check(vm.HasLayout && store.Load().Layout.Single().Exe == rule.Exe, "Запись добавленного окна на диск");
            vm.AddLayoutWindow(window);
            Check(vm.LayoutItems.Count == 1, "Защита от дубликатов");
            vm.LayoutItems.Single().Included = false;
            Check(!vm.HasActiveWindows && !store.Load().Layout[0].Enabled, "Исключение из раскладки");
            vm.LayoutItems.Single().Included = true;
            using var placement = new LayoutService();
            Check(await placement.RestoreNowAsync([rule]) == 1, "Установка контрольной позиции");
            vm.SaveLayoutCommand.Execute(null);
            Check(store.Load().Layout[0].Target(monitor) == rule.Target(monitor), "Кнопка запоминания");
            Move(h, monitor.Work);
            await Task.Delay(350);
            vm.RestoreLayoutCommand.Execute(null);
            await WaitFor(() => LayoutWindow.Read(h)?.IsPlaced(rule, monitor) == true, "Кнопка восстановления");
            Native.ShowWindowAsync(h, 0);
            await Task.Delay(300);
            vm.SaveLayoutCommand.Execute(null);
            Check(store.Load().Layout[0].Target(monitor) == rule.Target(monitor), "Скрытые окна сохраняют прежнюю позицию");
            Native.ShowWindowAsync(h, Native.SW_SHOWNOACTIVATE);
            await Task.Delay(300);
            vm.LayoutItems.Single().RemoveCommand.Execute(null);
            Check(!vm.HasLayout && store.Load().Layout.Count == 0, "Удаление положения");
        }
        finally { File.Delete(path); }
    }
}

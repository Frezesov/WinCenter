using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using WinCenter.Core;
using WinCenter.ViewModels;

namespace WinCenter.Controls;

public sealed class MonitorPreview : Canvas
{
    public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(
        nameof(Items), typeof(IReadOnlyList<LayoutItem>), typeof(MonitorPreview),
        new PropertyMetadata(null, (obj, _) => ((MonitorPreview)obj).Draw()));

    public IReadOnlyList<LayoutItem>? Items
    {
        get => (IReadOnlyList<LayoutItem>?)GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    private string? _zoom;
    public static readonly DependencyProperty HintProperty = DependencyProperty.Register(
        nameof(Hint), typeof(string), typeof(MonitorPreview), new PropertyMetadata(""));

    public string Hint
    {
        get => (string)GetValue(HintProperty);
        private set => SetValue(HintProperty, value);
    }

    public MonitorPreview()
    {
        SizeChanged += (_, _) => Draw();
        Loaded += (_, _) => Draw();
        ClipToBounds = true;
    }

    private void Draw()
    {
        Children.Clear();
        if (DataContext is not MainViewModel vm || Items == null || vm.Monitors.Count == 0 ||
            ActualWidth <= 0 || ActualHeight <= 0) return;
        var monitors = vm.Monitors;
        if (monitors.Count < 2 || !monitors.Any(m => m.Id == _zoom)) _zoom = null;
        var shown = monitors.Where(m => _zoom == null || m.Id == _zoom).ToList();
        Hint = monitors.Count < 2 ? shown[0].Caption : _zoom == null
            ? "Нажмите на монитор, чтобы увеличить"
            : $"{shown[0].Caption}  ·  Нажмите ещё раз для возврата";
        var desktop = shown.Select(m => m.Bounds).Aggregate(System.Drawing.Rectangle.Union);
        double scale = Math.Min(ActualWidth / desktop.Width, ActualHeight / desktop.Height);
        double x = (ActualWidth - desktop.Width * scale) / 2;
        double y = (ActualHeight - desktop.Height * scale) / 2;
        foreach (var m in shown)
        {
            var b = m.Bounds;
            double width = Math.Max(1, b.Width * scale - 5);
            double height = Math.Max(1, b.Height * scale - 5);
            var contents = new Canvas { Width = width, Height = height, ClipToBounds = true };
            var display = new Border
            {
                Width = width, Height = height, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(1)
            };
            display.SetResourceReference(Border.BackgroundProperty, "ControlSolidFillColorDefaultBrush");
            display.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeColorSecondaryBrush");
            contents.Children.Add(display);

            var apps = Items.Where(i => i.Monitor == m && i.Included).ToList();
            var center = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            center.Children.Add(Label(m.Primary ? $"{m.Number}  ·  Основной" : m.Number, 16, true));
            if (width > 115 && height > 60) center.Children.Add(Label($"{b.Width} × {b.Height}", 12, false));
            if (apps.Count == 0) display.Child = center;

            int index = 0;
            foreach (var item in apps)
            {
                var t = item.Rule.Target(m);
                double sx = Math.Max(0, width - 6) / b.Width, sy = Math.Max(0, height - 6) / b.Height;
                double w = t.Width * sx - 2, h = t.Height * sy - 2;
                if (w <= 0 || h <= 0) continue;
                var pane = Pane(item, w, h, index++);
                SetLeft(pane, 4 + (t.Left - b.Left) * sx);
                SetTop(pane, 4 + (t.Top - b.Top) * sy);
                contents.Children.Add(pane);
            }
            var button = new Button
            {
                Content = contents, Padding = new Thickness(0), BorderThickness = new Thickness(0),
                Template = (ControlTemplate)FindResource("MonitorButton"), Focusable = monitors.Count > 1,
                Cursor = monitors.Count > 1 ? System.Windows.Input.Cursors.Hand : System.Windows.Input.Cursors.Arrow,
                ToolTip = m.Caption + (monitors.Count == 1 ? "" : _zoom == null ? "\nНажмите, чтобы увеличить" : "\nПоказать все мониторы")
            };
            AutomationProperties.SetName(button, m.Caption + " " + string.Join(", ", apps.Select(a => a.Name)));
            button.Click += (_, _) =>
            {
                if (monitors.Count <= 1) return;
                _zoom = _zoom == null ? m.Id : null;
                Draw();
            };
            SetLeft(button, x + (b.Left - desktop.Left) * scale + 2.5);
            SetTop(button, y + (b.Top - desktop.Top) * scale + 2.5);
            Children.Add(button);
        }
    }

    private static Grid Pane(LayoutItem item, double w, double h, int index)
    {
        var grid = new Grid { Width = w, Height = h, ClipToBounds = true, ToolTip = $"{item.Name} · {item.Description}" };
        var backdrop = new Border { CornerRadius = new CornerRadius(4) };
        backdrop.SetResourceReference(Border.BackgroundProperty, "ControlSolidFillColorDefaultBrush");
        grid.Children.Add(backdrop);
        var tint = new Border
        {
            CornerRadius = new CornerRadius(4), Opacity = 0.24,
            Background = new SolidColorBrush(index % 2 == 0 ? Color.FromRgb(43, 149, 235) : Color.FromRgb(122, 102, 237))
        };
        grid.Children.Add(tint);
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        double size = Math.Min(Math.Min(w, h) - 6, 28);
        if (size >= 12 && item.Icon != null)
        {
            var icon = new Image { Width = size, Height = size, Source = item.Icon };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
            stack.Children.Add(icon);
        }
        if ((w >= 64 && h >= 56) || item.Icon == null)
        {
            var title = Label(item.Name, 12, true);
            title.MaxWidth = Math.Max(0, w - 4);
            title.Margin = new Thickness(0, 3, 0, 0);
            stack.Children.Add(title);
        }
        grid.Children.Add(stack);
        return grid;
    }

    private static TextBlock Label(string text, double size, bool strong)
    {
        var label = new TextBlock
        {
            Text = text, FontSize = size, TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = strong ? FontWeights.SemiBold : FontWeights.Normal
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, strong ? "TextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        return label;
    }
}

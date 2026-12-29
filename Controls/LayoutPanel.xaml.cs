using System.IO;
using System.Windows;
using System.Windows.Controls;
using WinCenter.ViewModels;

namespace WinCenter.Controls;

public partial class LayoutPanel : UserControl
{
    public LayoutPanel() => InitializeComponent();

    private void OnAddWindow(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm) return;
        var menu = new ContextMenu { MaxHeight = Math.Min(500, SystemParameters.WorkArea.Height * 0.7) };
        menu.SetResourceReference(StyleProperty, "MenuStyle");
        foreach (var window in vm.AvailableWindows())
        {
            var item = new MenuItem
            {
                Header = Path.GetFileNameWithoutExtension(window.Exe),
                InputGestureText = $"{window.Frame.Width} × {window.Frame.Height}"
            };
            if (ProgramIcon.Load(window.Path) is { } icon)
                item.Icon = new Image { Source = icon, Width = 16, Height = 16 };
            item.Click += (_, _) => vm.AddLayoutWindow(window);
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "Нет других открытых окон", IsEnabled = false });
        MenuPlacement.OpenBelow(menu, (FrameworkElement)sender);
    }
}

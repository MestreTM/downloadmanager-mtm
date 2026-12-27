using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Mdm.App.Windows;

public static class Dialogs
{
    private const string Title = "Mestre Download Manager";

    /// <summary>No lugar da MessageBox do Windows, que é sempre clara.</summary>
    private static bool Show(string message, string glyph, string color, string accept, string? reject)
    {
        var owner = Application.Current.Windows.Cast<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible);
        var icon = new TextBlock { Text = glyph, FontSize = 28, FontFamily = (FontFamily)Application.Current.FindResource("Icons"), Margin = new Thickness(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Top };
        icon.SetResourceReference(TextBlock.ForegroundProperty, color);
        var body = new DockPanel { Margin = new Thickness(20, 20, 24, 20) };
        body.Children.Add(icon);
        body.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 420, MinWidth = 220, VerticalAlignment = VerticalAlignment.Center });

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var ok = new Button { Content = accept, IsDefault = true, IsCancel = reject is null, MinWidth = 90, Style = (Style)Application.Current.FindResource("Primary") };
        buttons.Children.Add(ok);
        if (reject is not null) buttons.Children.Add(new Button { Content = reject, IsCancel = true, MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) });
        var panel = new StackPanel();
        panel.Children.Add(body);
        panel.Children.Add(new Border { Style = (Style)Application.Current.FindResource("Footer"), Child = buttons });

        var w = new Window
        {
            Title = Title, Content = panel, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize, Style = (Style)Application.Current.FindResource("Dialog"),
            Owner = owner, ShowInTaskbar = owner is null, Topmost = owner is null, WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
        };
        ok.Click += (_, _) => w.DialogResult = true;
        w.Loaded += (_, _) => { ok.Focus(); (reject is null ? System.Media.SystemSounds.Exclamation : System.Media.SystemSounds.Question).Play(); };
        return w.ShowDialog() == true;
    }

    public static void Error(string message) => Show(message, "\uE7BA", "IconOrange", "OK", null);
    public static bool Confirm(string message) => Show(message, "\uE9CE", "IconBlue", T("_Sim"), T("_Não"));

    public static string? Prompt(Window owner, string title, string label, string initial)
    {
        var box = new TextBox { Text = initial };
        var ok = new Button { Content = "OK", IsDefault = true, MinWidth = 90, Style = (Style)Application.Current.FindResource("Primary") };
        var cancel = new Button { Content = T("Cancelar"), IsCancel = true, MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 6) });
        panel.Children.Add(box);
        panel.Children.Add(buttons);
        var w = new Window { Title = title, Owner = owner, Content = panel, Width = 460, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Style = (Style)Application.Current.FindResource("Dialog") };
        ok.Click += (_, _) => { if (box.Text.Trim().Length > 0) w.DialogResult = true; };
        w.Loaded += (_, _) => { box.Focus(); var dot = initial.LastIndexOf('.'); box.Select(0, dot > 0 ? dot : initial.Length); };
        return w.ShowDialog() == true ? box.Text.Trim() : null;
    }
}

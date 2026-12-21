using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace CodexChatSync.App;

public static class DialogHelper
{
    public static Task ShowInfoAsync(Window owner, string title, string message) =>
        ShowDialogAsync(owner, title, message, isConfirm: false);

    public static Task ShowErrorAsync(Window owner, string title, string message) =>
        ShowDialogAsync(owner, title, message, isConfirm: false, accentHex: "#DC2626");

    public static Task ShowWarningAsync(Window owner, string title, string message) =>
        ShowDialogAsync(owner, title, message, isConfirm: false, accentHex: "#B45309");

    public static Task<bool> ConfirmAsync(Window owner, string title, string message, string confirmText = "Continuar") =>
        ShowDialogAsync(owner, title, message, isConfirm: true, confirmText: confirmText);

    private static async Task<bool> ShowDialogAsync(
        Window owner,
        string title,
        string message,
        bool isConfirm,
        string confirmText = "Aceptar",
        string accentHex = "#2563EB")
    {
        var result = false;
        var dlg = new Window
        {
            Title = title,
            Width = 480,
            SizeToContent = SizeToContent.Height,
            MinHeight = 160,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brushes.White
        };

        var root = new StackPanel
        {
            Margin = new Thickness(20),
            Spacing = 16
        };

        root.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.Parse("#1E293B"))
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8
        };

        if (isConfirm)
        {
            var cancelBtn = new Button
            {
                Content = "Cancelar",
                Padding = new Thickness(14, 7),
                CornerRadius = new CornerRadius(6)
            };
            cancelBtn.Click += (_, _) => dlg.Close();
            buttons.Children.Add(cancelBtn);
        }

        var okBtn = new Button
        {
            Content = isConfirm ? confirmText : "Aceptar",
            Background = new SolidColorBrush(Color.Parse(accentHex)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(16, 7),
            CornerRadius = new CornerRadius(6),
            FontWeight = FontWeight.SemiBold
        };
        okBtn.Click += (_, _) =>
        {
            result = true;
            dlg.Close();
        };
        buttons.Children.Add(okBtn);

        root.Children.Add(buttons);
        dlg.Content = root;

        await dlg.ShowDialog(owner);
        return result;
    }
}

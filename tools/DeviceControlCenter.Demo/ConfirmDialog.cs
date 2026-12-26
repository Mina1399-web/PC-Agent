using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeviceControlCenter.Demo;

public static class ConfirmDialog
{
    public static bool Show(Window owner, string title, string message, string confirmText, string cancelText)
    {
        var dialog = new Window
        {
            Title = title,
            Owner = owner,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.Height,
            Width = 480,
            MinWidth = 360,
            MaxWidth = 680,
            ShowInTaskbar = false,
            Background = FindBrush(owner, "CardBrush", Brushes.Black),
            Foreground = FindBrush(owner, "InkBrush", Brushes.White),
            FontFamily = owner.FontFamily,
            FontSize = owner.FontSize,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
        };

        var messageBlock = new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            Foreground = dialog.Foreground,
            Margin = new Thickness(0, 0, 0, 18),
        };

        var yesButton = new Button
        {
            Content = confirmText,
            IsDefault = true,
            MinWidth = 96,
            Margin = new Thickness(0, 0, 8, 0),
        };
        if (owner.TryFindResource("PrimaryButton") is Style primaryStyle)
        {
            yesButton.Style = primaryStyle;
        }

        var noButton = new Button
        {
            Content = cancelText,
            IsCancel = true,
            MinWidth = 96,
        };
        if (owner.TryFindResource("SecondaryButton") is Style secondaryStyle)
        {
            noButton.Style = secondaryStyle;
        }

        yesButton.Click += (_, _) => dialog.DialogResult = true;
        noButton.Click += (_, _) => dialog.DialogResult = false;

        var buttonRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        buttonRow.Children.Add(yesButton);
        buttonRow.Children.Add(noButton);

        var content = new StackPanel();
        content.Children.Add(messageBlock);
        content.Children.Add(buttonRow);

        dialog.Content = new Border
        {
            Padding = new Thickness(22),
            Background = dialog.Background,
            Child = content,
        };
        dialog.Loaded += (_, _) => yesButton.Focus();

        return dialog.ShowDialog() == true;
    }

    private static Brush FindBrush(Window owner, string key, Brush fallback) =>
        owner.TryFindResource(key) as Brush ?? fallback;
}

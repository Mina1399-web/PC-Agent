using System;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;

namespace HostAgent.Desktop;

internal sealed class IncidentExportDestinationDialog(FrameworkElement owner, Func<string,string> text) : IIncidentExportDestinationDialog
{
    public IncidentExportDestinationRequest? ChooseDestination()
    {
        var window = Window.GetWindow(owner);
        if (window is null || !owner.IsLoaded || !owner.IsVisible || window.WindowState == WindowState.Minimized)
            return null;

        // OpenFolderDialog is a folder selection, not the native save dialog which may
        // attempt a test create. The subsequent filename is collected in memory only.
        // Neither step opens, creates, truncates or writes the requested .json file.
        var folders = new OpenFolderDialog
        {
            Multiselect = false,
            Title = text("ChooseExportDirectory")
        };
        if (folders.ShowDialog(window) != true || string.IsNullOrWhiteSpace(folders.FolderName)) return null;

        var fileName = new TextBox { Text = "incident-report.json", MinWidth = 300, Margin = new Thickness(0, 8, 0, 12) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var select = new Button { Content = text("SelectExportFileName"), IsDefault = true, MinWidth = 100, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = text("CancelExport"), IsCancel = true, MinWidth = 80 };
        buttons.Children.Add(select);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(new TextBlock { Text = text("EnterExportFileName"), TextWrapping = TextWrapping.Wrap, MaxWidth = 420 });
        panel.Children.Add(fileName);
        panel.Children.Add(buttons);
        var nameDialog = new Window
        {
            Owner = window, Title = text("ChooseExportDestination"), Content = panel,
            SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        select.Click += (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(fileName.Text)) nameDialog.DialogResult = true;
        };
        nameDialog.Loaded += (_, _) => { fileName.Focus(); fileName.SelectAll(); };
        return nameDialog.ShowDialog() == true
            ? new(folders.FolderName, fileName.Text)
            : null;
    }
}

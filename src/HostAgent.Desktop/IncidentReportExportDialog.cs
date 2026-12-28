using System;
using Microsoft.Win32;
using System.Windows;

namespace HostAgent.Desktop;

internal sealed class IncidentExportDestinationDialog(FrameworkElement owner, Func<string,string> text) : IIncidentExportDestinationDialog
{
    public IncidentExportDestinationRequest? ChooseDestination()
    {
        var window = Window.GetWindow(owner);
        if (window is null || !owner.IsLoaded || !owner.IsVisible || window.WindowState == WindowState.Minimized)
            return null;
        var dialog = new SaveFileDialog
        {
            AddExtension = true,
            CheckPathExists = true,
            DefaultExt = ".json",
            Filter = text("ExportJsonFilter"),
            OverwritePrompt = false, // The resolver and FILE_CREATE deny existing files; no overwrite flow.
            Title = text("ChooseExportDestination"),
            ValidateNames = true
        };
        if (dialog.ShowDialog(window) != true || string.IsNullOrWhiteSpace(dialog.FileName)) return null;
        var directory = System.IO.Path.GetDirectoryName(dialog.FileName);
        var fileName = System.IO.Path.GetFileName(dialog.FileName);
        return string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(fileName)
            ? null : new(directory, fileName);
    }
}
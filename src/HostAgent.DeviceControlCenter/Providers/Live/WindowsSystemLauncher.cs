using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Providers.Live;

public sealed class WindowsSystemLauncher(TimeProvider? clock = null) : ISystemLauncher
{
    private readonly TimeProvider timeProvider = clock ?? TimeProvider.System;

    public bool IsSimulated => false;

    public Task<OperationResult> OpenAsync(
        string actionCode,
        string? targetId,
        SystemLaunchTarget target,
        string? argument,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var started = target switch
            {
                SystemLaunchTarget.SoundSettings => StartUri("ms-settings:sound"),
                SystemLaunchTarget.BluetoothSettings => StartUri("ms-settings:bluetooth"),
                SystemLaunchTarget.PrintersSettings => StartUri("ms-settings:printers"),
                SystemLaunchTarget.PrintQueue => StartPrintQueue(argument),
                SystemLaunchTarget.DisplaySettings => StartUri("ms-settings:display"),
                SystemLaunchTarget.ProjectionSettings => StartUri("ms-settings:display"),
                SystemLaunchTarget.DisplaySwitch => StartDisplaySwitch(),
                SystemLaunchTarget.DeviceSettings => StartUri("ms-settings:connecteddevices"),
                _ => false,
            };

            return Task.FromResult(started
                ? new OperationResult(OperationOutcome.Accepted, actionCode, targetId, timeProvider.GetUtcNow(), Detail: "system_dialog_opened")
                : new OperationResult(OperationOutcome.Failed, actionCode, targetId, timeProvider.GetUtcNow(), "ErrApiFailure"));
        }
        catch (OperationCanceledException)
        {
            return Task.FromResult(new OperationResult(OperationOutcome.Cancelled, actionCode, targetId, timeProvider.GetUtcNow(), "OpCancelled"));
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 5)
        {
            return Task.FromResult(new OperationResult(OperationOutcome.Failed, actionCode, targetId, timeProvider.GetUtcNow(), "ErrAccessDenied"));
        }
        catch (Exception exception)
        {
            return Task.FromResult(new OperationResult(OperationOutcome.Failed, actionCode, targetId, timeProvider.GetUtcNow(), "ErrApiFailure", exception.GetType().Name));
        }
    }

    private static bool StartUri(string uri)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = uri,
            UseShellExecute = true,
        };
        using var process = Process.Start(startInfo);
        return process is not null;
    }

    private static bool StartDisplaySwitch()
    {
        var executable = Path.Combine(Environment.SystemDirectory, "DisplaySwitch.exe");
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = true,
        };
        using var process = Process.Start(startInfo);
        return process is not null;
    }

    private static bool StartPrintQueue(string? printerFullName)
    {
        if (string.IsNullOrWhiteSpace(printerFullName))
        {
            return false;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "rundll32.exe"),
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("printui.dll,PrintUIEntry");
        startInfo.ArgumentList.Add("/o");
        startInfo.ArgumentList.Add("/n");
        startInfo.ArgumentList.Add(printerFullName);
        using var process = Process.Start(startInfo);
        return process is not null;
    }
}

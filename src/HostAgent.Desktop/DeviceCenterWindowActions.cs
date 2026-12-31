using System;
using System.Threading;
using System.Threading.Tasks;
using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.Desktop;

internal sealed record DeviceCenterWindowActions(
    Func<CancellationToken, Task<OperationResult>> OpenAudioSettings,
    Func<string, string?, bool, CancellationToken, Task<OperationResult>> SetEndpointMute,
    Func<string, bool> ConfirmEndpointMute,
    Func<CancellationToken, Task<OperationResult>> OpenBluetoothSettings,
    Func<CancellationToken, Task<OperationResult>> OpenPrinterSettings,
    Func<CancellationToken, Task<OperationResult>> OpenDisplaySettings,
    Func<CancellationToken, Task<OperationResult>> OpenDisplaySwitch,
    Func<CancellationToken, Task<OperationResult>> OpenPeripheralSettings,
    Func<string, string?, float, CancellationToken, Task<OperationResult>>? SetEndpointVolume = null,
    Func<string, bool>? ConfirmEndpointVolume = null,
    Func<string, string?, bool, bool, CancellationToken, Task<OperationResult>>? SetBluetoothRadio = null,
    Func<string, bool>? ConfirmBluetoothRadio = null,
    Func<PrinterSnapshot, PrinterJobControlTarget, PrinterJobControlAction, CancellationToken, Task<HostAgent.DeviceControlCenter.Services.PrinterJobPreparation>>? PreparePrinterJob = null,
    Func<string, bool>? ConfirmPrinterJob = null);

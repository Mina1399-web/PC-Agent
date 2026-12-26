using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using HostAgent.DeviceControlCenter.Localization;
using HostAgent.DeviceControlCenter.Models;
using HostAgent.DeviceControlCenter.Services;

namespace DeviceControlCenter.Demo;

public partial class MainWindow : Window
{
    private readonly DeviceCenterLocalization localization = LanguageHolder.Current;
    private readonly DispatcherTimer searchTimer;
    private DeviceCenterService service = DeviceCenterService.CreateSimulated();
    private DeviceCenterSnapshot? snapshot;
    private CancellationTokenSource? refreshCts;
    private long refreshGeneration;
    private bool isRefreshing;
    private bool isLiveMode;
    private bool suppressSelection;
    private bool initialized;
    private bool modeSwitching;
    private string searchQuery = string.Empty;
    private DeviceFilter filter = DeviceFilter.All;
    private OperationResult? lastOperationResult;
    private CancellationTokenSource? operationCts;
    private bool isExecutingOperation;

    public MainWindow()
    {
        InitializeComponent();
        searchTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(180),
        };
        searchTimer.Tick += (_, _) =>
        {
            searchTimer.Stop();
            BuildAllUi();
        };
        LanguageHolder.Current = localization;
        localization.Changed += Localization_Changed;
        Loaded += MainWindow_Loaded;
        Closed += (_, _) =>
        {
            searchTimer.Stop();
            localization.Changed -= Localization_Changed;
            refreshCts?.Cancel();
            operationCts?.Cancel();
        };
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        initialized = true;
        AdjustWindowToWorkArea();
        ApplyLanguage();
        UpdateBusyState();
        UpdateStatusBar();
        BuildAllUi();
        await StartRefreshAsync();
    }

    private void AdjustWindowToWorkArea()
    {
        var workArea = SystemParameters.WorkArea;
        if (workArea.Width > 0 && Width > workArea.Width)
        {
            Width = Math.Max(MinWidth, workArea.Width * 0.96);
        }

        if (workArea.Height > 0 && Height > workArea.Height)
        {
            Height = Math.Max(MinHeight, workArea.Height * 0.96);
        }
    }

    private void Localization_Changed(object? sender, EventArgs e)
    {
        if (!initialized)
        {
            return;
        }

        ApplyLanguage();
        BuildAllUi();
        UpdateStatusBar();
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e) => await StartRefreshAsync();

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        refreshCts?.Cancel();
        operationCts?.Cancel();
        CancelButton.IsEnabled = false;
    }

    private async Task StartRefreshAsync(bool preserveOperationResult = false)
    {
        if (isRefreshing || modeSwitching || isExecutingOperation)
        {
            return;
        }

        isRefreshing = true;
        var generation = ++refreshGeneration;
        var cts = new CancellationTokenSource();
        refreshCts = cts;
        var capturedService = service;
        UpdateBusyState();
        StatusText.Text = preserveOperationResult && lastOperationResult is not null
            ? DescribeOperationResult(lastOperationResult)
            : T("RefreshInProgress");
        try
        {
            var result = await capturedService.GetSnapshotAsync(cts.Token);
            if (generation != refreshGeneration || !ReferenceEquals(capturedService, service))
            {
                return;
            }

            snapshot = result;
            if (!preserveOperationResult)
            {
                lastOperationResult = null;
            }

            BuildAllUi();
            UpdateStatusBar();
        }
        catch (OperationCanceledException)
        {
            if (generation == refreshGeneration)
            {
                StatusText.Text = T("OpCancelled");
            }
        }
        catch (Exception exception)
        {
            if (generation == refreshGeneration)
            {
                StatusText.Text = T(exception is UnauthorizedAccessException ? "ErrAccessDenied" : "ErrApiFailure");
            }
        }
        finally
        {
            if (generation == refreshGeneration)
            {
                refreshCts = null;
                isRefreshing = false;
                UpdateBusyState();
            }

            cts.Dispose();
        }
    }

    private async void ModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || suppressSelection || modeSwitching || isExecutingOperation)
        {
            return;
        }

        if (ModeCombo.SelectedItem is not ComboOption<bool> option || option.Value == isLiveMode)
        {
            return;
        }

        await SwitchModeAsync(option.Value);
    }

    private async Task SwitchModeAsync(bool live)
    {
        if (modeSwitching || isExecutingOperation)
        {
            return;
        }

        modeSwitching = true;
        UpdateBusyState();
        try
        {
            if (isRefreshing)
            {
                refreshCts?.Cancel();
                while (isRefreshing)
                {
                    await Task.Delay(25);
                }
            }

            refreshGeneration++;
            isLiveMode = live;
            service = isLiveMode
                ? DeviceCenterService.CreateLive(uiDispatcher: new WpfUiDispatcher(Dispatcher))
                : DeviceCenterService.CreateSimulated();
            snapshot = null;
            lastOperationResult = null;
            ApplyLanguage();
            BuildAllUi();
            UpdateStatusBar();
        }
        finally
        {
            modeSwitching = false;
            UpdateBusyState();
        }

        await StartRefreshAsync();
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!initialized || suppressSelection || isExecutingOperation)
        {
            return;
        }

        searchQuery = SearchBox.Text ?? string.Empty;
        searchTimer.Stop();
        searchTimer.Start();
    }

    private void FilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || suppressSelection || isExecutingOperation)
        {
            return;
        }

        if (FilterCombo.SelectedItem is ComboOption<DeviceFilter> option)
        {
            filter = option.Value;
            BuildAllUi();
        }
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized || suppressSelection)
        {
            return;
        }

        if (LanguageCombo.SelectedItem is InterfaceLanguage language)
        {
            localization.SelectLanguage(language.Code);
        }
    }

    private void UpdateBusyState()
    {
        var busy = isRefreshing || isExecutingOperation || modeSwitching;
        var contentEnabled = !busy;
        RefreshButton.IsEnabled = !isRefreshing && !isExecutingOperation && !modeSwitching;
        CancelButton.IsEnabled = isRefreshing || isExecutingOperation;
        BusyBar.Visibility = isRefreshing || isExecutingOperation ? Visibility.Visible : Visibility.Collapsed;
        ModeCombo.IsEnabled = !busy;
        LanguageCombo.IsEnabled = !busy;
        SearchBox.IsEnabled = contentEnabled;
        FilterCombo.IsEnabled = contentEnabled;
        OverviewPanel.IsEnabled = contentEnabled;
        AudioPanel.IsEnabled = contentEnabled;
        BluetoothPanel.IsEnabled = contentEnabled;
        PrintersPanel.IsEnabled = contentEnabled;
        MonitorsPanel.IsEnabled = contentEnabled;
        PeripheralsPanel.IsEnabled = contentEnabled;
    }

    private void UpdateStatusBar()
    {
        LastUpdatedText.Text = snapshot is null
            ? string.Empty
            : $"{T("LastUpdated")}: {FormatTime(snapshot.MeasuredAt)}";
        if (lastOperationResult is not null)
        {
            StatusText.Text = DescribeOperationResult(lastOperationResult);
        }
        else if (isExecutingOperation)
        {
            StatusText.Text = T("CommonOperationResult") + "…";
        }
        else if (isRefreshing)
        {
            StatusText.Text = T("RefreshInProgress");
        }
        else if (snapshot is null)
        {
            StatusText.Text = T("Loading");
        }
        else
        {
            StatusText.Text = T(isLiveMode ? "CommonLiveHint" : "ModeSimulationHint");
        }
    }
}

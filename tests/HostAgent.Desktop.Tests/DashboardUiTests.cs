using System.Windows;
using System.Globalization;
using System.IO;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Polyline = System.Windows.Shapes.Polyline;
using HostAgent.Core.Dashboard;
using HostAgent.Desktop;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Dashboard;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class DashboardUiTests
{
    [Fact]
    public async Task Refresh_projects_the_existing_cached_secure_boot_response_into_orbit_security()
    {
        await StaTest.RunAsync(() =>
        {
            var now = DateTimeOffset.UtcNow;
            var commands = new List<string>();
            var snapshot = new DashboardSnapshot(now, "Shadow", true, false, new(now, 0), new(now, 0), null,
                [], [], [], null, [], [], [], []);
            var status = new ViewSecureBootStatus(
                @"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "available", now, null, true, true);
            var controller = new DashboardController((payload, _) =>
            {
                var request = ViewProtocol.Parse(payload);
                commands.Add(request.Command);
                return ValueTask.FromResult(request.Command switch
                {
                    "overview" => AdminProtocol.Reply(true, "overview", snapshot),
                    "secure-boot-status" => AdminProtocol.Reply(true, "secure-boot-status", status),
                    "history" => AdminProtocol.Reply(true, "history", Array.Empty<ViewMetric>()),
                    _ => AdminProtocol.Reply(false, request.Command)
                });
            });
            var loc = TestLocalization.CzechStandard();
            var window = new MainWindow(controller, loc);
            try
            {
                window.Show();
                var view = (SituationSubsystemView)window.FindName("SubsystemView");
                PumpUntil(() => commands.Contains("secure-boot-status"));
                var list = (Panel)view.FindName("SubsystemList");
                var security = Assert.IsType<RadioButton>(list.Children[7]);
                security.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                var statusText = (TextBlock)view.FindName("OrbitSecuritySecureBootStatusText");
                PumpUntil(() => statusText.Text.Contains(loc.Text("SecureBootStatusEnabled"), StringComparison.Ordinal));

                Assert.Contains(loc.Text("SecureBootStatusEnabled"), statusText.Text);
                Assert.Contains(now.ToLocalTime().ToString("G", loc.Culture), statusText.Text);
                Assert.Single(commands, command => command == "secure-boot-status");
                Assert.False(((Expander)view.FindName("OrbitSecurityTechnicalDetailsExpander")).IsExpanded);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task Disk_io_evidence_requires_fresh_sample_and_preserves_native_metadata()
    {
        await StaTest.RunAsync(() =>
        {
            var fresh = new ViewDiskIoDiagnostics(DateTimeOffset.UtcNow, "available",
                [new("format_value", "read", 0, 7, null), new("format_value", "write", 0, 0, false)]);
            ViewDiskIoDiagnostics? current = fresh;
            var view = new DashboardSnapshot(DateTimeOffset.UtcNow, "Shadow", true, false, null, null, null,
                [], [], [], null, [], [], [], [])
            {
                DiskIoDiagnostics = fresh
            };
            var controller = new DashboardController((payload, _) =>
                ValueTask.FromResult(ViewProtocol.Parse(payload).Command == "overview"
                    ? AdminProtocol.Reply(true, "overview", view with { DiskIoDiagnostics = current })
                    : AdminProtocol.Reply(true, "history", Array.Empty<ViewMetric>())));
            var window = new MainWindow(controller, TestLocalization.Czech());
            try
            {
                window.Show();
                var evidence = (TextBlock)window.FindName("DiskIoEvidenceText");
                var details = (TextBlock)window.FindName("DiskIoEvidenceTechnicalText");
                var expander = (Expander)window.FindName("DiskIoDetailsExpander");
                PumpUntil(() => evidence.Text.Contains("Windows") && details.Text.Contains("stav dat 7"));
                Assert.DoesNotContain("PDH", evidence.Text);
                Assert.Contains(fresh.AtUtc!.Value.ToLocalTime().ToString("g", TestLocalization.Czech().Culture), evidence.Text);
                Assert.Contains("čtení a zápisu disku", evidence.Text);
                Assert.Contains("nelze poznat, zda je disk v pořádku", evidence.Text);
                Assert.DoesNotContain("diagnostika I/O", evidence.Text);
                Assert.DoesNotContain("stav dat 7", evidence.Text);
                Assert.DoesNotContain("nativní stav", evidence.Text);
                Assert.Contains("PDH", details.Text);
                Assert.Contains("stav dat 7", details.Text);
                Assert.Contains("nekonečná nebo nečíselná hodnota", details.Text);
                Assert.False(expander.IsExpanded);
                Assert.True(expander.Focusable);

                var refresh = (Button)window.FindName("RefreshButton");
                current = fresh with { AtUtc = DateTimeOffset.UtcNow.AddMinutes(-4) };
                refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(() => evidence.Text.Contains("zastaralý"));
                Assert.DoesNotContain("aktuální", evidence.Text);
                Assert.DoesNotContain("stav dat 7", evidence.Text);

                current = fresh with { AtUtc = null };
                refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(() => evidence.Text.Contains("není známý"));
                Assert.DoesNotContain("zastaralý", evidence.Text);

                current = fresh with { AtUtc = DateTimeOffset.UtcNow.AddMinutes(2) };
                refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(() => evidence.Text.Contains("budoucnosti"));
                Assert.DoesNotContain("zastaralý", evidence.Text);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task Unavailable_memory_and_denied_service_list_render_their_own_data_state()
    {
        await StaTest.RunAsync(() =>
        {
            var now = DateTimeOffset.UtcNow;
            var other = new ViewDataState("Windows", now, "available", null);
            var view = new DashboardSnapshot(now, "Shadow", true, false, new(now, 0), new(now, 0), null,
                [], [], [], null, [], [], [], [])
            {
                DataState = new(other, new("GlobalMemoryStatusEx", now, "unavailable", "invalid_sample"), other,
                    other, other, new("services", now, "unavailable", "access_denied"), other)
            };
            var controller = new DashboardController((payload, _) =>
                ValueTask.FromResult(ViewProtocol.Parse(payload).Command == "overview"
                    ? AdminProtocol.Reply(true, "overview", view)
                    : AdminProtocol.Reply(true, "history", Array.Empty<ViewMetric>())));
            var window = new MainWindow(controller, TestLocalization.Czech());
            try
            {
                window.Show();
                var memory = (TextBlock)window.FindName("MemoryText");
                PumpUntil(() => memory.ToolTip is string text && text.Contains("GlobalMemoryStatusEx"));
                Assert.Equal("—", memory.Text);
                Assert.Contains("Neplatné měření", Assert.IsType<string>(memory.ToolTip));
                Assert.Equal(Visibility.Hidden, ((ProgressBar)window.FindName("MemoryMeter")).Visibility);
                Assert.Equal("0 %", ((TextBlock)window.FindName("CpuText")).Text);
                Assert.Contains("Přístup odepřen", ((TextBlock)window.FindName("ServicesEmptyText")).Text);
            }
            finally { window.Close(); }
        });
    }

    // Each test process keeps its own synthetic captures; never overwrite earlier evidence.
    private static readonly string CaptureDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HostAgent-DEV-evidence",
        "dashboard-design-" + Guid.NewGuid().ToString("N"));
    [Fact]
    public async Task Real_wpf_window_renders_synthetic_data_and_clears_disconnected_metrics()
    {
        await StaTest.RunAsync(()=>
        {
            MainWindow? window=null;
            try
            {
                var now=DateTimeOffset.UtcNow;var online=true;var stale=false;var historyRequests=new List<string>();
                var incident=new ViewIncident(Guid.NewGuid().ToString("N"),"Active","windows_bugcheck",88,"High",now.AddHours(-1),2);
                var view=new DashboardSnapshot(now,"Shadow",true,false,new(now,42),new(now,64),new(now,7200),
                    [new("C:",5_368_709_120,137_438_953_472,now)],[new(42,"Ukázkový proces",1,1_610_612_736){StartTimeUtcTicks=100}],
                    [new("Ukázková služba","Running")],1,[incident,incident with{Id=Guid.NewGuid().ToString("N"),State="Resolved",Code="memory_pressure"}],
                    [new("cpu-memory","collector_ok",false),new("disk","smart_unavailable",false)],[],[])
                {
                    DiskIoDiagnostics = new(now, "available", [new("format_value", "read", 0, 0, true)])
                };
                var history=Enumerable.Range(0,96).Where(i=>i is <40 or >52)
                    .Select(i=>new ViewMetric(now.AddMinutes(-15*(96-i)),42+16*Math.Sin(i/8d))).ToArray();
                var controller=new DashboardController((payload,_)=>
                {
                    var request=ViewProtocol.Parse(payload);
                    if(request.Command=="history")historyRequests.Add(request.Body.GetProperty("metric").GetString()??"null");
                    if(!online)return ValueTask.FromResult(AdminProtocol.Reply(false,"view_unavailable"));
                    return ValueTask.FromResult(request.Command switch
                    {
                        "overview"=>AdminProtocol.Reply(true,"overview",stale?view with{GeneratedAtUtc=now.AddHours(-1)}:view),
                        "history"=>AdminProtocol.Reply(true,"history",request.Body.GetProperty("metric").GetString()=="cpu"?history:history.Select(x=>x with{Value=x.Value+20}).ToArray()),
                        "incident"=>AdminProtocol.Reply(true,"incident",new ViewIncidentDetail(incident,"stop_code_classification_only",[new("eventlog",10,now)],false)),
                        _=>AdminProtocol.Reply(false,"view_unavailable")
                    });
                });
                window=new MainWindow(controller,TestLocalization.Czech(),null,
                    _=>new WindowsInventory([new("Ukázkový proces / Sample process", "42", "Running", "128 MiB") ]),()=>true);window.Show();
                PumpUntil(()=>((TextBlock)window.FindName("CpuText")).Text.Contains("42"));
                Assert.Contains("64",((TextBlock)window.FindName("MemoryText")).Text);
                Assert.Equal("2 h 00 min",((TextBlock)window.FindName("UptimeText")).Text);
                Assert.Equal(((SolidColorBrush)window.FindResource("InkBrush")).Color,((SolidColorBrush)((TextBlock)window.FindName("CpuText")).Foreground).Color);
                Assert.False(((Button)window.FindName("OperationButton")).IsEnabled);
                Assert.Contains("Shadow",((TextBlock)window.FindName("OperationHintText")).Text);
                Assert.Equal("1",((TextBlock)window.FindName("IncidentCountText")).Text);
                Assert.Equal(((TextBlock)window.FindName("CpuText")).Text,((TextBlock)window.FindName("SystemCpuText")).Text);
                Assert.Equal(((TextBlock)window.FindName("MemoryText")).Text,((TextBlock)window.FindName("SystemMemoryText")).Text);
                Assert.Contains("místní služby Host Agent",((TextBlock)window.FindName("SystemEvidenceMetaText")).Text);
                Assert.Single(((DataGrid)window.FindName("DisksGrid")).Items.Cast<object>());
                Assert.Contains("Aktuální údaje o čtení a zápisu disku jsou dostupné", ((TextBlock)window.FindName("DiskIoEvidenceText")).Text);
                Assert.Single(((DataGrid)window.FindName("ServicesGrid")).Items.Cast<object>());
                PumpUntil(()=>((Canvas)window.FindName("Chart")).Children.OfType<Polyline>().Count()==4);
                var chartLines=((Canvas)window.FindName("Chart")).Children.OfType<Polyline>().ToArray();
                var chartDetails=string.Join(",",chartLines.Select(line=>line.Points.Count.ToString(CultureInfo.InvariantCulture)));
                Assert.True(chartLines.Length==4,$"historyRequests={string.Join(",",historyRequests)}; linePointCounts={chartDetails}");
                Assert.Equal(Visibility.Collapsed,((TextBlock)window.FindName("ChartEmptyText")).Visibility);
                var processGrid=(DataGrid)window.FindName("ProcessGrid");processGrid.SelectedIndex=0;
                Assert.Equal("42",((TextBox)window.FindName("PidInput")).Text);
                Assert.Equal("100",((TextBox)window.FindName("TicksInput")).Text);
                var tabs=(TabControl)window.FindName("DashboardTabs");
                Assert.False(((TabItem)tabs.Items[1]).Focusable);
                Assert.False(((TabItem)tabs.Items[1]).IsTabStop);
                tabs.SelectedIndex=1;
                Assert.Equal(1,tabs.SelectedIndex);
                tabs.SelectedIndex=0;
                Assert.Equal(0,tabs.SelectedIndex);
                Assert.True(window.RequestDesktopMode(DesktopMode.Standard));
                foreach(var language in new[]{"cs-CZ","en","de"})
                {
                    window.Localization.SelectLanguage(language);
                    foreach(var size in new[]{(1280d,800d),(850d,620d)})
                    {
                        window.Width=size.Item1;window.Height=size.Item2;window.UpdateLayout();
                        Assert.Equal(Visibility.Visible,((Button)window.FindName("TriageActionButton")).Visibility);
                        Assert.Equal(DesktopMode.Standard,window.CurrentDesktopMode);
                        Capture(window,$"standard-{language}-{size.Item1:0}x{size.Item2:0}-synthetic");
                    }
                }
                window.Localization.SelectLanguage("cs-CZ");
                Assert.True(window.RequestDesktopMode(DesktopMode.Developer));
                foreach(var size in new[]{(1280d,880d),(1280d,800d),(1000d,760d),(850d,620d)})
                {
                    window.Width=size.Item1;window.Height=size.Item2;window.UpdateLayout();
                    Assert.Equal(window.ActualWidth<1050?2:4,((System.Windows.Controls.Primitives.UniformGrid)window.FindName("MetricsGrid")).Columns);
                    Capture(window,$"developer-{size.Item1:0}x{size.Item2:0}-synthetic");
                }
                window.Width=1280;window.Height=880;
                var theme=(Button)window.FindName("ThemeButton");
                theme.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Capture(window,"overview-light-synthetic");
                theme.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                foreach(var language in new[]{"en","de"})
                {
                    window.Localization.SelectLanguage(language);
                    window.Width=850;window.Height=620;
                    Capture(window,$"overview-{language}-850-synthetic");
                }
                window.Localization.SelectLanguage("cs-CZ");
                window.Width=1280;window.Height=880;
                var overviewScroll=(ScrollViewer)((TabItem)tabs.Items[0]).Content;
                overviewScroll.ScrollToBottom();Capture(window,"overview-tables-synthetic");overviewScroll.ScrollToTop();
                for(var index=1;index<tabs.Items.Count;index++)
                {
                    tabs.SelectedIndex=index;window.UpdateLayout();
                    if(index==1)
                    {
                        var incidentsGrid=(DataGrid)window.FindName("IncidentsGrid");
                        incidentsGrid.SelectedItem=incidentsGrid.Items.Cast<ViewIncident>().Single(row=>row.Id==incident.Id);
                        PumpUntil(()=>((TextBox)window.FindName("DetailText")).Text.Contains("stop kódu"));
                        var incidentSummary=((TextBlock)window.FindName("OperationIncidentSummary")).Text;
                        Assert.DoesNotContain(incident.Id,incidentSummary);
                        Assert.DoesNotContain("Není vybraná",incidentSummary);
                    }
                    Capture(window,$"section-{index}-synthetic");
                }
                window.Width=850;window.Height=620;Capture(window,"windows-administration-850-synthetic");
                tabs.SelectedIndex=tabs.Items.Count-2;Capture(window,"maintenance-850-synthetic");
                window.Width=1280;window.Height=880;
                tabs.SelectedIndex=0;
                online=false;
                var refresh=(Button)window.FindName("RefreshButton");
                refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(()=>((TextBlock)window.FindName("CpuText")).Text=="—");
                Assert.Null(controller.Snapshot);Assert.Empty(((DataGrid)window.FindName("DisksGrid")).Items.Cast<object>());
                Assert.Equal("—",((TextBlock)window.FindName("IncidentCountText")).Text);
                Assert.Empty(((DataGrid)window.FindName("ServicesGrid")).Items.Cast<object>());
                Assert.Equal(Visibility.Visible,((TextBlock)window.FindName("ChartEmptyText")).Visibility);
                Assert.Empty(((Canvas)window.FindName("Chart")).Children.OfType<Polyline>());
                Assert.Contains("Není vybraná",((TextBlock)window.FindName("OperationIncidentSummary")).Text);
                Capture(window,"disconnected");
                online=true;stale=true;
                refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpUntil(()=>((TextBlock)window.FindName("StatusText")).Text.Contains("zastaralá"));
                Assert.Null(controller.Snapshot);Assert.False(((Button)window.FindName("OperationButton")).IsEnabled);
                Capture(window,"stale");
                for (var cycle = 0; cycle < 3; cycle++)
                {
                    online = false;
                    refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    PumpUntil(() => ((TextBlock)window.FindName("CpuText")).Text == "—");
                    Assert.Null(controller.Snapshot);
                    Assert.False(((Button)window.FindName("OperationButton")).IsEnabled);
                    online = true; stale = false;
                    refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    PumpUntil(() => ((TextBlock)window.FindName("CpuText")).Text == "42 %");
                    Assert.NotNull(controller.Snapshot);
                }
            }
            finally {window?.Close();}
        }, TimeSpan.FromSeconds(60));
    }
    private static void Capture(MainWindow window,string name)
    {
        window.Title="Host Agent — UKÁZKOVÁ DATA / test rozhraní";
        System.Windows.Automation.AutomationProperties.SetName(window,"Host Agent, ukázková syntetická data");
        var status=(TextBlock)window.FindName("StatusText");
        if(!status.Text.StartsWith("UKÁZKOVÁ DATA"))status.Text="UKÁZKOVÁ DATA • "+status.Text;
        window.UpdateLayout();
        var frame=new DispatcherFrame();Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,new Action(()=>frame.Continue=false));Dispatcher.PushFrame(frame);
        var content=(FrameworkElement)window.Content;
        var bitmap=new RenderTargetBitmap((int)content.ActualWidth,(int)content.ActualHeight,96,96,PixelFormats.Pbgra32);bitmap.Render(content);
        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
        var directory=CaptureDirectory;Directory.CreateDirectory(directory);
        using var output=File.Create(Path.Combine(directory,name+".png"));encoder.Save(output);
    }
    private static void PumpUntil(Func<bool> condition)
    {
        var deadline=DateTime.UtcNow.AddSeconds(8);
        while(!condition() && DateTime.UtcNow<deadline)
        {
            var frame=new DispatcherFrame();Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,new Action(()=>frame.Continue=false));
            Dispatcher.PushFrame(frame);Thread.Sleep(20);
        }
        Assert.True(condition());
    }
}

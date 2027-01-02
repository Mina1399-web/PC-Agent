using System.Reflection;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using HostAgent.Core.Dashboard;
using HostAgent.Core.Models.Diagnosis;
using HostAgent.Core.Models.Incidents;
using HostAgent.Core.Models.Remediation;
using HostAgent.Core.Models.Security;
using HostAgent.Core.Models.Telemetry;
using HostAgent.Desktop;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Dashboard;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class IncidentHistoryUiTests
{
    [Theory]
    [InlineData(41,"Microsoft-Windows-Kernel-Power","Windows zaznamenal ukazatel neočekávaného vypnutí","Windows recorded an unexpected-shutdown indicator","Tato událost neurčuje příčinu","This event does not establish the cause","Další krok: poznamenejte si","Next step: note whether")]
    [InlineData(6008,"EventLog","Windows v čase","Windows recorded that the previous shutdown was unexpected","Tato událost neurčuje příčinu","This event does not establish the cause","Další krok: poznamenejte si","Next step: note whether")]
    [InlineData(18,"Microsoft-Windows-WHEA-Logger","Windows zaznamenal systémovou událost v čase","Windows recorded a system event at","Tento záznam sám neurčuje příčinu","This record alone does not explain the reason","Další krok: pokud se v této době","Next step: if something went wrong around this time")]
    public Task Saved_Windows_event_detail_uses_plain_localized_summary_and_expandable_record_details(
        int eventId,string provider,string czechSummary,string englishSummary,
        string czechLimit,string englishLimit,string czechNext,string englishNext) => StaTest.RunAsync(() =>
    {
        var now=DateTimeOffset.UtcNow;
        var at=now.AddMinutes(-3);
        var incident=new ViewIncident(Guid.NewGuid().ToString("N"),"Detected",eventId==18?"whea_event_recorded":"unexpected_shutdown_event",100,eventId==18?"Information":"Warning",now,1)
            {CreatedAtUtc=now,UpdatedAtUtc=now};
        var savedEvent=new ViewSavedWindowsEvent(eventId,7123,at,"System",provider);
        var detail=new ViewIncidentDetail(incident,"direct_observation",
            [new ViewEvidence("eventlog",null,at){SavedWindowsEvent=savedEvent}],false);
        var view=new DashboardSnapshot(now,"Shadow",true,false,null,null,null,[],[],[],null,
            [incident],[],[],[]){SupportsIncidentHistory=true};
        var localization=TestLocalization.CzechStandard();
        var controller=new DashboardController((payload,_)=>
        {
            var request=ViewProtocol.Parse(payload);
            return request.Command switch
            {
                "overview"=>ValueTask.FromResult(AdminProtocol.Reply(true,"overview",view)),
                "history"=>ValueTask.FromResult(AdminProtocol.Reply(true,"history",Array.Empty<ViewMetric>())),
                "incident-page"=>ValueTask.FromResult(AdminProtocol.Reply(true,"incident-page",new ViewIncidentPage([incident],null))),
                "incident"=>ValueTask.FromResult(AdminProtocol.Reply(true,"incident",detail)),
                _=>ValueTask.FromResult(AdminProtocol.Reply(false,"view_request_rejected",null))
            };
        });

        var window=new MainWindow(controller,localization);
        try
        {
            window.Show();
            Drain();
            var tabs=Assert.IsAssignableFrom<TabControl>(window.FindName("DashboardTabs"));
            tabs.SelectedItem=tabs.Items.OfType<TabItem>().Single(tab=>Equals(tab.Tag,DesktopRoute.Events));
            var grid=Assert.IsAssignableFrom<DataGrid>(window.FindName("IncidentsGrid"));
            PumpUntil(()=>grid.Items.Count==1);
            grid.SelectedItem=incident;
            var summary=Assert.IsAssignableFrom<TextBox>(window.FindName("DetailText"));
            PumpUntil(()=>summary.Text.Contains(czechSummary,StringComparison.Ordinal));
            Assert.Contains(czechLimit,summary.Text);
            Assert.Contains(czechNext,summary.Text);

            var expander=Assert.IsAssignableFrom<Expander>(window.FindName("ShutdownEventEvidenceDetailsExpander"));
            Assert.Equal(Visibility.Visible,expander.Visibility);
            Assert.False(expander.IsExpanded);
            var technical=Assert.IsAssignableFrom<TextBlock>(window.FindName("ShutdownEventEvidenceDetailsText"));
            Assert.Contains($"ID události: {eventId}",technical.Text);
            Assert.Contains("ID záznamu: 7123",technical.Text);
            Assert.Contains(provider,technical.Text);

            window.Localization.SelectLanguage("en");
            Drain();
            Assert.Contains(englishSummary,summary.Text);
            Assert.Contains(englishLimit,summary.Text);
            Assert.Contains(englishNext,summary.Text);
            Assert.Contains($"Event ID: {eventId}",technical.Text);
            if(eventId==18)
            {
                window.Localization.SelectLanguage("de");
                Drain();
                Assert.Contains("Windows hat am",summary.Text);
                Assert.Contains("Dieser Eintrag allein nennt weder den Grund",summary.Text);
                Assert.Contains("Nächster Schritt:",summary.Text);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task History_uses_created_UTC_order_and_labels_latest_diagnosis_and_evidence_as_UTC() => StaTest.RunAsync(() =>
    {
        var now = DateTimeOffset.UtcNow;
        var olderDiagnosisAt = now.AddHours(-1);
        var newerDiagnosisAt = now.AddDays(-2);
        var evidenceAt = now.AddMinutes(-11);
        ViewIncident Row(string id, DateTimeOffset created, DateTimeOffset diagnosisAt) =>
            new(id, "Active", "memory_pressure", 80, "Warning", diagnosisAt, 2)
            { CreatedAtUtc = created, UpdatedAtUtc = now };
        var newest = Row("00000000000000000000000000000002", now.AddDays(-1), newerDiagnosisAt);
        var older = Row("00000000000000000000000000000001", now.AddDays(-3), olderDiagnosisAt);
        var rows = new[] { newest, older };
        var detail = new ViewIncidentDetail(newest, "bounded_saved_evidence",
            [new ViewEvidence("test.saved", 1, evidenceAt)], false);
        var view = new DashboardSnapshot(now, "Shadow", true, false, null, null, null, [], [], [], null,
            [older, newest], [], [], []) { SupportsIncidentHistory = true };
        var loc = TestLocalization.CzechStandard();
        var incidentPageRequests = 0;
        var controller = new DashboardController((payload, _) =>
        {
            var request = ViewProtocol.Parse(payload);
            if (request.Command == "incident-page") incidentPageRequests++;
            return ValueTask.FromResult(request.Command switch
            {
                "overview" => AdminProtocol.Reply(true, "overview", view),
                "history" => AdminProtocol.Reply(true, "history", Array.Empty<ViewMetric>()),
                "incident-page" => AdminProtocol.Reply(true, "incident-page", new ViewIncidentPage(rows, null)),
                "incident" => AdminProtocol.Reply(true, "incident", detail),
                _ => AdminProtocol.Reply(false, "view_request_rejected", null)
            });
        });
        var window = new MainWindow(controller, loc);
        try
        {
            window.Show();
            Drain();
            var tabs = Assert.IsAssignableFrom<TabControl>(window.FindName("DashboardTabs"));
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, DesktopRoute.Events));
            var grid = Assert.IsAssignableFrom<DataGrid>(window.FindName("IncidentsGrid"));
            PumpUntil(() => grid.Items.Count == 2,
                () => $"pageRequests={incidentPageRequests}, selectedTab={tabs.SelectedItem}, items={grid.Items.Count}");

            Assert.False(grid.CanUserSortColumns);
            var timeColumn = Assert.IsType<DataGridTextColumn>(window.FindName("IncidentCreatedColumn"));
            var diagnosisColumn = Assert.IsType<DataGridTextColumn>(window.FindName("IncidentDiagnosisColumn"));
            Assert.Equal(Visibility.Visible, timeColumn.Visibility);
            Assert.Equal(Visibility.Collapsed, diagnosisColumn.Visibility);
            Assert.Equal(System.ComponentModel.ListSortDirection.Descending, timeColumn.SortDirection);
            var notice = Assert.IsAssignableFrom<TextBlock>(window.FindName("IncidentLifecycleCapabilityNotice"));
            Assert.True(grid.IsReadOnly);
            Assert.Equal(loc.Text("IncidentHistoryLifecycleReadOnly"), notice.Text);
            var observationColumn = Assert.IsType<DataGridTextColumn>(window.FindName("IncidentObservationColumn"));
            Assert.IsType<IncidentObservationConverter>(Assert.IsType<Binding>(observationColumn.Binding).Converter);
            var updatedColumn = Assert.IsType<DataGridTextColumn>(window.FindName("IncidentUpdatedColumn"));
            Assert.IsType<IncidentLocalTimeConverter>(Assert.IsType<Binding>(updatedColumn.Binding).Converter);
            Assert.IsType<IncidentLocalTimeConverter>(Assert.IsType<Binding>(diagnosisColumn.Binding).Converter);
            var timeBinding = Assert.IsType<Binding>(timeColumn.Binding);
            Assert.IsType<IncidentLocalTimeConverter>(timeBinding.Converter);
            Assert.Equal("CreatedAtUtc", timeBinding.Path!.Path);
            Assert.Equal(loc.Text("IncidentHistoryCreatedNewest"), timeColumn.Header);
            Assert.Contains(loc.Text("IncidentHistorySortOrder"),
                System.Windows.Automation.AutomationProperties.GetHelpText(grid));
            Assert.Equal(new[] { newest.Id, older.Id }, grid.Items.Cast<ViewIncident>().Select(row => row.Id));
            Assert.True(newest.AtUtc < older.AtUtc, "The fixture must make diagnosis time disagree with creation order.");

            grid.SelectedItem = newest;
            var detailText = Assert.IsAssignableFrom<TextBox>(window.FindName("DetailText"));
            var expectedDiagnosis = newerDiagnosisAt.ToString("g", loc.Culture) + " UTC";
            var expectedEvidence = evidenceAt.ToString("g", loc.Culture) + " UTC";
            PumpUntil(() => detailText.Text.Contains(expectedDiagnosis, StringComparison.Ordinal)
                && detailText.Text.Contains(expectedEvidence, StringComparison.Ordinal),
                () => detailText.Text);
            Assert.Contains("poslední vyhodnocení " + expectedDiagnosis, detailText.Text);
            Assert.Contains("test.saved / 1 / " + expectedEvidence, detailText.Text);

            window.Localization.SelectLanguage("en");
            Drain();
            Assert.Equal(loc.Text("IncidentHistoryCreatedNewest"), timeColumn.Header);
            Assert.Contains(loc.Text("IncidentHistorySortOrder"),
                System.Windows.Automation.AutomationProperties.GetHelpText(grid));
            Assert.Contains("latest diagnosis " + newerDiagnosisAt.ToString("g", loc.Culture) + " UTC", detailText.Text);
            Assert.Contains("test.saved / 1 / " + evidenceAt.ToString("g", loc.Culture) + " UTC", detailText.Text);

            window.Localization.SelectLanguage("de");
            Drain();
            Assert.Equal(loc.Text("IncidentHistoryCreatedNewest"), timeColumn.Header);
            Assert.Contains(loc.Text("IncidentHistorySortOrder"),
                System.Windows.Automation.AutomationProperties.GetHelpText(grid));
            Assert.Contains("letzte Diagnose " + newerDiagnosisAt.ToString("g", loc.Culture) + " UTC", detailText.Text);
            Assert.Contains("test.saved / 1 / " + evidenceAt.ToString("g", loc.Culture) + " UTC", detailText.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Legacy_incident_list_is_newest_diagnosis_first_when_snapshot_rows_are_unsorted() => StaTest.RunAsync(() =>
    {
        var generatedAt = DateTimeOffset.UtcNow;
        var newest = new ViewIncident("00000000000000000000000000000002", "Active",
            "memory_pressure", 75, "Warning", generatedAt.AddMinutes(-2), 1);
        var older = new ViewIncident("00000000000000000000000000000001", "Detected",
            "memory_pressure", 70, "Warning", generatedAt.AddMinutes(-12), 1);
        var view = new DashboardSnapshot(generatedAt, "Shadow", true, false, null, null, null,
            [], [], [], null, [older, newest], [], [], []);
        var controller = new DashboardController((payload, _) =>
        {
            var command = ViewProtocol.Parse(payload).Command;
            return ValueTask.FromResult(command switch
            {
                "overview" => AdminProtocol.Reply(true, "overview", view),
                "history" => AdminProtocol.Reply(true, "history", Array.Empty<ViewMetric>()),
                "incident-page" => AdminProtocol.Reply(true, "incident-page", new ViewIncidentPage([], null)),
                _ => AdminProtocol.Reply(false, "view_request_rejected", null)
            });
        });
        var window = new MainWindow(controller, TestLocalization.CzechStandard());
        try
        {
            window.Show();
            Drain();
            var tabs = Assert.IsAssignableFrom<TabControl>(window.FindName("DashboardTabs"));
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, DesktopRoute.Events));
            var grid = Assert.IsAssignableFrom<DataGrid>(window.FindName("IncidentsGrid"));
            PumpUntil(() => grid.Items.Count == 2, () => $"items={grid.Items.Count}");

            Assert.False(view.SupportsIncidentHistory);
            Assert.Equal(new[] { newest.Id, older.Id }, grid.Items.Cast<ViewIncident>().Select(row => row.Id));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Legacy_incident_list_shows_latest_diagnosis_time_when_creation_time_is_unavailable() => StaTest.RunAsync(() =>
    {
        var generatedAt = DateTimeOffset.UtcNow;
        var diagnosisAt = generatedAt.AddMinutes(-4);
        var incident = new ViewIncident("00000000000000000000000000000003", "Detected",
            "memory_pressure", 75, "Warning", diagnosisAt, 1)
            { CreatedAtUtc = null, UpdatedAtUtc = diagnosisAt };
        var view = new DashboardSnapshot(generatedAt, "Shadow", true, false, null, null, null,
            [], [], [], null, [incident], [], [], []);
        var loc = TestLocalization.CzechStandard();
        var incidentPageRequests = 0;
        var controller = new DashboardController((payload, _) =>
        {
            var command = ViewProtocol.Parse(payload).Command;
            if (command == "incident-page") incidentPageRequests++;
            return ValueTask.FromResult(command switch
            {
                "overview" => AdminProtocol.Reply(true, "overview", view),
                "history" => AdminProtocol.Reply(true, "history", Array.Empty<ViewMetric>()),
                "incident-page" => AdminProtocol.Reply(true, "incident-page", new ViewIncidentPage([], null)),
                _ => AdminProtocol.Reply(false, "view_request_rejected", null)
            });
        });
        var window = new MainWindow(controller, loc);
        try
        {
            window.Show();
            Drain();
            var tabs = Assert.IsAssignableFrom<TabControl>(window.FindName("DashboardTabs"));
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, DesktopRoute.Events));
            var grid = Assert.IsAssignableFrom<DataGrid>(window.FindName("IncidentsGrid"));
            PumpUntil(() => grid.Items.Count == 1,
                () => $"pageRequests={incidentPageRequests}, items={grid.Items.Count}");

            Assert.Equal(0, incidentPageRequests);
            Assert.False(grid.CanUserSortColumns);
            var diagnosisColumn = Assert.IsType<DataGridTextColumn>(window.FindName("IncidentDiagnosisColumn"));
            var creationColumn = Assert.IsType<DataGridTextColumn>(window.FindName("IncidentCreatedColumn"));
            Assert.Equal(Visibility.Visible, diagnosisColumn.Visibility);
            Assert.Equal(Visibility.Collapsed, creationColumn.Visibility);
            var timeBinding = Assert.IsType<Binding>(diagnosisColumn.Binding);
            Assert.Equal("AtUtc", timeBinding.Path!.Path);
            Assert.Equal(loc.Text("IncidentHistoryLatestDiagnosis"), diagnosisColumn.Header);
            Assert.Contains(loc.Text("IncidentHistoryDiagnosisTimeHelp"),
                System.Windows.Automation.AutomationProperties.GetHelpText(grid));
            Assert.Null(incident.CreatedAtUtc);

            grid.ScrollIntoView(incident);
            Drain();
            var rendered = Assert.IsAssignableFrom<TextBlock>(diagnosisColumn.GetCellContent(incident));
            Assert.Equal(DesktopLocalization.FormatLocalTimestamp(diagnosisAt, loc.Culture), rendered.Text);

            window.Localization.SelectLanguage("en");
            Drain();
            Assert.Equal(loc.Text("IncidentHistoryLatestDiagnosis"), diagnosisColumn.Header);
            Assert.Contains(loc.Text("IncidentHistoryDiagnosisTimeHelp"),
                System.Windows.Automation.AutomationProperties.GetHelpText(grid));
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Incident_detail_opens_only_saved_WER_records_with_accessible_localized_links() => StaTest.RunAsync(() =>
    {
        var now=DateTimeOffset.UtcNow;
        var at=new DateTimeOffset(now.Year,now.Month,now.Day,now.Hour,now.Minute,0,now.Offset).AddMinutes(-7);
        var incident=new ViewIncident(Guid.NewGuid().ToString("N"),"Detected","windows_bugcheck",80,"Warning",at,2)
            {CreatedAtUtc=at,UpdatedAtUtc=now};
        var other=new ViewIncident(Guid.NewGuid().ToString("N"),"Detected","memory_pressure",70,"Warning",at,1)
            {CreatedAtUtc=at,UpdatedAtUtc=now};
        var first=new ViewWerEvent(1001,4201,at,0xA,"101226-1200-01.dmp","System",
            "Microsoft-Windows-WER-SystemErrorReporting",[0x1234,0x5678]);
        var second=first with{RecordId=4202,AtUtc=at.AddSeconds(25),DumpFileName=null};
        ViewIncidentDetail Detail(ViewIncident row,IReadOnlyList<ViewEvidence> evidence)
            =>new(row,"stop_code_classification_only",evidence,false);
        var firstDetail=Detail(incident,
        [
            new ViewEvidence("eventlog.bugcheck",0xA,at){WerEvent=first},
            new ViewEvidence("eventlog.bugcheck",0xA,second.AtUtc){WerEvent=second}
        ]);
        var otherDetail=Detail(other,[new ViewEvidence("eventlog.bugcheck",0xA,now)
            {WerEvent=new ViewWerEvent(999,0,default,null,null,"System","Microsoft-Windows-WER-SystemErrorReporting",[])}]);
        var view=new DashboardSnapshot(now,"Shadow",true,false,null,null,null,[],[],[],null,
            [incident,other],[],[],[]){SupportsIncidentHistory=true};
        var loc=TestLocalization.CzechStandard();
        var investigationRequests=0;
        var incidentPageRequests=0;
        var controller=new DashboardController((payload,_)=>
        {
            var request=ViewProtocol.Parse(payload);
            return request.Command switch
            {
                "overview"=>ValueTask.FromResult(AdminProtocol.Reply(true,"overview",view)),
                "history"=>ValueTask.FromResult(AdminProtocol.Reply(true,"history",Array.Empty<ViewMetric>())),
                "incident-page"=>ReadIncidentPage(),
                "incident"=>ValueTask.FromResult(AdminProtocol.Reply(true,"incident",
                    request.Body.GetProperty("incidentId").GetString()==incident.Id?firstDetail:otherDetail)),
                "investigate"=>CountInvestigation(),
                _=>ValueTask.FromResult(AdminProtocol.Reply(false,"view_request_rejected",null))
            };
        });
        ValueTask<byte[]> CountInvestigation()
        {
            investigationRequests++;
            return ValueTask.FromResult(AdminProtocol.Reply(false,"view_request_rejected",null));
        }
        ValueTask<byte[]> ReadIncidentPage()
        {
            incidentPageRequests++;
            var rows=new[]{incident,other}
                .OrderByDescending(row=>row.CreatedAtUtc)
                .ThenByDescending(row=>row.Id,StringComparer.Ordinal)
                .ToArray();
            return ValueTask.FromResult(AdminProtocol.Reply(true,"incident-page",new ViewIncidentPage(rows,null)));
        }

        var window=new MainWindow(controller,loc);
        try
        {
            window.Show();
            Drain();
            var tabs=Assert.IsAssignableFrom<TabControl>(window.FindName("DashboardTabs"));
            tabs.SelectedItem=tabs.Items.OfType<TabItem>().Single(tab=>Equals(tab.Tag,DesktopRoute.Events));
            var grid=Assert.IsAssignableFrom<DataGrid>(window.FindName("IncidentsGrid"));
            PumpUntil(()=>grid.Items.Count==2,()=> $"pageRequests={incidentPageRequests}, selectedTab={tabs.SelectedItem}, items={grid.Items.Count}");
            grid.SelectedItem=grid.Items.Cast<ViewIncident>().Single(row=>row.Id==incident.Id);

            var panel=Assert.IsAssignableFrom<StackPanel>(window.FindName("WerEventLinksPanel"));
            PumpUntil(()=>panel.Visibility==Visibility.Visible);
            Assert.True(panel.Visibility==Visibility.Visible,
                $"WER links were not rendered. Rows={grid.Items.Count}, selected={grid.SelectedItem}, detail={Assert.IsAssignableFrom<TextBox>(window.FindName("DetailText")).Text}");
            var buttons=Assert.IsAssignableFrom<StackPanel>(window.FindName("WerEventLinksButtons"))
                .Children.OfType<Button>().ToArray();
            Assert.Equal(2,buttons.Length);
            Assert.Contains("Zobrazit uložený záznam",buttons[0].Content.ToString());
            Assert.NotEqual(buttons[0].Content.ToString(),buttons[1].Content.ToString());
            Assert.Contains("4201",buttons[0].Content.ToString());
            Assert.Contains("4202",buttons[1].Content.ToString());
            Assert.Contains("Otevřít jeden uložený záznam",System.Windows.Automation.AutomationProperties.GetName(buttons[0]));
            Assert.Contains("4201",System.Windows.Automation.AutomationProperties.GetName(buttons[0]));
            Assert.Contains("4202",System.Windows.Automation.AutomationProperties.GetName(buttons[1]));
            buttons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();

            var details=Assert.IsAssignableFrom<Expander>(window.FindName("WerEventDetailsExpander"));
            Assert.Equal(Visibility.Visible,details.Visibility);
            Assert.True(details.IsExpanded);
            Assert.Equal(loc.Text("WerEventSavedRecordSummary"),
                Assert.IsAssignableFrom<TextBlock>(window.FindName("WerEventSummaryText")).Text);
            var technical=Assert.IsAssignableFrom<Expander>(window.FindName("WerEventTechnicalDetailsExpander"));
            Assert.False(technical.IsExpanded);

            window.Localization.SelectLanguage("en");
            Drain();
            buttons=Assert.IsAssignableFrom<StackPanel>(window.FindName("WerEventLinksButtons"))
                .Children.OfType<Button>().ToArray();
            Assert.Contains("View saved record",buttons[0].Content.ToString());
            Assert.True(details.IsExpanded);
            Assert.False(technical.IsExpanded);
            technical.IsExpanded=true;
            Drain();
            var technicalText=Assert.IsAssignableFrom<TextBlock>(window.FindName("WerEventTechnicalDetailsText")).Text;
            Assert.Contains("Event ID: 1001",technicalText);
            Assert.Contains("Record ID: 4202",technicalText);
            Assert.Contains("Microsoft-Windows-WER-SystemErrorReporting",technicalText);
            Assert.Contains("Bugcheck code: 0x0000000A",technicalText);
            Assert.DoesNotContain("synthetic-machine",technicalText);
            Assert.Equal(0,investigationRequests);

            grid.SelectedItem=grid.Items.Cast<ViewIncident>().Single(row=>row.Id==other.Id);
            PumpUntil(()=>panel.Visibility==Visibility.Collapsed
                && Assert.IsAssignableFrom<TextBox>(window.FindName("DetailText")).Text.Contains("eventlog.bugcheck",StringComparison.Ordinal));
            Assert.Equal(other.Id,Assert.IsType<ViewIncident>(grid.SelectedItem).Id);
            Assert.Equal(Visibility.Collapsed,panel.Visibility);
            Assert.Equal(Visibility.Collapsed,details.Visibility);
            Assert.False(details.IsExpanded);
            Assert.Empty(Assert.IsAssignableFrom<StackPanel>(window.FindName("WerEventLinksButtons")).Children);
            Assert.Contains("eventlog.bugcheck",Assert.IsAssignableFrom<TextBox>(window.FindName("DetailText")).Text);
        }
        finally{window.Close();}
    });

    [Fact]
    public Task Defender_incident_explains_the_observed_setting_and_keeps_source_details_collapsed() => StaTest.RunAsync(() =>
    {
        var now=DateTimeOffset.UtcNow.AddMinutes(-1);
        var loc=TestLocalization.CzechStandard();
        var row=new ViewIncident(Guid.NewGuid().ToString("N"),"Detected","defender_protection_limited",100,"Warning",now,1)
            {CreatedAtUtc=now,UpdatedAtUtc=now};
        var evidence=new ViewEvidence("defender.protection",null,now)
        {
            DefenderStatus=new(DefenderStatusEvidence.WindowsWmiSource,"partial",now,"protection_not_enabled",
                "active",true,false,false)
        };
        var detail=new ViewIncidentDetail(row,"direct_observation",[evidence],false);
        var view=new DashboardSnapshot(now,"Shadow",true,false,null,null,null,[],[],[],null,[row],[],[],[])
            {SupportsIncidentHistory=true};
        var controller=new DashboardController((payload,_)=>
        {
            var command=ViewProtocol.Parse(payload).Command;
            return ValueTask.FromResult(command switch
            {
                "overview"=>AdminProtocol.Reply(true,"overview",view),
                "history"=>AdminProtocol.Reply(true,"history",Array.Empty<ViewMetric>()),
                "incident-page"=>AdminProtocol.Reply(true,"incident-page",new ViewIncidentPage([row],null)),
                "incident"=>AdminProtocol.Reply(true,"incident",detail),
                _=>throw new InvalidOperationException(command)
            });
        });
        var window=new MainWindow(controller,loc);
        try
        {
            window.Show();
            Drain();
            var tabs=Assert.IsAssignableFrom<TabControl>(window.FindName("DashboardTabs"));
            tabs.SelectedItem=tabs.Items.OfType<TabItem>().Single(tab=>Equals(tab.Tag,DesktopRoute.Events));
            Drain();
            Assert.IsAssignableFrom<DataGrid>(window.FindName("IncidentsGrid")).SelectedIndex=0;
            Drain();

            var summary=Assert.IsAssignableFrom<TextBox>(window.FindName("DetailText")).Text;
            Assert.Contains("Microsoft Defender",summary);
            Assert.Contains("Ochrana v reálném čase je vypnutá",summary);
            Assert.Contains("Ochrana při přístupu k souborům je vypnutá",summary);
            Assert.Contains("Zabezpečení Windows",summary);
            Assert.Contains("může snížit ochranu Microsoft Defenderem",summary);
            Assert.Contains("Nehodnotí jiný antivirus",summary);
            Assert.Contains("Jistota popisuje, co nahlásil Windows",summary);

            var details=Assert.IsAssignableFrom<Expander>(window.FindName("DefenderEvidenceDetailsExpander"));
            Assert.Equal(Visibility.Visible,details.Visibility);
            Assert.False(details.IsExpanded);
            details.IsExpanded=true;
            Drain();
            var technical=Assert.IsAssignableFrom<TextBlock>(window.FindName("DefenderEvidenceDetailsText")).Text;
            Assert.Contains(DefenderStatusEvidence.WindowsWmiSource,technical);
            Assert.Contains("Stav ochrany je neúplný",technical);
            Assert.Contains("Jeden nebo více signálů ochrany není zapnutý.",technical);
            Assert.Contains("Aktivní ochrana",technical);
            Assert.DoesNotContain("protection_not_enabled",technical);
            Assert.DoesNotContain("; partial;",technical);
            Assert.DoesNotContain("; active;",technical);
            Assert.Contains("služba povolena: Ano",technical);
            Assert.Contains("ochrana v reálném čase: Ne",technical);
            Assert.Contains("ochrana při přístupu: Ne",technical);

            foreach(var (language,state,reason,mode) in new[]
            {
                ("en","Protection status is partial","One or more protection signals are not enabled.","Active protection"),
                ("de","Schutzstatus ist unvollständig","Ein oder mehrere Schutzsignale sind nicht aktiviert.","Aktiver Schutz")
            })
            {
                window.Localization.SelectLanguage(language);
                Drain();
                details=Assert.IsAssignableFrom<Expander>(window.FindName("DefenderEvidenceDetailsExpander"));
                details.IsExpanded=true;
                Drain();
                technical=Assert.IsAssignableFrom<TextBlock>(window.FindName("DefenderEvidenceDetailsText")).Text;
                Assert.Contains(state,technical);
                Assert.Contains(reason,technical);
                Assert.Contains(mode,technical);
                Assert.DoesNotContain("protection_not_enabled",technical);
                Assert.DoesNotContain("; partial;",technical);
                Assert.DoesNotContain("; active;",technical);
            }
        }
        finally{window.Close();}
    });

    [Fact]
    public Task Secure_Boot_incident_explains_the_observation_and_keeps_registry_details_collapsed() => StaTest.RunAsync(() =>
    {
        var now=DateTimeOffset.UtcNow.AddMinutes(-1);
        var loc=TestLocalization.CzechStandard();
        var row=new ViewIncident(Guid.NewGuid().ToString("N"),"Detected","secure_boot_not_enabled",100,"Warning",now,1)
            {CreatedAtUtc=now,UpdatedAtUtc=now};
        var evidence=new ViewEvidence("secure_boot_status",null,now)
        {
            SecureBootStatus=new(SecureBootStatusEvidence.RegistrySource,"available",now,null,false,true)
        };
        var detail=new ViewIncidentDetail(row,"direct_observation",[evidence],false);
        var view=new DashboardSnapshot(now,"Shadow",true,false,null,null,null,[],[],[],null,[row],[],[],[])
            {SupportsIncidentHistory=true};
        var controller=new DashboardController((payload,_)=>
        {
            var command=ViewProtocol.Parse(payload).Command;
            return ValueTask.FromResult(command switch
            {
                "overview"=>AdminProtocol.Reply(true,"overview",view),
                "history"=>AdminProtocol.Reply(true,"history",Array.Empty<ViewMetric>()),
                "incident-page"=>AdminProtocol.Reply(true,"incident-page",new ViewIncidentPage([row],null)),
                "incident"=>AdminProtocol.Reply(true,"incident",detail),
                _=>throw new InvalidOperationException(command)
            });
        });
        var window=new MainWindow(controller,loc);
        try
        {
            window.Show();
            Drain();
            var tabs=Assert.IsAssignableFrom<TabControl>(window.FindName("DashboardTabs"));
            tabs.SelectedItem=tabs.Items.OfType<TabItem>().Single(tab=>Equals(tab.Tag,DesktopRoute.Events));
            Drain();
            Assert.IsAssignableFrom<DataGrid>(window.FindName("IncidentsGrid")).SelectedIndex=0;
            Drain();

            var summary=Assert.IsAssignableFrom<TextBox>(window.FindName("DetailText")).Text;
            Assert.Contains("Zabezpečené spouštění je podporované, ale vypnuté",summary);
            Assert.Contains("Windows hlásí, že je vypnuté",summary);
            Assert.Contains("Může to snížit ochranu",summary);
            Assert.Contains("firmwaru počítače",summary);
            Assert.Contains("Host Agent firmware ani nastavení startu nikdy nemění",summary);
            Assert.DoesNotContain(SecureBootStatusEvidence.RegistrySource,summary);

            var details=Assert.IsAssignableFrom<Expander>(window.FindName("SecureBootEvidenceDetailsExpander"));
            Assert.Equal(Visibility.Visible,details.Visibility);
            Assert.False(details.IsExpanded);
            details.IsExpanded=true;
            Drain();
            var technical=Assert.IsAssignableFrom<TextBlock>(window.FindName("SecureBootEvidenceDetailsText")).Text;
            Assert.Contains(SecureBootStatusEvidence.RegistrySource,technical);
            Assert.Contains("Dostupný",technical);
            Assert.Contains("Další důvod nebyl uveden",technical);
            Assert.Contains("povoleno: Ne",technical);
            Assert.Contains("podporováno: Ano",technical);

            foreach(var (language,summaryText,technicalStatus,reason,enabled,supported) in new[]
            {
                ("en","supports Secure Boot","Available","No additional reason reported","enabled: No","supported: Yes"),
                ("de","unterstützt Secure Boot","Verfügbar","Kein zusätzlicher Grund gemeldet","aktiviert: Nein","unterstützt: Ja")
            })
            {
                window.Localization.SelectLanguage(language);
                Drain();
                summary=Assert.IsAssignableFrom<TextBox>(window.FindName("DetailText")).Text;
                Assert.Contains(summaryText,summary);
                Assert.Contains("Host Agent",summary);
                details=Assert.IsAssignableFrom<Expander>(window.FindName("SecureBootEvidenceDetailsExpander"));
                details.IsExpanded=true;
                Drain();
                technical=Assert.IsAssignableFrom<TextBlock>(window.FindName("SecureBootEvidenceDetailsText")).Text;
                Assert.Contains(technicalStatus,technical);
                Assert.Contains(reason,technical);
                Assert.Contains(enabled,technical);
                Assert.Contains(supported,technical);
            }
        }
        finally{window.Close();}
    });

    [Fact]
    public Task Firewall_profile_incident_explains_local_setting_and_keeps_source_details_collapsed() => StaTest.RunAsync(() =>
    {
        var now=DateTimeOffset.UtcNow.AddMinutes(-1);
        var loc=TestLocalization.CzechStandard();
        var row=new ViewIncident(Guid.NewGuid().ToString("N"),"Detected","firewall_profile_disabled",100,"Warning",now,1)
            {CreatedAtUtc=now,UpdatedAtUtc=now};
        var evidence=new ViewEvidence("firewall.profile.private",null,now)
        {
            FirewallPosture=new(FirewallPostureEvidence.LocalSettingsSource,FirewallPostureEvidence.LocalSettingsScope,
                "partial","profile_read_incomplete",now,0x3,"private","available",null,false)
        };
        var detail=new ViewIncidentDetail(row,"direct_observation",[evidence],false);
        var view=new DashboardSnapshot(now,"Shadow",true,false,null,null,null,[],[],[],null,[row],[],[],[])
            {SupportsIncidentHistory=true};
        var controller=new DashboardController((payload,_)=>
        {
            var command=ViewProtocol.Parse(payload).Command;
            return ValueTask.FromResult(command switch
            {
                "overview"=>AdminProtocol.Reply(true,"overview",view),
                "history"=>AdminProtocol.Reply(true,"history",Array.Empty<ViewMetric>()),
                "incident-page"=>AdminProtocol.Reply(true,"incident-page",new ViewIncidentPage([row],null)),
                "incident"=>AdminProtocol.Reply(true,"incident",detail),
                _=>throw new InvalidOperationException(command)
            });
        });
        var window=new MainWindow(controller,loc);
        try
        {
            window.Show();
            Drain();
            var tabs=Assert.IsAssignableFrom<TabControl>(window.FindName("DashboardTabs"));
            tabs.SelectedItem=tabs.Items.OfType<TabItem>().Single(tab=>Equals(tab.Tag,DesktopRoute.Events));
            Drain();
            Assert.IsAssignableFrom<DataGrid>(window.FindName("IncidentsGrid")).SelectedIndex=0;
            Drain();

            var summary=Assert.IsAssignableFrom<TextBox>(window.FindName("DetailText")).Text;
            Assert.Contains("Místní nastavení brány firewall je pro síťový profil vypnuté",summary);
            Assert.Contains("Windows hlásí, že místní nastavení brány firewall je pro síťový profil Privátní vypnuté",summary);
            Assert.Contains("může snížit místní ochranu brány firewall",summary);
            Assert.Contains("Účinná zásada brány firewall se může lišit",summary);
            Assert.Contains("Zabezpečení Windows",summary);
            Assert.Contains("Host Agent nastavení brány firewall nemění",summary);
            Assert.DoesNotContain(FirewallPostureEvidence.LocalSettingsSource,summary);
            Assert.DoesNotContain("profile_read_incomplete",summary);

            var details=Assert.IsAssignableFrom<Expander>(window.FindName("FirewallPostureEvidenceDetailsExpander"));
            Assert.Equal(Visibility.Visible,details.Visibility);
            Assert.False(details.IsExpanded);
            details.IsExpanded=true;
            Drain();
            var technical=Assert.IsAssignableFrom<TextBlock>(window.FindName("FirewallPostureEvidenceDetailsText")).Text;
            Assert.Contains(FirewallPostureEvidence.LocalSettingsSource,technical);
            Assert.Contains("local_settings",technical);
            Assert.Contains("Částečný",technical);
            Assert.Contains("Nejméně jeden aktivní profil se nepodařilo načíst",technical);
            Assert.Contains("místní nastavení povoleno: Ne",technical);
            Assert.DoesNotContain("profile_read_incomplete",technical);

            foreach(var (language,summaryText,impact,profile,partial,reason) in new[]
            {
                ("en","local firewall setting is off","Effective firewall policy can differ","Private","Partial","At least one active profile could not be read"),
                ("de","lokale Firewall-Einstellung","Die wirksame Firewall-Richtlinie kann abweichen","Privat","Teilweise","Mindestens ein aktives Profil konnte nicht gelesen werden")
            })
            {
                window.Localization.SelectLanguage(language);
                Drain();
                summary=Assert.IsAssignableFrom<TextBox>(window.FindName("DetailText")).Text;
                Assert.Contains(summaryText,summary);
                Assert.Contains(profile,summary);
                Assert.Contains(impact,summary);
                details=Assert.IsAssignableFrom<Expander>(window.FindName("FirewallPostureEvidenceDetailsExpander"));
                details.IsExpanded=true;
                Drain();
                technical=Assert.IsAssignableFrom<TextBlock>(window.FindName("FirewallPostureEvidenceDetailsText")).Text;
                Assert.Contains(partial,technical);
                Assert.Contains(reason,technical);
                Assert.DoesNotContain("profile_read_incomplete",technical);
            }
        }
        finally{window.Close();}
    });

    [Fact]
    public Task Device_health_incident_shows_plain_summary_and_keeps_codes_collapsed() => StaTest.RunAsync(() =>
    {
        var now=DateTimeOffset.UtcNow.AddMinutes(-1);
        var loc=TestLocalization.CzechStandard();
        var row=new ViewIncident(Guid.NewGuid().ToString("N"),"Detected","device_health_problem",70,"Warning",now,1)
            {CreatedAtUtc=now,UpdatedAtUtc=now};
        var report=new ViewEvidence("device_health_summary",2,now)
            {DeviceHealth=new("partial","enumeration_limit",8,10,null,null,null,null)};
        var finding=new ViewEvidence("device_health_finding",10,now)
            {DeviceHealth=new("partial","enumeration_limit",8,10,"Síťový adaptér",Guid.Parse("4d36e96f-e325-11ce-bfc1-08002be10318"),10,
                "pnp-0123456789abcdef0123456789abcdef")};
        var detail=new ViewIncidentDetail(row,"probable_cause_estimate",[report,finding],false);
        var view=new DashboardSnapshot(now,"Shadow",true,false,null,null,null,[],[],[],null,[row],[],[],[])
            {SupportsIncidentHistory=true};
        var controller=new DashboardController((payload,_)=>
        {
            var command=ViewProtocol.Parse(payload).Command;
            return ValueTask.FromResult(command switch
            {
                "overview"=>AdminProtocol.Reply(true,"overview",view),
                "history"=>AdminProtocol.Reply(true,"history",Array.Empty<ViewMetric>()),
                "incident-page"=>AdminProtocol.Reply(true,"incident-page",new ViewIncidentPage([row],null)),
                "incident"=>AdminProtocol.Reply(true,"incident",detail),
                _=>throw new InvalidOperationException(command)
            });
        });
        var window=new MainWindow(controller,loc);
        try
        {
            window.Show();
            Drain();
            var tabs=Assert.IsAssignableFrom<TabControl>(window.FindName("DashboardTabs"));
            tabs.SelectedItem=tabs.Items.OfType<TabItem>().Single(tab=>Equals(tab.Tag,DesktopRoute.Events));
            Drain();
            Assert.IsAssignableFrom<DataGrid>(window.FindName("IncidentsGrid")).SelectedIndex=0;
            Drain();

            var summary=Assert.IsAssignableFrom<TextBox>(window.FindName("DetailText")).Text;
            Assert.Contains("Windows zaznamenal problém u 2 zařízení",summary);
            Assert.Contains("8 z 10",summary);
            Assert.Contains("Síťový adaptér",summary);
            Assert.Contains("Příčina ani dopad zatím nebyly potvrzeny",summary);
            Assert.DoesNotContain("pnp-0123456789abcdef",summary,StringComparison.Ordinal);

            var details=Assert.IsAssignableFrom<Expander>(window.FindName("DeviceHealthDetailsExpander"));
            Assert.Equal(Visibility.Visible,details.Visibility);
            Assert.False(details.IsExpanded);
            details.IsExpanded=true;
            Drain();
            var technical=Assert.IsAssignableFrom<TextBlock>(window.FindName("DeviceHealthDetailsText")).Text;
            Assert.Contains("kód problému Windows: 10",technical);
            Assert.Contains("pnp-0123456789abcdef0123456789abcdef",technical);
            Assert.Contains("stabilní během běhu služby",technical);
            Assert.Contains("po jejím restartu se změní",technical);
            Assert.DoesNotContain("RAW-INSTANCE-SENTINEL",technical,StringComparison.Ordinal);
        }
        finally{window.Close();}
    });

    [Theory]
    [InlineData("cs-CZ", "Systém Windows zaznamenal možný problém")]
    [InlineData("en", "Windows reported a possible problem")]
    [InlineData("de", "Windows hat ein mögliches Problem")]
    public Task Disk_failure_incident_shows_backup_guidance_and_keeps_native_details_collapsed(string language, string expectedSummary) =>
        StaTest.RunAsync(() =>
        {
            var now=DateTimeOffset.UtcNow.AddMinutes(-1);
            var preferences=new DesktopLocalizationTests.PreferencesFixture();
            var loc=new DesktopLocalization(preferences.Preferences,CultureInfo.GetCultureInfo(language));
            var row=new ViewIncident(Guid.NewGuid().ToString("N"),"Detected","disk_failure_predicted",100,"Warning",now,1)
            {CreatedAtUtc=now,UpdatedAtUtc=now,AffectedDisk="PhysicalDrive0"};
            var evidence=new ViewEvidence("disk.health.failure_prediction",null,now)
            {
                DiskHealth=new(DiskHealthCoverage.StoragePredictFailureSource,"PhysicalDrive0","FailurePredicted",
                    "smart_failure_predicted",now,now.AddSeconds(-2),now,DiskHealthCoverage.DeviceScoped,
                    DiskHealthCoverage.BoundedIndexScan,64,1)
            };
            var detail=new ViewIncidentDetail(row,"direct_observation",[evidence],false);
            var view=new DashboardSnapshot(now,"Shadow",true,false,null,null,null,[],[],[],null,[row],[],[],[])
                {SupportsIncidentHistory=true};
            var controller=new DashboardController((payload,_)=>
            {
                var command=ViewProtocol.Parse(payload).Command;
                return ValueTask.FromResult(command switch
                {
                    "overview"=>AdminProtocol.Reply(true,"overview",view),
                    "history"=>AdminProtocol.Reply(true,"history",Array.Empty<ViewMetric>()),
                    "incident-page"=>AdminProtocol.Reply(true,"incident-page",new ViewIncidentPage([row],null)),
                    "incident"=>AdminProtocol.Reply(true,"incident",detail),
                    _=>throw new InvalidOperationException(command)
                });
            });
            var window=new MainWindow(controller,loc);
            try
            {
                window.Show();
                Drain();
                var tabs=Assert.IsAssignableFrom<TabControl>(window.FindName("DashboardTabs"));
                tabs.SelectedItem=tabs.Items.OfType<TabItem>().Single(tab=>Equals(tab.Tag,DesktopRoute.Events));
                Drain();
                Assert.IsAssignableFrom<DataGrid>(window.FindName("IncidentsGrid")).SelectedIndex=0;
                Drain();

                var summary=Assert.IsAssignableFrom<TextBox>(window.FindName("DetailText")).Text;
                Assert.Contains(expectedSummary,summary);
                Assert.Contains("PhysicalDrive0",summary);
                Assert.Contains(loc.Text("DiskHealthEvidenceNextStep"),summary);
                Assert.Contains(loc.Text("DiskHealthEvidenceScopeLimit"),summary);
                Assert.DoesNotContain("smart_failure_predicted",summary,StringComparison.Ordinal);
                Assert.DoesNotContain(DiskHealthCoverage.StoragePredictFailureSource,summary,StringComparison.Ordinal);

                var details=Assert.IsAssignableFrom<Expander>(window.FindName("DiskHealthEvidenceDetailsExpander"));
                Assert.Equal(Visibility.Visible,details.Visibility);
                Assert.False(details.IsExpanded);
                details.IsExpanded=true;
                Drain();
                var technical=Assert.IsAssignableFrom<TextBlock>(window.FindName("DiskHealthEvidenceDetailsText")).Text;
                Assert.Contains(DiskHealthCoverage.StoragePredictFailureSource,technical);
                Assert.Contains("PhysicalDrive0",technical);
                Assert.Contains("smart_failure_predicted",technical);
                Assert.Contains("64",technical);
                Assert.Contains("1",technical);
            }
            finally{window.Close();preferences.Dispose();}
        });

    [Fact]
    public Task More_pages_keep_selection_on_failure_and_late_replies_cannot_overwrite_refresh() => StaTest.RunAsync(() =>
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        ViewIncident Row(int i) => new(i.ToString("x32"), "Resolved", "memory_pressure", 80, "Warning", now, 1)
            { CreatedAtUtc = now, UpdatedAtUtc = now };
        byte[] Ok(string code, object data) => AdminProtocol.Reply(true, code, data);
        var loc = TestLocalization.CzechStandard();
        var rows = Enumerable.Range(6, 20).Reverse().Select(Row).ToArray();
        var view = new DashboardSnapshot(DateTimeOffset.UtcNow, "Shadow", true, false,
            null, null, null, [], [], [], null, rows, [], [], []) { SupportsIncidentHistory = true };
        var cursor = new IncidentHistoryCursor(now.UtcTicks, rows[^1].Id);
        var pending = new TaskCompletionSource<byte[]>();
        var firstReads = 0;
        var olderReads = 0;
        var controller = new DashboardController((payload, _) =>
        {
            var request = ViewProtocol.Parse(payload);
            if (request.Command == "overview") return ValueTask.FromResult(Ok("overview", view));
            if (request.Command == "history") return ValueTask.FromResult(Ok("history", Array.Empty<ViewMetric>()));
            if (request.Command == "incident")
                return ValueTask.FromResult(Ok("incident", new ViewIncidentDetail(rows[0], "probable_cause_estimate", [], false)));
            if (ViewProtocol.ReadIncidentCursor(request.Body) is null)
            {
                firstReads++;
                return ValueTask.FromResult(Ok("incident-page", firstReads == 1
                    ? new ViewIncidentPage(rows, cursor) : new ViewIncidentPage([rows[0], Row(4)], null)));
            }
            olderReads++;
            return olderReads == 1
                ? ValueTask.FromResult(AdminProtocol.Reply(false, "view_request_rejected", null))
                : new ValueTask<byte[]>(pending.Task);
        });
        var window = new MainWindow(controller, loc);
        try
        {
            window.Show();
            Drain();
            Assert.Equal(0, firstReads);
            var tabs = Assert.IsAssignableFrom<TabControl>(window.FindName("DashboardTabs"));
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, DesktopRoute.Events));
            Drain();
            var grid = Assert.IsAssignableFrom<DataGrid>(window.FindName("IncidentsGrid"));
            var older = Assert.IsAssignableFrom<Button>(window.FindName("OlderIncidentsButton"));
            var refresh = Assert.IsAssignableFrom<Button>(window.FindName("RefreshHistoryButton"));
            var status = Assert.IsAssignableFrom<TextBlock>(window.FindName("IncidentsEmptyText"));
            Assert.Equal(20, grid.Items.Count);
            Assert.True(older.IsEnabled);
            grid.SelectedIndex = 0;
            Assert.Contains(loc.Text("IncidentHistoryRecoveryUnverified"),
                Assert.IsAssignableFrom<TextBox>(window.FindName("DetailText")).Text);
            var selectedId = Assert.IsType<ViewIncident>(grid.SelectedItem).Id;

            older.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            Assert.Equal(loc.Text("IncidentHistoryOlderFailed"), status.Text);
            Assert.Equal(selectedId, Assert.IsType<ViewIncident>(grid.SelectedItem).Id);
            Assert.Equal(20, grid.Items.Count);

            older.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            Assert.Equal(2, grid.Items.Count);
            Assert.Equal(selectedId, Assert.IsType<ViewIncident>(grid.SelectedItem).Id);
            Assert.False(older.IsEnabled);
            pending.SetResult(Ok("incident-page", new ViewIncidentPage([Row(5)], null)));
            Drain();
            Assert.Equal(2, grid.Items.Count);
            Assert.DoesNotContain(grid.Items.OfType<ViewIncident>(), row => row.Id == Row(5).Id);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Successful_older_page_appends_distinct_rows_in_order_and_retains_the_loaded_count() => StaTest.RunAsync(() =>
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        // Same CreatedAtUtc tick forces the store's IncidentId tie-break; distinct N GUIDs keep the cursor valid.
        ViewIncident Row(int i) => new(Guid.Parse($"00000000-0000-0000-0000-{i:x12}").ToString("N"),
            "Resolved", "memory_pressure", 80, "Warning", now, 1)
            { CreatedAtUtc = now, UpdatedAtUtc = now };
        var first = Enumerable.Range(5, 20).Reverse().Select(Row).ToArray();
        var older = Enumerable.Range(1, 4).Reverse().Select(Row).ToArray();
        var firstPageIds = first.Select(row => row.Id).ToArray();
        var olderPageIds = older.Select(row => row.Id).ToArray();
        var expectedCursor = new IncidentHistoryCursor(now.UtcTicks, firstPageIds[^1]);
        var olderCursorSeen = false;
        var olderPagesRead = 0;
        var firstPageReads = 0;
        var loc = TestLocalization.CzechStandard();
        var view = new DashboardSnapshot(now, "Shadow", true, false, null, null, null, [], [], [], null,
            [], [], [], []) { SupportsIncidentHistory = true };
        var controller = new DashboardController((payload, _) =>
        {
            var request = ViewProtocol.Parse(payload);
            if (request.Command == "overview") return ValueTask.FromResult(AdminProtocol.Reply(true, "overview", view));
            if (request.Command == "history") return ValueTask.FromResult(AdminProtocol.Reply(true, "history", Array.Empty<ViewMetric>()));
            if (request.Command != "incident-page") return ValueTask.FromResult(AdminProtocol.Reply(false, "view_request_rejected", null));
            var requested = ViewProtocol.ReadIncidentCursor(request.Body);
            if (requested is null)
            {
                firstPageReads++;
                return ValueTask.FromResult(AdminProtocol.Reply(true, "incident-page", new ViewIncidentPage(first, expectedCursor)));
            }
            // Oldest first row is exactly the cursor advertised by the first page.
            olderCursorSeen |= requested == expectedCursor;
            olderPagesRead++;
            return ValueTask.FromResult(AdminProtocol.Reply(true, "incident-page", new ViewIncidentPage(older, null)));
        });
        var window = new MainWindow(controller, loc);
        try
        {
            window.Show();
            Drain();
            var tabs = Assert.IsAssignableFrom<TabControl>(window.FindName("DashboardTabs"));
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, DesktopRoute.Events));
            var grid = Assert.IsAssignableFrom<DataGrid>(window.FindName("IncidentsGrid"));
            var olderButton = Assert.IsAssignableFrom<Button>(window.FindName("OlderIncidentsButton"));
            var status = Assert.IsAssignableFrom<TextBlock>(window.FindName("IncidentsEmptyText"));

            PumpUntil(() => grid.Items.Count == 20, () => $"first={firstPageReads}, older={olderPagesRead}, items={grid.Items.Count}");
            Assert.Equal(firstPageIds, grid.Items.Cast<ViewIncident>().Select(row => row.Id));
            Assert.Equal(loc.Text("IncidentHistoryCount", 20), status.Text);
            Assert.True(olderButton.IsEnabled);
            Assert.Equal(Visibility.Visible, olderButton.Visibility);

            olderButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpUntil(() => grid.Items.Count == 24, () => $"first={firstPageReads}, older={olderPagesRead}, items={grid.Items.Count}");

            Assert.Equal(1, olderPagesRead);
            Assert.True(olderCursorSeen, "The older request must send the cursor from the first page before it.");
            Assert.Equal(olderPageIds, grid.Items.Cast<ViewIncident>().Skip(20).Select(row => row.Id));
            Assert.Equal(firstPageIds.Concat(olderPageIds).ToArray(), grid.Items.Cast<ViewIncident>().Select(row => row.Id));
            Assert.Equal(24, grid.Items.Cast<ViewIncident>().Select(row => row.Id).Distinct(StringComparer.Ordinal).Count());
            Assert.Equal(loc.Text("IncidentHistoryCount", 24), status.Text);
            Assert.False(olderButton.IsEnabled);

            // Exhausted: further clicks do not read another page.
            olderButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();
            Assert.Equal(1, olderPagesRead);
            Assert.Equal(24, grid.Items.Count);
            Assert.Equal(loc.Text("IncidentHistoryCount", 24), status.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Older_service_keeps_the_recent_list_and_does_not_probe_paging() => StaTest.RunAsync(() =>
    {
        var now = DateTimeOffset.UtcNow;
        var row = new ViewIncident(Guid.NewGuid().ToString("N"), "Active", "memory_pressure", 80, "Warning", now, 1);
        var view = new DashboardSnapshot(now, "Shadow", true, false, null, null, null, [], [], [], null, [row], [], [], []);
        var requests = new List<string>();
        var controller = new DashboardController((payload, _) =>
        {
            var command = ViewProtocol.Parse(payload).Command;
            requests.Add(command);
            return ValueTask.FromResult(command == "overview"
                ? AdminProtocol.Reply(true, "overview", view)
                : AdminProtocol.Reply(true, "history", Array.Empty<ViewMetric>()));
        });
        var loc = TestLocalization.CzechStandard();
        var window = new MainWindow(controller, loc);
        try
        {
            window.Show();
            Drain();
            var tabs = Assert.IsAssignableFrom<TabControl>(window.FindName("DashboardTabs"));
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, DesktopRoute.Events));
            Drain();
            var grid = Assert.IsAssignableFrom<DataGrid>(window.FindName("IncidentsGrid"));
            Assert.Equal(row, Assert.Single(grid.Items.OfType<ViewIncident>()));
            Assert.DoesNotContain("incident-page", requests);
            Assert.Equal(loc.Text("IncidentHistoryLegacy"),
                Assert.IsAssignableFrom<TextBlock>(window.FindName("IncidentsEmptyText")).Text);
            Assert.Equal(Visibility.Collapsed, Assert.IsAssignableFrom<Button>(window.FindName("OlderIncidentsButton")).Visibility);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Reconnect_reloads_selected_detail_at_the_same_revision_and_discards_previous_reply() =>
        StaTest.RunAsync(() =>
        {
            var now = DateTimeOffset.UtcNow;
            var loc = TestLocalization.CzechStandard();
            var row = new ViewIncident(Guid.NewGuid().ToString("N"), "Active", "memory_pressure", 80, "Warning", now, 1)
                { CreatedAtUtc = now, UpdatedAtUtc = now };
            var view = new DashboardSnapshot(now, "Shadow", true, false, null, null, null, [], [], [],
                null, [row], [], [], []) { SupportsIncidentHistory = true };
            var connected = true;
            var detailReads = 0;
            var previousDetail = new TaskCompletionSource<byte[]>();
            byte[] Detail(string source) => AdminProtocol.Reply(true, "incident",
                new ViewIncidentDetail(row, "probable_cause_estimate", [new ViewEvidence(source, 1, now)], false));
            var controller = new DashboardController((payload, _) =>
            {
                var command = ViewProtocol.Parse(payload).Command;
                if (!connected)
                    return ValueTask.FromResult(AdminProtocol.Reply(false, "view_request_rejected", null));
                switch (command)
                {
                    case "overview": return ValueTask.FromResult(AdminProtocol.Reply(true, command, view));
                    case "history": return ValueTask.FromResult(AdminProtocol.Reply(true, command, Array.Empty<ViewMetric>()));
                    case "incident-page": return ValueTask.FromResult(AdminProtocol.Reply(true, command, new ViewIncidentPage([row], null)));
                    case "incident":
                        detailReads++;
                        return detailReads == 1 ? new ValueTask<byte[]>(previousDetail.Task)
                            : ValueTask.FromResult(Detail("restored-source"));
                    default: throw new InvalidOperationException(command);
                }
            });

            var window = new MainWindow(controller, loc);
            try
            {
                window.Show();
                Drain();
                var tabs = Assert.IsAssignableFrom<TabControl>(window.FindName("DashboardTabs"));
                tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, DesktopRoute.Events));
                Drain();
                var grid = Assert.IsAssignableFrom<DataGrid>(window.FindName("IncidentsGrid"));
                var refresh = Assert.IsAssignableFrom<Button>(window.FindName("RefreshButton"));
                var details = Assert.IsAssignableFrom<TextBox>(window.FindName("DetailText"));
                grid.SelectedIndex = 0;
                Assert.Equal(1, detailReads);

                connected = false;
                refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Drain();
                Assert.Equal(row, Assert.IsType<ViewIncident>(grid.SelectedItem));
                Assert.Equal(loc.Text("DetailsAreUnavailableAPreviousStatusIsNotCurrentEvidence"), details.Text);

                connected = true;
                refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Drain();
                Assert.Equal(row, Assert.IsType<ViewIncident>(grid.SelectedItem));
                Assert.Equal(2, detailReads);
                Assert.Contains("restored-source", details.Text);

                previousDetail.SetResult(Detail("previous-source"));
                Drain();
                Assert.Contains("restored-source", details.Text);
                Assert.DoesNotContain("previous-source", details.Text);
            }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData(true, "matching", "windows_bugcheck")]
    [InlineData(false, "matching", "windows_bugcheck")]
    [InlineData(false, "missing", "windows_bugcheck")]
    [InlineData(false, "mismatched", "windows_bugcheck")]
    [InlineData(true, "matching", "service_stopped")]
    [InlineData(false, "matching", "service_crash")]
    public Task Investigation_recommendation_opens_exact_saved_evidence_and_ignores_previous_request(
        bool targetOnPage, string response, string incidentCode) => StaTest.RunAsync(() =>
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(-1);
        var target = new ViewIncident(Guid.NewGuid().ToString("N"), "Active", incidentCode, 80, "Warning", now, 1)
            { CreatedAtUtc = now, UpdatedAtUtc = now };
        var other = new ViewIncident(Guid.NewGuid().ToString("N"), "Active", "memory_pressure", 80, "Warning", now, 1)
            { CreatedAtUtc = now, UpdatedAtUtc = now };
        var listed = targetOnPage ? target : other;
        var view = new DashboardSnapshot(DateTimeOffset.UtcNow, "Shadow", true, false, null, null, null, [], [], [], null,
            [target, other], [], [], []) { SupportsIncidentHistory = true };
        var loc = TestLocalization.CzechStandard();
        var pending = new TaskCompletionSource<byte[]>();
        var requestedIds = new List<string>();
        var investigations = 0;

        byte[] Detail(ViewIncident row, string source) => AdminProtocol.Reply(true, "incident",
            new ViewIncidentDetail(row, incidentCode == "windows_bugcheck" ? "stop_code_classification_only" : "probable_cause_estimate", [new ViewEvidence(source, 1, now)], false));

        var controller = new DashboardController((payload, _) =>
        {
            var request = ViewProtocol.Parse(payload);
            switch (request.Command)
            {
                case "overview": return ValueTask.FromResult(AdminProtocol.Reply(true, "overview", view));
                case "history": return ValueTask.FromResult(AdminProtocol.Reply(true, "history", Array.Empty<ViewMetric>()));
                case "incident-page":
                    return ValueTask.FromResult(AdminProtocol.Reply(true, "incident-page", new ViewIncidentPage([listed], null)));
                case "investigate":
                    investigations++;
                    return ValueTask.FromResult(AdminProtocol.Reply(false, "view_request_rejected", null));
                case "incident":
                    requestedIds.Add(request.Body.GetProperty("incidentId").GetString()!);
                    return requestedIds.Count == 1 ? new ValueTask<byte[]>(pending.Task) : ValueTask.FromResult(response switch
                    {
                        "matching" => Detail(target, incidentCode == "windows_bugcheck" ? "target-evidence" : "service"),
                        "mismatched" => Detail(other, "wrong-evidence"),
                        _ => AdminProtocol.Reply(false, "view_request_rejected", null)
                    });
                default: throw new InvalidOperationException(request.Command);
            }
        });

        var window = new MainWindow(controller, loc);
        try
        {
            window.Show();
            Drain();
            var tabs = Assert.IsAssignableFrom<TabControl>(window.FindName("DashboardTabs"));
            TabItem Tab(DesktopRoute route) => tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, route));
            tabs.SelectedItem = Tab(DesktopRoute.Events);
            Drain();
            var grid = Assert.IsAssignableFrom<DataGrid>(window.FindName("IncidentsGrid"));
            grid.SelectedIndex = 0;
            Assert.Equal(new[] { listed.Id }, requestedIds);
            tabs.SelectedItem = Tab(DesktopRoute.Recommendations);
            Drain();

            var panel = Assert.IsAssignableFrom<StackPanel>(window.FindName("RecommendationsPanel"));
            var card = Assert.IsAssignableFrom<StackPanel>(Assert.Single(panel.Children.OfType<Border>()).Child);
            Assert.Single(card.Children.OfType<Button>()).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Drain();

            Assert.Same(Tab(DesktopRoute.Events), tabs.SelectedItem);
            Assert.Equal(new[] { listed.Id, target.Id }, requestedIds);
            Assert.Equal(0, investigations);
            if (targetOnPage) Assert.Equal(target.Id, Assert.IsType<ViewIncident>(grid.SelectedItem).Id);
            else Assert.Null(grid.SelectedItem);

            var detail = Assert.IsAssignableFrom<TextBox>(window.FindName("DetailText"));
            if (response == "matching")
            {
                if (incidentCode == "windows_bugcheck") Assert.Contains("target-evidence", detail.Text);
                else
                {
                    var stamp = now.ToUniversalTime().ToString("g", loc.Culture) + " UTC";
                    Assert.Contains(loc.Text("IncidentRecordedEvidenceWithoutInterpretedValue",
                        loc.Text("ProcessesAndServices"), stamp), detail.Text);
                    Assert.DoesNotContain("target-evidence", detail.Text);
                }
            }
            else Assert.Equal(loc.Text("DetailsAreUnavailable"), detail.Text);
            var latestText = detail.Text;
            pending.SetResult(Detail(listed, "late-evidence"));
            Drain();
            Assert.Equal(latestText, detail.Text);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task Service_recovery_readback_is_incident_bound_and_expires_in_plain_language() => StaTest.RunAsync(() =>
    {
        var now = DateTimeOffset.UtcNow;
        var incident = new ViewIncident(Guid.NewGuid().ToString("N"), "Escalated", "service_crash", 85, "High", now, 1)
            { CreatedAtUtc = now, UpdatedAtUtc = now, AffectedService = "HostAgent" };
        var view = new DashboardSnapshot(now, "Shadow", true, false, null, null, null, [], [], [], null,
            [incident], [], [], []) { SupportsIncidentHistory = true };
        var loc = TestLocalization.CzechStandard();
        var controller = new DashboardController((payload, _) =>
        {
            var request = ViewProtocol.Parse(payload);
            return ValueTask.FromResult(request.Command switch
            {
                "overview" => AdminProtocol.Reply(true, "overview", view),
                "history" => AdminProtocol.Reply(true, "history", Array.Empty<ViewMetric>()),
                "incident-page" => AdminProtocol.Reply(true, "incident-page", new ViewIncidentPage([incident], null)),
                "incident" => AdminProtocol.Reply(true, "incident", new ViewIncidentDetail(incident,
                    "probable_cause_estimate", [new ViewEvidence("eventlog.service-crash", 1, now)], false)),
                _ => AdminProtocol.Reply(false, "view_request_rejected", null)
            });
        });
        var window = new MainWindow(controller, loc);
        try
        {
            window.Show();
            Drain();
            var tabs = Assert.IsAssignableFrom<TabControl>(window.FindName("DashboardTabs"));
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, DesktopRoute.Events));
            Drain();
            var grid = Assert.IsAssignableFrom<DataGrid>(window.FindName("IncidentsGrid"));
            grid.SelectedIndex = 0;
            Drain();
            var detailText = Assert.IsAssignableFrom<TextBox>(window.FindName("DetailText"));
            var readbackField = typeof(MainWindow).GetField("_serviceRecoveryReadback", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var requestIdField = typeof(MainWindow).GetField("_serviceRecoveryExpectedRequestId", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var render = typeof(MainWindow).GetMethod("RenderDetail", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var completed = now.AddSeconds(-20);
            var requestId = Guid.NewGuid();
            requestIdField.SetValue(window, requestId);
            readbackField.SetValue(window, new ServiceRecoveryReadback(requestId, HelperOperation.StartService, incident.Id, "HostAgent", completed,
                completed.AddSeconds(1), true, true, ServiceRecoveryReadback.ServiceControllerSource));
            render.Invoke(window, null);
            Assert.Contains("Po požadavku na opravu", detailText.Text);
            Assert.Contains("Incident zůstává otevřený", detailText.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(ServiceRecoveryReadback.ServiceControllerSource, detailText.Text);

            requestIdField.SetValue(window, Guid.NewGuid());
            render.Invoke(window, null);
            Assert.Contains("už není aktuální", detailText.Text);
            requestIdField.SetValue(window, requestId);

            readbackField.SetValue(window, new ServiceRecoveryReadback(requestId, HelperOperation.StartService, incident.Id, "HostAgent", completed,
                now.Subtract(ServiceRecoveryReadback.MaximumAge).AddTicks(-1), true, true,
                ServiceRecoveryReadback.ServiceControllerSource));
            render.Invoke(window, null);
            Assert.Contains("už není aktuální", detailText.Text);
            Assert.Contains("incident zůstává otevřený", detailText.Text, StringComparison.OrdinalIgnoreCase);

            readbackField.SetValue(window, new ServiceRecoveryReadback(requestId, HelperOperation.StartService, incident.Id, "AnotherService", completed,
                now.AddSeconds(-1), true, true, ServiceRecoveryReadback.ServiceControllerSource));
            render.Invoke(window, null);
            Assert.DoesNotContain("Po požadavku na opravu", detailText.Text);

            var detailField = typeof(MainWindow).GetField("_selectedDetail", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var selectedDetail = Assert.IsType<ViewIncidentDetail>(detailField.GetValue(window));
            detailField.SetValue(window, selectedDetail with
            {
                ServiceConditionVerification = new ServiceConditionVerification(incident.Id, "HostAgent",
                    completed, now, ServiceConditionVerification.NotObserved, "condition_not_observed",
                    now.AddSeconds(-2), now.AddSeconds(-1), now.AddSeconds(-30), now.AddHours(-24), now.AddSeconds(-1))
            });
            render.Invoke(window, null);
            Assert.Contains(loc.Text("ServiceConditionNotObserved"), detailText.Text);
            Assert.Contains("incident zůstává otevřený", detailText.Text, StringComparison.OrdinalIgnoreCase);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(850, 620)]
    [InlineData(1280, 880)]
    public Task Incident_report_controls_remain_reachable_from_page_scroll(int width, int height) => StaTest.RunAsync(() =>
    {
        var now = DateTimeOffset.UtcNow;
        var snapshot = new DashboardSnapshot(now, "Shadow", true, false, null, null, null,
            [], [], [], null, [], [], [], []);
        var controller = new DashboardController((payload, _) => ValueTask.FromResult(
            ViewProtocol.Parse(payload).Command == "overview"
                ? AdminProtocol.Reply(true, "overview", snapshot)
                : AdminProtocol.Reply(true, "history", Array.Empty<ViewMetric>())));
        var window = new MainWindow(controller, TestLocalization.CzechStandard()) { Width = width, Height = height };
        try
        {
            window.Show();
            Drain();
            var tabs = Assert.IsAssignableFrom<TabControl>(window.FindName("DashboardTabs"));
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, DesktopRoute.Events));
            Drain();
            var scroll = Assert.IsType<ScrollViewer>(window.FindName("EventsPageScroll"));
            var report = Assert.IsType<IncidentReportCenterView>(window.FindName("IncidentReportCenterView"));
            foreach (var name in new[] { "BuildPreviewButton", "ChooseDestinationButton" })
            {
                var button = Assert.IsType<Button>(report.FindName(name));
                button.BringIntoView();
                Drain();
                var bounds = button.TransformToAncestor(scroll).TransformBounds(new Rect(button.RenderSize));
                Assert.True(button.ActualHeight > 0);
                Assert.True(bounds.Top >= -1 && bounds.Bottom <= scroll.ViewportHeight + 1,
                    $"{name} clipped at {width}x{height}: {bounds} / {scroll.ViewportHeight}");
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task History_only_incident_is_not_used_as_maintenance_action_scope() => StaTest.RunAsync(() =>
    {
        var now = DateTimeOffset.UtcNow;
        var historical = new ViewIncident(Guid.NewGuid().ToString("N"), "Resolved", "service_crash", 90, "High", now.AddHours(-2), 1)
            { CreatedAtUtc = now.AddHours(-2), UpdatedAtUtc = now.AddHours(-1) };
        var view = new DashboardSnapshot(now, "Confirmation", false, false, new(now, 10), new(now, 20), new(now, 60),
            [], [], [], 1, [], [], [], []) { SupportsIncidentHistory = true };
        var controller = new DashboardController((payload, _) =>
        {
            var request = ViewProtocol.Parse(payload);
            return ValueTask.FromResult(request.Command switch
            {
                "overview" => AdminProtocol.Reply(true, "overview", view),
                "history" => AdminProtocol.Reply(true, "history", Array.Empty<ViewMetric>()),
                "incident-page" => AdminProtocol.Reply(true, "incident-page", new ViewIncidentPage([historical], null)),
                _ => AdminProtocol.Reply(false, "view_request_rejected", null)
            });
        });
        var localization = TestLocalization.Czech();
        var window = new MainWindow(controller, localization);
        try
        {
            window.Show();
            Drain();
            var tabs = Assert.IsAssignableFrom<TabControl>(window.FindName("DashboardTabs"));
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(tab => Equals(tab.Tag, DesktopRoute.Events));
            var grid = Assert.IsAssignableFrom<DataGrid>(window.FindName("IncidentsGrid"));
            PumpUntil(() => grid.Items.Count == 1 && grid.Items[0] is ViewIncident { Id: var id } && id == historical.Id);
            grid.SelectedIndex = 0;
            var summary = Assert.IsAssignableFrom<TextBlock>(window.FindName("OperationIncidentSummary"));
            PumpUntil(() => summary.Text == localization.Text("HistoricalIncidentCannotPrepareAction"));
            Assert.DoesNotContain(localization.Text("NoIncidentSelected"), summary.Text, StringComparison.Ordinal);
            Assert.False(Assert.IsAssignableFrom<Button>(window.FindName("OperationButton")).IsEnabled);
        }
        finally { window.Close(); }
    });

    private static void Drain() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static void PumpUntil(Func<bool> condition,Func<string>? diagnostics=null)
    {
        var deadline=DateTime.UtcNow.AddSeconds(5);
        while(!condition())
        {
            if(DateTime.UtcNow>=deadline)throw new TimeoutException($"The expected incident evidence UI did not appear. {diagnostics?.Invoke()}");
            var frame=new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background,new Action(()=>frame.Continue=false));
            Dispatcher.PushFrame(frame);
        }
    }
}

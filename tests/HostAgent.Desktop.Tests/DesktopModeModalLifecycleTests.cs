using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using HostAgent.Core.Dashboard;
using HostAgent.Desktop;
using HostAgent.Infrastructure.Administration;
using HostAgent.Infrastructure.Dashboard;
using Xunit;

namespace HostAgent.Desktop.Tests;

public sealed class DesktopModeModalLifecycleTests
{
    [Fact]
    public async Task Developer_consent_modal_accept_cancel_and_owner_close_are_consistent()
    {
        await StaTest.RunAsync(RunLifecycle, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Reentrant_developer_request_does_not_stack_a_second_consent_dialog()
    {
        await StaTest.RunAsync(RunReentrantRequest, TimeSpan.FromSeconds(10));
    }

    private static void RunReentrantRequest()
    {
        var localization=TestLocalization.CzechStandard();
        var owner=new MainWindow(
            new DashboardController((_,_)=>ValueTask.FromResult(AdminProtocol.Reply(false,"unavailable"))),
            localization,null,_=>new WindowsInventory([]));
        owner.Show();
        var outerTimer=new DispatcherTimer(DispatcherPriority.Normal){Interval=TimeSpan.FromMilliseconds(20)};
        var nestedConfirmTimer=new DispatcherTimer(DispatcherPriority.Normal){Interval=TimeSpan.FromMilliseconds(20)};
        var nestedResult=true;
        var nestedDialogCount=-1;
        var nestedDialogWasOpened=false;
        outerTimer.Tick+=(_,_)=>
        {
            outerTimer.Stop();
            var outerDialog=owner.OwnedWindows.Cast<Window>().Single(w=>w.IsVisible);
            nestedConfirmTimer.Tick+=(_,_)=>
            {
                var visible=owner.OwnedWindows.Cast<Window>().Where(w=>w.IsVisible).ToArray();
                var nested=visible.SingleOrDefault(w=>!ReferenceEquals(w,outerDialog));
                if(nested is null)return;
                nestedConfirmTimer.Stop();
                nestedDialogWasOpened=true;
                ClickDialogButton(nested,localization.Text("Confirm"));
            };
            nestedConfirmTimer.Start();
            nestedResult=owner.RequestDesktopMode(DesktopMode.Developer);
            nestedConfirmTimer.Stop();
            nestedDialogCount=owner.OwnedWindows.Cast<Window>().Count(w=>w.IsVisible);
            ClickDialogButton(outerDialog,localization.Text("Cancel"));
        };
        outerTimer.Start();
        bool outerResult;
        try { outerResult=owner.RequestDesktopMode(DesktopMode.Developer); }
        finally { outerTimer.Stop(); nestedConfirmTimer.Stop(); owner.Close(); }

        Assert.False(outerResult);
        Assert.False(nestedResult);
        Assert.False(nestedDialogWasOpened);
        Assert.Equal(1,nestedDialogCount);
        Assert.DoesNotContain(owner.OwnedWindows.Cast<Window>(),window=>window.IsVisible);
        Assert.Equal(DesktopMode.Standard,owner.CurrentDesktopMode);
        Assert.Equal(DesktopMode.Standard,localization.ReadDesktopMode());
    }

    private static void RunLifecycle()
    {
        var localization = TestLocalization.CzechStandard();
        var window = new MainWindow(
            new DashboardController((_, _) => ValueTask.FromResult(AdminProtocol.Reply(false, "unavailable"))),
            localization, null, _ => new WindowsInventory([]));
        window.Show();
        try
        {
            var modeButton = Assert.IsType<Button>(window.FindName("DesktopModeButton"));
            Assert.True(modeButton.Focus());

            var first = RunConsent(window, modeButton, localization.Text("Cancel"));
            Assert.False(first.IsVisible);
            Assert.True(window.IsEnabled);
            Assert.Equal(DesktopMode.Standard, window.CurrentDesktopMode);
            Assert.Equal(DesktopMode.Standard, localization.ReadDesktopMode());
            Assert.Same(modeButton, Keyboard.FocusedElement);

            Assert.True(modeButton.Focus());
            var second = RunConsent(window, modeButton, localization.Text("Confirm"));
            Assert.NotSame(first, second);
            Assert.False(second.IsVisible);
            Assert.True(window.IsEnabled);
            Assert.Equal(DesktopMode.Developer, window.CurrentDesktopMode);
            Assert.Equal(DesktopMode.Developer, localization.ReadDesktopMode());
            Assert.Same(modeButton, Keyboard.FocusedElement);

            var visibleDialogs = window.OwnedWindows.Cast<Window>().Count(dialog => dialog.IsVisible);
            Assert.True(window.RequestDesktopMode(DesktopMode.Developer));
            Assert.Equal(visibleDialogs, window.OwnedWindows.Cast<Window>().Count(dialog => dialog.IsVisible));
            Assert.Equal(DesktopMode.Developer, window.CurrentDesktopMode);

            modeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.DoesNotContain(window.OwnedWindows.Cast<Window>(), w => w.IsVisible);
            Assert.Equal(DesktopMode.Standard, window.CurrentDesktopMode);
            Assert.Equal(DesktopMode.Standard, localization.ReadDesktopMode());
        }
        finally { window.Close(); }

        var closeLocalization = TestLocalization.CzechStandard();
        var owner = new MainWindow(
            new DashboardController((_, _) => ValueTask.FromResult(AdminProtocol.Reply(false, "unavailable"))),
            closeLocalization, null, _ => new WindowsInventory([]));
        owner.Show();
        var closeTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(20) };
        var closeTick = false;
        var closeDialogFound = false;
        var closeEvent = false;
        closeTimer.Tick += (_, _) =>
        {
            closeTimer.Stop();
            closeTick = true;
            var dialog = owner.OwnedWindows.Cast<Window>().SingleOrDefault(w => w.IsVisible);
            if (dialog is null) { owner.Close(); return; }
            closeDialogFound = true;
            dialog.Closed += (_, _) => closeEvent = true;
            owner.Close();
        };
        closeTimer.Start();
        bool result;
        try { result = owner.RequestDesktopMode(DesktopMode.Developer); }
        finally { closeTimer.Stop(); }
        Assert.False(result);
        Assert.True(closeTick);
        Assert.True(closeDialogFound);
        Assert.True(closeEvent);
        Assert.False(owner.IsVisible);
        Assert.Equal(DesktopMode.Standard, owner.CurrentDesktopMode);
        Assert.Equal(DesktopMode.Standard, closeLocalization.ReadDesktopMode());
    }

    private static Window RunConsent(MainWindow owner, Button button, string choice)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(20) };
        var ticks = 0;
        var found = false;
        var closed = false;
        DesktopMode? modeWhenClosed = null;
        Window? dialog = null;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            ticks++;
            dialog = owner.OwnedWindows.Cast<Window>().SingleOrDefault(w => w.IsVisible && ReferenceEquals(w.Owner, owner));
            if (dialog is null && ticks < 20) return;
            if (dialog is null) { owner.Close(); return; }
            found = true;
            dialog.Closed += (_, _) => { closed = true; modeWhenClosed = owner.Localization.ReadDesktopMode(); };
            var target = Descendants(dialog).OfType<Button>().SingleOrDefault(b => Equals(b.Content, choice));
            if (target is null) { timer.Stop(); dialog.Close(); return; }
            var peer = new ButtonAutomationPeer(target);
            Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke)).Invoke();
        };
        timer.Start();
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        timer.Stop();
        Assert.True(ticks > 0);
        Assert.True(found);
        Assert.True(closed);
        Assert.Equal(DesktopMode.Standard, modeWhenClosed);
        Assert.NotNull(dialog);
        return dialog;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }

    private static void ClickDialogButton(Window dialog,string label)
    {
        var target=Descendants(dialog).OfType<Button>().Single(button=>Equals(button.Content,label));
        var peer=new ButtonAutomationPeer(target);
        Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }
}


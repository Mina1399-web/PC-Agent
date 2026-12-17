using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;

namespace HostAgent.Desktop;

public partial class HardwareInventoryView : UserControl
{
    public event EventHandler? ReadRequested;
    internal Button ReadButtonElement => ReadButton;
    internal TextBox CurrentTextElement => CurrentText;
    internal Expander HistoryExpanderElement => HistoryExpander;
    internal TextBox HistoryTextElement => HistoryText;

    public HardwareInventoryView() => InitializeComponent();

    internal void FocusReadButton() => ReadButton.Focus();

    internal void Present(string current, string history, string historyHeader, bool loading, bool hasHistory)
    {
        CurrentText.Text = current;
        HistoryText.Text = history;
        HistoryExpander.Header = historyHeader;
        HistoryExpander.Visibility = hasHistory ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(HistoryExpander, historyHeader);
        ReadButton.IsEnabled = !loading;
    }

    private void ReadClick(object sender, RoutedEventArgs e) => ReadRequested?.Invoke(this, EventArgs.Empty);
}

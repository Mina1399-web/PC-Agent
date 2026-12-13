using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using HostAgent.Core.Models.Inventory;
using HostAgent.Infrastructure.Collectors;

namespace HostAgent.Desktop;

public partial class MainWindow
{
    private static readonly (string Id, string Label)[] InventoryCategories =
    [
        ("cpu", "Processor"), ("topology", "HardwareInventoryTopology"),
        ("board", "HardwareInventoryBoard"), ("bios", "HardwareInventoryBios"),
        ("firmware", "HardwareInventoryFirmware"), ("memory", "RAM"), ("gpu", "HardwareInventoryGpu")
    ];

    private readonly Dictionary<string, HardwareInventoryCategory?> _hardwareInventory = new();
    private bool _hardwareInventoryLoading;

    private async void ReadHardwareInventoryClick(object sender, RoutedEventArgs e)
        => await LoadHardwareInventory();

    private async Task LoadHardwareInventory()
    {
        // Leave the button focusable while reading so keyboard focus does not move.
        if (_hardwareInventoryLoading || _closing.IsCancellationRequested) return;
        _hardwareInventoryLoading = true;
        RenderHardwareInventory();
        try
        {
            var results = new Dictionary<string, HardwareInventoryCategory?>();
            foreach (var (category, _) in InventoryCategories)
            {
                _closing.Token.ThrowIfCancellationRequested();
                var result = await _controller.ReadAsync<HardwareInventoryCategory>(
                    "hardware-inventory", new { category }, _closing.Token);
                results[category] = IsInventoryResponse(category, result) ? result : null;
            }
            _closing.Token.ThrowIfCancellationRequested();
            foreach (var pair in results) _hardwareInventory[pair.Key] = pair.Value;
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested) { }
        finally
        {
            _hardwareInventoryLoading = false;
            if (!_closing.IsCancellationRequested) RenderHardwareInventory();
        }
    }

    private static bool IsInventoryResponse(string category, HardwareInventoryCategory? response)
        => response is { Evidence: not null,
            Current.Count: <= WindowsHardwareInventory.MaximumItems,
            Prior.Count: <= WindowsHardwareInventory.MaximumItems }
            && response.Category == category
            && response.Evidence.Source == HardwareInventorySources.ForCategory(category)
            && response.PriorOmitted >= 0
            && response.PriorOmitted <= WindowsHardwareInventory.MaximumItems - response.Prior.Count
            && response.Current.All(HasInventoryFields)
            && response.Prior.All(HasInventoryFields);

    private static bool HasInventoryFields(InventoryItem? item)
        => item is { Fields.Count: <= 3, SlotEvidence: not null } &&
            item.Fields.All(field => field is { Evidence: not null });

    private void RenderHardwareInventory()
    {
        if (HardwareInventoryText is null) return;
        var now = DateTimeOffset.UtcNow;
        var currentLines = new List<string>();
        var historyLines = new List<string>();
        var historyCount = 0;
        if (_hardwareInventoryLoading) currentLines.Add(T("HardwareInventoryLoading"));
        else if (_hardwareInventory.Count == 0) currentLines.Add(T("HardwareInventoryPrompt"));
        else
        {
            foreach (var (category, label) in InventoryCategories)
            {
                if (currentLines.Count > 0) currentLines.Add("");
                currentLines.Add(T(label));
                if (_hardwareInventory[category] is not { } report)
                {
                    currentLines.Add(T("DataTrustUnavailable"));
                    continue;
                }

                var evidence = CurrentInventoryEvidence(report.Evidence, now);
                currentLines.Add(DescribeInventoryEvidence(evidence));
                if (category == "gpu" && (report.Current.Count > 0 || report.Prior.Count > 0))
                    currentLines.Add(T("HardwareInventoryGpuPhysicalUnknown"));
                if (evidence.Status is "available" or "partial")
                    AppendInventoryItems(currentLines, category, report.Current, report.Evidence, now, historical: false);
                if (report.Prior.Count > 0 || evidence.Status == "stale" && report.Current.Count > 0
                    || report.PriorOmitted > 0)
                {
                    if (historyLines.Count > 0) historyLines.Add("");
                    historyLines.Add(T(label));
                    historyLines.Add(T("HardwareInventoryPrior"));
                    if (evidence.Status == "stale")
                    {
                        AppendInventoryItems(historyLines, category, report.Current, report.Evidence, now, historical: true);
                        historyCount += report.Current.Count;
                    }
                    AppendInventoryItems(historyLines, category, report.Prior, report.Evidence, now, historical: true);
                    if (report.PriorOmitted > 0) historyLines.Add(T("HardwareInventoryPriorOmitted", report.PriorOmitted));
                    historyCount += report.Prior.Count + report.PriorOmitted;
                }
            }
        }
        var currentText = string.Join(Environment.NewLine, currentLines);
        if (HardwareInventoryText.Text != currentText) HardwareInventoryText.Text = currentText;
        var historyText = string.Join(Environment.NewLine, historyLines);
        if (HardwareInventoryHistoryText.Text != historyText) HardwareInventoryHistoryText.Text = historyText;
        var hasHistory = historyCount > 0;
        HardwareInventoryHistoryExpander.Visibility = hasHistory ? Visibility.Visible : Visibility.Collapsed;
        if (hasHistory)
        {
            var historyHeader = T("HardwareInventoryHistoryHeader", historyCount);
            HardwareInventoryHistoryExpander.Header = historyHeader;
            System.Windows.Automation.AutomationProperties.SetName(HardwareInventoryHistoryExpander, historyHeader);
        }
    }

    // Match the inventory cache window, which is longer than live telemetry freshness.
    private static InventoryEvidence CurrentInventoryEvidence(InventoryEvidence evidence, DateTimeOffset now)
    {
        if (evidence.Status is not ("available" or "partial")) return evidence;
        if (evidence.AtUtc is not { } at || at > now)
            return evidence with { Status = "unknown", Reason = "invalid_sample_time" };
        return now - at > TimeSpan.FromHours(2)
            ? evidence with { Status = "stale", Reason = "sample_expired" }
            : evidence;
    }

    private string DescribeInventoryEvidence(InventoryEvidence evidence)
    {
        var reasonKey = evidence.Reason switch
        {
            "waiting_for_sample" => "HardwareInventoryWaiting",
            "no_reported_items" => "HardwareInventoryNoItems",
            "enumeration_limit" => "HardwareInventoryLimit",
            "missing_or_placeholder" => "HardwareInventoryMissingField",
            "invalid_sample_time" => "HardwareInventoryInvalidTime",
            "topology_requires_64bit" => "HardwareInventoryTopologyNeeds64Bit",
            "slot_collision" => "HardwareInventorySlotCollision",
            "slot_unidentified" => "HardwareInventorySlotUnidentified",
            "read_timeout" => "NetDetailTimeout",
            _ => null
        };
        var description = DataTrustDisplay.Describe(Localization,
            new(evidence.Source, evidence.AtUtc, evidence.Status, reasonKey is null ? evidence.Reason : null));
        return reasonKey is null ? description : T(reasonKey) + Environment.NewLine + description;
    }

    private void AppendInventoryItems(List<string> lines, string category, IReadOnlyList<InventoryItem> items,
        InventoryEvidence categoryEvidence, DateTimeOffset now, bool historical)
    {
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            lines.Add(T("HardwareInventoryEntry", i + 1));
            if (item.SlotEvidence.Reason is "slot_collision" or "slot_unidentified" or "enumeration_limit")
                lines.Add(DescribeInventoryEvidence(item.SlotEvidence));
            foreach (var field in item.Fields)
            {
                if (category == "gpu" && field.Name is not ("name" or "pnp_enumeration")) continue;
                var label = field.Name switch
                {
                    "name" => "HardwareInventoryModel",
                    "pnp_enumeration" when category == "gpu" => "HardwareInventoryGpuEnumeration",
                    "manufacturer" => "HardwareInventoryManufacturer",
                    "wmi_core_count" => "HardwareInventoryWmiCores",
                    "active_core_count" => "HardwareInventoryActiveCores",
                    "active_logical_processor_count" => "HardwareInventoryLogical",
                    "product" => "HardwareInventoryProduct",
                    "version" => "HardwareInventoryVersion",
                    "smbios_bios_version" => "HardwareInventoryVersion",
                    "boot_firmware_type" => "HardwareInventoryBootType",
                    "capacity_bytes" => "HardwareInventoryCapacity",
                    "configured_clock_mhz_reported" => "HardwareInventoryClock",
                    "smbios_type_code" => "HardwareInventoryMemoryType",
                    _ => null
                };
                if (label is null) continue;
                var state = historical ? field.Evidence : CurrentInventoryEvidence(field.Evidence, now);
                var canShow = state.Status == "available" && state.AtUtc is { } at && at <= now;
                var value = canShow ? FormatInventoryValue(category, field) : null;
                lines.Add(T("HardwareInventoryField", T(label), value ?? T("DataTrustUnknown")));
                if (historical || state != categoryEvidence || value is null)
                    lines.Add(DescribeInventoryEvidence(state));
            }
        }
    }

    private string? FormatInventoryValue(string category, InventoryField field)
    {
        if (category == "gpu")
        {
            if (field.Name == "name")
                return field.Text is { Length: > 0 and <= 64 } name && !name.Contains('\\') && !name.Any(char.IsControl)
                    ? name : null;

            return field.Text switch
            {
                "software_enumerated" => T("HardwareInventoryGpuSoftware"),
                "root_enumerated" => T("HardwareInventoryGpuRoot"),
                "pci_enumerated" => T("HardwareInventoryGpuPci"),
                "other_enumerator" => T("HardwareInventoryGpuOther"),
                _ => null
            };
        }
        if (field.Name == "boot_firmware_type")
        {
            return field.Text switch { "bios" => "BIOS", "uefi" => "UEFI", _ => null };
        }
        if (field.Number is { } number && number > 0)
        {
            return field.Name switch
            {
                "capacity_bytes" => T("HardwareInventoryGiB", number / 1073741824d),
                "configured_clock_mhz_reported" => T("HardwareInventoryMHz", number),
                _ => number.ToString("N0", Localization.Culture)
            };
        }
        return field.Text is { Length: > 0 and <= 64 } && !field.Text.Any(char.IsControl) ? field.Text : null;
    }
}

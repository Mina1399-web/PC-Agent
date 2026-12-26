using HostAgent.DeviceControlCenter.Localization;
using HostAgent.DeviceControlCenter.Models;

namespace DeviceControlCenter.Demo;

public sealed class DeviceCardItem
{
    public required DeviceRecord Record { get; init; }

    public required string Id { get; init; }

    public required string Name { get; init; }

    public required string Subtitle { get; init; }

    public required string StatusText { get; init; }

    public required DeviceStatus Status { get; init; }

    public required IReadOnlyList<string> SummaryLines { get; init; }

    public required IReadOnlyList<DeviceDetailLine> Details { get; init; }

    public required IReadOnlyList<string> Issues { get; init; }

    public string SearchText => string.Join(
        ' ',
        new[] { Name, Subtitle, Id, StatusText }
            .Concat(SummaryLines)
            .Concat(Issues)
            .Concat(Details.SelectMany(line => new[] { line.Label, line.Value })));
}

public sealed record DeviceDetailLine(string Label, string Value);

public sealed record ComboOption<T>(T Value, string Label);

public sealed record CardViewModel(
    string SectionCode,
    string Title,
    string StatusText,
    DeviceStatus Status,
    int DeviceCount,
    int ProblemCount,
    IReadOnlyList<string> Issues);

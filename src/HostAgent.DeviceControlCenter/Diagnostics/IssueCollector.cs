using HostAgent.DeviceControlCenter.Models;

namespace HostAgent.DeviceControlCenter.Diagnostics;

internal sealed class IssueCollector
{
    private readonly List<DeviceIssue> issues = [];

    public IssueCollector()
    {
    }

    public IssueCollector(IEnumerable<DeviceIssue> initial)
    {
        foreach (var issue in initial)
        {
            Add(issue);
        }
    }

    public void Add(DeviceIssue issue)
    {
        if (issues.Any(existing => existing.Code == issue.Code &&
                existing.TargetId == issue.TargetId &&
                existing.Severity == issue.Severity &&
                existing.IsBlocking == issue.IsBlocking))
        {
            return;
        }

        issues.Add(issue);
    }

    public void Add(string code, IssueSeverity severity, string? targetId = null, bool isBlocking = false) =>
        Add(new DeviceIssue(code, severity, targetId, isBlocking));

    public IReadOnlyList<DeviceIssue> ToList() => issues.AsReadOnly();
}

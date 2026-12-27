using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace HostAgent.AutomationCenter;

public static class SimulationFingerprint
{
    public static string ForEvidence(EvidenceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var builder = new StringBuilder();
        Append(builder, "snapshot", snapshot.SnapshotId);
        Append(builder, "target", snapshot.Target?.Id);
        Append(builder, "kind", snapshot.Target?.Kind);
        Append(builder, "captured", snapshot.CapturedAtUtc.UtcTicks.ToString(CultureInfo.InvariantCulture));
        if (!snapshot.Items.IsDefault)
        {
            foreach (var item in snapshot.Items.OrderBy(item => item?.Id ?? string.Empty, StringComparer.Ordinal))
            {
                if (item is null)
                {
                    continue;
                }

                Append(builder, "item", item.Id);
                Append(builder, "target", item.TargetId);
                Append(builder, "source", item.Source);
                Append(builder, "type", item.Type);
                Append(builder, "status", item.Status);
                Append(builder, "measured", item.MeasuredAtUtc.UtcTicks.ToString(CultureInfo.InvariantCulture));
                Append(builder, "number", item.NumericValue?.ToString("R", CultureInfo.InvariantCulture));
                Append(builder, "flag", item.BooleanValue?.ToString());
                Append(builder, "code", item.Code);
            }
        }

        return Hash(builder.ToString());
    }

    public static string ForConfiguration(RuleConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var builder = new StringBuilder();
        Append(builder, "rule", configuration.RuleId);
        Append(builder, "enabled", configuration.Enabled);
        Append(builder, "primary", configuration.PrimaryThreshold.ToString("R", CultureInfo.InvariantCulture));
        Append(builder, "secondary", configuration.SecondaryThreshold.ToString("R", CultureInfo.InvariantCulture));
        Append(builder, "maxAge", configuration.MaxEvidenceAge.Ticks.ToString(CultureInfo.InvariantCulture));
        Append(builder, "cooldown", configuration.Cooldown.Ticks.ToString(CultureInfo.InvariantCulture));
        Append(builder, "attempts", configuration.MaxAttemptsPerWindow.ToString(CultureInfo.InvariantCulture));
        Append(builder, "executions", configuration.MaxExecutionsPerWindow.ToString(CultureInfo.InvariantCulture));
        Append(builder, "rateWindow", configuration.RateWindow.Ticks.ToString(CultureInfo.InvariantCulture));
        Append(builder, "previewLifetime", configuration.PreviewLifetime.Ticks.ToString(CultureInfo.InvariantCulture));
        return Hash(builder.ToString());
    }

    private static void Append(StringBuilder builder, string name, object? value)
    {
        builder.Append(name).Append('=').Append(value).Append(';');
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

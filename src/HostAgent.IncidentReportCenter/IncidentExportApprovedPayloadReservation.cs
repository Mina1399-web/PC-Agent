using System.Runtime.CompilerServices;

namespace HostAgent.IncidentReportCenter;

internal static class IncidentExportApprovedPayloadReservation
{
    private static readonly object Gate = new();
    private static readonly ConditionalWeakTable<IncidentExportApprovedPayload, object> Reservations = new();

    internal static bool TryReserve(IncidentExportApprovedPayload payload)
    {
        lock (Gate)
        {
            if (Reservations.TryGetValue(payload, out _))
                return false;
            Reservations.Add(payload, new object());
            return true;
        }
    }
}

using HostAgent.Core.Models.Inventory;

namespace HostAgent.Core.Contracts;

/// <summary>Provides the latest bounded Windows PnP report to the diagnostic cycle.</summary>
public interface IDeviceHealthEvidenceSource
{
    DeviceHealthReport Read(DateTimeOffset nowUtc);
}

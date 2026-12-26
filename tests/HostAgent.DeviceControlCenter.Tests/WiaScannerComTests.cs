using System.Collections;
using System.Runtime.InteropServices;
using HostAgent.DeviceControlCenter.Providers.Live;
using Xunit;

namespace HostAgent.DeviceControlCenter.Tests;

public sealed class WiaScannerComTests
{
    [Fact]
    public void ReadWiaScannersFromManager_ReadsDeviceIdAndProperties_AndDisposesEnumerator()
    {
        var infos = new FakeWiaDeviceInfos(
        [
            new FakeWiaDevice(2, "camera-1", null),
            new FakeWiaDevice(1, "wia-device-a", new FakeWiaProperties(new FakeWiaProperty("Name", 7, "Flatbed A"))),
            new FakeWiaDevice(1, "wia-device-b", null),
            new FakeWiaDevice(1, " ", null),
        ]);
        var manager = new FakeWiaManager(infos);

        var scanners = WindowsPrinterProvider.ReadWiaScannersFromManager(
            manager,
            TestSnapshots.MeasuredAt,
            CancellationToken.None,
            out var limitation,
            out var issue);

        Assert.Equal(2, scanners.Length);
        Assert.Equal("wia-device-a", scanners[0].Identity.StableId);
        Assert.Equal("wia-device-a|Flatbed A", scanners[0].IdentityFingerprint);
        Assert.Equal("Flatbed A", scanners[0].DisplayName);
        Assert.Equal("wia-device-b", scanners[1].Identity.StableId);
        Assert.Equal("Scanner", scanners[1].DisplayName);
        Assert.Equal("scanner_identity_unavailable", limitation);
        Assert.Null(issue);
        Assert.Equal(1, infos.EnumeratorCount);
        Assert.True(infos.EnumeratorDisposed);
    }

    [Fact]
    public void ReadWiaScannersFromManager_Cancellation_DisposesEnumerator()
    {
        using var source = new CancellationTokenSource();
        var infos = new FakeWiaDeviceInfos(
        [
            new FakeWiaDevice(1, "wia-device-a", new FakeWiaProperties(new FakeWiaProperty("Name", 7, "Flatbed"))),
            new FakeWiaDevice(1, "wia-device-b", null),
        ])
        {
            OnMoveNext = index =>
            {
                if (index == 1)
                {
                    source.Cancel();
                }
            },
        };
        var manager = new FakeWiaManager(infos);

        Assert.Throws<OperationCanceledException>(() =>
            WindowsPrinterProvider.ReadWiaScannersFromManager(
                manager,
                TestSnapshots.MeasuredAt,
                source.Token,
                out _,
                out _));
        Assert.True(infos.EnumeratorDisposed);
    }

    [Fact]
    public void ReadWiaScannersFromManager_ItemFailure_IsPartial_AndDisposesEnumerator()
    {
        var infos = new FakeWiaDeviceInfos(
        [
            new ThrowingWiaDevice(),
            new FakeWiaDevice(1, "wia-device-b", new FakeWiaProperties(new FakeWiaProperty("Name", 7, "Flatbed B"))),
        ]);
        var manager = new FakeWiaManager(infos);

        var scanners = WindowsPrinterProvider.ReadWiaScannersFromManager(
            manager,
            TestSnapshots.MeasuredAt,
            CancellationToken.None,
            out var limitation,
            out var issue);

        Assert.Single(scanners);
        Assert.Equal("wia-device-b", scanners[0].Identity.StableId);
        Assert.Equal("Flatbed B", scanners[0].DisplayName);
        Assert.Equal("scanner_partial", limitation);
        Assert.Null(issue);
        Assert.True(infos.EnumeratorDisposed);
    }

    [Fact]
    public void ReleaseWiaComObject_FinalReleasesOwnedComInstance()
    {
        var type = Type.GetTypeFromProgID("Scripting.Dictionary");
        if (type is null)
        {
            return;
        }

        var comObject = Activator.CreateInstance(type)
            ?? throw new InvalidOperationException("Test COM instance could not be created.");
        Assert.True(Marshal.IsComObject(comObject));

        WindowsPrinterProvider.ReleaseWiaComObject(comObject);

        Assert.Throws<InvalidComObjectException>(() => Marshal.GetIUnknownForObject(comObject));
        WindowsPrinterProvider.ReleaseWiaComObject(comObject);
        WindowsPrinterProvider.ReleaseWiaComObject(null);
        WindowsPrinterProvider.ReleaseWiaComObject(new object());
    }
}

public sealed class FakeWiaManager
{
    public FakeWiaManager(FakeWiaDeviceInfos deviceInfos) => DeviceInfos = deviceInfos;

    public FakeWiaDeviceInfos DeviceInfos { get; }
}

public sealed class FakeWiaDeviceInfos : IEnumerable
{
    private readonly IReadOnlyList<object?> items;

    public FakeWiaDeviceInfos(IReadOnlyList<object?> items) => this.items = items;

    public int EnumeratorCount { get; private set; }

    public bool EnumeratorDisposed { get; private set; }

    public Action<int>? OnMoveNext { get; set; }

    public IEnumerator GetEnumerator()
    {
        EnumeratorCount++;
        return new FakeWiaEnumerator(this, items);
    }

    internal void RaiseMoveNext(int index) => OnMoveNext?.Invoke(index);

    internal void MarkDisposed() => EnumeratorDisposed = true;
}

public sealed class FakeWiaEnumerator : IEnumerator, IDisposable
{
    private readonly FakeWiaDeviceInfos owner;
    private readonly IReadOnlyList<object?> items;
    private int index = -1;

    public FakeWiaEnumerator(FakeWiaDeviceInfos owner, IReadOnlyList<object?> items)
    {
        this.owner = owner;
        this.items = items;
    }

    public object? Current => index >= 0 && index < items.Count ? items[index] : null;

    public bool MoveNext()
    {
        index++;
        owner.RaiseMoveNext(index);
        return index < items.Count;
    }

    public void Reset() => index = -1;

    public void Dispose() => owner.MarkDisposed();
}

public sealed class FakeWiaDevice
{
    public FakeWiaDevice(int type, string? deviceId, FakeWiaProperties? properties)
    {
        Type = type;
        DeviceID = deviceId;
        Properties = properties;
    }

    public int Type { get; }

    public string? DeviceID { get; }

    public FakeWiaProperties? Properties { get; }
}

public sealed class ThrowingWiaDevice
{
    public int Type => throw new InvalidOperationException("Simulated WIA item failure.");

    public string? DeviceID => null;

    public object? Properties => null;
}

public sealed class FakeWiaProperties
{
    private readonly IReadOnlyList<FakeWiaProperty> properties;

    public FakeWiaProperties(params FakeWiaProperty[] properties) => this.properties = properties;

    public int Count => properties.Count;

    public FakeWiaProperty? this[object key]
    {
        get
        {
            if (key is int index)
            {
                return index >= 1 && index <= properties.Count ? properties[index - 1] : null;
            }

            if (key is string name)
            {
                return properties.FirstOrDefault(property =>
                    string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(property.PropertyID.ToString(), name, StringComparison.Ordinal));
            }

            return null;
        }
    }
}

public sealed class FakeWiaProperty
{
    public FakeWiaProperty(string name, int propertyId, object? value)
    {
        Name = name;
        PropertyID = propertyId;
        Value = value;
    }

    public string Name { get; }

    public int PropertyID { get; }

    public object? Value { get; }
}

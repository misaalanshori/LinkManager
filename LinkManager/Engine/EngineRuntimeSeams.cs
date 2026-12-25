using System.Net;
using System.Net.NetworkInformation;
using LinkManager.Network;

namespace LinkManager.Engine;

internal readonly record struct ResolvedAdapterInfo(
    string? CurrentIp,
    string? InterfaceName,
    int InterfaceIndex,
    IReadOnlyList<IPAddress> DnsServers);

internal interface IAdapterRuntime
{
    ResolvedAdapterInfo Resolve(string identifier);
}

internal interface IConnectivityProber
{
    Task<bool> CheckConnectivity(
        string sourceIp,
        int interfaceIndex = -1,
        IReadOnlyList<IPAddress>? dnsServers = null,
        CancellationToken ct = default);
}

internal interface IMetricController
{
    Task SetMetricDual(int interfaceIndex, int metric, CancellationToken ct = default);
    Task ResetToAutomatic(int interfaceIndex, CancellationToken ct = default);
}

internal interface INetworkChangeSource : IDisposable
{
    event Action? NetworkChanged;
}

internal sealed class DefaultAdapterRuntime : IAdapterRuntime
{
    public static readonly DefaultAdapterRuntime Instance = new();

    public ResolvedAdapterInfo Resolve(string identifier)
    {
        var iface = AdapterResolver.ResolveInterface(identifier);
        var ip = AdapterResolver.ResolveIp(identifier, iface);
        var ifIndex = AdapterResolver.GetIpv4InterfaceIndex(iface);
        var dns = AdapterResolver.GetIpv4DnsServers(iface);
        return new ResolvedAdapterInfo(ip, iface?.Name, ifIndex, dns);
    }
}

internal sealed class DefaultMetricController : IMetricController
{
    public static readonly DefaultMetricController Instance = new();

    public Task SetMetricDual(int interfaceIndex, int metric, CancellationToken ct = default)
        => MetricManager.SetMetricDual(interfaceIndex, metric, ct);

    public Task ResetToAutomatic(int interfaceIndex, CancellationToken ct = default)
        => MetricManager.ResetToAutomatic(interfaceIndex, ct);
}

internal sealed class SystemNetworkChangeSource : INetworkChangeSource
{
    public event Action? NetworkChanged;
    private bool _disposed;

    public SystemNetworkChangeSource()
    {
        NetworkChange.NetworkAddressChanged += OnChanged;
        NetworkChange.NetworkAvailabilityChanged += OnChanged;
    }

    private void OnChanged(object? sender, EventArgs e)
    {
        if (!_disposed)
            NetworkChanged?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NetworkChange.NetworkAddressChanged -= OnChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnChanged;
    }
}

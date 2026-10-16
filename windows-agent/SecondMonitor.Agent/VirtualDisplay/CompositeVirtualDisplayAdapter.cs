namespace SecondMonitor.Agent.VirtualDisplay;

public sealed class CompositeVirtualDisplayAdapter : IVirtualDisplayDriverAdapter
{
    private readonly IReadOnlyList<IVirtualDisplayDriverAdapter> _adapters;
    private IVirtualDisplayDriverAdapter? _activeBackend;

    public CompositeVirtualDisplayAdapter(IReadOnlyList<IVirtualDisplayDriverAdapter>? adapters = null)
    {
        _adapters = adapters is { Count: > 0 }
            ? adapters
            : [new ParsecVddDriverAdapter(), new CustomIddPipeDriverAdapter()];
    }

    public string DriverName => _activeBackend?.DriverName ?? _adapters[0].DriverName;

    public VirtualDisplayDriverStatus Probe()
    {
        foreach (IVirtualDisplayDriverAdapter adapter in _adapters)
        {
            VirtualDisplayDriverStatus status = adapter.Probe();
            if (status.IsAvailable)
            {
                _activeBackend = adapter;
                return status;
            }
        }

        return new VirtualDisplayDriverStatus(
            false,
            "Nenhum driver IDD instalado",
            "Execute virtual-display/scripts/install-virtual-display.ps1 como Administrador para habilitar o segundo monitor virtual estendido.");
    }

    public async Task<int?> PlugMonitorAsync(CancellationToken ct)
    {
        foreach (IVirtualDisplayDriverAdapter adapter in _adapters)
        {
            VirtualDisplayDriverStatus status = adapter.Probe();
            if (!status.IsAvailable)
            {
                continue;
            }

            int? slot = await adapter.PlugMonitorAsync(ct).ConfigureAwait(false);
            if (slot.HasValue)
            {
                _activeBackend = adapter;
                return slot;
            }
        }

        return null;
    }

    public async Task<bool> UnplugMonitorAsync(int slotIndex, CancellationToken ct)
    {
        var backend = _activeBackend;
        if (backend is not null)
        {
            return await backend.UnplugMonitorAsync(slotIndex, ct).ConfigureAwait(false);
        }

        foreach (IVirtualDisplayDriverAdapter adapter in _adapters)
        {
            if (await adapter.UnplugMonitorAsync(slotIndex, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    public async Task<bool> PingWatchdogAsync(int slotIndex, CancellationToken ct)
    {
        var backend = _activeBackend;
        if (backend is not null)
        {
            return await backend.PingWatchdogAsync(slotIndex, ct).ConfigureAwait(false);
        }

        return false;
    }
}

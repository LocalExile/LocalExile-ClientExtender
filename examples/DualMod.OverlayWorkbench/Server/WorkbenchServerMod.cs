using DualMod.OverlayWorkbench.Shared;
using LocalExile.Client.ServerBridge;

namespace DualMod.OverlayWorkbench.Server;

/// <summary>
/// Server half of <c>DualMod.OverlayWorkbench</c> serving live DPS telemetry and world-space marker pins
/// over <see cref="ClientBridgeHost"/> channel <c>overlayworkbench</c>.
/// </summary>
public sealed class WorkbenchServerMod : IDisposable
{
    private readonly ClientBridgeHost _bridge;
    private readonly IWorkbenchBackend _backend;
    private readonly List<IDisposable> _subscriptions = [];
    private bool _disposed;

    /// <summary>Creates a new <see cref="WorkbenchServerMod"/>.</summary>
    public WorkbenchServerMod(ClientBridgeHost bridge, IWorkbenchBackend backend)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
    }

    /// <summary>Attaches channel handlers to <see cref="ClientBridgeHost"/>.</summary>
    public void Attach()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _subscriptions.Add(_bridge.On<WorkbenchSyncRequest>(
            WorkbenchProtocol.ChannelName,
            async (session, req) =>
            {
                int max = req.MaxSamples > 0 ? req.MaxSamples : 32;
                var resp = new WorkbenchSyncResponse(
                    _backend.GetAreaId(session.ConnectionId),
                    _backend.GetRecentSamples(session.ConnectionId, max),
                    _backend.GetWorldPins(session.ConnectionId));
                await session.SendAsync(WorkbenchProtocol.ChannelName, resp).ConfigureAwait(false);
            }));
    }

    /// <summary>Pushes a fresh snapshot directly to a connected client session.</summary>
    public Task PushSnapshotAsync(IClientSession session, int maxSamples = 32, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var resp = new WorkbenchSyncResponse(
            _backend.GetAreaId(session.ConnectionId),
            _backend.GetRecentSamples(session.ConnectionId, maxSamples),
            _backend.GetWorldPins(session.ConnectionId));
        return session.SendAsync(WorkbenchProtocol.ChannelName, resp, cancellationToken: cancellationToken);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (IDisposable sub in _subscriptions)
        {
            sub.Dispose();
        }

        _subscriptions.Clear();
    }
}

using System.Collections.Concurrent;
using DualMod.OverlayWorkbench.Shared;

namespace DualMod.OverlayWorkbench.Server;

/// <summary>Backend state provider supplying live combat DPS samples and server-side world markers.</summary>
public interface IWorkbenchBackend
{
    /// <summary>Gets the current area identifier for <paramref name="connectionId"/>.</summary>
    string GetAreaId(string connectionId);

    /// <summary>Gets up to <paramref name="maxSamples"/> recent DPS samples.</summary>
    IReadOnlyList<WorkbenchDpsSample> GetRecentSamples(string connectionId, int maxSamples);

    /// <summary>Gets the current server-authored world-space markers for <paramref name="connectionId"/>.</summary>
    IReadOnlyList<WorkbenchWorldPin> GetWorldPins(string connectionId);
}

/// <summary>Thread-safe in-memory <see cref="IWorkbenchBackend"/> suitable for standalone servers and unit tests.</summary>
public sealed class InMemoryWorkbenchBackend : IWorkbenchBackend
{
    private sealed class SessionState
    {
        public string AreaId = "1_1_town";
        public readonly List<WorkbenchDpsSample> Samples = [];
        public readonly List<WorkbenchWorldPin> Pins = [];
    }

    private readonly ConcurrentDictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <summary>Sets the active area id for <paramref name="connectionId"/>.</summary>
    public void SetArea(string connectionId, string areaId)
    {
        SessionState st = _sessions.GetOrAdd(connectionId, static _ => new SessionState());
        lock (_gate)
        {
            st.AreaId = areaId;
        }
    }

    /// <summary>Records a combat DPS sample for <paramref name="connectionId"/>.</summary>
    public void AddDpsSample(string connectionId, float dps, float hitRatePerSecond)
    {
        SessionState st = _sessions.GetOrAdd(connectionId, static _ => new SessionState());
        lock (_gate)
        {
            int seq = st.Samples.Count + 1;
            st.Samples.Add(new WorkbenchDpsSample(seq, dps, hitRatePerSecond, st.AreaId));
            if (st.Samples.Count > 256)
            {
                st.Samples.RemoveAt(0);
            }
        }
    }

    /// <summary>Adds or replaces a server-authored world pin for <paramref name="connectionId"/>.</summary>
    public void UpsertPin(string connectionId, WorkbenchWorldPin pin)
    {
        ArgumentNullException.ThrowIfNull(pin);
        SessionState st = _sessions.GetOrAdd(connectionId, static _ => new SessionState());
        lock (_gate)
        {
            st.Pins.RemoveAll(p => p.PinId == pin.PinId);
            st.Pins.Add(pin);
        }
    }

    /// <inheritdoc/>
    public string GetAreaId(string connectionId)
    {
        if (!_sessions.TryGetValue(connectionId, out SessionState? st))
        {
            return "1_1_town";
        }

        lock (_gate)
        {
            return st.AreaId;
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<WorkbenchDpsSample> GetRecentSamples(string connectionId, int maxSamples)
    {
        if (!_sessions.TryGetValue(connectionId, out SessionState? st))
        {
            return [];
        }

        int cap = Math.Clamp(maxSamples, 1, 256);
        lock (_gate)
        {
            int skip = Math.Max(0, st.Samples.Count - cap);
            return [.. st.Samples.Skip(skip)];
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<WorkbenchWorldPin> GetWorldPins(string connectionId)
    {
        if (!_sessions.TryGetValue(connectionId, out SessionState? st))
        {
            return [];
        }

        lock (_gate)
        {
            return [.. st.Pins];
        }
    }
}

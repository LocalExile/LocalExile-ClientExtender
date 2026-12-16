using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace LocalExile.Client.Host.Native;

/// <summary>
/// Dynamic export bindings for the Central Atlas Widgets C ABI
/// (<c>nm_atlas_widget_*</c>) exported directly from <c>LocalExile.ClientHost.dll</c>.
/// Resolved lazily via <see cref="ResolveClientHostExport"/> so the main
/// <c>nm_api_table_t</c> layout stays untouched.
/// </summary>
public sealed unsafe partial class NativeShimBridge
{
    private static int s_atlasWidgetExportsResolved;
    private static delegate* unmanaged[Cdecl]<NmAtlasWidgetDesc*, uint*, NmStatus> s_atlasWidgetRegister;
    private static delegate* unmanaged[Cdecl]<uint, NmAtlasWidgetDesc*, NmStatus> s_atlasWidgetUpdate;
    private static delegate* unmanaged[Cdecl]<uint, NmStatus> s_atlasWidgetUnregister;
    private static delegate* unmanaged[Cdecl]<NmStatus> s_atlasWidgetClearAll;
    private static delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<uint, void*, void>, void*, NmStatus> s_atlasWidgetSetClickCallback;
    private static delegate* unmanaged[Cdecl]<byte> s_atlasWidgetsIsReady;

    // Never-reused monotonic tokens for native click callbacks so an in-flight
    // native call after unregister/dispose cannot dereference a freed GCHandle.
    private static long s_nextAtlasWidgetClickToken;
    private static readonly ConcurrentDictionary<nint, Action<uint>> s_atlasWidgetClickHandlers = new();

    private readonly object _atlasWidgetClickLock = new();
    private nint _atlasWidgetClickToken;

    private static void EnsureAtlasWidgetExportsResolved()
    {
        if (Volatile.Read(ref s_atlasWidgetExportsResolved) != 0)
        {
            return;
        }

        nint reg = ResolveClientHostExport("nm_atlas_widget_register");
        nint upd = ResolveClientHostExport("nm_atlas_widget_update");
        nint unreg = ResolveClientHostExport("nm_atlas_widget_unregister");
        nint clr = ResolveClientHostExport("nm_atlas_widget_clear_all");
        nint cb = ResolveClientHostExport("nm_atlas_widget_set_click_callback");
        nint ready = ResolveClientHostExport("nm_atlas_widgets_is_ready");

        s_atlasWidgetRegister = (delegate* unmanaged[Cdecl]<NmAtlasWidgetDesc*, uint*, NmStatus>)reg;
        s_atlasWidgetUpdate = (delegate* unmanaged[Cdecl]<uint, NmAtlasWidgetDesc*, NmStatus>)upd;
        s_atlasWidgetUnregister = (delegate* unmanaged[Cdecl]<uint, NmStatus>)unreg;
        s_atlasWidgetClearAll = (delegate* unmanaged[Cdecl]<NmStatus>)clr;
        s_atlasWidgetSetClickCallback = (delegate* unmanaged[Cdecl]<delegate* unmanaged[Cdecl]<uint, void*, void>, void*, NmStatus>)cb;
        s_atlasWidgetsIsReady = (delegate* unmanaged[Cdecl]<byte>)ready;

        Volatile.Write(ref s_atlasWidgetExportsResolved, 1);
    }

    public bool SupportsAtlasWidgets
    {
        get
        {
            if (Volatile.Read(ref _disposed) || _table is null)
            {
                return false;
            }

            EnsureAtlasWidgetExportsResolved();
            return s_atlasWidgetRegister is not null
                && s_atlasWidgetUpdate is not null
                && s_atlasWidgetUnregister is not null
                && s_atlasWidgetClearAll is not null
                && s_atlasWidgetSetClickCallback is not null
                && s_atlasWidgetsIsReady is not null
                && s_atlasWidgetsIsReady() != 0;
        }
    }

    public uint RegisterAtlasWidget(
        LocalExile.Client.Sdk.AtlasWidgetKind kind,
        string? title,
        string? text,
        string? tooltip,
        string? activeTooltip,
        int progress,
        int maxProgress,
        bool isActive,
        float offsetX,
        float offsetY)
    {
        EnsureAtlasWidgetExportsResolved();
        if (Volatile.Read(ref _disposed) || _table is null || s_atlasWidgetRegister is null)
        {
            return 0;
        }

        NmAtlasWidgetDesc desc = BuildAtlasWidgetDesc(
            (uint)kind, title, text, tooltip, activeTooltip, progress, maxProgress, isActive, offsetX, offsetY);
        uint id = 0;
        return s_atlasWidgetRegister(&desc, &id) == NmStatus.Ok ? id : 0;
    }

    public bool UpdateAtlasWidget(
        uint widgetId,
        LocalExile.Client.Sdk.AtlasWidgetKind kind,
        string? title,
        string? text,
        string? tooltip,
        string? activeTooltip,
        int progress,
        int maxProgress,
        bool isActive,
        float offsetX,
        float offsetY)
    {
        EnsureAtlasWidgetExportsResolved();
        if (Volatile.Read(ref _disposed) || _table is null || s_atlasWidgetUpdate is null)
        {
            return false;
        }

        NmAtlasWidgetDesc desc = BuildAtlasWidgetDesc(
            (uint)kind, title, text, tooltip, activeTooltip, progress, maxProgress, isActive, offsetX, offsetY);
        return s_atlasWidgetUpdate(widgetId, &desc) == NmStatus.Ok;
    }

    public bool UnregisterAtlasWidget(uint widgetId)
    {
        EnsureAtlasWidgetExportsResolved();
        if (Volatile.Read(ref _disposed) || _table is null || s_atlasWidgetUnregister is null)
        {
            return false;
        }

        return s_atlasWidgetUnregister(widgetId) == NmStatus.Ok;
    }

    public void ClearAtlasWidgets()
    {
        EnsureAtlasWidgetExportsResolved();
        if (Volatile.Read(ref _disposed) || _table is null || s_atlasWidgetClearAll is null)
        {
            return;
        }

        _ = s_atlasWidgetClearAll();
    }

    public IDisposable RegisterAtlasWidgetClickCallback(Action<uint> onClick)
    {
        ArgumentNullException.ThrowIfNull(onClick);
        EnsureAtlasWidgetExportsResolved();
        if (s_atlasWidgetSetClickCallback is null)
        {
            return EmptySubscription.Instance;
        }

        nint token = (nint)Interlocked.Increment(ref s_nextAtlasWidgetClickToken);
        lock (_atlasWidgetClickLock)
        {
            if (Volatile.Read(ref _disposed) || _table is null)
            {
                return EmptySubscription.Instance;
            }

            s_atlasWidgetClickHandlers[token] = onClick;
            nint previousToken = _atlasWidgetClickToken;
            if (previousToken != 0)
            {
                s_atlasWidgetClickHandlers.TryRemove(previousToken, out _);
            }

            _atlasWidgetClickToken = token;
            s_atlasWidgetSetClickCallback(&OnNativeAtlasWidgetClicked, (void*)token);
        }

        return new AtlasWidgetClickSubscription(this, token);
    }

    private void ReleaseAtlasWidgetClickToken(nint token)
    {
        s_atlasWidgetClickHandlers.TryRemove(token, out _);

        lock (_atlasWidgetClickLock)
        {
            if (_atlasWidgetClickToken != token)
            {
                return;
            }

            _atlasWidgetClickToken = 0;
            if (s_atlasWidgetSetClickCallback is not null)
            {
                s_atlasWidgetSetClickCallback(null, null);
            }
        }
    }

    private void DisposeAtlasWidgetsLocked()
    {
        lock (_atlasWidgetClickLock)
        {
            if (_atlasWidgetClickToken != 0)
            {
                s_atlasWidgetClickHandlers.TryRemove(_atlasWidgetClickToken, out _);
                _atlasWidgetClickToken = 0;
                if (s_atlasWidgetSetClickCallback is not null)
                {
                    s_atlasWidgetSetClickCallback(null, null);
                }
            }
        }
    }

    internal static nint RegisterAtlasWidgetClickTokenForTest(Action<uint> callback)
    {
        nint token = (nint)Interlocked.Increment(ref s_nextAtlasWidgetClickToken);
        s_atlasWidgetClickHandlers[token] = callback;
        return token;
    }

    internal static void UnregisterAtlasWidgetClickTokenForTest(nint token)
    {
        s_atlasWidgetClickHandlers.TryRemove(token, out _);
    }

    internal static void DispatchAtlasWidgetClickTokenForTest(uint widgetId, nint token)
    {
        DispatchAtlasWidgetClickToken(widgetId, (void*)token);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeAtlasWidgetClicked(uint widgetId, void* userData)
    {
        DispatchAtlasWidgetClickToken(widgetId, userData);
    }

    private static void DispatchAtlasWidgetClickToken(uint widgetId, void* userData)
    {
        if (userData is null)
        {
            return;
        }

        nint token = (nint)userData;
        if (s_atlasWidgetClickHandlers.TryGetValue(token, out Action<uint>? cb))
        {
            try
            {
                cb(widgetId);
            }
            catch
            {
                // Never propagate managed exceptions across an unmanaged callback boundary.
            }
        }
    }

    private static NmAtlasWidgetDesc BuildAtlasWidgetDesc(
        uint kind,
        string? title,
        string? text,
        string? tooltip,
        string? activeTooltip,
        int progress,
        int maxProgress,
        bool isActive,
        float offsetX,
        float offsetY)
    {
        NmAtlasWidgetDesc desc = default;
        desc.StructSize = (uint)sizeof(NmAtlasWidgetDesc);
        desc.Kind = kind;
        desc.Progress = progress;
        desc.MaxProgress = maxProgress;
        desc.IsActive = isActive ? (byte)1 : (byte)0;
        desc.OffsetX = float.IsFinite(offsetX) ? offsetX : 0f;
        desc.OffsetY = float.IsFinite(offsetY) ? offsetY : 0f;

        WriteUtf8(title, desc.Title, 64);
        WriteUtf8(tooltip, desc.Tooltip, 256);
        WriteUtf8(activeTooltip, desc.ActiveTooltip, 256);
        WriteUtf8(text, desc.Text, 64);
        return desc;
    }

    private static void WriteUtf8(string? value, byte* dest, int capacity)
    {
        if (string.IsNullOrEmpty(value) || capacity <= 1)
        {
            return;
        }

        Span<byte> buf = new Span<byte>(dest, capacity);
        buf.Clear();

        ReadOnlySpan<char> chars = value.AsSpan();
        int maxBytes = capacity - 1;
        int written = 0;
        Encoder encoder = Encoding.UTF8.GetEncoder();
        encoder.Convert(chars, buf[..maxBytes], flush: true, out _, out written, out _);
        buf[written] = 0;
    }

    private sealed class AtlasWidgetClickSubscription : IDisposable
    {
        private readonly NativeShimBridge _owner;
        private readonly nint _token;
        private int _disposed;

        public AtlasWidgetClickSubscription(NativeShimBridge owner, nint token)
        {
            _owner = owner;
            _token = token;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _owner.ReleaseAtlasWidgetClickToken(_token);
            }
        }
    }

    private sealed class EmptySubscription : IDisposable
    {
        public static readonly EmptySubscription Instance = new();
        public void Dispose() { }
    }
}

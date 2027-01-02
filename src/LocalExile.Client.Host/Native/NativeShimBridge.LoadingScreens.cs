using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Native;

/// <summary>
/// Dynamic export bindings for the Custom Loading Screen C ABI
/// (<c>nm_loading_screen_set_resolver</c>) exported from <c>LocalExile.ClientHost.dll</c>.
/// Resolved lazily via <see cref="ResolveClientHostExport"/> so <c>nm_abi_table_t</c> stays untouched.
/// </summary>
public sealed unsafe partial class NativeShimBridge
{
    [StructLayout(LayoutKind.Sequential)]
    private struct NmLoadingScreenContext
    {
        public uint StructSize;
        public int Act;
        public ushort Hash16;
        public ushort OverrideFlags;
        public uint Reserved;
        public byte* AreaIdUtf8;
        public byte* AreaNameUtf8;
        public byte* StockImageUtf8;
        public void* ReservedPtr;
    }

    private static int s_loadingScreenExportResolved;
    private static delegate* unmanaged[Cdecl]<
        delegate* unmanaged[Cdecl]<NmLoadingScreenContext*, byte*, nuint, void*, int>,
        void*,
        NmStatus> s_loadingScreenSetResolver;

    private static long s_nextLoadingScreenToken;
    private static readonly ConcurrentDictionary<nint, Func<LoadingScreenContext, string?>>
        s_loadingScreenResolvers = new();

    [ThreadStatic]
    private static int s_nativeResolveDepth;

    private readonly object _loadingScreenLock = new();
    private readonly object _loadingScreenNativeLock = new();
    private bool _loadingScreenDisposed;
    private bool _loadingScreenDisposedDrained;
    private nint _loadingScreenDesiredToken;
    private nint _loadingScreenInstalledToken;

    private static void EnsureLoadingScreenExportResolved()
    {
        if (Volatile.Read(ref s_loadingScreenExportResolved) != 0)
        {
            return;
        }

        nint fn = ResolveClientHostExport("nm_loading_screen_set_resolver");
        s_loadingScreenSetResolver = (delegate* unmanaged[Cdecl]<
            delegate* unmanaged[Cdecl]<NmLoadingScreenContext*, byte*, nuint, void*, int>,
            void*,
            NmStatus>)fn;
        Volatile.Write(ref s_loadingScreenExportResolved, 1);
    }

    /// <inheritdoc/>
    public void SetLoadingScreenResolver(Func<LoadingScreenContext, string?>? resolver)
    {
        EnsureLoadingScreenExportResolved();
        if (s_loadingScreenSetResolver is null)
        {
            return;
        }

        lock (_loadingScreenLock)
        {
            if (_loadingScreenDisposed || Volatile.Read(ref _disposed) || _table is null)
            {
                return;
            }

            nint prevDesired = _loadingScreenDesiredToken;
            if (resolver is null)
            {
                _loadingScreenDesiredToken = 0;
            }
            else
            {
                nint nextToken = (nint)Interlocked.Increment(ref s_nextLoadingScreenToken);
                s_loadingScreenResolvers[nextToken] = resolver;
                _loadingScreenDesiredToken = nextToken;
            }

            if (prevDesired != 0 && prevDesired != _loadingScreenInstalledToken)
            {
                s_loadingScreenResolvers.TryRemove(prevDesired, out _);
            }
        }

        SyncLoadingScreenNative();
    }

    private void DisposeLoadingScreens()
    {
        lock (_loadingScreenLock)
        {
            _loadingScreenDisposed = true;
            nint prevDesired = _loadingScreenDesiredToken;
            _loadingScreenDesiredToken = 0;
            if (prevDesired != 0 && prevDesired != _loadingScreenInstalledToken)
            {
                s_loadingScreenResolvers.TryRemove(prevDesired, out _);
            }

            if (s_loadingScreenSetResolver is null)
            {
                if (_loadingScreenInstalledToken != 0)
                {
                    s_loadingScreenResolvers.TryRemove(_loadingScreenInstalledToken, out _);
                    _loadingScreenInstalledToken = 0;
                }

                _loadingScreenDisposedDrained = true;
                return;
            }
        }

        SyncLoadingScreenNative();
    }

    // Serializes native set_resolver calls under _loadingScreenNativeLock (never held by callbacks or under
    // _loadingScreenLock/_phase1Gate) and defers re-entrant callback calls to ThreadPool to prevent deadlock.
    private void SyncLoadingScreenNative()
    {
        if (s_loadingScreenSetResolver is null)
        {
            return;
        }

        if (s_nativeResolveDepth > 0)
        {
            ThreadPool.QueueUserWorkItem(
                static state => ((NativeShimBridge)state!).SyncLoadingScreenNative(),
                this,
                preferLocal: false);
            return;
        }

        lock (_loadingScreenNativeLock)
        {
            while (true)
            {
                nint desiredToken;
                nint installedToken;
                bool needDisposeDrain;
                lock (_loadingScreenLock)
                {
                    desiredToken = _loadingScreenDesiredToken;
                    installedToken = _loadingScreenInstalledToken;
                    needDisposeDrain = _loadingScreenDisposed && !_loadingScreenDisposedDrained;
                }

                if (desiredToken == installedToken && !needDisposeDrain)
                {
                    break;
                }

                NmStatus status = desiredToken == 0
                    ? s_loadingScreenSetResolver(null, null)
                    : s_loadingScreenSetResolver(&OnNativeLoadingScreenResolve, (void*)desiredToken);
                if (status != NmStatus.Ok)
                {
                    string op = desiredToken == 0 ? "clear" : "install";
                    System.Diagnostics.Trace.TraceWarning(
                        $"nm_loading_screen_set_resolver({op}) returned {status}.");
                }

                lock (_loadingScreenLock)
                {
                    if (desiredToken == 0)
                    {
                        if (installedToken != 0)
                        {
                            s_loadingScreenResolvers.TryRemove(installedToken, out _);
                        }

                        _loadingScreenInstalledToken = 0;
                        if (_loadingScreenDisposed)
                        {
                            _loadingScreenDisposedDrained = true;
                        }
                    }
                    else if (status == NmStatus.Ok)
                    {
                        if (installedToken != 0 && installedToken != desiredToken)
                        {
                            s_loadingScreenResolvers.TryRemove(installedToken, out _);
                        }

                        _loadingScreenInstalledToken = desiredToken;
                    }
                    else
                    {
                        s_loadingScreenResolvers.TryRemove(desiredToken, out _);
                        if (_loadingScreenDesiredToken == desiredToken)
                        {
                            _loadingScreenDesiredToken = _loadingScreenInstalledToken;
                        }
                    }
                }
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnNativeLoadingScreenResolve(
        NmLoadingScreenContext* ctx,
        byte* outPathUtf8,
        nuint outCap,
        void* userData)
    {
        if (ctx is null || outPathUtf8 is null || outCap < 2)
        {
            return 0;
        }

        outPathUtf8[0] = 0;
        nint token = (nint)userData;
        if (!s_loadingScreenResolvers.TryGetValue(token, out Func<LoadingScreenContext, string?>? resolver))
        {
            return 0;
        }

        s_nativeResolveDepth++;
        try
        {
            string areaId = ctx->AreaIdUtf8 is not null
                ? Marshal.PtrToStringUTF8((nint)ctx->AreaIdUtf8) ?? string.Empty
                : string.Empty;
            string areaName = ctx->AreaNameUtf8 is not null
                ? Marshal.PtrToStringUTF8((nint)ctx->AreaNameUtf8) ?? string.Empty
                : string.Empty;
            string? stockImage = ctx->StockImageUtf8 is not null
                ? Marshal.PtrToStringUTF8((nint)ctx->StockImageUtf8)
                : null;
            if (string.IsNullOrWhiteSpace(stockImage))
            {
                stockImage = null;
            }

            var managedCtx = new LoadingScreenContext(
                AreaId: areaId,
                AreaName: areaName,
                Act: ctx->Act,
                Hash16: ctx->Hash16,
                OverrideFlags: ctx->OverrideFlags,
                StockImagePath: stockImage);

            string? chosen = resolver(managedCtx);
            if (string.IsNullOrWhiteSpace(chosen))
            {
                return 0;
            }

            int maxBytes = (int)Math.Min(outCap - 1, int.MaxValue);
            int byteCount = Encoding.UTF8.GetByteCount(chosen);
            if (byteCount <= 0 || byteCount > maxBytes)
            {
                return 0;
            }

            int written = Encoding.UTF8.GetBytes(chosen.AsSpan(), new Span<byte>(outPathUtf8, maxBytes));
            if (written <= 0 || written > maxBytes)
            {
                outPathUtf8[0] = 0;
                return 0;
            }

            outPathUtf8[written] = 0;
            return 1;
        }
        catch
        {
            outPathUtf8[0] = 0;
            return 0;
        }
        finally
        {
            s_nativeResolveDepth--;
        }
    }
}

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
    private static readonly ConcurrentDictionary<nint, Func<LoadingScreenContext, string?>> s_loadingScreenResolvers = new();

    private readonly object _loadingScreenLock = new();
    private nint _loadingScreenToken;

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
            if (Volatile.Read(ref _disposed) || _table is null)
            {
                return;
            }

            nint prevToken = _loadingScreenToken;
            if (resolver is null)
            {
                _loadingScreenToken = 0;
                if (prevToken != 0)
                {
                    s_loadingScreenResolvers.TryRemove(prevToken, out _);
                    _ = s_loadingScreenSetResolver(null, null);
                }

                return;
            }

            nint nextToken = (nint)Interlocked.Increment(ref s_nextLoadingScreenToken);
            s_loadingScreenResolvers[nextToken] = resolver;
            NmStatus status = s_loadingScreenSetResolver(&OnNativeLoadingScreenResolve, (void*)nextToken);
            if (status == NmStatus.Ok)
            {
                _loadingScreenToken = nextToken;
                if (prevToken != 0)
                {
                    s_loadingScreenResolvers.TryRemove(prevToken, out _);
                }
            }
            else
            {
                s_loadingScreenResolvers.TryRemove(nextToken, out _);
            }
        }
    }

    private void DisposeLoadingScreensLocked()
    {
        lock (_loadingScreenLock)
        {
            nint token = _loadingScreenToken;
            _loadingScreenToken = 0;
            if (token != 0)
            {
                s_loadingScreenResolvers.TryRemove(token, out _);
                if (s_loadingScreenSetResolver is not null)
                {
                    _ = s_loadingScreenSetResolver(null, null);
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
    }
}

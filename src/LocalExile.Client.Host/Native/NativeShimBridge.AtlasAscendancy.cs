namespace LocalExile.Client.Host.Native;

/// <summary>
/// Optional shim export for Atlas ascendancy wheels: <c>nm_atlas_set_renderer_skip_vtable(const void* vtable)</c> makes
/// the shim's <c>PassiveSkillGraphView::SetGraph</c> detour ignore controls with that vtable, so binding the wheel to the
/// Atlas allocation does not move the Atlas cluster renderer off the tree. Resolved lazily; absent on shims built before it.
/// </summary>
public sealed unsafe partial class NativeShimBridge
{
    private static int s_atlasRendererSkipResolved;
    private static delegate* unmanaged[Cdecl]<void*, NmStatus> s_atlasSetRendererSkipVtable;

    private static void EnsureAtlasRendererSkipResolved()
    {
        if (Volatile.Read(ref s_atlasRendererSkipResolved) != 0)
        {
            return;
        }

        s_atlasSetRendererSkipVtable = (delegate* unmanaged[Cdecl]<void*, NmStatus>)ResolveClientHostExport("nm_atlas_set_renderer_skip_vtable");
        Volatile.Write(ref s_atlasRendererSkipResolved, 1);
    }

    /// <summary>Whether the loaded shim can skip a control vtable in its Atlas SetGraph detour.</summary>
    public bool SupportsAtlasRendererSkip
    {
        get
        {
            if (Volatile.Read(ref _disposed) || _table is null)
            {
                return false;
            }

            EnsureAtlasRendererSkipResolved();
            return s_atlasSetRendererSkipVtable is not null;
        }
    }

    /// <summary>Sets (or clears with 0) the control vtable the shim's Atlas SetGraph detour ignores.</summary>
    public NmStatus SetAtlasRendererSkipVtable(nint vtable)
    {
        if (!SupportsAtlasRendererSkip)
        {
            return NmStatus.ErrNotInitialized;
        }

        return s_atlasSetRendererSkipVtable((void*)vtable);
    }
}

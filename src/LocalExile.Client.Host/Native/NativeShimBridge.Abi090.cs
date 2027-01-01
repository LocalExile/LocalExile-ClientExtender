using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using LocalExile.Client.Sdk.Engine;

namespace LocalExile.Client.Host.Native;

public sealed unsafe partial class NativeShimBridge
{
    private sealed class PacketObserverWrapper(NativeShimBridge bridge, Action<ObservedPacketEventArgs> callback)
    {
        public readonly NativeShimBridge Bridge = bridge;
        public readonly Action<ObservedPacketEventArgs> Callback = callback;
    }

    // The shim snapshots subscribers before calling them, so a callback can outlive unregistration.
    // Unlike a freed and recycled GCHandle, an opaque id cannot resolve to a later subscription.
    private static long s_nextPacketObserverId;
    private static readonly ConcurrentDictionary<nint, PacketObserverWrapper> s_packetObservers = new();
    private readonly Dictionary<nint, ulong> _packetObserverTokens = [];

    private readonly List<Action<EntityLifecycleEventArgs>> _entityLifecycleCallbacks = [];
    private readonly List<Action<uint, int, int>> _statChangedCallbacks = [];
    private readonly List<Action<BuffChangedEventArgs>> _buffCallbacks = [];
    private readonly List<Action<int, uint, uint, uint>> _playerLifecycleCallbacks = [];
    private bool _entityLifecycleNativeHooked;
    private bool _statChangedNativeHooked;
    private bool _buffNativeHooked;
    private bool _playerLifecycleNativeHooked;

    // ── Game Allocator & Explicit-Address Inline Detour ────────────────────────────────────────

    /// <inheritdoc/>
    public nint GameAlloc(nuint size, nuint alignment = 16, ushort tag = NativeShimConstants.DefaultAllocTag)
    {
        if (_table->GameAlloc is null)
        {
            throw new NotSupportedException("Native shim does not expose game_alloc.");
        }

        void* ptr = null;
        NmStatus status = _table->GameAlloc(size, alignment, tag, &ptr);
        EnsureOk(status, "GameAlloc");
        return (nint)ptr;
    }

    /// <inheritdoc/>
    public void GameFree(nint ptr, nuint alignment = 16)
    {
        if (ptr == nint.Zero)
        {
            return;
        }

        if (_table->GameFree is null)
        {
            throw new NotSupportedException("Native shim does not expose game_free.");
        }

        NmStatus status = _table->GameFree((void*)ptr, alignment);
        EnsureOk(status, "GameFree");
    }

    /// <inheritdoc/>
    public ulong InstallInlineHookAt(nint address, string? expectedBytesHex, nint detourTarget, out nint trampoline)
    {
        // No pre-zero: a reused slot may still be read by a detour of its previous hook. The shim writes only on success.
        if (address == nint.Zero)
        {
            throw new ArgumentException("Cannot install hook at null address.", nameof(address));
        }

        if (_table->InstallInlineHookAt is null)
        {
            throw new NotSupportedException("Native shim does not expose install_inline_hook_at.");
        }

        byte[]? hexUtf8 = string.IsNullOrWhiteSpace(expectedBytesHex) ? null : ToNullTerminatedUtf8(expectedBytesHex);

        // The shim writes the trampoline before the detour goes live, so it goes straight into the caller's storage
        // (e.g. a HookOriginal slot or mod static field via the out chain).
        fixed (byte* pHex = hexUtf8)
        fixed (nint* pTramp = &trampoline)
        {
            ulong handle = 0;
            NmStatus status = _table->InstallInlineHookAt(unchecked((ulong)address), pHex, (void*)detourTarget, (void**)pTramp, &handle);
            if (status != NmStatus.Ok)
            {
                EnsureOk(status, $"InstallInlineHookAt(0x{(ulong)address:X})");
            }

            return handle;
        }
    }

    // ── Address Library Offset & Constant Lookups (slots 199..200) ─────────────────────────────

    /// <inheritdoc/>
    public bool LookupOffset(string name, out uint offset)
    {
        offset = 0;
        if (_table->LookupOffset is null || string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        byte[] utf8 = ToNullTerminatedUtf8(name.Trim());
        fixed (byte* pName = utf8)
        {
            uint value = 0;
            if (_table->LookupOffset(pName, &value) == NmStatus.Ok)
            {
                offset = value;
                return true;
            }
        }

        return false;
    }

    /// <inheritdoc/>
    public bool LookupConstant(string name, out long intValue, out string? stringValue, out bool isString)
    {
        intValue = 0;
        stringValue = null;
        isString = false;
        if (_table->LookupConstant is null || string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        byte[] utf8 = ToNullTerminatedUtf8(name.Trim());
        fixed (byte* pName = utf8)
        {
            long iv = 0;
            nuint len = 0;
            int isStrFlag = 0;
            byte[] buf = new byte[256];
            fixed (byte* pBuf = buf)
            {
                NmStatus st = _table->LookupConstant(pName, &iv, pBuf, (nuint)buf.Length, &len, &isStrFlag);
                if (st == NmStatus.ErrBufferTooSmall && len > 0)
                {
                    int needed = checked((int)len + 1);
                    buf = new byte[needed];
                    fixed (byte* pBuf2 = buf)
                    {
                        st = _table->LookupConstant(pName, &iv, pBuf2, (nuint)buf.Length, &len, &isStrFlag);
                        if (st != NmStatus.Ok)
                        {
                            return false;
                        }
                    }
                }
                else if (st != NmStatus.Ok)
                {
                    return false;
                }
            }

            isString = isStrFlag != 0;
            intValue = iv;
            stringValue = isString ? Encoding.UTF8.GetString(buf, 0, checked((int)len)) : null;
            return true;
        }
    }

    // ── UI Completeness (slots 162..175) ───────────────────────────────────────────────────────

    private static string? ReadNativeControlUtf8String(
        nint control,
        delegate* unmanaged[Cdecl]<void*, byte*, nuint, nuint*, NmStatus> fn)
    {
        if (control == nint.Zero || fn is null)
        {
            return null;
        }

        nuint length = 0;
        NmStatus st = fn((void*)control, null, 0, &length);
        if (st != NmStatus.Ok && st != NmStatus.ErrBufferTooSmall)
        {
            return null;
        }

        if (length == 0)
        {
            return string.Empty;
        }

        for (int attempt = 0; attempt < 3; attempt++)
        {
            int cap = checked((int)length + 1);
            byte[] buf = new byte[cap];
            fixed (byte* pBuf = buf)
            {
                nuint actual = 0;
                st = fn((void*)control, pBuf, (nuint)cap, &actual);
                if (st == NmStatus.Ok)
                {
                    return Encoding.UTF8.GetString(buf, 0, checked((int)actual));
                }

                if (st != NmStatus.ErrBufferTooSmall || actual == 0)
                {
                    return null;
                }

                length = actual;
            }
        }

        return null;
    }

    /// <inheritdoc/>
    public bool SetNativeUiLabelColor(nint labelControl, uint rgba) =>
        labelControl != nint.Zero && _table->UiLabelSetColor is not null &&
        _table->UiLabelSetColor((void*)labelControl, rgba) == NmStatus.Ok;

    /// <inheritdoc/>
    public string? GetNativeUiText(nint control) =>
        _table->UiGetText is not null ? ReadNativeControlUtf8String(control, _table->UiGetText) : null;

    /// <inheritdoc/>
    public UiControlKind ClassifyNativeUiControl(nint control)
    {
        if (control == nint.Zero || _table->UiClassifyControl is null)
        {
            return UiControlKind.Unknown;
        }

        int kind = (int)NmUiControlKind.Unknown;
        if (_table->UiClassifyControl((void*)control, &kind) != NmStatus.Ok)
        {
            return UiControlKind.Unknown;
        }

        return Enum.IsDefined(typeof(UiControlKind), kind) ? (UiControlKind)kind : UiControlKind.Unknown;
    }

    /// <inheritdoc/>
    public bool AddNativeUiChild(nint parentControl, nint childControl, int index = -1) =>
        parentControl != nint.Zero && childControl != nint.Zero && _table->UiAddChild is not null &&
        _table->UiAddChild((void*)parentControl, (void*)childControl, index) == NmStatus.Ok;

    /// <inheritdoc/>
    public bool CloseAllInGamePanels() =>
        _table->UiInGameCloseAllPanels is not null && _table->UiInGameCloseAllPanels() == NmStatus.Ok;

    /// <inheritdoc/>
    public bool OpenSplitStackDialog(uint inventoryId, uint itemId, uint maxStack, ushort flags = 0, ushort extra = 0) =>
        _table->UiSplitWindowShow is not null &&
        _table->UiSplitWindowShow(inventoryId, itemId, maxStack, flags, extra) == NmStatus.Ok;

    /// <inheritdoc/>
    public bool SetInventoryCosmeticsTab(bool showCosmetics) =>
        _table->UiInventorySetCosmetics is not null &&
        _table->UiInventorySetCosmetics(showCosmetics ? 1 : 0) == NmStatus.Ok;

    // ── Local Chat (slot 189) ──────────────────────────────────────────────────────────────────

    /// <inheritdoc/>
    public void AddLocalChatMessage(string text, string? sender = null, uint argbColor = 0) =>
        _ = TryAddLocalChatMessage(text, sender, argbColor);

    /// <inheritdoc/>
    public bool TryAddLocalChatMessage(string text, string? sender = null, uint argbColor = 0)
    {
        if (string.IsNullOrEmpty(text) || _table->ChatAddLocal is null)
        {
            return false;
        }

        byte[]? senderUtf8 = string.IsNullOrEmpty(sender) ? null : ToNullTerminatedUtf8(sender);
        byte[] textUtf8 = ToNullTerminatedUtf8(text);
        fixed (byte* pSender = senderUtf8)
        fixed (byte* pText = textUtf8)
        {
            return _table->ChatAddLocal(pSender, pText, argbColor) == NmStatus.Ok;
        }
    }

    // ── 3D Spatial Audio (slots 176..178) ──────────────────────────────────────────────────────

    /// <inheritdoc/>
    public int PlayAudio3d(
        string virtualOrDiskPath,
        float x,
        float y,
        float z,
        float volume,
        float minDistance,
        float maxDistance,
        bool loop)
    {
        if (Volatile.Read(ref _disposed) || string.IsNullOrWhiteSpace(virtualOrDiskPath) ||
            !float.IsFinite(volume) || _table->AudioPlayOgg3d is null)
        {
            return 0;
        }

        byte[] pathUtf8 = ToNullTerminatedUtf8(virtualOrDiskPath.Trim());
        int handle = 0;
        float clamped = Math.Clamp(volume, 0f, 1f);
        fixed (byte* pPath = pathUtf8)
        {
            if (_table->AudioPlayOgg3d(pPath, x, y, z, clamped, minDistance, maxDistance, loop ? 1 : 0, &handle) == NmStatus.Ok && handle > 0)
            {
                return handle;
            }
        }

        return 0;
    }

    /// <inheritdoc/>
    public bool SetAudioChannel3d(int channelHandle, float x, float y, float z, float minDistance, float maxDistance) =>
        !Volatile.Read(ref _disposed) && channelHandle > 0 && _table->AudioSetChannel3d is not null &&
        _table->AudioSetChannel3d(channelHandle, x, y, z, minDistance, maxDistance) == NmStatus.Ok;

    /// <inheritdoc/>
    public bool SetAudioListener3d(
        float posX, float posY, float posZ,
        float fwdX, float fwdY, float fwdZ,
        float upX, float upY, float upZ) =>
        !Volatile.Read(ref _disposed) && _table->AudioSetListener3d is not null &&
        _table->AudioSetListener3d(posX, posY, posZ, fwdX, fwdY, fwdZ, upX, upY, upZ) == NmStatus.Ok;

    // ── Inventory, Stash & Deep Item Inspection (slots 179..184, 201..203) ─────────────────────

    /// <inheritdoc/>
    public InventoryInfo? GetInventoryInfo(uint inventoryId)
    {
        if (_table->InvGetInfo is null)
        {
            return null;
        }

        NmInventoryInfo info = default;
        info.StructSize = (uint)sizeof(NmInventoryInfo);
        if (_table->InvGetInfo(inventoryId, &info) != NmStatus.Ok)
        {
            return null;
        }

        return new InventoryInfo(
            info.InventoryId,
            info.InvType,
            checked((int)info.Cols),
            checked((int)info.Rows),
            checked((int)info.ItemCount));
    }

    /// <inheritdoc/>
    public IReadOnlyList<HoveredItemInfo> GetInventoryItems(uint inventoryId)
    {
        if (_table->InvListItems is null)
        {
            return [];
        }

        uint cap = 64;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var buf = new NmItemSnapshot[cap];
            uint count = 0;
            uint total = 0;
            fixed (NmItemSnapshot* pBuf = buf)
            {
                NmStatus st = _table->InvListItems(inventoryId, pBuf, cap, &count, &total);
                if (st == NmStatus.ErrBufferTooSmall || total > cap)
                {
                    cap = Math.Max(total, cap * 2);
                    continue;
                }

                if (st != NmStatus.Ok)
                {
                    return [];
                }
            }

            int n = checked((int)Math.Min(count, cap));
            var list = new List<HoveredItemInfo>(n);
            for (int i = 0; i < n; i++)
            {
                if (buf[i].Present != 0)
                {
                    list.Add(MapItemSnapshotToHoveredItem(in buf[i]));
                }
            }

            return list;
        }

        return [];
    }

    /// <inheritdoc/>
    public ItemExtraInfo? GetItemExtra(nint itemEntityHandle)
    {
        if (itemEntityHandle == nint.Zero || _table->ItemGetExtra is null)
        {
            return null;
        }

        NmItemExtra extra = default;
        extra.StructSize = (uint)sizeof(NmItemExtra);
        if (_table->ItemGetExtra((void*)itemEntityHandle, &extra) != NmStatus.Ok)
        {
            return null;
        }

        return new ItemExtraInfo(
            Quality: extra.Quality,
            RequiredLevel: extra.ReqLevel,
            SocketCount: checked((int)extra.SocketCount),
            BaseHash32: extra.BaseHash32,
            IsAccountBound: extra.AccountBound != 0,
            IsCorrupted: extra.Corrupted != 0,
            Influences: (ItemInfluenceFlags)extra.InfluencesMask,
            HasQuality: extra.HasQuality != 0,
            HasSockets: extra.HasSockets != 0,
            IsMirrored: extra.Mirrored != 0,
            IsSplit: extra.Split != 0,
            IsSynthesised: extra.Synthesised != 0,
            IsFoil: extra.Foil != 0);
    }

    /// <inheritdoc/>
    public IReadOnlyList<ItemModInfo> GetItemMods(nint itemEntityHandle, ItemModKindMask mask = ItemModKindMask.All)
    {
        if (itemEntityHandle == nint.Zero || _table->ItemListMods is null)
        {
            return [];
        }

        uint cap = 16;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var buf = new NmItemMod[cap];
            uint count = 0;
            uint total = 0;
            fixed (NmItemMod* pBuf = buf)
            {
                NmStatus st = _table->ItemListMods((void*)itemEntityHandle, (uint)mask, pBuf, cap, &count, &total);
                if (st == NmStatus.ErrBufferTooSmall || total > cap)
                {
                    cap = Math.Max(total, cap * 2);
                    continue;
                }

                if (st != NmStatus.Ok)
                {
                    return [];
                }
            }

            return MapItemMods(buf, checked((int)Math.Min(count, cap)));
        }

        return [];
    }

    /// <inheritdoc/>
    public ItemSocketsInfo? GetItemSockets(nint itemEntityHandle, bool inspectGems = true)
    {
        if (itemEntityHandle == nint.Zero || _table->ItemGetSockets is null)
        {
            return null;
        }

        NmItemSockets raw = default;
        raw.StructSize = (uint)sizeof(NmItemSockets);
        if (_table->ItemGetSockets((void*)itemEntityHandle, &raw) != NmStatus.Ok)
        {
            return null;
        }

        int socketCount = (int)Math.Min(raw.SocketCount, 6u);
        int groupCount = (int)Math.Min(raw.LinkGroupCount, 6u);
        var linkGroups = new int[groupCount];
        for (int g = 0; g < groupCount; g++)
        {
            linkGroups[g] = raw.LinkGroups[g];
        }

        var sockets = new List<ItemSocketInfo>(socketCount);
        int currentGroup = 0;
        int remainingInGroup = groupCount > 0 ? linkGroups[0] : 0;
        for (int i = 0; i < socketCount; i++)
        {
            while (remainingInGroup <= 0 && currentGroup + 1 < groupCount)
            {
                currentGroup++;
                remainingInGroup = linkGroups[currentGroup];
            }

            int groupIndex = groupCount > 0 ? currentGroup : i;
            if (remainingInGroup > 0)
            {
                remainingInGroup--;
            }

            byte colorByte = raw.Colors[i];
            ItemSocketColor color = Enum.IsDefined(typeof(ItemSocketColor), colorByte)
                ? (ItemSocketColor)colorByte
                : ItemSocketColor.Unknown;
            nint gemHandle = unchecked((nint)raw.SocketedGems[i]);
            ItemDetails? gemDetails = inspectGems && gemHandle != nint.Zero
                ? GetItemDetailsInternal(gemHandle, null, inspectSocketedGems: false)
                : null;
            sockets.Add(new ItemSocketInfo(i, groupIndex, color, gemHandle, gemDetails));
        }

        return new ItemSocketsInfo(socketCount, linkGroups, sockets, raw.HiddenSockets != 0);
    }

    /// <inheritdoc/>
    public ItemDetails? GetItemDetails(nint itemEntityHandle, HoveredItemInfo? baseSnapshot = null) =>
        GetItemDetailsInternal(itemEntityHandle, baseSnapshot, inspectSocketedGems: true);

    private ItemDetails? GetItemDetailsInternal(nint itemEntityHandle, HoveredItemInfo? baseSnapshot, bool inspectSocketedGems)
    {
        if (itemEntityHandle == nint.Zero || _table->ItemGetDetails is null)
        {
            return null;
        }

        NmItemDetails d = default;
        d.StructSize = (uint)sizeof(NmItemDetails);
        if (_table->ItemGetDetails((void*)itemEntityHandle, &d) != NmStatus.Ok)
        {
            return null;
        }

        IReadOnlyList<ItemModInfo> allMods = GetItemMods(itemEntityHandle, ItemModKindMask.All);
        var implicits = new List<ItemModInfo>();
        var explicits = new List<ItemModInfo>();
        var crafted = new List<ItemModInfo>();
        var fractured = new List<ItemModInfo>();
        var enchants = new List<ItemModInfo>();
        var scourge = new List<ItemModInfo>();
        var hidden = new List<ItemModInfo>();

        foreach (ItemModInfo mod in allMods)
        {
            switch (mod.Kind)
            {
                case ItemModKind.Implicit:
                    implicits.Add(mod);
                    break;
                case ItemModKind.Enchant:
                    enchants.Add(mod);
                    break;
                case ItemModKind.Scourge:
                    scourge.Add(mod);
                    break;
                case ItemModKind.Hidden:
                    hidden.Add(mod);
                    break;
                default:
                    if (mod.IsCrafted)
                    {
                        crafted.Add(mod);
                    }
                    else if (mod.IsFractured)
                    {
                        fractured.Add(mod);
                    }
                    else
                    {
                        explicits.Add(mod);
                    }

                    break;
            }
        }

        ItemSocketsInfo sockets = GetItemSockets(itemEntityHandle, inspectSocketedGems) ?? ItemSocketsInfo.Empty;
        return new ItemDetails
        {
            EntityHandle = itemEntityHandle,
            ItemId = baseSnapshot?.ItemId ?? 0u,
            InventoryId = baseSnapshot?.InventoryId ?? 0u,
            GridX = baseSnapshot?.GridX ?? 0,
            GridY = baseSnapshot?.GridY ?? 0,
            Width = baseSnapshot?.Width ?? 1,
            Height = baseSnapshot?.Height ?? 1,
            MetadataPath = baseSnapshot?.MetadataPath ?? string.Empty,
            BaseName = baseSnapshot?.BaseName ?? string.Empty,
            ItemName = d.GetItemName(),
            StackSize = baseSnapshot?.StackSize ?? 1u,
            MaxStackSize = baseSnapshot?.MaxStackSize ?? 1u,
            Rarity = MapItemRarity(d.Rarity),
            ItemLevel = checked((int)d.ItemLevel),
            RequiredLevel = checked((int)d.ReqLevel),
            Quality = d.Quality,
            IsIdentified = d.Identified != 0,
            IsCorrupted = d.Corrupted != 0,
            IsAccountBound = d.AccountBound != 0,
            IsMirrored = d.Mirrored != 0,
            IsSplit = d.Split != 0,
            IsSynthesised = d.Synthesised != 0,
            IsFractured = d.FracturedCount > 0 || fractured.Count > 0,
            FracturedModCount = d.FracturedCount,
            IsFoil = d.Foil != 0,
            CannotUse = d.CannotUse != 0,
            Influences = (ItemInfluenceFlags)d.InfluencesMask,
            ComponentFlags = (ItemDetailsComponentFlags)d.HasFlags,
            BaseHash32 = d.BaseHash32,
            ImplicitMods = implicits,
            ExplicitMods = explicits,
            CraftedMods = crafted,
            FracturedMods = fractured,
            EnchantMods = enchants,
            ScourgeMods = scourge,
            HiddenMods = hidden,
            Sockets = sockets,
            GemLevel = checked((int)d.GemLevel),
            GemMaxLevel = checked((int)d.GemMaxLevel),
            GemExperience = d.GemExperience,
            GemFlags = d.GemFlags,
            MapTier = d.MapTier,
            Armour = d.Armour,
            Evasion = d.Evasion,
            EnergyShield = d.EnergyShield,
            Ward = d.Ward,
            BlockChance = d.BlockChance,
            PhysicalDamageMin = d.PhysMin,
            PhysicalDamageMax = d.PhysMax,
            FireDamageMin = d.FireMin,
            FireDamageMax = d.FireMax,
            ColdDamageMin = d.ColdMin,
            ColdDamageMax = d.ColdMax,
            LightningDamageMin = d.LightningMin,
            LightningDamageMax = d.LightningMax,
            ChaosDamageMin = d.ChaosMin,
            ChaosDamageMax = d.ChaosMax,
            AttackTimeMs = d.AttackTimeMs,
            CriticalStrikeChanceBasisPoints = d.CritChance,
            WeaponRange = d.WeaponRange,
            CurrentCharges = d.CurrentCharges,
            MaxCharges = d.MaxCharges,
            ChargesPerUse = d.ChargesPerUse,
            MemoryStrands = d.MemoryStrands,
        };
    }

    private static List<ItemModInfo> MapItemMods(NmItemMod[] buf, int count)
    {
        var list = new List<ItemModInfo>(count);
        for (int i = 0; i < count; i++)
        {
            NmItemMod m = buf[i];
            int vc = (int)Math.Min(m.ValueCount, 8u);
            var vals = new int[vc];
            for (int v = 0; v < vc; v++)
            {
                vals[v] = m.Values[v];
            }

            ItemModKind kind = Enum.IsDefined(typeof(ItemModKind), (int)m.ModKind)
                ? (ItemModKind)(int)m.ModKind
                : ItemModKind.Explicit;
            list.Add(new ItemModInfo(
                Kind: kind,
                Id: m.GetId(),
                Name: m.GetName(),
                Domain: m.Domain,
                GenerationType: m.GenerationType,
                Hash32: m.Hash32,
                Hash16: m.Hash16,
                IsCrafted: m.IsCrafted != 0,
                IsFractured: m.IsFractured != 0,
                Values: vals));
        }

        return list;
    }

    /// <inheritdoc/>
    public IReadOnlyList<StashTabInfo> GetStashTabs(StashMode mode = StashMode.Personal)
    {
        if (_table->StashListTabs is null)
        {
            return [];
        }

        uint cap = 64;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var buf = new NmStashTabInfo[cap];
            uint count = 0;
            uint total = 0;
            fixed (NmStashTabInfo* pBuf = buf)
            {
                NmStatus st = _table->StashListTabs((uint)mode, pBuf, cap, &count, &total);
                if (st == NmStatus.ErrBufferTooSmall || total > cap)
                {
                    cap = Math.Max(total, cap * 2);
                    continue;
                }

                if (st != NmStatus.Ok)
                {
                    return [];
                }
            }

            int n = checked((int)Math.Min(count, cap));
            var list = new List<StashTabInfo>(n);
            for (int i = 0; i < n; i++)
            {
                NmStashTabInfo t = buf[i];
                StashTabType tabType = Enum.IsDefined(typeof(StashTabType), (int)t.StashType)
                    ? (StashTabType)(int)t.StashType
                    : StashTabType.Unknown;
                StashMode tabMode = Enum.IsDefined(typeof(StashMode), t.StashMode)
                    ? (StashMode)t.StashMode
                    : mode;
                list.Add(new StashTabInfo(
                    Index: checked((int)t.TabIndex),
                    Id: t.TabId,
                    Type: tabType,
                    Name: t.GetName(),
                    MapTier: null,
                    IsGuild: tabMode == StashMode.Guild,
                    IsRemoveOnly: (t.Flags & 0x08u) != 0,
                    Color: t.Colour,
                    ParentFolderIndex: t.ParentFolderIndex >= 0 ? t.ParentFolderIndex : null)
                {
                    Flags = t.Flags,
                    Mode = tabMode,
                });
            }

            return list;
        }

        return [];
    }

    /// <inheritdoc/>
    public bool SelectStashTab(StashMode mode, int tabIndex) =>
        tabIndex >= 0 && _table->StashSelectTab is not null &&
        _table->StashSelectTab((uint)mode, (uint)tabIndex) == NmStatus.Ok;

    /// <inheritdoc/>
    public IReadOnlyList<StashAffinityEntry> GetStashAffinities(StashMode mode = StashMode.Personal)
    {
        if (_table->StashGetAffinities is null)
        {
            return [];
        }

        uint cap = 32;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var buf = new NmAffinityTarget[cap];
            uint count = 0;
            uint total = 0;
            fixed (NmAffinityTarget* pBuf = buf)
            {
                NmStatus st = _table->StashGetAffinities((uint)mode, pBuf, cap, &count, &total);
                if (st == NmStatus.ErrBufferTooSmall || total > cap)
                {
                    cap = Math.Max(total, cap * 2);
                    continue;
                }

                if (st != NmStatus.Ok)
                {
                    return [];
                }
            }

            int n = checked((int)Math.Min(count, cap));
            var list = new List<StashAffinityEntry>(n);
            for (int i = 0; i < n; i++)
            {
                list.Add(new StashAffinityEntry(buf[i].TabIndex, buf[i].AffinityId));
            }

            return list;
        }

        return [];
    }

    // ── Enriched WorldEntity, WorldLabel, Lifecycle, Monster Mods & GroundEffect ──────────────

    /// <inheritdoc/>
    public WorldEntityExtraInfo? GetWorldEntityExtra(uint entityId)
    {
        if (_table->WorldGetEntityExtra is null)
        {
            return null;
        }

        NmWorldEntityExtra extra = default;
        extra.StructSize = (uint)sizeof(NmWorldEntityExtra);
        if (_table->WorldGetEntityExtra(entityId, &extra) != NmStatus.Ok)
        {
            return null;
        }

        return new WorldEntityExtraInfo(
            EntityId: extra.EntityId,
            TeamFlags: extra.TeamFlags,
            Rotation: extra.Rotation,
            BoundsX: extra.BoundsX,
            BoundsY: extra.BoundsY,
            BoundsZ: extra.BoundsZ,
            TileHash: extra.TileHash,
            HasTransitionable: extra.HasTransitionable != 0,
            TransitionableState: extra.TransitionableState,
            IsHovered: extra.IsHovered != 0,
            IsStrongbox: extra.IsStrongbox != 0,
            IsLocked: extra.IsLocked != 0,
            IsDestroyed: extra.IsDestroyed != 0,
            DisplayName: extra.GetRenderName());
    }

    /// <inheritdoc/>
    public WorldLabelStateInfo GetWorldLabelState()
    {
        if (_table->WorldGetLabelState is null)
        {
            return new WorldLabelStateInfo(0, nint.Zero, nint.Zero, false);
        }

        NmWorldLabelState state = default;
        state.StructSize = (uint)sizeof(NmWorldLabelState);
        if (_table->WorldGetLabelState(&state) != NmStatus.Ok)
        {
            return new WorldLabelStateInfo(0, nint.Zero, nint.Zero, false);
        }

        return new WorldLabelStateInfo(
            HoveredEntityId: state.HoveredEntityId,
            HoveredEntityHandle: (nint)state.HoveredEntityPtr,
            HoveredLabelHandle: (nint)state.HoveredLabelPtr,
            AlwaysHighlightEnabled: state.AlwaysHighlightToggle != 0);
    }

    /// <inheritdoc/>
    public IDisposable RegisterEntityLifecycleCallback(Action<EntityLifecycleEventArgs> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_phase1Gate)
        {
            _entityLifecycleCallbacks.Add(callback);
            if (!_entityLifecycleNativeHooked && _table->WorldSetEntityLifecycleCallback is not null)
            {
                void* ud = EnsureSelfCallbackUserDataLocked();
                if (_table->WorldSetEntityLifecycleCallback(&OnNativeEntityLifecycle, ud) == NmStatus.Ok)
                {
                    _entityLifecycleNativeHooked = true;
                }
            }
        }

        return new ActionDisposable(() =>
        {
            lock (_phase1Gate)
            {
                _entityLifecycleCallbacks.Remove(callback);
                if (_entityLifecycleCallbacks.Count == 0 && _entityLifecycleNativeHooked && _table->WorldSetEntityLifecycleCallback is not null)
                {
                    _table->WorldSetEntityLifecycleCallback(null, null);
                    _entityLifecycleNativeHooked = false;
                }
            }
        });
    }

    /// <inheritdoc/>
    public IReadOnlyList<ItemModInfo> GetMonsterMods(uint entityId, ItemModKindMask mask = ItemModKindMask.All)
    {
        if (_table->WorldListMonsterMods is null)
        {
            return [];
        }

        uint cap = 16;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var buf = new NmItemMod[cap];
            uint count = 0;
            uint total = 0;
            fixed (NmItemMod* pBuf = buf)
            {
                NmStatus st = _table->WorldListMonsterMods(entityId, (uint)mask, pBuf, cap, &count, &total);
                if (st == NmStatus.ErrBufferTooSmall || total > cap)
                {
                    cap = Math.Max(total, cap * 2);
                    continue;
                }

                if (st != NmStatus.Ok)
                {
                    return [];
                }
            }

            return MapItemMods(buf, checked((int)Math.Min(count, cap)));
        }

        return [];
    }

    /// <inheritdoc/>
    public GroundEffectInfo? GetGroundEffect(uint entityId)
    {
        if (_table->WorldGetGroundEffect is null)
        {
            return null;
        }

        NmGroundEffect ge = default;
        ge.StructSize = (uint)sizeof(NmGroundEffect);
        if (_table->WorldGetGroundEffect(entityId, &ge) != NmStatus.Ok)
        {
            return null;
        }

        return new GroundEffectInfo(
            EntityId: ge.EntityId,
            EffectKind: ge.EffectKind,
            Scale: ge.Scale,
            IsHidden: ge.IsHidden != 0,
            GroundEffectRowHandle: (nint)ge.GroundEffectRow);
    }

    // ── Extended Camera & Overrides (slots 190..191) ───────────────────────────────────────────

    /// <inheritdoc/>
    public CameraStateEx GetCameraStateEx()
    {
        if (_table->CameraGetStateEx is null)
        {
            return CameraStateEx.Invalid;
        }

        NmCameraStateEx ex = default;
        ex.StructSize = (uint)sizeof(NmCameraStateEx);
        if (_table->CameraGetStateEx(&ex) != NmStatus.Ok || ex.Valid == 0)
        {
            return CameraStateEx.Invalid;
        }

        var view = new float[16];
        var proj = new float[16];
        var viewNoShake = new float[16];
        for (int i = 0; i < 16; i++)
        {
            view[i] = ex.ViewMatrix[i];
            proj[i] = ex.ProjMatrix[i];
            viewNoShake[i] = ex.ViewNoShake[i];
        }

        return new CameraStateEx(
            IsValid: true,
            Offset: new WorldPosition3D(ex.Offset[0], ex.Offset[1], ex.Offset[2]),
            ZRotationRadians: ex.ZRotation,
            FocusWorld: new WorldPosition3D(ex.FocusWorld[0], ex.FocusWorld[1], ex.FocusWorld[2]),
            NearPlane: ex.NearPlane,
            FarPlane: ex.FarPlane,
            ViewMatrix: view,
            ProjectionMatrix: proj,
            ViewNoShakeMatrix: viewNoShake);
    }

    /// <inheritdoc/>
    public bool SetCameraOverrides(CameraOverrides? overrides)
    {
        if (_table->CameraSetOverrides is null)
        {
            return false;
        }

        NmCameraOverride raw = default;
        raw.StructSize = (uint)sizeof(NmCameraOverride);
        if (overrides is not null)
        {
            NmCameraOverrideMask mask = NmCameraOverrideMask.None;
            if (overrides.ZRotationRadians is float zRot)
            {
                mask |= NmCameraOverrideMask.ZRotation;
                raw.ZRotation = zRot;
            }

            if (overrides.OffsetX.HasValue || overrides.OffsetY.HasValue || overrides.OffsetZ.HasValue)
            {
                mask |= NmCameraOverrideMask.Offset;
                raw.OffsetX = overrides.OffsetX ?? 0f;
                raw.OffsetY = overrides.OffsetY ?? 0f;
                raw.OffsetZ = overrides.OffsetZ ?? 0f;
            }

            if (overrides.DisableShake is bool disableShake)
            {
                mask |= NmCameraOverrideMask.DisableShake;
                raw.DisableShake = disableShake ? (byte)1 : (byte)0;
            }

            if (overrides.KeepStockFog)
            {
                mask |= NmCameraOverrideMask.StockFog;
            }

            raw.Mask = (uint)mask;
        }

        return _table->CameraSetOverrides(&raw) == NmStatus.Ok;
    }

    // ── Extended Item Filter (slots 192..195) ──────────────────────────────────────────────────

    /// <inheritdoc/>
    public IReadOnlyList<ItemFilterEntry> ListInstalledItemFilters()
    {
        if (_table->FilterListInstalled is null)
        {
            return [];
        }

        uint cap = 32;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var buf = new NmItemFilterEntry[cap];
            uint count = 0;
            uint total = 0;
            fixed (NmItemFilterEntry* pBuf = buf)
            {
                NmStatus st = _table->FilterListInstalled(pBuf, cap, &count, &total);
                if (st == NmStatus.ErrBufferTooSmall || total > cap)
                {
                    cap = Math.Max(total, cap * 2);
                    continue;
                }

                if (st != NmStatus.Ok)
                {
                    return [];
                }
            }

            int n = checked((int)Math.Min(count, cap));
            var list = new List<ItemFilterEntry>(n);
            for (int i = 0; i < n; i++)
            {
                NmItemFilterEntry e = buf[i];
                list.Add(new ItemFilterEntry(
                    Index: e.Index,
                    Name: e.GetName(),
                    Path: e.GetPath(),
                    FilterKind: e.FilterKind,
                    IsActive: e.IsActive != 0,
                    IsOnline: e.IsOnline != 0));
            }

            return list;
        }

        return [];
    }

    /// <inheritdoc/>
    public bool SelectItemFilter(string nameOrPath, uint filterKind = 1)
    {
        if (string.IsNullOrWhiteSpace(nameOrPath) || _table->FilterSelect is null)
        {
            return false;
        }

        byte[] utf8 = ToNullTerminatedUtf8(nameOrPath.Trim());
        fixed (byte* pName = utf8)
        {
            return _table->FilterSelect(pName, filterKind) == NmStatus.Ok;
        }
    }

    /// <inheritdoc/>
    public ItemFilterResult ParseAndEvaluateItemFilter(string filterText, uint entityId, out string? customSound)
    {
        customSound = null;
        if (string.IsNullOrEmpty(filterText) || _table->FilterParseAndEvaluate is null)
        {
            return ItemFilterResult.Unevaluated;
        }

        byte[] textUtf8 = ToNullTerminatedUtf8(filterText);
        NmItemFilterResult res = default;
        res.StructSize = (uint)sizeof(NmItemFilterResult);
        byte[] soundBuf = new byte[512];
        nuint soundLen = 0;
        fixed (byte* pText = textUtf8)
        fixed (byte* pSound = soundBuf)
        {
            NmStatus st = _table->FilterParseAndEvaluate(pText, entityId, &res, pSound, (nuint)soundBuf.Length, &soundLen);
            if (st == NmStatus.ErrBufferTooSmall && soundLen > 0)
            {
                soundBuf = new byte[checked((int)soundLen + 1)];
                fixed (byte* pSound2 = soundBuf)
                {
                    st = _table->FilterParseAndEvaluate(pText, entityId, &res, pSound2, (nuint)soundBuf.Length, &soundLen);
                }
            }

            if (st != NmStatus.Ok)
            {
                return ItemFilterResult.Unevaluated;
            }
        }

        if (soundLen > 0)
        {
            customSound = Encoding.UTF8.GetString(soundBuf, 0, checked((int)soundLen));
        }

        return MapItemFilterResult(in res);
    }

    /// <inheritdoc/>
    public string? GetWorldItemCustomSound(uint entityId)
    {
        if (_table->FilterGetWorldItemCustomSound is null)
        {
            return null;
        }

        nuint length = 0;
        NmStatus st = _table->FilterGetWorldItemCustomSound(entityId, null, 0, &length);
        if ((st != NmStatus.Ok && st != NmStatus.ErrBufferTooSmall) || length == 0)
        {
            return null;
        }

        byte[] buf = new byte[checked((int)length + 1)];
        fixed (byte* pBuf = buf)
        {
            nuint actual = 0;
            if (_table->FilterGetWorldItemCustomSound(entityId, pBuf, (nuint)buf.Length, &actual) == NmStatus.Ok && actual > 0)
            {
                return Encoding.UTF8.GetString(buf, 0, checked((int)actual));
            }
        }

        return null;
    }

    // ── Live Stats Callback & GEAL Stock Builtins (slots 196..198) ─────────────────────────────

    /// <inheritdoc/>
    public IDisposable RegisterStatChangedCallback(Action<uint, int, int> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_phase1Gate)
        {
            _statChangedCallbacks.Add(callback);
            if (!_statChangedNativeHooked && _table->StatsSetChangedCallback is not null)
            {
                void* ud = EnsureSelfCallbackUserDataLocked();
                if (_table->StatsSetChangedCallback(&OnNativeStatChanged, ud) == NmStatus.Ok)
                {
                    _statChangedNativeHooked = true;
                }
            }
        }

        return new ActionDisposable(() =>
        {
            lock (_phase1Gate)
            {
                _statChangedCallbacks.Remove(callback);
                if (_statChangedCallbacks.Count == 0 && _statChangedNativeHooked && _table->StatsSetChangedCallback is not null)
                {
                    _table->StatsSetChangedCallback(null, null);
                    _statChangedNativeHooked = false;
                }
            }
        });
    }

    /// <inheritdoc/>
    public IReadOnlyList<string> GetStockGealBuiltins()
    {
        if (_table->GealGetStockBuiltinCount is null || _table->GealGetStockBuiltinAt is null)
        {
            return [];
        }

        uint count = 0;
        if (_table->GealGetStockBuiltinCount(&count) != NmStatus.Ok || count == 0)
        {
            return [];
        }

        var result = new List<string>(checked((int)count));
        byte[] buf = new byte[256];
        for (uint i = 0; i < count; i++)
        {
            nuint len = 0;
            fixed (byte* pBuf = buf)
            {
                NmStatus st = _table->GealGetStockBuiltinAt(i, pBuf, (nuint)buf.Length, &len);
                if (st == NmStatus.ErrBufferTooSmall && len > 0)
                {
                    buf = new byte[checked((int)len + 1)];
                    fixed (byte* pBuf2 = buf)
                    {
                        st = _table->GealGetStockBuiltinAt(i, pBuf2, (nuint)buf.Length, &len);
                    }
                }

                if (st == NmStatus.Ok && len > 0)
                {
                    result.Add(Encoding.UTF8.GetString(buf, 0, checked((int)len)));
                }
            }
        }

        return result;
    }

    // ── Buffs (slots 204..205) ─────────────────────────────────────────────────────────────────

    /// <inheritdoc/>
    public IReadOnlyList<ActiveBuffInfo> GetEntityBuffs(uint entityId = 0)
    {
        if (_table->WorldListEntityBuffs is null)
        {
            return [];
        }

        uint cap = 32;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var buf = new NmBuffInfo[cap];
            uint count = 0;
            uint total = 0;
            fixed (NmBuffInfo* pBuf = buf)
            {
                NmStatus st = _table->WorldListEntityBuffs(entityId, pBuf, cap, &count, &total);
                if (st == NmStatus.ErrBufferTooSmall || total > cap)
                {
                    cap = Math.Max(total, cap * 2);
                    continue;
                }

                if (st != NmStatus.Ok)
                {
                    return [];
                }
            }

            int n = checked((int)Math.Min(count, cap));
            var list = new List<ActiveBuffInfo>(n);
            for (int i = 0; i < n; i++)
            {
                list.Add(MapBuffInfo(in buf[i]));
            }

            return list;
        }

        return [];
    }

    /// <inheritdoc/>
    public IDisposable RegisterBuffCallback(Action<BuffChangedEventArgs> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_phase1Gate)
        {
            _buffCallbacks.Add(callback);
            if (!_buffNativeHooked && _table->WorldSetBuffCallback is not null)
            {
                void* ud = EnsureSelfCallbackUserDataLocked();
                if (_table->WorldSetBuffCallback(&OnNativeBuffEvent, ud) == NmStatus.Ok)
                {
                    _buffNativeHooked = true;
                }
            }
        }

        return new ActionDisposable(() =>
        {
            lock (_phase1Gate)
            {
                _buffCallbacks.Remove(callback);
                if (_buffCallbacks.Count == 0 && _buffNativeHooked && _table->WorldSetBuffCallback is not null)
                {
                    _table->WorldSetBuffCallback(null, null);
                    _buffNativeHooked = false;
                }
            }
        });
    }

    private static ActiveBuffInfo MapBuffInfo(in NmBuffInfo b) =>
        new(
            BuffId: b.GetId(),
            DisplayName: b.GetName(),
            Charges: b.Charges,
            Duration: b.Duration,
            TimeLeft: b.TimeLeft,
            TimeRate: b.TimeRate,
            SourceEntityId: b.SourceEntityId,
            BuffCategory: b.BuffCategory,
            InstanceId: b.InstanceId,
            SkillId: b.SkillId,
            FlaskSlot: b.FlaskSlot,
            IsDebuff: b.IsDebuff != 0,
            IsFlask: b.IsFlask != 0,
            IsInvisible: b.IsInvisible != 0,
            IsRemovable: b.IsRemovable != 0,
            DisplayMode: b.DisplayMode,
            Flags: b.Flags);

    // ── Player Identity, Lifecycle & Actor/Skills (slots 206..210) ─────────────────────────────

    /// <inheritdoc/>
    public PlayerIdentityInfo? GetPlayerIdentity(uint entityId = 0)
    {
        if (_table->WorldGetPlayerIdentity is null)
        {
            return null;
        }

        NmPlayerIdentity id = default;
        id.StructSize = (uint)sizeof(NmPlayerIdentity);
        if (_table->WorldGetPlayerIdentity(entityId, &id) != NmStatus.Ok)
        {
            return null;
        }

        return new PlayerIdentityInfo(
            EntityId: id.EntityId,
            CharacterName: id.GetCharacterName(),
            ClassId: id.ClassId,
            ClassName: PlayerClassNames.GetClassName(id.ClassId),
            AscendancyId: id.AscendancyId,
            AscendancyName: PlayerClassNames.GetAscendancyName(id.ClassId, id.AscendancyId),
            Level: id.Level,
            Experience: id.Experience,
            IsDead: id.IsDead != 0,
            AllocationKey: id.AllocationKey,
            PortraitFrame: id.PortraitFrame,
            PortraitId: id.PortraitId);
    }

    /// <inheritdoc/>
    public IDisposable RegisterPlayerLifecycleCallback(Action<int, uint, uint, uint> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_phase1Gate)
        {
            _playerLifecycleCallbacks.Add(callback);
            if (!_playerLifecycleNativeHooked && _table->WorldSetPlayerLifecycleCallback is not null)
            {
                void* ud = EnsureSelfCallbackUserDataLocked();
                if (_table->WorldSetPlayerLifecycleCallback(&OnNativePlayerLifecycle, ud) == NmStatus.Ok)
                {
                    _playerLifecycleNativeHooked = true;
                }
            }
        }

        return new ActionDisposable(() =>
        {
            lock (_phase1Gate)
            {
                _playerLifecycleCallbacks.Remove(callback);
                if (_playerLifecycleCallbacks.Count == 0 && _playerLifecycleNativeHooked && _table->WorldSetPlayerLifecycleCallback is not null)
                {
                    _table->WorldSetPlayerLifecycleCallback(null, null);
                    _playerLifecycleNativeHooked = false;
                }
            }
        });
    }

    /// <inheritdoc/>
    public ActorStateInfo? GetActorState(uint entityId = 0)
    {
        if (_table->WorldGetActorState is null)
        {
            return null;
        }

        NmActorState s = default;
        s.StructSize = (uint)sizeof(NmActorState);
        if (_table->WorldGetActorState(entityId, &s) != NmStatus.Ok)
        {
            return null;
        }

        return new ActorStateInfo(
            EntityId: s.EntityId,
            CurrentAnimationId: s.CurrentAnimationId,
            PreviousAnimationId: s.PrevAnimationId,
            Flags: s.Flags,
            Flags2: s.Flags2,
            CurrentSkillId: s.CurrentSkillId,
            CurrentActionSeq: s.CurrentActionSeq,
            CurrentActionFlags: s.CurrentActionFlags,
            TargetEntityId: s.CurrentTargetEntityId,
            TargetGridX: s.CurrentTargetGridX,
            TargetGridY: s.CurrentTargetGridY,
            QueuedSkillId: s.QueuedSkillId,
            SkillCount: checked((int)s.SkillCount),
            DeployedCount: checked((int)s.DeployedCount))
        {
            AnimationElapsedTime = s.AnimationElapsedTime,
            AnimationDuration = s.AnimationDuration,
            AnimationPlaybackSpeed = s.AnimationPlaybackSpeed,
            AnimationNormalizedProgress = s.AnimationNormalizedProgress,
        };
    }

    /// <inheritdoc/>
    public IReadOnlyList<ActorSkillInfo> GetActorSkills(uint entityId = 0)
    {
        if (_table->WorldListActorSkills is null)
        {
            return [];
        }

        uint cap = 32;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var buf = new NmActorSkill[cap];
            uint count = 0;
            uint total = 0;
            fixed (NmActorSkill* pBuf = buf)
            {
                NmStatus st = _table->WorldListActorSkills(entityId, pBuf, cap, &count, &total);
                if (st == NmStatus.ErrBufferTooSmall || total > cap)
                {
                    cap = Math.Max(total, cap * 2);
                    continue;
                }

                if (st != NmStatus.Ok)
                {
                    return [];
                }
            }

            int n = checked((int)Math.Min(count, cap));
            var list = new List<ActorSkillInfo>(n);
            for (int i = 0; i < n; i++)
            {
                NmActorSkill sk = buf[i];
                list.Add(new ActorSkillInfo(
                    SkillId: sk.SkillId,
                    ActionTypeId: sk.ActionTypeId,
                    InternalId: sk.GetInternalId(),
                    BaseCooldownMs: sk.BaseCooldownMs,
                    CooldownMs: sk.CooldownMs,
                    MaxUses: sk.MaxUses,
                    ActiveUses: sk.ActiveUses,
                    NextChargeRemainingSeconds: sk.NextChargeRemainingSec,
                    NextChargeTotalSeconds: sk.NextChargeTotalSec,
                    VaalSoulsCurrent: sk.VaalSoulsCurrent,
                    VaalSoulsCapacity: sk.VaalSoulsCapacity,
                    IsVaal: sk.IsVaal != 0,
                    IsOnCooldown: sk.OnCooldown != 0));
            }

            return list;
        }

        return [];
    }

    /// <inheritdoc/>
    public IReadOnlyList<DeployedObjectInfo> GetDeployedObjects(uint entityId = 0)
    {
        if (_table->WorldListDeployedObjects is null)
        {
            return [];
        }

        uint cap = 32;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var buf = new NmDeployedObject[cap];
            uint count = 0;
            uint total = 0;
            fixed (NmDeployedObject* pBuf = buf)
            {
                NmStatus st = _table->WorldListDeployedObjects(entityId, pBuf, cap, &count, &total);
                if (st == NmStatus.ErrBufferTooSmall || total > cap)
                {
                    cap = Math.Max(total, cap * 2);
                    continue;
                }

                if (st != NmStatus.Ok)
                {
                    return [];
                }
            }

            int n = checked((int)Math.Min(count, cap));
            var list = new List<DeployedObjectInfo>(n);
            for (int i = 0; i < n; i++)
            {
                list.Add(new DeployedObjectInfo(buf[i].EntityId, buf[i].SkillId, buf[i].ObjectTypeId));
            }

            return list;
        }

        return [];
    }

    // ── Terrain & Minimap (slots 211..214) ─────────────────────────────────────────────────────

    /// <inheritdoc/>
    public TerrainInfo? GetTerrainInfo()
    {
        if (_table->WorldGetTerrainInfo is null)
        {
            return null;
        }

        NmTerrainInfo info = default;
        info.StructSize = (uint)sizeof(NmTerrainInfo);
        if (_table->WorldGetTerrainInfo(&info) != NmStatus.Ok)
        {
            return null;
        }

        return new TerrainInfo(
            TilesX: info.TilesX,
            TilesY: info.TilesY,
            Width: checked((int)info.CellsX),
            Height: checked((int)info.CellsY),
            RowStrideBytes: checked((int)info.RowStrideBytes),
            Layer0ByteLength: checked((int)info.Layer0ByteLen),
            Layer1ByteLength: checked((int)info.Layer1ByteLen),
            HeightStep: info.HeightStep,
            TileHash: info.TileHash);
    }

    /// <inheritdoc/>
    public byte[]? ReadTerrainWalkability(uint layer = 0)
    {
        if (_table->WorldReadTerrainWalkability is null)
        {
            return null;
        }

        uint required = 0;
        NmStatus st = _table->WorldReadTerrainWalkability(layer, null, 0, &required);
        if ((st != NmStatus.Ok && st != NmStatus.ErrBufferTooSmall) || required == 0)
        {
            return null;
        }

        byte[] buf = new byte[checked((int)required)];
        uint written = 0;
        fixed (byte* pBuf = buf)
        {
            st = _table->WorldReadTerrainWalkability(layer, pBuf, required, &written);
            if (st != NmStatus.Ok)
            {
                return null;
            }
        }

        if (written < (uint)buf.Length)
        {
            Array.Resize(ref buf, checked((int)written));
        }

        return buf;
    }

    /// <inheritdoc/>
    public bool TryGetTerrainHeight(float x, float y, bool isGridCoords, out float height)
    {
        height = 0f;
        if (_table->WorldGetTerrainHeight is null)
        {
            return false;
        }

        float h = 0f;
        if (_table->WorldGetTerrainHeight(x, y, isGridCoords ? 1 : 0, &h) != NmStatus.Ok)
        {
            return false;
        }

        height = h;
        return true;
    }

    /// <inheritdoc/>
    public IReadOnlyList<MinimapIconInfo> GetMinimapIcons()
    {
        if (_table->WorldListMinimapIcons is null)
        {
            return [];
        }

        uint cap = 64;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var buf = new NmMinimapIcon[cap];
            uint count = 0;
            uint total = 0;
            fixed (NmMinimapIcon* pBuf = buf)
            {
                NmStatus st = _table->WorldListMinimapIcons(pBuf, cap, &count, &total);
                if (st == NmStatus.ErrBufferTooSmall || total > cap)
                {
                    cap = Math.Max(total, cap * 2);
                    continue;
                }

                if (st != NmStatus.Ok)
                {
                    return [];
                }
            }

            int n = checked((int)Math.Min(count, cap));
            var list = new List<MinimapIconInfo>(n);
            for (int i = 0; i < n; i++)
            {
                NmMinimapIcon m = buf[i];
                list.Add(new MinimapIconInfo(
                    EntityId: m.EntityId,
                    IconId: m.GetIconId(),
                    WorldX: m.WorldX,
                    WorldY: m.WorldY,
                    GridX: m.GridX,
                    GridY: m.GridY,
                    MinimapRadius: m.MinimapRadius,
                    LargeMapRadius: m.LargeMapRadius,
                    IsHidden: m.IsHidden != 0,
                    HasVisibilityOverride: m.HasVisOverride != 0));
            }

            return list;
        }

        return [];
    }

    // ── Passive & Atlas Tree (slots 215..217) ──────────────────────────────────────────────────

    /// <inheritdoc/>
    public PassiveTreeStateInfo? GetPassiveTreeState(bool atlasTree = false)
    {
        if (_table->PassiveGetTreeState is null)
        {
            return null;
        }

        NmPassiveTreeState s = default;
        s.StructSize = (uint)sizeof(NmPassiveTreeState);
        if (_table->PassiveGetTreeState(atlasTree ? 1 : 0, &s) != NmStatus.Ok)
        {
            return null;
        }

        return new PassiveTreeStateInfo(
            IsAtlasTree: s.IsAtlas != 0,
            AllocatedCount: checked((int)s.AllocatedCount),
            ClusterCount: checked((int)s.ClusterCount),
            UnspentPoints: checked((int)s.UnspentPoints),
            UnspentAscendancyPoints: checked((int)s.UnspentAscendancy),
            RefundPoints: checked((int)s.RefundPoints),
            AscendancyTotal: checked((int)s.AscendancyTotal),
            AscendancyAllocated: checked((int)s.AscendancyAllocated),
            AtlasPresetIndex: checked((int)s.AtlasPresetIndex),
            ClassId: s.ClassId,
            AscendancyId: s.AscendancyId,
            Level: checked((int)s.Level));
    }

    /// <inheritdoc/>
    public IReadOnlyList<ushort> GetAllocatedPassives(bool atlasTree = false, bool includeClusters = true)
    {
        if (_table->PassiveListAllocated is null)
        {
            return [];
        }

        uint cap = 256;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var buf = new ushort[cap];
            uint count = 0;
            uint total = 0;
            fixed (ushort* pBuf = buf)
            {
                NmStatus st = _table->PassiveListAllocated(atlasTree ? 1 : 0, includeClusters ? 1 : 0, pBuf, cap, &count, &total);
                if (st == NmStatus.ErrBufferTooSmall || total > cap)
                {
                    cap = Math.Max(total, cap * 2);
                    continue;
                }

                if (st != NmStatus.Ok)
                {
                    return [];
                }
            }

            int n = checked((int)Math.Min(count, cap));
            var result = new ushort[n];
            Array.Copy(buf, result, n);
            return result;
        }

        return [];
    }

    /// <inheritdoc/>
    public bool SetPassiveSearchText(bool atlasTree, string query)
    {
        if (_table->PassiveSetSearchText is null)
        {
            return false;
        }

        byte[] utf8 = ToNullTerminatedUtf8(query ?? string.Empty);
        fixed (byte* pQuery = utf8)
        {
            return _table->PassiveSetSearchText(atlasTree ? 1 : 0, pQuery) == NmStatus.Ok;
        }
    }

    // ── Read-Only Stock Packet Observer (slots 221..222) ───────────────────────────────────────

    /// <inheritdoc/>
    public IDisposable RegisterPacketObserver(PacketObserverFlags flags, Action<ObservedPacketEventArgs> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        lock (_phase1Gate)
        {
            if (Volatile.Read(ref _disposed) || flags == PacketObserverFlags.None || _table->NetRegisterPacketObserver is null)
            {
                return NoopDisposable.Instance;
            }

            nint id = checked((nint)Interlocked.Increment(ref s_nextPacketObserverId));
            s_packetObservers[id] = new PacketObserverWrapper(this, callback);
            ulong token = 0;
            NmStatus st = _table->NetRegisterPacketObserver((uint)flags, &OnNativePacketObserved, (void*)id, &token);
            if (st != NmStatus.Ok)
            {
                s_packetObservers.TryRemove(id, out _);
                return NoopDisposable.Instance;
            }

            _packetObserverTokens.Add(id, token);
            return new ActionDisposable(() =>
            {
                lock (_phase1Gate)
                {
                    UnregisterPacketObserverLocked(id);
                }
            });
        }
    }

    private void UnregisterPacketObserverLocked(nint id)
    {
        if (!_packetObserverTokens.Remove(id, out ulong token)) return;
        s_packetObservers.TryRemove(id, out _);
        if (_table->NetUnregisterPacketObserver is not null)
        {
            _table->NetUnregisterPacketObserver(token);
        }
    }

    // ── Unmanaged Callbacks & Cleanup ──────────────────────────────────────────────────────────

    private void DisposeAbi090Locked()
    {
        if (_entityLifecycleNativeHooked && _table->WorldSetEntityLifecycleCallback is not null)
        {
            _table->WorldSetEntityLifecycleCallback(null, null);
            _entityLifecycleNativeHooked = false;
        }

        if (_statChangedNativeHooked && _table->StatsSetChangedCallback is not null)
        {
            _table->StatsSetChangedCallback(null, null);
            _statChangedNativeHooked = false;
        }

        if (_buffNativeHooked && _table->WorldSetBuffCallback is not null)
        {
            _table->WorldSetBuffCallback(null, null);
            _buffNativeHooked = false;
        }

        if (_playerLifecycleNativeHooked && _table->WorldSetPlayerLifecycleCallback is not null)
        {
            _table->WorldSetPlayerLifecycleCallback(null, null);
            _playerLifecycleNativeHooked = false;
        }

        foreach (nint id in _packetObserverTokens.Keys.ToArray())
        {
            UnregisterPacketObserverLocked(id);
        }

        _entityLifecycleCallbacks.Clear();
        _statChangedCallbacks.Clear();
        _buffCallbacks.Clear();
        _playerLifecycleCallbacks.Clear();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeEntityLifecycle(int eventKind, uint entityId, NmWorldEntitySnapshot* snapshotPtr, void* userData)
    {
        if (userData is null)
        {
            return;
        }

        try
        {
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (!handle.IsAllocated || handle.Target is not NativeShimBridge bridge || Volatile.Read(ref bridge._disposed))
            {
                return;
            }

            using GameThreadScope _ = bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
            Action<EntityLifecycleEventArgs>[] listeners;
            lock (bridge._phase1Gate)
            {
                if (bridge._entityLifecycleCallbacks.Count == 0)
                {
                    return;
                }

                listeners = [.. bridge._entityLifecycleCallbacks];
            }

            WorldEntitySnapshot? snapshot = snapshotPtr is not null ? MapWorldEntitySnapshot(in *snapshotPtr) : null;
            var args = new EntityLifecycleEventArgs(entityId, (NmEntityLifecycleEvent)eventKind == NmEntityLifecycleEvent.Spawned, snapshot);
            foreach (Action<EntityLifecycleEventArgs> cb in listeners)
            {
                try { cb(args); } catch { }
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeStatChanged(uint entityId, int statId, int newValue, void* userData)
    {
        if (userData is null)
        {
            return;
        }

        try
        {
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (!handle.IsAllocated || handle.Target is not NativeShimBridge bridge || Volatile.Read(ref bridge._disposed))
            {
                return;
            }

            using GameThreadScope _ = bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
            Action<uint, int, int>[] listeners;
            lock (bridge._phase1Gate)
            {
                if (bridge._statChangedCallbacks.Count == 0)
                {
                    return;
                }

                listeners = [.. bridge._statChangedCallbacks];
            }

            foreach (Action<uint, int, int> cb in listeners)
            {
                try { cb(entityId, statId, newValue); } catch { }
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeBuffEvent(int eventKind, uint entityId, ushort instanceId, NmBuffInfo* buffOrNull, void* userData)
    {
        if (userData is null)
        {
            return;
        }

        try
        {
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (!handle.IsAllocated || handle.Target is not NativeShimBridge bridge || Volatile.Read(ref bridge._disposed))
            {
                return;
            }

            using GameThreadScope _ = bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
            Action<BuffChangedEventArgs>[] listeners;
            lock (bridge._phase1Gate)
            {
                if (bridge._buffCallbacks.Count == 0)
                {
                    return;
                }

                listeners = [.. bridge._buffCallbacks];
            }

            ActiveBuffInfo? buff = buffOrNull is not null ? MapBuffInfo(in *buffOrNull) : null;
            var args = new BuffChangedEventArgs(entityId, instanceId, (NmBuffEventKind)eventKind == NmBuffEventKind.Added, buff);
            foreach (Action<BuffChangedEventArgs> cb in listeners)
            {
                try { cb(args); } catch { }
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativePlayerLifecycle(int eventKind, uint entityId, uint param0, uint param1, void* userData)
    {
        if (userData is null)
        {
            return;
        }

        try
        {
            GCHandle handle = GCHandle.FromIntPtr((nint)userData);
            if (!handle.IsAllocated || handle.Target is not NativeShimBridge bridge || Volatile.Read(ref bridge._disposed))
            {
                return;
            }

            using GameThreadScope _ = bridge.EnterNativeGameThreadScope(captureGameThreadId: true);
            Action<int, uint, uint, uint>[] listeners;
            lock (bridge._phase1Gate)
            {
                if (bridge._playerLifecycleCallbacks.Count == 0)
                {
                    return;
                }

                listeners = [.. bridge._playerLifecycleCallbacks];
            }

            foreach (Action<int, uint, uint, uint> cb in listeners)
            {
                try { cb(eventKind, entityId, param0, param1); } catch { }
            }
        }
        catch
        {
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativePacketObserved(int direction, ushort opcode, uint rulesetId, byte* payload, uint payloadLen, void* userData)
    {
        if (userData is null)
        {
            return;
        }

        try
        {
            if (!s_packetObservers.TryGetValue((nint)userData, out PacketObserverWrapper? wrapper) ||
                Volatile.Read(ref wrapper.Bridge._disposed))
            {
                return;
            }

            byte[] copy = payload is not null && payloadLen > 0
                ? new ReadOnlySpan<byte>(payload, checked((int)payloadLen)).ToArray()
                : [];
            PacketDirection dir = (NmPacketDir)direction == NmPacketDir.C2s
                ? PacketDirection.ClientToServer
                : PacketDirection.ServerToClient;
            uint? optRuleset = (opcode is 0x02C9 or 0x02CA) && rulesetId != 0 ? rulesetId : null;
            wrapper.Callback(new ObservedPacketEventArgs(dir, opcode, optRuleset, copy));
        }
        catch
        {
        }
    }
}

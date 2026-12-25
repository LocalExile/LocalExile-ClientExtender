using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using LocalExile.Client.Host.Addresses;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Raw;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class GameStructTests : IDisposable
{
    private readonly SimulatedNativeBridge _bridge = new();

    public void Dispose() => _bridge.Dispose();

    private static readonly StructOffsetEntry[] SyntheticOffsets =
    [
        new("network.app.instance_client", "App", 0x10, "InstanceClient*", "static_verified"),
        new("network.instance_client.world", "InstanceClient", 0x8, "ClientWorld*", "static_verified"),
        new("world.client_world.area_level", "ClientWorld", 0x4, "uint8_t", "static_verified"),
        new("world.client_world.local_player", "ClientWorld", 0x20, "Entity*", "static_verified"),
        new("world.client_world.position", "ClientWorld", 0x30, "float[3]", "static_verified"),
        new("world.client_world.user_data", "ClientWorld", 0x38, "void*", "static_verified"),
        new("entity.client_entity.id", "ClientEntity", 0x0, "uint32_t", "static_verified"),
        new("components.life.cur_hp", "Life", 0x8, "int32_t", "live_verified"),
        new("components.life.hp_pool", "Life", 0x10, "LifePool", "static_verified"),
        new("components.life.reserved", "Life", 0x20, "size_t", "static_verified"),
        new("x.dup", "Dup", 0x0, "int32_t", "static_verified"),
        new("y.dup", "Dup", 0x4, "int32_t", "static_verified"),
        new("components.life.max_es", "Life", 0x18, "int32_t", "unverified_3_29_3c"),
        new("ui.panel.children", "Panel", 0x8, "Control**", "static_verified"),
    ];

    private (RawMemoryService Raw, JsonAddressLibrary Lib, nint GlobalSlot) CreateSynthetic()
    {
        nint slot = _bridge.AllocateSimulatedMemory(8);
        var lib = new JsonAddressLibrary(
            ClientBuildId.Build3293d,
            "3.29.3d",
            slot,
            [new AddressEntry("network.app_global", 0, "network", "static_verified", Kind: "data")],
            offsets: SyntheticOffsets);
        return (new RawMemoryService(lib, _bridge), lib, slot);
    }

    [Fact]
    public void AddressLibrary_TryGetOffsetEntry_ExposesTypeAndStatusThroughTheSdkInterface()
    {
        (_, JsonAddressLibrary lib, _) = CreateSynthetic();
        IAddressLibrary sdk = lib;

        Assert.Equal(SyntheticOffsets.Length, sdk.Offsets.Count);
        Assert.True(sdk.TryGetOffsetEntry("COMPONENTS.LIFE.CUR_HP", out StructOffsetEntry? entry));
        Assert.Equal(new StructOffsetEntry("components.life.cur_hp", "Life", 0x8, "int32_t", "live_verified"), entry);
        Assert.True(entry.IsVerified);
        Assert.False(sdk.TryGetOffsetEntry("components.life.nope", out entry));
        Assert.Null(entry);
        Assert.False(sdk.TryGetOffsetEntry(" ", out _));
        Assert.False(sdk.TryGetOffsetEntry(null!, out _));
    }

    [Fact]
    public void TryRead_FieldByShortAndFullName()
    {
        (RawMemoryService raw, JsonAddressLibrary lib, _) = CreateSynthetic();
        nint life = _bridge.AllocateSimulatedMemory(0x40);
        raw.Write(life + 0x8, 123);

        GameStruct view = GameStruct.At(raw, lib, "Life", life);
        Assert.True(view.TryRead("cur_hp", out int shortHp));
        Assert.True(view.TryRead("components.life.cur_hp", out int fullHp));
        Assert.Equal(123, shortHp);
        Assert.Equal(123, fullHp);
    }

    [Fact]
    public void TryRead_AmbiguousShortNameThrowsAndFullNameWorks()
    {
        (RawMemoryService raw, JsonAddressLibrary lib, _) = CreateSynthetic();
        nint dup = _bridge.AllocateSimulatedMemory(8);
        raw.Write(dup + 4, 7);
        GameStruct view = GameStruct.At(raw, lib, "Dup", dup);

        KeyNotFoundException ex = Assert.Throws<KeyNotFoundException>(() => view.TryRead("dup", out int _));
        Assert.Contains("ambiguous", ex.Message);
        Assert.Contains("x.dup", ex.Message);
        Assert.Contains("y.dup", ex.Message);

        Assert.True(view.TryRead("y.dup", out int value));
        Assert.Equal(7, value);
    }

    [Fact]
    public void TryRead_MissingNameThrowsWithFieldList()
    {
        (RawMemoryService raw, JsonAddressLibrary lib, _) = CreateSynthetic();
        GameStruct view = GameStruct.At(raw, lib, "Life", _bridge.AllocateSimulatedMemory(0x40));

        KeyNotFoundException ex = Assert.Throws<KeyNotFoundException>(() => view.TryRead("max_hp", out int _));
        Assert.Contains("components.life.cur_hp", ex.Message);
        Assert.Contains("components.life.hp_pool", ex.Message);

        // A field of another struct is not visible through this view.
        Assert.Throws<KeyNotFoundException>(() => view.TryRead("area_level", out byte _));
    }

    [Fact]
    public void StructNames_AreCaseInsensitiveAndUnknownStructsAreNamed()
    {
        (RawMemoryService raw, JsonAddressLibrary lib, _) = CreateSynthetic();
        nint life = _bridge.AllocateSimulatedMemory(0x40);
        raw.Write(life + 0x8, 55);

        Assert.True(GameStruct.At(raw, lib, "life", life).TryRead("CUR_HP", out int hp));
        Assert.Equal(55, hp);

        KeyNotFoundException ex = Assert.Throws<KeyNotFoundException>(() => GameStruct.At(raw, lib, "Lyfe", life).TryRead("cur_hp", out int _));
        Assert.Contains("Unknown struct 'Lyfe'", ex.Message);
    }

    [Fact]
    public void UnverifiedField_ThrowsLikeUnverifiedSymbols()
    {
        (RawMemoryService raw, JsonAddressLibrary lib, _) = CreateSynthetic();
        GameStruct view = GameStruct.At(raw, lib, "Life", _bridge.AllocateSimulatedMemory(0x40));

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => view.TryRead("max_es", out int _));
        Assert.Contains("components.life.max_es", ex.Message);
        Assert.Contains("unverified_3_29_3c", ex.Message);
        Assert.False(new StructOffsetEntry("a.b", "A", 0, "int32_t", "unverified_3_29_3c").IsVerified);
        Assert.True(new StructOffsetEntry("a.b", "A", 0, "int32_t", "code_shared_3_29_3c").IsVerified);
    }

    [Fact]
    public void TryRead_RejectsSizeMismatch()
    {
        (RawMemoryService raw, JsonAddressLibrary lib, _) = CreateSynthetic();
        nint world = _bridge.AllocateSimulatedMemory(0x40);
        nint life = _bridge.AllocateSimulatedMemory(0x40);
        raw.Write(world + 0x30, new Vector3(1f, 2f, 3f));
        GameStruct w = GameStruct.At(raw, lib, "ClientWorld", world);
        GameStruct l = GameStruct.At(raw, lib, "Life", life);

        Assert.Throws<ArgumentException>(() => l.TryRead("cur_hp", out long _));
        Assert.Throws<ArgumentException>(() => l.TryRead("cur_hp", out short _));
        Assert.Throws<ArgumentException>(() => l.TryRead("reserved", out int _));
        Assert.True(l.TryRead("reserved", out ulong _));
        Assert.Throws<ArgumentException>(() => w.TryRead("area_level", out int _));
        Assert.Throws<ArgumentException>(() => w.TryRead("local_player", out int _));
        Assert.Throws<ArgumentException>(() => w.TryRead("position", out double _));

        Assert.True(w.TryRead("area_level", out byte _));
        Assert.True(w.TryRead("local_player", out nint _));
        Assert.True(w.TryRead("position", out float x));
        Assert.True(w.TryRead("position", out Vector3 pos));
        Assert.Equal(1f, x);
        Assert.Equal(new Vector3(1f, 2f, 3f), pos);

        // Unknown composite types accept any size.
        Assert.True(l.TryRead("hp_pool", out long _));
        Assert.True(l.TryRead("hp_pool", out byte _));
    }

    [Fact]
    public void GlobalAndFollow_ResolveChainAndTypeTargetsFromPointerType()
    {
        (RawMemoryService raw, JsonAddressLibrary lib, nint slot) = CreateSynthetic();
        nint app = _bridge.AllocateSimulatedMemory(0x20);
        nint ic = _bridge.AllocateSimulatedMemory(0x10);
        nint world = _bridge.AllocateSimulatedMemory(0x40);
        nint player = _bridge.AllocateSimulatedMemory(0x10);
        raw.Write(slot, app);
        raw.Write(app + 0x10, ic);
        raw.Write(ic + 0x8, world);
        raw.Write(world + 0x20, player);
        raw.Write(world + 0x4, (byte)68);

        GameStruct a = GameStruct.Global(raw, lib, "network.app_global", "App");
        Assert.Equal(app, a.Address);
        Assert.Equal("App", a.StructName);

        Assert.True(a.Follow("instance_client", out GameStruct i));
        Assert.Equal(("InstanceClient", ic), (i.StructName, i.Address));
        Assert.True(i.Follow("world", out GameStruct w));
        Assert.Equal(("ClientWorld", world), (w.StructName, w.Address));
        Assert.True(w.TryRead("area_level", out byte level));
        Assert.Equal(68, level);

        Assert.True(w.Follow("local_player", out GameStruct aliased, "ClientEntity"));
        Assert.Equal(("ClientEntity", player), (aliased.StructName, aliased.Address));
    }

    [Fact]
    public void Follow_RejectsTargetsWithoutFieldsBeforeReadingThePointer()
    {
        (RawMemoryService raw, JsonAddressLibrary lib, _) = CreateSynthetic();
        nint world = _bridge.AllocateSimulatedMemory(0x40);
        raw.Write(world + 0x20, world);
        raw.Write(world + 0x38, world);
        GameStruct w = GameStruct.At(raw, lib, "ClientWorld", world);
        GameStruct nullWorld = GameStruct.At(raw, lib, "ClientWorld", nint.Zero);

        foreach (GameStruct view in new[] { w, nullWorld })
        {
            // void* and an alias type with no fields of its own (Entity) are not followable without an override.
            ArgumentException voidPtr = Assert.Throws<ArgumentException>(() => view.Follow("user_data", out _));
            Assert.Contains("void*", voidPtr.Message);
            Assert.Throws<ArgumentException>(() => view.Follow("local_player", out _));

            KeyNotFoundException typo = Assert.Throws<KeyNotFoundException>(() => view.Follow("local_player", out _, "ClientEntty"));
            Assert.Contains("Unknown struct 'ClientEntty'", typo.Message);
        }

        Assert.True(w.TryRead("user_data", out nint userData));
        Assert.Equal(world, userData);
    }

    [Fact]
    public void Global_ReadsFromTheSimulatedImage()
    {
        // A test-owned image buffer, not one from AllocateSimulatedMemory.
        nint image = Marshal.AllocHGlobal(0x100);
        try
        {
            using var bridge = new SimulatedNativeBridge(imageBase: image) { SimulatedImageSize = 0x100 };
            var lib = new JsonAddressLibrary(
                ClientBuildId.Build3293d,
                "3.29.3d",
                image,
                [new AddressEntry("network.app_global", 0x40, "network", "static_verified", Kind: "data")],
                offsets: SyntheticOffsets);
            var raw = new RawMemoryService(lib, bridge);
            nint app = bridge.AllocateSimulatedMemory(0x20);
            raw.Write(image + 0x40, app);

            GameStruct a = GameStruct.Global(raw, lib, "network.app_global", "App");
            Assert.Equal(app, a.Address);
            Assert.True(raw.TryRead(image + 0xf8, out long _));
            Assert.False(raw.TryRead(image + 0xfc, out long _)); // straddles the image end
        }
        finally
        {
            Marshal.FreeHGlobal(image);
        }
    }

    [Fact]
    public void Default_AndLibraryWithoutStructEntries_ThrowWithTheRealCause()
    {
        (RawMemoryService raw, _, _) = CreateSynthetic();

        GameStruct uninitialized = default;
        Assert.True(uninitialized.IsNull);
        Assert.Throws<InvalidOperationException>(() => uninitialized.TryRead("cur_hp", out int _));
        Assert.Throws<InvalidOperationException>(() => uninitialized.Follow("world", out _));

        InvalidOperationException ex = Assert.Throws<InvalidOperationException>(
            () => GameStruct.At(raw, new OffsetsOnlyLibrary(), "Life", 0x1000).TryRead("cur_hp", out int _));
        Assert.Contains("exposes no struct offsets", ex.Message);
    }

    [Fact]
    public void SimulatedGameAllocation_IsReadable()
    {
        (RawMemoryService raw, _, _) = CreateSynthetic();
        nint alloc = _bridge.GameAlloc(0x10);
        raw.Write(alloc + 8, 99L);

        Assert.True(raw.TryRead(alloc + 8, out long value));
        Assert.Equal(99L, value);
        Assert.False(raw.TryRead(alloc + 0xc, out long _));
    }

    [Fact]
    public void Global_NullPointerGivesNullViewWhoseReadsFail()
    {
        (RawMemoryService raw, JsonAddressLibrary lib, _) = CreateSynthetic();

        GameStruct app = GameStruct.Global(raw, lib, "network.app_global", "App");
        Assert.True(app.IsNull);
        Assert.False(app.Follow("instance_client", out GameStruct ic));
        Assert.True(ic.IsNull);
    }

    [Fact]
    public void Follow_FailsOnNullPointerAndUnreadableMemory()
    {
        (RawMemoryService raw, JsonAddressLibrary lib, _) = CreateSynthetic();
        nint ic = _bridge.AllocateSimulatedMemory(0x10);

        // Null pointer field: the target is a typed null view, so chained reads return false instead of throwing.
        Assert.False(GameStruct.At(raw, lib, "InstanceClient", ic).Follow("world", out GameStruct w));
        Assert.True(w.IsNull);
        Assert.Equal("ClientWorld", w.StructName);
        Assert.False(w.TryRead("area_level", out byte _));
        Assert.False(w.Follow("local_player", out GameStruct p, "ClientEntity"));
        Assert.Equal(("ClientEntity", nint.Zero), (p.StructName, p.Address));

        // Pointer to pointer: rejected, it is not a struct pointer.
        ArgumentException pp = Assert.Throws<ArgumentException>(() => GameStruct.At(raw, lib, "Panel", ic).Follow("children", out _));
        Assert.Contains("pointer to a pointer", pp.Message);
        Assert.True(GameStruct.At(raw, lib, "Panel", ic).TryRead("children", out nint _));

        // View on unmapped memory: the pointer field itself is unreadable.
        Assert.False(GameStruct.At(raw, lib, "InstanceClient", 0x1000).Follow("world", out _));

        // Stale pointer: Follow succeeds, reads through it fail.
        raw.Write(ic + 0x8, (nint)0x2000);
        Assert.True(GameStruct.At(raw, lib, "InstanceClient", ic).Follow("world", out GameStruct stale));
        Assert.False(stale.TryRead("area_level", out byte _));

        // Not a pointer.
        nint world = _bridge.AllocateSimulatedMemory(0x40);
        Assert.Throws<ArgumentException>(() => GameStruct.At(raw, lib, "ClientWorld", world).Follow("area_level", out _));
    }

    [Fact]
    public void RawTryRead_ReturnsFalseOnUnmappedOrPartiallyMappedMemory()
    {
        (RawMemoryService raw, _, _) = CreateSynthetic();
        nint buf = _bridge.AllocateSimulatedMemory(8);
        raw.Write(buf, 0x1122334455667788L);

        Assert.True(raw.TryRead(buf, out long whole));
        Assert.Equal(0x1122334455667788L, whole);
        Assert.False(raw.TryRead(nint.Zero, out int _));
        Assert.False(raw.TryRead(0x1000, out int _));
        Assert.False(raw.TryRead(buf + 4, out long straddling));
        Assert.Equal(0, straddling);

        // The mod-scoped wrapper forwards TryRead instead of falling back to the interface default.
        Assert.True(TryReadThroughInterface(new ScopedRawMemory(raw, _ => { }), buf, out long viaScoped));
        Assert.Equal(whole, viaScoped);
    }

    [Fact]
    public void MemoryProbe_ChecksCommitAndProtectionOfEveryRegion()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        const uint MemCommit = 0x1000, MemReserve = 0x2000, MemRelease = 0x8000;
        const uint ReadWrite = 0x04, ReadOnly = 0x02, NoAccess = 0x01, Guard = 0x100, ExecuteOnly = 0x10;
        const int Page = 0x1000;

        nint pages = VirtualAlloc(0, 5 * Page, MemCommit | MemReserve, ReadWrite);
        nint reserved = VirtualAlloc(0, Page, MemReserve, NoAccess);
        Assert.NotEqual(nint.Zero, pages);
        Assert.NotEqual(nint.Zero, reserved);
        try
        {
            // [0] RW, [1] READONLY, [2] NOACCESS, [3] RW|GUARD, [4] EXECUTE (committed, not readable)
            Assert.True(VirtualProtect(pages + Page, Page, ReadOnly, out _));
            Assert.True(VirtualProtect(pages + 2 * Page, Page, NoAccess, out _));
            Assert.True(VirtualProtect(pages + 3 * Page, Page, ReadWrite | Guard, out _));
            Assert.True(VirtualProtect(pages + 4 * Page, Page, ExecuteOnly, out _));

            Assert.True(MemoryProbe.IsReadable(pages, 8));
            Assert.True(MemoryProbe.IsReadable(pages + Page - 4, 8)); // RW -> READONLY
            Assert.False(MemoryProbe.IsReadable(pages + 2 * Page - 4, 8)); // READONLY -> NOACCESS
            Assert.False(MemoryProbe.IsReadable(pages + 2 * Page, 4));
            Assert.False(MemoryProbe.IsReadable(pages + 3 * Page, 4)); // guard page
            Assert.False(MemoryProbe.IsReadable(pages + 4 * Page, 4)); // execute-only
            Assert.False(MemoryProbe.IsReadable(reserved, 4)); // reserved, not committed
            Assert.False(MemoryProbe.IsReadable(nint.Zero, 4));
            Assert.False(MemoryProbe.IsReadable(pages, -1));
            Assert.False(MemoryProbe.IsReadable(unchecked((nint)ulong.MaxValue - 3), 8)); // range wraps past the end

            // The cached probe gives the same answers, spanning regions included. On its own thread, so the entries it
            // learns for these pages (released below) never answer for another test that gets the same addresses.
            RunOnOwnThread(() =>
            {
                Assert.True(MemoryProbe.IsReadableCached(pages, 8));
                Assert.True(MemoryProbe.IsReadableCached(pages + Page - 4, 8));
                Assert.False(MemoryProbe.IsReadableCached(pages + 2 * Page - 4, 8));
                Assert.False(MemoryProbe.IsReadableCached(pages + 2 * Page, 4));
                Assert.False(MemoryProbe.IsReadableCached(pages + 3 * Page, 4));
                Assert.False(MemoryProbe.IsReadableCached(pages + 4 * Page, 4));
                Assert.False(MemoryProbe.IsReadableCached(reserved, 4));
                Assert.False(MemoryProbe.IsReadableCached(nint.Zero, 4));
                Assert.False(MemoryProbe.IsReadableCached(pages, 0));
                Assert.False(MemoryProbe.IsReadableCached(unchecked((nint)ulong.MaxValue - 3), 8));
            });
        }
        finally
        {
            VirtualFree(pages, 0, MemRelease);
            VirtualFree(reserved, 0, MemRelease);
        }
    }

    [Fact]
    public void MemoryProbe_Cached_AnswersFromTheRegionUntilItExpires_AndInvalidateCachedClearsIt()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // On its own thread: the stale entry this leaves must not answer for other tests that reuse the address.
        RunOnOwnThread(() =>
        {
            const uint MemCommit = 0x1000, MemReserve = 0x2000, MemRelease = 0x8000, ReadWrite = 0x04;
            nint page = VirtualAlloc(0, 0x1000, MemCommit | MemReserve, ReadWrite);
            Assert.NotEqual(nint.Zero, page);
            Assert.True(MemoryProbe.IsReadableCached(page + 16, 8));
            Assert.True(VirtualFree(page, 0, MemRelease));

            // Released since it was cached: the cache still says readable, which is why the copy runs behind the
            // exception wall.
            Assert.True(MemoryProbe.IsReadableCached(page, 8));
            Assert.False(MemoryProbe.IsReadable(page, 8));

            // Invalidating the faulted address evicts the stale region so subsequent reads do not re-fault.
            MemoryProbe.InvalidateCached(page + 16);
            Assert.False(MemoryProbe.IsReadableCached(page, 8));
        });
    }

    [Fact]
    public void MemoryProbe_NonWindows_ReturnsFalseAndInvalidateIsNoOp()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.False(MemoryProbe.IsReadable(0x1000, 8));
        Assert.False(MemoryProbe.IsReadableCached(0x1000, 8));
        MemoryProbe.InvalidateCached(nint.Zero);
        MemoryProbe.InvalidateCached(0x1000);
    }

    [Fact]
    public void GameStruct_Global_WhitespaceStructName_ThrowsBeforeResolvingSymbol()
    {
        (RawMemoryService raw, JsonAddressLibrary lib, _) = CreateSynthetic();
        Assert.Throws<ArgumentException>(() => GameStruct.Global(raw, lib, "does.not.exist", "   "));
        Assert.Throws<ArgumentException>(() => GameStruct.Global(raw, lib, "does.not.exist", ""));
        Assert.Throws<ArgumentNullException>(() => GameStruct.Global(raw, lib, "does.not.exist", null!));
    }

    private static void RunOnOwnThread(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                body();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.Start();
        thread.Join();
        Assert.Null(failure);
    }

    [Fact]
    public unsafe void NativeShimBridge_TryReadMemory_CopiesBehindTheExceptionWall()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        NmAbiTable table = default;
        table.StructSize = (uint)sizeof(NmAbiTable);
        table.AbiVersion = NativeShimConstants.AbiVersion;
        table.CallNativeGuarded = &MockCallNativeGuarded;
        using var bridge = new NativeShimBridge((nint)(&table));

        long value = 0x1122334455667788;
        Span<byte> dest = stackalloc byte[8];
        s_guardedCalls = 0;
        s_guardedStatus = NmStatus.Ok;
        Assert.True(bridge.TryReadMemory((nint)(&value), dest));
        Assert.Equal(value, BitConverter.ToInt64(dest));
        Assert.Equal(1, s_guardedCalls);
        Assert.Equal(NativeLibrary.GetExport(NativeLibrary.Load("ntdll.dll"), "memmove"), s_guardedTarget);

        // A fault caught by the wall is a failed read, not a crash.
        s_guardedStatus = NmStatus.ErrGameException;
        Assert.False(bridge.TryReadMemory((nint)(&value), dest));

        // A call the shim refuses (nothing ran) falls back to the checked plain copy instead of failing every read.
        s_guardedStatus = NmStatus.ErrNotSupportedOnPlatform;
        dest.Clear();
        s_guardedCalls = 0;
        Assert.True(bridge.TryReadMemory((nint)(&value), dest));
        Assert.Equal(value, BitConverter.ToInt64(dest));
        Assert.Equal(1, s_guardedCalls); // the guarded call was tried, then the plain copy filled dest
        Assert.False(bridge.TryReadMemory(0x1000, dest));
        Assert.Equal(1, s_guardedCalls); // refused by the region check before any native call
        s_guardedStatus = NmStatus.Ok;

        // Unreadable addresses never reach the native copy.
        s_guardedCalls = 0;
        Assert.False(bridge.TryReadMemory(0x1000, dest));
        Assert.False(bridge.TryReadMemory(nint.Zero, dest));
        Assert.Equal(0, s_guardedCalls);
    }

    [Fact]
    public unsafe void NativeShimBridge_TryReadMemory_WithoutTheGuardedCall_ChecksEveryRead()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        NmAbiTable table = default;
        table.StructSize = (uint)sizeof(NmAbiTable);
        table.AbiVersion = NativeShimConstants.AbiVersion;
        using var bridge = new NativeShimBridge((nint)(&table));

        int value = 42;
        Span<byte> dest = stackalloc byte[4];
        Assert.True(bridge.TryReadMemory((nint)(&value), dest));
        Assert.Equal(42, BitConverter.ToInt32(dest));
        Assert.False(bridge.TryReadMemory(0x1000, dest));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // a shim without the guarded call
    public unsafe void NativeShimBridge_TryWriteMemory_WritesOnlyToWritableMemory(bool guarded)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        NmAbiTable table = default;
        table.StructSize = (uint)sizeof(NmAbiTable);
        table.AbiVersion = NativeShimConstants.AbiVersion;
        table.CallNativeGuarded = guarded ? &MockCallNativeGuarded : null;
        using var bridge = new NativeShimBridge((nint)(&table));

        long value = 0;
        s_guardedCalls = 0;
        s_guardedStatus = NmStatus.Ok;
        Assert.True(bridge.TryWriteMemory((nint)(&value), BitConverter.GetBytes(0x1122334455667788)));
        Assert.Equal(0x1122334455667788, value);
        Assert.Equal(guarded ? 1 : 0, s_guardedCalls);

        // Unmapped, null and read-only (code of a loaded module) addresses never reach the copy.
        nint code = NativeLibrary.GetExport(NativeLibrary.Load("ntdll.dll"), "memmove");
        Assert.False(bridge.TryWriteMemory(0x1000, [1]));
        Assert.False(bridge.TryWriteMemory(nint.Zero, [1]));
        Assert.False(bridge.TryWriteMemory(code, [1]));
        Assert.False(bridge.TryWriteMemory((nint)(&value), []));
        Assert.Equal(guarded ? 1 : 0, s_guardedCalls);
        if (!guarded)
        {
            return;
        }

        // A fault caught by the wall is a failed write; a call the shim refuses (nothing ran) becomes a plain copy.
        s_guardedStatus = NmStatus.ErrGameException;
        Assert.False(bridge.TryWriteMemory((nint)(&value), BitConverter.GetBytes(1L)));
        Assert.Equal(0x1122334455667788, value);
        s_guardedStatus = NmStatus.ErrNotSupportedOnPlatform;
        Assert.True(bridge.TryWriteMemory((nint)(&value), BitConverter.GetBytes(2L)));
        Assert.Equal(2, value);
        s_guardedStatus = NmStatus.Ok;
    }

    [Fact]
    public void SimulatedBridge_TryWriteMemory_WritesOnlyToAllocatedMemory()
    {
        using var bridge = new SimulatedNativeBridge();
        nint memory = bridge.AllocateSimulatedMemory(8);
        byte[] read = new byte[8];

        Assert.True(bridge.TryWriteMemory(memory, [1, 2, 3, 4, 5, 6, 7, 8]));
        Assert.True(bridge.TryReadMemory(memory, read));
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], read);
        Assert.False(bridge.TryWriteMemory(0x1000, [1]));
        Assert.False(bridge.TryWriteMemory(nint.Zero, [1]));
        Assert.False(bridge.TryWriteMemory(memory, []));
    }

    private static int s_guardedCalls;
    private static NmStatus s_guardedStatus;
    private static nint s_guardedTarget;

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static unsafe NmStatus MockCallNativeGuarded(NmNativeCallDesc* desc, NmExceptionInfo* exception)
    {
        s_guardedCalls++;
        s_guardedTarget = unchecked((nint)desc->TargetAddress);
        if (s_guardedStatus != NmStatus.Ok)
        {
            return s_guardedStatus;
        }

        Assert.Equal(3u, desc->ArgCount);
        Buffer.MemoryCopy((void*)desc->Args[1], (void*)desc->Args[0], (long)desc->Args[2], (long)desc->Args[2]);
        return NmStatus.Ok;
    }

    [Theory]
    [InlineData("3.29.3d.json")]
    [InlineData("3.29.3c.json")]
    [InlineData("3.29.3c-328126.json")]
    public void RealJson_EveryOffsetLoadsAsUniqueStructField(string table)
    {
        string path = Path.Combine(FindAddressesDirectory(), table);
        IAddressLibrary sdk = JsonAddressLibrary.LoadFromFile(path);
        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement[] offsets = [.. doc.RootElement.GetProperty("offsets").EnumerateArray()];

        Assert.Equal(offsets.Length, sdk.Offsets.Count);
        var fields = new List<StructOffsetEntry>();
        foreach (JsonElement o in offsets)
        {
            string name = o.GetProperty("name").GetString()!;
            Assert.True(sdk.TryGetOffsetEntry(name, out StructOffsetEntry? field), name);
            Assert.Equal(o.GetProperty("struct").GetString(), field.StructName);
            Assert.Equal(o.GetProperty("type").GetString(), field.TypeName);
            Assert.Equal(o.GetProperty("status").GetString(), field.Status);
            Assert.Equal(Convert.ToUInt64(o.GetProperty("offset").GetString(), 16), field.Offset);
            Assert.Equal(sdk.Offsets[name], (uint)field.Offset);
            fields.Add(field);
        }

        // Unique full names, and unique short names within each struct (so short lookups never hit ambiguity).
        Assert.Equal(offsets.Length, fields.Select(f => f.Name.ToLowerInvariant()).Distinct().Count());
        Assert.Equal(offsets.Length, fields.Select(f => (f.StructName.ToLowerInvariant(), f.Name[(f.Name.LastIndexOf('.') + 1)..].ToLowerInvariant())).Distinct().Count());
    }

    [Fact]
    public void Real3293dJson_DocumentedPlayerLifeChainResolves()
    {
        JsonAddressLibrary real = JsonAddressLibrary.LoadFromFile(Path.Combine(FindAddressesDirectory(), "3.29.3d.json"));
        Assert.True(real.TryGetEntry("network.app_global", out AddressEntry? global));
        Assert.Equal("data", global!.Kind);
        Assert.True(global.IsVerified);
        Assert.True(real.TryResolveRva("components.get_life", out _));

        // Same offsets as the real build; the global slot and objects live in simulated memory.
        nint slot = _bridge.AllocateSimulatedMemory(8);
        var lib = new JsonAddressLibrary(
            ClientBuildId.Build3293d,
            "3.29.3d",
            slot,
            [global with { Rva = 0 }, new AddressEntry("components.get_life", 0x10, "components", "static_verified")],
            offsets: real.Offsets);
        var raw = new RawMemoryService(lib, _bridge);
        IAddressLibrary addresses = lib;

        nint app = _bridge.AllocateSimulatedMemory(0x400);
        nint ic = _bridge.AllocateSimulatedMemory(0xd000);
        nint world = _bridge.AllocateSimulatedMemory(0xb00);
        nint playerPtr = _bridge.AllocateSimulatedMemory(0x100);
        nint lifePtr = _bridge.AllocateSimulatedMemory(0x300);
        raw.Write(slot, app);
        raw.Write(app + 0x348, ic);
        raw.Write(ic + 0xc278, world);
        raw.Write(world + 0x970, playerPtr);
        raw.Write(lifePtr + 0x1a8, 4321);
        _bridge.RegisterNativeStub("components.get_life", args => args[0] == playerPtr ? lifePtr : 0);

        // The exact chain from docs/guides/server-bridge.md.
        int hp = 0;
        bool read = false;
        var app2 = GameStruct.Global(raw, addresses, "network.app_global", "App");
        if (app2.Follow("instance_client", out var ic2)
            && ic2.Follow("world", out var world2)
            && world2.Follow("local_player", out var player, "ClientEntity"))
        {
            nint ptr = raw.Call("components.get_life", player.Address);
            read = GameStruct.At(raw, addresses, "Life", ptr).TryRead<int>("cur_hp", out hp);
        }

        Assert.True(read);
        Assert.Equal(4321, hp);
    }

    [Fact]
    public void Real3293dJson_ControlPointersTargetTheTooltipOnlyControlStruct()
    {
        // The tables list ui.control.tooltips_* under "Control" and the other control fields under "UI::Control".
        JsonAddressLibrary real = JsonAddressLibrary.LoadFromFile(Path.Combine(FindAddressesDirectory(), "3.29.3d.json"));
        var lib = new JsonAddressLibrary(ClientBuildId.Build3293d, "3.29.3d", 0, [], offsets: real.Offsets);
        var raw = new RawMemoryService(lib, _bridge);
        Assert.True(lib.TryGetOffset("ui.world_label_mgr.hovered_label", out uint hoveredOffset));
        Assert.True(lib.TryGetOffset("ui.control.parent", out uint parentOffset));

        nint manager = _bridge.AllocateSimulatedMemory(0x800);
        nint control = _bridge.AllocateSimulatedMemory(0x400);
        raw.Write(manager + (nint)hoveredOffset, control);
        raw.Write(control + (nint)parentOffset, (nint)0x1234);
        var labels = GameStruct.At(raw, lib, "WorldLabelManager", manager);

        Assert.True(labels.Follow("hovered_label", out GameStruct tooltipView));
        Assert.Equal("Control", tooltipView.StructName);
        Assert.True(tooltipView.TryRead<nint>("tooltips_begin", out _));
        Assert.Throws<KeyNotFoundException>(() => tooltipView.TryRead<nint>("parent", out _));

        Assert.True(labels.Follow("hovered_label", out GameStruct control2, "UI::Control"));
        Assert.True(control2.TryRead<nint>("parent", out nint parent));
        Assert.Equal((nint)0x1234, parent);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1859", Justification = "Must dispatch through IRawMemory so a missing override falls back to the interface default.")]
    private static bool TryReadThroughInterface(IRawMemory raw, nint address, out long value) => raw.TryRead(address, out value);

    private static string FindAddressesDirectory()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            string candidate = Path.Combine(dir, "data", "addresses");
            if (File.Exists(Path.Combine(candidate, "3.29.3d.json")))
            {
                return candidate;
            }

            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new DirectoryNotFoundException("Could not locate data/addresses/3.29.3d.json.");
    }

    [DllImport("kernel32", SetLastError = true)]
    private static extern nint VirtualAlloc(nint address, nuint size, uint allocationType, uint protect);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool VirtualProtect(nint address, nuint size, uint newProtect, out uint oldProtect);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool VirtualFree(nint address, nuint size, uint freeType);

    // Keeps every IAddressLibrary default, like a third-party library without struct metadata.
    private sealed class OffsetsOnlyLibrary : IAddressLibrary
    {
        public ClientBuildId Build => ClientBuildId.Unknown;
        public string BuildVersion => "test";
        public string? ExecutableSha256 => null;
        public nint ImageBase => 0;
        public IReadOnlyCollection<AddressEntry> Entries => [];
        public IReadOnlyDictionary<string, uint> Offsets { get; } = new Dictionary<string, uint> { ["components.life.cur_hp"] = 8 };

        public bool TryGetEntry(string symbolName, out AddressEntry? entry)
        {
            entry = null;
            return false;
        }

        public bool TryResolveRva(string symbolName, out ulong rva)
        {
            rva = 0;
            return false;
        }

        public bool TryResolveAddress(string symbolName, out nint address)
        {
            address = 0;
            return false;
        }

        public nint ResolveAddress(string symbolName) => throw new KeyNotFoundException(symbolName);
    }
}

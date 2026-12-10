using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class ControlHoverInventoryTests
{
    private static readonly string[] TokenPaths = ["/hover", "/inventory?id=1"];
    private static readonly uint[] GridOrder = [10, 20, 30];

    private static async Task WithServerAsync(Func<SimulatedNativeBridge, HttpClient, Task> body)
    {
        var bridge = new SimulatedNativeBridge();
        string tmpDir = Path.Combine(Path.GetTempPath(), "lece-hoverinv-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var runtime = new ClientHostRuntime(bridge);
            runtime.Start();
            using var ctl = OverlayControlServer.Start(runtime, port: 0, explicitToken: new string('d', 40), tokenDirectory: tmpDir);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{ctl.Port}") };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ctl.BearerToken);
            using var pumpCts = new CancellationTokenSource();
            Task pump = Task.Run(async () =>
            {
                while (!pumpCts.IsCancellationRequested)
                {
                    runtime.TickFrame();
                    try { await Task.Delay(10, pumpCts.Token); } catch (OperationCanceledException) { break; }
                }
            });
            try
            {
                await body(bridge, http);
            }
            finally
            {
                pumpCts.Cancel();
                await pump;
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static async Task<(HttpStatusCode Status, JsonElement Json)> GetAsync(HttpClient http, string path)
    {
        using HttpResponseMessage resp = await http.GetAsync(path);
        string body = await resp.Content.ReadAsStringAsync();
        return (resp.StatusCode, JsonDocument.Parse(body).RootElement.Clone());
    }

    private static HoveredItemInfo Item(uint id, uint inv, int x, int y, int w, int h, string baseName, uint stack = 1) =>
        new(nint.Zero, nint.Zero, id, inv, x, y, w, h, "Metadata/Items/Test/" + baseName.Replace(" ", ""), baseName, stack, 20,
            ItemRarity.Magic, IsIdentified: true, IsCorrupted: false, ItemLevel: 68, ItemClassId: 5);

    [Fact]
    public Task HoverReportsNullsWhenNothingIsHovered() => WithServerAsync(async (_, http) =>
    {
        (HttpStatusCode status, JsonElement json) = await GetAsync(http, "/hover");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("control").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("item").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("cursorItem").ValueKind);
    });

    [Fact]
    public Task HoverControlScreenRectIsInClientPixels() => WithServerAsync(async (bridge, http) =>
    {
        bridge.EnableSimulatedNativeUi = true;
        var cell = bridge.RegisterSimulatedStockControl("cell_0_3");
        cell.Rect = new UiRect(1600f, 800f, 80f, 160f);
        bridge.SimulatedHoveredControlHandle = cell.Handle;
        bridge.SimulatedCameraState = CameraState.Invalid with { ViewportWidth = 1600f, ViewportHeight = 900f };
        await Task.Delay(50);

        (HttpStatusCode status, JsonElement json) = await GetAsync(http, "/hover");
        Assert.Equal(HttpStatusCode.OK, status);
        JsonElement control = json.GetProperty("control");
        Assert.Equal(1600f, control.GetProperty("x").GetSingle());
        JsonElement screen = control.GetProperty("screen");
        Assert.Equal(900f, screen.GetProperty("x").GetSingle());
        Assert.Equal(450f, screen.GetProperty("y").GetSingle());
        Assert.Equal(45f, screen.GetProperty("width").GetSingle());
        Assert.Equal(90f, screen.GetProperty("height").GetSingle());
    });

    [Fact]
    public Task HoverControlWithUnreadRectHasNoScreenRect() => WithServerAsync(async (bridge, http) =>
    {
        bridge.EnableSimulatedNativeUi = true;
        var cell = bridge.RegisterSimulatedStockControl("cell_unread"); // Rect stays empty, as when the native read fails
        bridge.SimulatedHoveredControlHandle = cell.Handle;
        bridge.SimulatedCameraState = CameraState.Invalid with { ViewportWidth = 1600f, ViewportHeight = 900f };
        await Task.Delay(50);

        (_, JsonElement json) = await GetAsync(http, "/hover");
        Assert.Equal("cell_unread", json.GetProperty("control").GetProperty("id").GetString());
        Assert.Equal(JsonValueKind.Null, json.GetProperty("control").GetProperty("screen").ValueKind);
    });

    [Theory]
    [InlineData("/hover")]
    [InlineData("/inventory?id=1")]
    public async Task RoutesReadGameStateOnTheGameThread(string path)
    {
        // No frame pump: a route that reads on the game thread cannot answer until the next frame.
        var bridge = new SimulatedNativeBridge();
        bridge.SetSimulatedInventory(new InventoryInfo(1, 1, 12, 5, 0), new[] { Item(10, 1, 0, 0, 1, 1, "Orb of Testing") });
        string tmpDir = Path.Combine(Path.GetTempPath(), "lece-hoverinv-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var runtime = new ClientHostRuntime(bridge);
            runtime.Start();
            using var ctl = OverlayControlServer.Start(runtime, port: 0, explicitToken: new string('d', 40), tokenDirectory: tmpDir);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{ctl.Port}") };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ctl.BearerToken);

            Task<(HttpStatusCode Status, JsonElement Json)> request = GetAsync(http, path);
            Assert.NotSame(request, await Task.WhenAny(request, Task.Delay(300)));

            for (int i = 0; i < 200 && !request.IsCompleted; i++)
            {
                runtime.TickFrame();
                await Task.Delay(10);
            }

            Assert.True(request.IsCompleted);
            Assert.Equal(HttpStatusCode.OK, (await request).Status);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public Task HoverReportsControlItemAndCursorItemAndFollowsChanges() => WithServerAsync(async (bridge, http) =>
    {
        bridge.EnableSimulatedNativeUi = true;
        var panel = bridge.RegisterSimulatedStockControl("inventory_panel");
        var cell = bridge.RegisterSimulatedStockControl("cell_3_1", panel.Handle);
        cell.Rect = new UiRect(1880f, 1100f, 78f, 78f);
        bridge.SimulatedHoveredControlHandle = cell.Handle;
        bridge.SimulatedHoveredItem = Item(42, 1, 3, 1, 1, 1, "Orb of Testing", 7);
        bridge.SimulatedCursorItem = new CursorItemInfo(CursorMode.HoldingItem, nint.Zero, 9, 1, 5, 2, 2, 3,
            "Metadata/Items/Armours/Test", "Test Plate", 3, 10, ItemRarity.Rare, IsIdentified: false, IsCorrupted: true, ShiftKeep: true);
        await Task.Delay(50);

        (HttpStatusCode status, JsonElement json) = await GetAsync(http, "/hover");
        Assert.Equal(HttpStatusCode.OK, status);
        JsonElement control = json.GetProperty("control");
        Assert.Equal("cell_3_1", control.GetProperty("id").GetString());
        Assert.True(control.TryGetProperty("type", out _));
        Assert.EndsWith("cell_3_1", control.GetProperty("path").GetString());
        Assert.Equal(1880f, control.GetProperty("x").GetSingle());
        Assert.Equal(1100f, control.GetProperty("y").GetSingle());
        Assert.Equal(78f, control.GetProperty("width").GetSingle());
        Assert.Equal(78f, control.GetProperty("height").GetSingle());
        Assert.Equal(JsonValueKind.Null, control.GetProperty("screen").ValueKind); // no camera, no pixel rect

        JsonElement item = json.GetProperty("item");
        Assert.Equal(42u, item.GetProperty("itemId").GetUInt32());
        Assert.Equal(1u, item.GetProperty("inventoryId").GetUInt32());
        Assert.Equal(3, item.GetProperty("x").GetInt32());
        Assert.Equal(1, item.GetProperty("y").GetInt32());
        Assert.Equal("Orb of Testing", item.GetProperty("baseName").GetString());
        Assert.Equal("Metadata/Items/Test/OrbofTesting", item.GetProperty("path").GetString());
        Assert.Equal(7u, item.GetProperty("stackSize").GetUInt32());
        Assert.Equal(20u, item.GetProperty("maxStackSize").GetUInt32());
        Assert.Equal("Magic", item.GetProperty("rarity").GetString());
        Assert.True(item.GetProperty("identified").GetBoolean());
        Assert.Equal(68, item.GetProperty("itemLevel").GetInt32());
        Assert.Equal(5u, item.GetProperty("itemClassId").GetUInt32());

        JsonElement cursor = json.GetProperty("cursorItem");
        Assert.Equal("HoldingItem", cursor.GetProperty("mode").GetString());
        Assert.Equal(9u, cursor.GetProperty("itemId").GetUInt32());
        Assert.Equal(1u, cursor.GetProperty("sourceInventoryId").GetUInt32());
        Assert.Equal(5, cursor.GetProperty("sourceX").GetInt32());
        Assert.Equal(2, cursor.GetProperty("sourceY").GetInt32());
        Assert.Equal("Metadata/Items/Armours/Test", cursor.GetProperty("path").GetString());
        Assert.Equal(3u, cursor.GetProperty("stackSize").GetUInt32());
        Assert.Equal(10u, cursor.GetProperty("maxStackSize").GetUInt32());
        Assert.True(cursor.GetProperty("shiftKeep").GetBoolean());
        Assert.Equal(2, cursor.GetProperty("width").GetInt32());
        Assert.Equal(3, cursor.GetProperty("height").GetInt32());
        Assert.Equal("Test Plate", cursor.GetProperty("baseName").GetString());
        Assert.Equal("Rare", cursor.GetProperty("rarity").GetString());
        Assert.False(cursor.GetProperty("identified").GetBoolean());
        Assert.True(cursor.GetProperty("corrupted").GetBoolean());

        // The item is dropped and the mouse leaves: the next read says so (no stale cached values).
        bridge.SimulatedCursorItem = null;
        bridge.SimulatedHoveredItem = null;
        bridge.SimulatedHoveredControlHandle = nint.Zero;
        await Task.Delay(50);
        (_, json) = await GetAsync(http, "/hover");
        Assert.Equal(JsonValueKind.Null, json.GetProperty("control").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("item").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("cursorItem").ValueKind);
    });

    [Fact]
    public Task InventoryListsItemsInGridOrder() => WithServerAsync(async (bridge, http) =>
    {
        bridge.SetSimulatedInventory(new InventoryInfo(1, 1, 12, 5, 0), new[]
        {
            Item(30, 1, 4, 2, 2, 3, "Test Plate"),
            Item(10, 1, 7, 0, 1, 1, "Orb of Testing", 12),
            Item(20, 1, 0, 1, 1, 1, "Scroll of Testing", 3),
        });

        (HttpStatusCode status, JsonElement json) = await GetAsync(http, "/inventory?id=1");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1u, json.GetProperty("id").GetUInt32());
        Assert.Equal(12, json.GetProperty("width").GetInt32());
        Assert.Equal(5, json.GetProperty("height").GetInt32());
        Assert.Equal(3, json.GetProperty("count").GetInt32());
        uint[] ids = json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("itemId").GetUInt32()).ToArray();
        Assert.Equal(GridOrder, ids); // row by row, then column
        JsonElement plate = json.GetProperty("items")[2];
        Assert.Equal(4, plate.GetProperty("x").GetInt32());
        Assert.Equal(2, plate.GetProperty("y").GetInt32());
        Assert.Equal(2, plate.GetProperty("width").GetInt32());
        Assert.Equal(3, plate.GetProperty("height").GetInt32());
        Assert.Equal("Test Plate", plate.GetProperty("baseName").GetString());
        Assert.Equal(12u, json.GetProperty("items")[0].GetProperty("stackSize").GetUInt32());

        bridge.SetSimulatedInventory(new InventoryInfo(1, 1, 12, 5, 0), Array.Empty<HoveredItemInfo>());
        (_, json) = await GetAsync(http, "/inventory?id=1");
        Assert.Equal(0, json.GetProperty("count").GetInt32());
        Assert.Equal(0, json.GetProperty("items").GetArrayLength());
    });

    [Fact]
    public Task HoverControlWithNonFiniteRectProducesValidJson() => WithServerAsync(async (bridge, http) =>
    {
        bridge.EnableSimulatedNativeUi = true;
        var cell = bridge.RegisterSimulatedStockControl("cell_nan");
        cell.Rect = new UiRect(float.NaN, float.PositiveInfinity, float.NegativeInfinity, float.NaN);
        bridge.SimulatedHoveredControlHandle = cell.Handle;
        bridge.SimulatedCameraState = CameraState.Invalid with { ViewportWidth = 1600f, ViewportHeight = 900f };
        await Task.Delay(50);

        (HttpStatusCode status, JsonElement json) = await GetAsync(http, "/hover");
        Assert.Equal(HttpStatusCode.OK, status);
        JsonElement control = json.GetProperty("control");
        Assert.Equal("cell_nan", control.GetProperty("id").GetString());
        Assert.Equal(0f, control.GetProperty("x").GetSingle());
        Assert.Equal(0f, control.GetProperty("y").GetSingle());
        Assert.Equal(0f, control.GetProperty("width").GetSingle());
        Assert.Equal(0f, control.GetProperty("height").GetSingle());
        Assert.Equal(JsonValueKind.Null, control.GetProperty("screen").ValueKind);
    });

    [Theory]
    [InlineData("/inventory", HttpStatusCode.BadRequest, "invalid_inventory_id")]
    [InlineData("/inventory?id=0", HttpStatusCode.BadRequest, "invalid_inventory_id")]
    [InlineData("/inventory?id=-3", HttpStatusCode.BadRequest, "invalid_inventory_id")]
    [InlineData("/inventory?id=main", HttpStatusCode.BadRequest, "invalid_inventory_id")]
    [InlineData("/inventory?id=abc&id=1", HttpStatusCode.BadRequest, "invalid_inventory_id")]
    [InlineData("/inventory?id=4294967296", HttpStatusCode.BadRequest, "invalid_inventory_id")]
    [InlineData("/inventory?id=77", HttpStatusCode.NotFound, "inventory_not_found")]
    public Task InventoryRejectsBadOrUnknownIds(string path, HttpStatusCode want, string error) => WithServerAsync(async (_, http) =>
    {
        (HttpStatusCode status, JsonElement json) = await GetAsync(http, path);
        Assert.Equal(want, status);
        Assert.Equal(error, json.GetProperty("error").GetString());
    });

    [Fact]
    public async Task HoverAndInventoryNeedTheToken()
    {
        await WithServerAsync(async (_, http) =>
        {
            http.DefaultRequestHeaders.Authorization = null;
            foreach (string path in TokenPaths)
            {
                using HttpResponseMessage resp = await http.GetAsync(path);
                Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            }
        });
    }
}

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

public sealed class ControlItemDetailsTests
{
    private const nint Handle = 0x1000;

    private static async Task WithServerAsync(Func<SimulatedNativeBridge, HttpClient, Task> body)
    {
        var bridge = new SimulatedNativeBridge();
        string tmpDir = Path.Combine(Path.GetTempPath(), "lece-item-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var runtime = new ClientHostRuntime(bridge);
            runtime.Start();
            using var ctl = OverlayControlServer.Start(runtime, port: 0, explicitToken: new string('e', 40), tokenDirectory: tmpDir);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{ctl.Port}") };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ctl.BearerToken);
            using var pumpCts = new CancellationTokenSource();
            Task loop = Task.Run(async () =>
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
                await loop;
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

    private static HoveredItemInfo Item(uint id, nint handle) =>
        new(handle, nint.Zero, id, 1, 3, 2, 2, 3, "Metadata/Items/Armours/BodyArmours/BodyStr1", "Plate Vest", 1, 1,
            ItemRarity.Rare, IsIdentified: true, IsCorrupted: true, ItemLevel: 84, ItemClassId: 7);

    private static ItemModInfo Mod(ItemModKind kind, string id, string name, int gen, int domain = 1, bool crafted = false, bool fractured = false, params int[] values) =>
        new(kind, id, name, domain, gen, 0x11223344, 0x5566, crafted, fractured, values);

    private static void SetUpRareArmour(SimulatedNativeBridge bridge)
    {
        bridge.SetSimulatedInventory(new InventoryInfo(1, 1, 12, 5, 0), new[] { Item(42, Handle) });
        bridge.SetSimulatedItemDetails(Handle, new ItemDetails
        {
            EntityHandle = Handle,
            BaseName = "Plate Vest",
            ItemName = "Doom Shell",
            Rarity = ItemRarity.Rare,
            ItemLevel = 84,
            RequiredLevel = 33,
            Quality = 20,
            IsIdentified = true,
            IsCorrupted = true,
            IsMirrored = false,
            IsFractured = true,
            IsFoil = false,
            Influences = ItemInfluenceFlags.Shaper,
            ImplicitMods = [Mod(ItemModKind.Implicit, "ImplicitLife1", "", 3, values: 25)],
            ExplicitMods = [Mod(ItemModKind.Explicit, "IncreasedLife7", "Rapturous", 1, values: 95), Mod(ItemModKind.Explicit, "FireResist4", "of the Furnace", 2, values: 36)],
            CraftedMods = [Mod(ItemModKind.Explicit, "EnduranceChargeOnKill1", "", 2, domain: 9, crafted: true, values: [])],
            FracturedMods = [Mod(ItemModKind.Explicit, "ArmourPercent3", "Reinforced", 1, fractured: true, values: [40, 41])],
            Sockets = new ItemSocketsInfo(3, [2, 1], [new ItemSocketInfo(0, 0, ItemSocketColor.Red), new ItemSocketInfo(1, 0, ItemSocketColor.Green), new ItemSocketInfo(2, 1, ItemSocketColor.Blue)]),
        });
    }

    [Fact]
    public Task ItemReportsDetailsModsAndSockets() => WithServerAsync(async (bridge, http) =>
    {
        SetUpRareArmour(bridge);

        (HttpStatusCode status, JsonElement json) = await GetAsync(http, "/item?inventory=1&id=42");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(42u, json.GetProperty("itemId").GetUInt32());
        Assert.Equal(1u, json.GetProperty("inventoryId").GetUInt32());
        Assert.Equal(3, json.GetProperty("x").GetInt32());
        Assert.Equal(2, json.GetProperty("y").GetInt32());
        Assert.Equal(2, json.GetProperty("width").GetInt32());
        Assert.Equal(3, json.GetProperty("height").GetInt32());
        Assert.Equal("Metadata/Items/Armours/BodyArmours/BodyStr1", json.GetProperty("path").GetString());
        Assert.Equal("Plate Vest", json.GetProperty("baseName").GetString());
        Assert.Equal("Doom Shell", json.GetProperty("name").GetString());
        Assert.Equal("Rare", json.GetProperty("rarity").GetString());
        Assert.Equal(84, json.GetProperty("itemLevel").GetInt32());
        Assert.Equal(33, json.GetProperty("requiredLevel").GetInt32());
        Assert.Equal(20, json.GetProperty("quality").GetInt32());
        Assert.True(json.GetProperty("identified").GetBoolean());
        Assert.True(json.GetProperty("corrupted").GetBoolean());
        Assert.False(json.GetProperty("mirrored").GetBoolean());
        Assert.True(json.GetProperty("fractured").GetBoolean());
        Assert.False(json.GetProperty("foil").GetBoolean());
        Assert.Equal("Shaper", Assert.Single(json.GetProperty("influences").EnumerateArray()).GetString());

        JsonElement mods = json.GetProperty("mods");
        Assert.Equal("ImplicitLife1", Assert.Single(mods.GetProperty("implicit").EnumerateArray()).GetProperty("id").GetString());
        JsonElement[] explicits = [.. mods.GetProperty("explicit").EnumerateArray()];
        Assert.Equal(2, explicits.Length);
        Assert.Equal("IncreasedLife7", explicits[0].GetProperty("id").GetString());
        Assert.Equal("Rapturous", explicits[0].GetProperty("name").GetString());
        Assert.Equal(1, explicits[0].GetProperty("generationType").GetInt32());
        Assert.Equal(95, Assert.Single(explicits[0].GetProperty("values").EnumerateArray()).GetInt32());
        Assert.Equal("of the Furnace", explicits[1].GetProperty("name").GetString());
        Assert.Equal(2, explicits[1].GetProperty("generationType").GetInt32());
        JsonElement crafted = Assert.Single(mods.GetProperty("crafted").EnumerateArray());
        Assert.Equal(9, crafted.GetProperty("domain").GetInt32());
        Assert.Empty(crafted.GetProperty("values").EnumerateArray());
        JsonElement frac = Assert.Single(mods.GetProperty("fractured").EnumerateArray());
        Assert.Equal([40, 41], frac.GetProperty("values").EnumerateArray().Select(v => v.GetInt32()));
        Assert.Empty(mods.GetProperty("enchant").EnumerateArray());
        Assert.Empty(mods.GetProperty("scourge").EnumerateArray());
        Assert.Empty(mods.GetProperty("hidden").EnumerateArray());

        JsonElement[] sockets = [.. json.GetProperty("sockets").EnumerateArray()];
        Assert.Equal(["R", "G", "B"], sockets.Select(s => s.GetProperty("color").GetString()));
        Assert.Equal([0, 0, 1], sockets.Select(s => s.GetProperty("group").GetInt32()));
        Assert.Equal([0, 1, 2], sockets.Select(s => s.GetProperty("index").GetInt32()));
    });

    [Fact]
    public Task ItemFollowsChangesToTheItem() => WithServerAsync(async (bridge, http) =>
    {
        SetUpRareArmour(bridge);
        (_, JsonElement before) = await GetAsync(http, "/item?inventory=1&id=42");
        Assert.Equal(2, before.GetProperty("mods").GetProperty("explicit").GetArrayLength());

        // A reroll replaces the mods; the next read shows the new ones.
        bridge.SetSimulatedItemDetails(Handle, new ItemDetails
        {
            EntityHandle = Handle,
            Rarity = ItemRarity.Rare,
            ExplicitMods = [Mod(ItemModKind.Explicit, "ColdResist2", "of the Seal", 2, values: 18)],
        });
        (_, JsonElement after) = await GetAsync(http, "/item?inventory=1&id=42");
        JsonElement mod = Assert.Single(after.GetProperty("mods").GetProperty("explicit").EnumerateArray());
        Assert.Equal("ColdResist2", mod.GetProperty("id").GetString());
        Assert.Equal(42u, after.GetProperty("itemId").GetUInt32()); // still identified by its inventory cell
    });

    [Theory]
    [InlineData("/item", HttpStatusCode.BadRequest, "invalid_inventory_id")]
    [InlineData("/item?id=42", HttpStatusCode.BadRequest, "invalid_inventory_id")]
    [InlineData("/item?inventory=0&id=42", HttpStatusCode.BadRequest, "invalid_inventory_id")]
    [InlineData("/item?inventory=abc&id=42", HttpStatusCode.BadRequest, "invalid_inventory_id")]
    [InlineData("/item?inventory=1", HttpStatusCode.BadRequest, "invalid_item_id")]
    [InlineData("/item?inventory=1&id=-3", HttpStatusCode.BadRequest, "invalid_item_id")]
    [InlineData("/item?inventory=1&id=4294967296", HttpStatusCode.BadRequest, "invalid_item_id")]
    [InlineData("/item?inventory=1&id=3000000000", HttpStatusCode.NotFound, "item_not_found")]
    [InlineData("/item?inventory=1&id=43", HttpStatusCode.NotFound, "item_not_found")]
    [InlineData("/item?inventory=2&id=42", HttpStatusCode.NotFound, "item_not_found")]
    [InlineData("/item?inventory=1&id=7", HttpStatusCode.NotFound, "item_not_found")]
    public Task ItemRejectsBadOrUnknownIds(string path, HttpStatusCode want, string error) => WithServerAsync(async (bridge, http) =>
    {
        SetUpRareArmour(bridge);
        // Item 7 is listed but has no entity (no details to read).
        bridge.SetSimulatedInventory(new InventoryInfo(1, 1, 12, 5, 0), new[] { Item(42, Handle), Item(7, nint.Zero) });

        (HttpStatusCode status, JsonElement json) = await GetAsync(http, path);

        Assert.Equal(want, status);
        Assert.Equal(error, json.GetProperty("error").GetString());
    });

    [Fact]
    public async Task ItemReadsOnTheGameThread()
    {
        // No frame pump: the route cannot answer until the next frame.
        var bridge = new SimulatedNativeBridge();
        SetUpRareArmour(bridge);
        string tmpDir = Path.Combine(Path.GetTempPath(), "lece-item-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var runtime = new ClientHostRuntime(bridge);
            runtime.Start();
            using var ctl = OverlayControlServer.Start(runtime, port: 0, explicitToken: new string('e', 40), tokenDirectory: tmpDir);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{ctl.Port}") };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ctl.BearerToken);

            Task<(HttpStatusCode Status, JsonElement Json)> request = GetAsync(http, "/item?inventory=1&id=42");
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
    public Task ItemNeedsTheToken() => WithServerAsync(async (bridge, http) =>
    {
        SetUpRareArmour(bridge);
        http.DefaultRequestHeaders.Authorization = null;
        using HttpResponseMessage resp = await http.GetAsync("/item?inventory=1&id=42");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    });
}

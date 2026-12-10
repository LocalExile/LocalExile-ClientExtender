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

public sealed class ControlUiTreeTests
{
    private static readonly string[] WindowOrder = ["alpha_win", "Zeta Win"];
    private static readonly string[] ToolbarChildren = ["caption", "search_box", "clear"];

    private const string PanelUi = """
        begin Frame
            id = "panel_root"
            begin Frame
                id = "toolbar"
                begin Label
                    id = "caption"
                    text = "Search commands"
                end
                begin TextBox
                    id = "search_box"
                    text = ""
                end
                begin Button
                    id = "clear"
                    text = "Clear"
                end
            end
            begin CheckBox
                id = "favourites"
                text = "Favourites only"
            end
            begin Label
                id = "status"
                text = "Ready"
            end
        end
        """;

    private static async Task WithServerAsync(Func<ClientHostRuntime, SimulatedNativeBridge, HttpClient, Task> body)
    {
        var bridge = new SimulatedNativeBridge();
        string tmpDir = Path.Combine(Path.GetTempPath(), "lece-uitree-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var runtime = new ClientHostRuntime(bridge);
            runtime.Start();
            using var ctl = OverlayControlServer.Start(runtime, port: 0, explicitToken: new string('d', 40), tokenDirectory: tmpDir);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{ctl.Port}") };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ctl.BearerToken);
            // No background frame pump: GetAsync ticks frames until the answer comes, so UI setup and the route's reads never
            // run at the same time. After each tick it clears the game-thread binding, so a request continuation that lands on
            // the ticking pool thread can't run its read inline outside a frame.
            await body(runtime, bridge, http);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static async Task<(HttpStatusCode Status, JsonElement Json)> GetAsync(ClientHostRuntime runtime, HttpClient http, string path)
    {
        Task<(HttpStatusCode Status, JsonElement Json)> request = SendAsync(http, path);
        for (int i = 0; i < 500 && !request.IsCompleted; i++)
        {
            Tick(runtime);
            await Task.Delay(10);
        }

        return await request;
    }

    private static void Tick(ClientHostRuntime runtime)
    {
        runtime.TickFrame();
        ((SimulatedNativeBridge)runtime.Bridge).ClearGameThreadBinding();
    }

    private static async Task<(HttpStatusCode Status, JsonElement Json)> SendAsync(HttpClient http, string path)
    {
        using HttpResponseMessage resp = await http.GetAsync(path);
        string body = await resp.Content.ReadAsStringAsync();
        return (resp.StatusCode, JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 1000 }).RootElement.Clone());
    }

    private static IUiWindow LoadPanel(ClientHostRuntime runtime, string? windowId = null)
    {
        _ = runtime.FileOverlayService.RegisterVirtualTextFile("Metadata/UI/Mods/Test/Panel.ui", PanelUi);
        return runtime.Ui.Load("Metadata/UI/Mods/Test/Panel.ui", windowId);
    }

    private static JsonElement Child(JsonElement node, string id) =>
        node.GetProperty("children").EnumerateArray().Single(c => c.GetProperty("id").GetString() == id);

    [Fact]
    public Task UiListsOpenWindowsSortedById() => WithServerAsync(async (runtime, sim, http) =>
    {
        (HttpStatusCode status, JsonElement json) = await GetAsync(runtime, http, "/ui");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(0, json.GetProperty("count").GetInt32());

        IUiWindow zeta = LoadPanel(runtime, "Zeta Win");
        IUiWindow alpha = LoadPanel(runtime, "alpha_win");
        alpha.Visible = false;

        (_, json) = await GetAsync(runtime, http, "/ui");
        Assert.Equal(2, json.GetProperty("count").GetInt32());
        string?[] ids = json.GetProperty("windows").EnumerateArray().Select(x => x.GetProperty("id").GetString()).ToArray();
        Assert.Equal(WindowOrder, ids);
        JsonElement first = json.GetProperty("windows")[0];
        Assert.Equal("Metadata/UI/Mods/Test/Panel.ui", first.GetProperty("sourcePath").GetString());
        Assert.True(first.GetProperty("open").GetBoolean());
        Assert.False(first.GetProperty("visible").GetBoolean());
        Assert.True(json.GetProperty("windows")[1].GetProperty("visible").GetBoolean());

        zeta.Close();
        (_, json) = await GetAsync(runtime, http, "/ui");
        Assert.Equal(1, json.GetProperty("count").GetInt32());
        Assert.Equal("alpha_win", json.GetProperty("windows")[0].GetProperty("id").GetString());
    });

    [Fact]
    public Task UiReachesWindowsMountedWithoutAnId() => WithServerAsync(async (runtime, bridge, http) =>
    {
        // Mods like AllTheCommands mount their panel with CreateWindowInto(host, path, null): no OpenWindows entry.
        bridge.EnableSimulatedNativeUi = true;
        _ = runtime.FileOverlayService.RegisterVirtualTextFile("Metadata/UI/Mods/Test/Panel.ui", PanelUi);
        IUiControl root = runtime.Ui.GetRootControl()!;
        IUiControl host = runtime.Ui.CreateFrame(root, "mod_host");
        IUiWindow panel = runtime.Ui.CreateWindowInto(host, "Metadata/UI/Mods/Test/Panel.ui", null);
        // A row window nested in the panel stays in the panel's tree, not in the list.
        IUiWindow row = runtime.Ui.CreateWindowInto(panel.Find("toolbar")!, "Metadata/UI/Mods/Test/Panel.ui", null);
        Assert.Empty(runtime.Ui.OpenWindows);
        panel.Find<ITextBox>("toolbar.search_box")!.Text = "portal";

        (HttpStatusCode status, JsonElement json) = await GetAsync(runtime, http, "/ui");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1, json.GetProperty("count").GetInt32());
        JsonElement listed = json.GetProperty("windows")[0];
        Assert.Equal("panel_root", listed.GetProperty("id").GetString());
        Assert.True(listed.GetProperty("unnamed").GetBoolean());

        (status, json) = await GetAsync(runtime, http, "/ui?window=PANEL_ROOT");
        Assert.Equal(HttpStatusCode.OK, status);
        JsonElement toolbar = Child(json.GetProperty("root"), "toolbar");
        Assert.Equal("portal", Child(toolbar, "search_box").GetProperty("text").GetString());
        Assert.Equal("Search commands", Child(Child(Child(toolbar, "panel_root"), "toolbar"), "caption").GetProperty("text").GetString());

        // A named window with the same id wins the lookup and is listed as named.
        IUiWindow named = LoadPanel(runtime, "panel_root");
        named.Find<ITextBox>("toolbar.search_box")!.Text = "named";
        (_, json) = await GetAsync(runtime, http, "/ui?window=panel_root");
        Assert.Equal("named", Child(Child(json.GetProperty("root"), "toolbar"), "search_box").GetProperty("text").GetString());
        (_, json) = await GetAsync(runtime, http, "/ui");
        Assert.Equal(2, json.GetProperty("count").GetInt32());
        Assert.Single(json.GetProperty("windows").EnumerateArray(), x => !x.GetProperty("unnamed").GetBoolean());
        named.Close();

        row.Close();
        panel.Close();
        // Destroying the host frame takes an unnamed window with it.
        IUiControl host2 = runtime.Ui.CreateFrame(root, "mod_host2");
        _ = runtime.Ui.CreateWindowInto(host2, "Metadata/UI/Mods/Test/Panel.ui", null);
        (_, json) = await GetAsync(runtime, http, "/ui");
        Assert.Equal(1, json.GetProperty("count").GetInt32());
        host2.Destroy();
        (_, json) = await GetAsync(runtime, http, "/ui");
        Assert.Equal(0, json.GetProperty("count").GetInt32());
        (status, _) = await GetAsync(runtime, http, "/ui?window=panel_root");
        Assert.Equal(HttpStatusCode.NotFound, status);
    });

    [Fact]
    public void UnnamedWindowNothingElseHoldsStaysListed()
    {
        // A mounted panel of plain labels has no subscriptions and wrappers are not cached: only the tracked list roots it.
        var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        _ = runtime.FileOverlayService.RegisterVirtualTextFile("Metadata/UI/Mods/Test/Labels.ui", """
            begin Frame
                id = "labels_root"
                begin Label
                    id = "status"
                    text = "Ready"
                end
            end
            """);
        WeakReference window = MountAndForget(runtime);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.True(window.IsAlive);
        Assert.Equal(1, CountUnnamed(runtime));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference MountAndForget(ClientHostRuntime runtime) =>
        new(runtime.Ui.CreateWindowInto(runtime.Ui.CreateFrame(runtime.Ui.GetRootControl()!, "mod_host"), "Metadata/UI/Mods/Test/Labels.ui", null));

    [Fact]
    public void ClosedUnnamedWindowDoesNotPinItsHandlers()
    {
        // The list is strong, so Close must drop the entry at once; otherwise a mod's Closed handler (and its ALC) stays alive.
        var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        _ = runtime.FileOverlayService.RegisterVirtualTextFile("Metadata/UI/Mods/Test/Labels.ui", """
            begin Frame
                id = "labels_root"
                begin Label
                    id = "status"
                    text = "Ready"
                end
            end
            """);
        (WeakReference window, WeakReference sentinel) = MountSubscribeAndClose(runtime);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(window.IsAlive, "closed window still alive");
        Assert.False(sentinel.IsAlive, "Closed handler target still alive");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (WeakReference Window, WeakReference Sentinel) MountSubscribeAndClose(ClientHostRuntime runtime)
    {
        IUiWindow win = runtime.Ui.CreateWindowInto(runtime.Ui.CreateFrame(runtime.Ui.GetRootControl()!, "mod_host"), "Metadata/UI/Mods/Test/Labels.ui", null);
        var sentinel = new ClosedSentinel();
        win.Closed += sentinel.OnClosed;
        win.Close();
        return (new WeakReference(win), new WeakReference(sentinel));
    }

    private sealed class ClosedSentinel
    {
        public int Count { get; private set; }

        public void OnClosed() => Count++;
    }

    // Separate frame so a Debug build does not keep the returned list (and the window) alive in the test method.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int CountUnnamed(ClientHostRuntime runtime) => runtime.Ui.GetUnnamedEmbeddedRootWindows().Count;

    [Fact]
    public Task UiTreeReportsTextStateAndLayoutLive() => WithServerAsync(async (runtime, sim, http) =>
    {
        IUiWindow win = LoadPanel(runtime, "atc_panel");
        win.Find<ITextBox>("toolbar.search_box")!.Text = "portal";
        win.Find<IButton>("toolbar.clear")!.IsEnabled = false;
        win.Find<ICheckBox>("favourites")!.IsChecked = true;
        win.Find("status")!.Visible = false;

        (HttpStatusCode status, JsonElement json) = await GetAsync(runtime, http, "/ui?window=atc_panel");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("atc_panel", json.GetProperty("window").GetString());
        Assert.Equal("Metadata/UI/Mods/Test/Panel.ui", json.GetProperty("sourcePath").GetString());
        Assert.True(json.GetProperty("open").GetBoolean());
        Assert.False(json.GetProperty("truncated").GetBoolean());

        JsonElement root = json.GetProperty("root");
        JsonElement toolbar = Child(root, "toolbar");
        string?[] order = toolbar.GetProperty("children").EnumerateArray().Select(c => c.GetProperty("id").GetString()).ToArray();
        Assert.Equal(ToolbarChildren, order);

        JsonElement caption = Child(toolbar, "caption");
        Assert.Equal("Label", caption.GetProperty("type").GetString());
        Assert.Equal("toolbar.caption", caption.GetProperty("path").GetString());
        Assert.Equal("Search commands", caption.GetProperty("text").GetString());
        Assert.True(caption.GetProperty("visible").GetBoolean());
        Assert.True(caption.GetProperty("enabled").GetBoolean());
        Assert.False(caption.TryGetProperty("checked", out _)); // only check boxes carry it

        JsonElement box = Child(toolbar, "search_box");
        Assert.Equal("TextBox", box.GetProperty("type").GetString());
        Assert.Equal("portal", box.GetProperty("text").GetString());

        Assert.False(Child(toolbar, "clear").GetProperty("enabled").GetBoolean());
        Assert.True(Child(root, "favourites").GetProperty("checked").GetBoolean());
        Assert.False(Child(root, "status").GetProperty("visible").GetBoolean());

        // A second read reflects changes made since (nothing is cached).
        win.Find<ILabel>("status")!.Text = "3 matches";
        win.Find<ICheckBox>("favourites")!.IsChecked = false;
        (_, json) = await GetAsync(runtime, http, "/ui?window=atc_panel");
        Assert.Equal("3 matches", Child(json.GetProperty("root"), "status").GetProperty("text").GetString());
        Assert.False(Child(json.GetProperty("root"), "favourites").GetProperty("checked").GetBoolean());
    });

    [Fact]
    public Task UiTreeGivesUiAndClientPixelRects() => WithServerAsync(async (runtime, bridge, http) =>
    {
        IUiWindow win = LoadPanel(runtime, "rects");
        IUiControl caption = win.Find("toolbar.caption")!;
        caption.SetPosition(1600f, 800f);
        caption.SetSize(80f, 160f);

        (_, JsonElement json) = await GetAsync(runtime, http, "/ui?window=rects");
        JsonElement node = Child(Child(json.GetProperty("root"), "toolbar"), "caption");
        Assert.Equal(1600f, node.GetProperty("x").GetSingle());
        Assert.Equal(800f, node.GetProperty("y").GetSingle());
        Assert.Equal(80f, node.GetProperty("width").GetSingle());
        Assert.Equal(160f, node.GetProperty("height").GetSingle());
        Assert.Equal(JsonValueKind.Null, node.GetProperty("screen").ValueKind); // no camera yet

        bridge.SimulatedCameraState = CameraState.Invalid with { ViewportWidth = 1600f, ViewportHeight = 900f };
        (_, json) = await GetAsync(runtime, http, "/ui?window=rects");
        JsonElement screen = Child(Child(json.GetProperty("root"), "toolbar"), "caption").GetProperty("screen");
        Assert.Equal(900f, screen.GetProperty("x").GetSingle());
        Assert.Equal(450f, screen.GetProperty("y").GetSingle());
        Assert.Equal(45f, screen.GetProperty("width").GetSingle());
        Assert.Equal(90f, screen.GetProperty("height").GetSingle());
        Assert.Equal(JsonValueKind.Null, Child(json.GetProperty("root"), "status").GetProperty("screen").ValueKind); // empty rect
    });

    [Fact]
    public Task UiWindowIdIsUrlDecoded() => WithServerAsync(async (runtime, sim, http) =>
    {
        LoadPanel(runtime, "Zeta Win");
        (HttpStatusCode status, JsonElement json) = await GetAsync(runtime, http, "/ui?window=Zeta%20Win");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Zeta Win", json.GetProperty("window").GetString());
        (status, _) = await GetAsync(runtime, http, "/ui?window=zeta+win"); // ids are case-insensitive, like IUiService.GetWindow
        Assert.Equal(HttpStatusCode.OK, status);
    });

    [Theory]
    [InlineData("/ui?window=", HttpStatusCode.BadRequest, "invalid_window")]
    [InlineData("/ui?window", HttpStatusCode.BadRequest, "invalid_window")]
    [InlineData("/ui?window=nope", HttpStatusCode.NotFound, "window_not_found")]
    public Task UiRejectsBadOrUnknownWindows(string path, HttpStatusCode want, string error) => WithServerAsync(async (runtime, sim, http) =>
    {
        LoadPanel(runtime, "atc_panel");
        (HttpStatusCode status, JsonElement json) = await GetAsync(runtime, http, path);
        Assert.Equal(want, status);
        Assert.Equal(error, json.GetProperty("error").GetString());
    });

    [Fact]
    public Task UiTreeIsCutOffAtTheNodeLimit() => WithServerAsync(async (runtime, sim, http) =>
    {
        IUiWindow win = LoadPanel(runtime, "big");
        IUiControl list = win.Find("toolbar")!;
        for (int i = 0; i < 5100; i++)
        {
            runtime.Ui.CreateLabel(list, "row " + i);
        }


        (HttpStatusCode status, JsonElement json) = await GetAsync(runtime, http, "/ui?window=big");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(json.GetProperty("truncated").GetBoolean());
        Assert.Equal(5000, Count(json.GetProperty("root")));

        static int Count(JsonElement n) => 1 + n.GetProperty("children").EnumerateArray().Sum(Count);
    });

    [Fact]
    public Task UiTreeAtExactlyTheLimitIsNotTruncated() => WithServerAsync(async (runtime, sim, http) =>
    {
        IUiWindow win = LoadPanel(runtime, "full");
        IUiControl list = win.Find("toolbar")!;
        for (int i = 0; i < 5000 - 7; i++) // the panel has 7 controls
        {
            runtime.Ui.CreateLabel(list, "row " + i);
        }


        (_, JsonElement json) = await GetAsync(runtime, http, "/ui?window=full");
        Assert.False(json.GetProperty("truncated").GetBoolean());
    });

    [Fact]
    public async Task UiReadsOnTheGameThread()
    {
        // No frame pump: the route cannot answer until the next frame.
        var bridge = new SimulatedNativeBridge();
        string tmpDir = Path.Combine(Path.GetTempPath(), "lece-uitree-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var runtime = new ClientHostRuntime(bridge);
            runtime.Start();
            LoadPanel(runtime, "gt");
            using var ctl = OverlayControlServer.Start(runtime, port: 0, explicitToken: new string('d', 40), tokenDirectory: tmpDir);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{ctl.Port}") };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ctl.BearerToken);

            foreach (string path in new[] { "/ui", "/ui?window=gt" })
            {
                Task<(HttpStatusCode Status, JsonElement Json)> request = SendAsync(http, path);
                Assert.NotSame(request, await Task.WhenAny(request, Task.Delay(300)));
                for (int i = 0; i < 200 && !request.IsCompleted; i++)
                {
                    Tick(runtime);
                    await Task.Delay(10);
                }

                Assert.True(request.IsCompleted);
                Assert.Equal(HttpStatusCode.OK, (await request).Status);
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public Task UiSkipsDetachedWindowsAndCountsHiddenAncestors() => WithServerAsync(async (runtime, bridge, http) =>
    {
        bridge.EnableSimulatedNativeUi = true;
        _ = runtime.FileOverlayService.RegisterVirtualTextFile("Metadata/UI/Mods/Test/Panel.ui", PanelUi);
        IUiControl root = runtime.Ui.GetRootControl()!;
        IUiControl host = runtime.Ui.CreateFrame(root, "mod_host");
        IUiWindow panel = runtime.Ui.CreateWindowInto(host, "Metadata/UI/Mods/Test/Panel.ui", null);

        // A hidden host hides the window and everything in it, whatever their own flags say.
        host.Visible = false;
        (_, JsonElement json) = await GetAsync(runtime, http, "/ui");
        Assert.False(json.GetProperty("windows")[0].GetProperty("visible").GetBoolean());
        (_, json) = await GetAsync(runtime, http, "/ui?window=panel_root");
        Assert.False(json.GetProperty("root").GetProperty("visible").GetBoolean());
        Assert.False(Child(Child(json.GetProperty("root"), "toolbar"), "caption").GetProperty("visible").GetBoolean());

        host.Visible = true;
        panel.Find("toolbar")!.Visible = false;
        (_, json) = await GetAsync(runtime, http, "/ui?window=panel_root");
        Assert.True(json.GetProperty("root").GetProperty("visible").GetBoolean());
        Assert.False(Child(Child(json.GetProperty("root"), "toolbar"), "caption").GetProperty("visible").GetBoolean());
        Assert.True(Child(json.GetProperty("root"), "status").GetProperty("visible").GetBoolean());
        (_, json) = await GetAsync(runtime, http, "/ui");
        Assert.True(json.GetProperty("windows")[0].GetProperty("visible").GetBoolean());

        // Detached (kept for reuse, not destroyed): not on screen, so not listed; listed again once re-attached.
        Assert.True(root.RemoveChild(host));
        (_, json) = await GetAsync(runtime, http, "/ui");
        Assert.Equal(0, json.GetProperty("count").GetInt32());
        (HttpStatusCode status, _) = await GetAsync(runtime, http, "/ui?window=panel_root");
        Assert.Equal(HttpStatusCode.NotFound, status);
        root.AddChild(host);
        (_, json) = await GetAsync(runtime, http, "/ui");
        Assert.Equal(1, json.GetProperty("count").GetInt32());
    });

    [Fact]
    public Task UiTreeCountsHiddenAncestorsOfManagedControls() => WithServerAsync(async (runtime, sim, http) =>
    {
        // Managed-only controls keep their own flag when an ancestor is hidden; the route reports what is shown.
        IUiWindow win = LoadPanel(runtime, "hidden");
        win.Find("toolbar")!.Visible = false;
        Assert.True(win.Find("toolbar.caption")!.Visible);

        (_, JsonElement json) = await GetAsync(runtime, http, "/ui?window=hidden");
        Assert.False(Child(Child(json.GetProperty("root"), "toolbar"), "caption").GetProperty("visible").GetBoolean());
        Assert.True(Child(json.GetProperty("root"), "status").GetProperty("visible").GetBoolean());
    });

    [Fact]
    public Task UiTreeStopsAtTheDepthLimit() => WithServerAsync(async (runtime, sim, http) =>
    {
        IUiWindow win = LoadPanel(runtime, "deep");
        IUiControl cur = win.Find("toolbar")!;
        for (int i = 0; i < 300; i++)
        {
            cur = runtime.Ui.CreateFrame(cur, "level_" + i);
        }

        (HttpStatusCode status, JsonElement json) = await GetAsync(runtime, http, "/ui?window=deep");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(json.GetProperty("truncated").GetBoolean());
        Assert.Equal(200, Depth(json.GetProperty("root")));

        static int Depth(JsonElement n) => 1 + n.GetProperty("children").EnumerateArray().Select(Depth).DefaultIfEmpty(0).Max();
    });

    [Fact]
    public Task UiTreeReportsAControlItCannotRead() => WithServerAsync(async (runtime, sim, http) =>
    {
        IUiWindow win = LoadPanel(runtime, "bad");
        var toolbar = (UiControlNode)win.Find("toolbar")!;
        var broken = (UiControlNode)runtime.Ui.CreateLabel(toolbar, "x", "broken");
        broken.Destroy();
        toolbar.MutableChildren.Add(broken); // a node whose getters throw, still in the tree

        (HttpStatusCode status, JsonElement json) = await GetAsync(runtime, http, "/ui?window=bad");
        Assert.Equal(HttpStatusCode.OK, status);
        JsonElement bad = Child(Child(json.GetProperty("root"), "toolbar"), "broken");
        Assert.StartsWith("ObjectDisposedException", bad.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal("Search commands", Child(Child(json.GetProperty("root"), "toolbar"), "caption").GetProperty("text").GetString());
        Assert.Equal("Ready", Child(json.GetProperty("root"), "status").GetProperty("text").GetString());
    });

    [Fact]
    public Task UiHandlesNativeParentCycleWithoutHanging() => WithServerAsync(async (runtime, bridge, http) =>
    {
        bridge.EnableSimulatedNativeUi = true;
        _ = runtime.FileOverlayService.RegisterVirtualTextFile("Metadata/UI/Mods/Test/Panel.ui", PanelUi);
        var cyclicStock = bridge.RegisterSimulatedStockControl("cyclic_parent");
        IUiControl host = runtime.Ui.WrapControl(cyclicStock.Handle)!;
        _ = runtime.Ui.CreateWindowInto(host, "Metadata/UI/Mods/Test/Panel.ui", "cyclic_win");
        // Corrupt native parent link forming a self-loop: IsShown must terminate and return false instead of hanging.
        cyclicStock.ParentHandle = cyclicStock.Handle;

        (HttpStatusCode listStatus, JsonElement listJson) = await GetAsync(runtime, http, "/ui");
        Assert.Equal(HttpStatusCode.OK, listStatus);
        Assert.Equal(1, listJson.GetProperty("count").GetInt32());
        Assert.False(listJson.GetProperty("windows")[0].GetProperty("visible").GetBoolean());

        (HttpStatusCode treeStatus, JsonElement treeJson) = await GetAsync(runtime, http, "/ui?window=cyclic_win");
        Assert.Equal(HttpStatusCode.OK, treeStatus);
        Assert.False(treeJson.GetProperty("root").GetProperty("visible").GetBoolean());
    });

    [Fact]
    public Task UiHandlesDisposedWindowOrAncestorWithoutDroppingResponse() => WithServerAsync(async (runtime, bridge, http) =>
    {
        bridge.EnableSimulatedNativeUi = true;
        _ = runtime.FileOverlayService.RegisterVirtualTextFile("Metadata/UI/Mods/Test/Panel.ui", PanelUi);
        IUiWindow live = LoadPanel(runtime, "live_win");
        IUiWindow destroyed = LoadPanel(runtime, "dead_win");
        // Simulate a destroyed window node still present in OpenWindows (e.g., broken/freed ancestor or mid-teardown):
        // Destroy() on a non-embedded window leaves it in _windows if _closeAction was bypassed, or mark via ancestor.
        IUiControl host = runtime.Ui.CreateFrame(runtime.Ui.GetRootControl()!, "disposed_host");
        IUiWindow embedded = runtime.Ui.CreateWindowInto(host, "Metadata/UI/Mods/Test/Panel.ui", "embedded_dead_parent");
        ((UiControlNode)host).Destroy(); // destroys host and embedded, leaving host disposed
        Assert.True(live.IsOpen);
        Assert.False(embedded.IsOpen);

        // Also test a throwing/disposed ancestor on a still-open window directly.
        var host2 = (UiControlNode)runtime.Ui.CreateFrame(runtime.Ui.GetRootControl()!, "host2");
        var childWin = (UiWindowNode)runtime.Ui.CreateWindowInto(host2, "Metadata/UI/Mods/Test/Panel.ui", "open_with_dead_parent");
        host2.MutableChildren.Clear(); // unlink so destroying host2 does not destroy childWin
        host2.Destroy(); // now childWin.Parent is disposed, so parent.Visible throws ObjectDisposedException

        (HttpStatusCode listStatus, JsonElement listJson) = await GetAsync(runtime, http, "/ui");
        Assert.Equal(HttpStatusCode.OK, listStatus);
        JsonElement listed = listJson.GetProperty("windows").EnumerateArray().Single(w => w.GetProperty("id").GetString() == "open_with_dead_parent");
        Assert.False(listed.GetProperty("visible").GetBoolean());

        (HttpStatusCode treeStatus, JsonElement treeJson) = await GetAsync(runtime, http, "/ui?window=open_with_dead_parent");
        Assert.Equal(HttpStatusCode.OK, treeStatus);
        Assert.False(treeJson.GetProperty("root").GetProperty("visible").GetBoolean());
        destroyed.Close();
        childWin.Close();
    });

    [Fact]
    public Task UiTreeSanitizesNonFiniteRectFloats() => WithServerAsync(async (runtime, bridge, http) =>
    {
        bridge.SimulatedCameraState = CameraState.Invalid with { ViewportWidth = 1600f, ViewportHeight = 900f };
        IUiWindow win = LoadPanel(runtime, "nan_rects");
        IUiControl caption = win.Find("toolbar.caption")!;
        caption.SetPosition(float.NaN, float.PositiveInfinity);
        caption.SetSize(float.NegativeInfinity, float.NaN);

        (HttpStatusCode status, JsonElement json) = await GetAsync(runtime, http, "/ui?window=nan_rects");
        Assert.Equal(HttpStatusCode.OK, status);
        JsonElement node = Child(Child(json.GetProperty("root"), "toolbar"), "caption");
        Assert.Equal(0f, node.GetProperty("x").GetSingle());
        Assert.Equal(0f, node.GetProperty("y").GetSingle());
        Assert.Equal(0f, node.GetProperty("width").GetSingle());
        Assert.Equal(0f, node.GetProperty("height").GetSingle());
        Assert.Equal(JsonValueKind.Null, node.GetProperty("screen").ValueKind);
    });

    [Fact]
    public Task UiNeedsTheToken() => WithServerAsync(async (_, _, http) =>
    {
        http.DefaultRequestHeaders.Authorization = null;
        using HttpResponseMessage resp = await http.GetAsync("/ui");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    });
}

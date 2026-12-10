using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class ControlWaitPanelConditionsTests
{
    private static async Task WithServerAsync(Func<SimulatedNativeBridge, HttpClient, Task> body)
    {
        var bridge = new SimulatedNativeBridge();
        string tmpDir = Path.Combine(Path.GetTempPath(), "lece-waitpanel-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var runtime = new ClientHostRuntime(bridge);
            runtime.Start();
            using var ctl = OverlayControlServer.Start(runtime, port: 0, explicitToken: new string('c', 40), tokenDirectory: tmpDir);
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

    private static async Task<(HttpStatusCode Status, JsonElement Json)> WaitAsync(HttpClient http, string condition, string value, int timeoutMs = 2000)
    {
        string payload = JsonSerializer.Serialize(new { condition, value, timeoutMs });
        using HttpResponseMessage resp = await http.PostAsync("/wait", new StringContent(payload, Encoding.UTF8, "application/json"));
        string body = await resp.Content.ReadAsStringAsync();
        return (resp.StatusCode, JsonDocument.Parse(body).RootElement.Clone());
    }

    private static void AssertMatched((HttpStatusCode Status, JsonElement Json) r, bool matched)
    {
        Assert.Equal(HttpStatusCode.OK, r.Status);
        Assert.Equal(matched, r.Json.GetProperty("matched").GetBoolean());
        Assert.Equal(matched, r.Json.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public Task PanelOpenAndClosedFollowActivePanels() => WithServerAsync(async (bridge, http) =>
    {
        bridge.SimulatedActivePanels = GamePanel.Hud | GamePanel.Inventory;

        AssertMatched(await WaitAsync(http, "panel_open", "inventory"), true);
        AssertMatched(await WaitAsync(http, "panel_open", "Inventory,Hud"), true);
        AssertMatched(await WaitAsync(http, "panel_open", "Inventory,Stash", 150), false);
        AssertMatched(await WaitAsync(http, "panel_closed", "EscapeMenu"), true);
        AssertMatched(await WaitAsync(http, "panel_closed", "Inventory", 150), false);
        // Any of the listed panels still open means "not closed".
        AssertMatched(await WaitAsync(http, "panel_closed", "Stash,Inventory", 150), false);

        // A wait that starts before the panel opens matches once it does.
        Task<(HttpStatusCode, JsonElement)> pending = WaitAsync(http, "panel_open", "EscapeMenu", 5000);
        await Task.Delay(200);
        Assert.False(pending.IsCompleted);
        bridge.SimulatedActivePanels |= GamePanel.EscapeMenu;
        AssertMatched(await pending, true);

        pending = WaitAsync(http, "panel_closed", "Inventory", 5000);
        await Task.Delay(200);
        Assert.False(pending.IsCompleted);
        bridge.SimulatedActivePanels &= ~GamePanel.Inventory;
        AssertMatched(await pending, true);
    });

    [Fact]
    public Task ScreenMatchesPreGameScreenName() => WithServerAsync(async (bridge, http) =>
    {
        bridge.SimulatedPreGameScreen = PreGameScreen.SelectCharacter;

        AssertMatched(await WaitAsync(http, "screen", "selectcharacter"), true);
        AssertMatched(await WaitAsync(http, "screen", "InGame", 150), false);

        Task<(HttpStatusCode, JsonElement)> pending = WaitAsync(http, "screen", "InGame", 5000);
        await Task.Delay(200);
        Assert.False(pending.IsCompleted);
        bridge.SimulatedPreGameScreen = PreGameScreen.InGame;
        AssertMatched(await pending, true);
    });

    [Theory]
    [InlineData("panel_open", "Inventroy", "invalid_panel")]
    [InlineData("panel_open", "4", "invalid_panel")]
    [InlineData("panel_closed", "None", "invalid_panel")]
    [InlineData("panel_closed", "", "invalid_panel")]
    [InlineData("panel_open", "Inventory,", "invalid_panel")]
    [InlineData("screen", "Lobby", "invalid_screen")]
    [InlineData("screen", "5", "invalid_screen")]
    [InlineData("screen", "Login,InGame", "invalid_screen")]
    public Task BadValuesFailFastInsteadOfTimingOut(string condition, string value, string error) => WithServerAsync(async (_, http) =>
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        (HttpStatusCode status, JsonElement json) = await WaitAsync(http, condition, value, 60_000);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal(error, json.GetProperty("error").GetString());
        Assert.True(sw.ElapsedMilliseconds < 10_000);
    });
}

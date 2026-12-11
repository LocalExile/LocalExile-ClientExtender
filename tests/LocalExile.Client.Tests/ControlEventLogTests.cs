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

public sealed class ControlEventLogTests
{
    private static async Task WithServerAsync(Func<SimulatedNativeBridge, ClientHostRuntime, HttpClient, Task> body)
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        using var ctl = OverlayControlServer.Start(runtime, port: 0, explicitToken: new string('e', 40));
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{ctl.Port}") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ctl.BearerToken);
        await body(bridge, runtime, http);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Json)> PostAsync(HttpClient http, string json)
    {
        using HttpResponseMessage resp = await http.PostAsync("/events", new StringContent(json, Encoding.UTF8, "application/json"));
        return (resp.StatusCode, JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement.Clone());
    }

    private static async Task<JsonElement> GetAsync(HttpClient http, string query = "")
    {
        using HttpResponseMessage resp = await http.GetAsync("/events" + query);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static List<JsonElement> Events(JsonElement json) => [.. json.GetProperty("events").EnumerateArray()];

    private static WorldEntitySnapshot Snap(uint id, string path, int x = 0, int y = 0) =>
        new(id, 0, WorldEntityKind.Monster, path, x, y, default);

    [Fact]
    public async Task NothingIsRecordedBeforeArming()
    {
        await WithServerAsync(async (bridge, _runtime, http) =>
        {
            bridge.SimulateEntityLifecycle(5, true, Snap(5, "Metadata/Monsters/Daemon/Freeze"));
            JsonElement json = await GetAsync(http);
            Assert.False(json.GetProperty("armed").GetBoolean());
            Assert.Equal(0, json.GetProperty("generation").GetInt64());
            Assert.Empty(Events(json));
        });
    }

    [Fact]
    public async Task SpawnsAndRemovalsAreRecordedInOrderWithPrefixFilterAndClientTimes()
    {
        await WithServerAsync(async (bridge, runtime, http) =>
        {
            (HttpStatusCode st, JsonElement armed) = await PostAsync(http, """{"prefixes":["Metadata/Monsters/Daemon","Metadata/MiscellaneousObjects/WorldItem"]}""");
            Assert.Equal(HttpStatusCode.OK, st);
            Assert.True(armed.GetProperty("armed").GetBoolean());
            Assert.Equal(1, armed.GetProperty("generation").GetInt64());

            bridge.SimulateEntityLifecycle(7, true, Snap(7, "Metadata/Monsters/Daemon/SummonDaemon", 10, 20));
            bridge.SimulateEntityLifecycle(8, true, Snap(8, "Metadata/Monsters/Zombies/Zombie"));
            runtime.TickFrame();
            bridge.SimulateEntityLifecycle(9, true, Snap(9, "metadata/miscellaneousobjects/worlditem"));
            bridge.SimulateEntityLifecycle(7, false, Snap(7, "Metadata/Monsters/Daemon/SummonDaemon", 10, 20));
            bridge.SimulateEntityLifecycle(10, false, null);

            JsonElement json = await GetAsync(http);
            List<JsonElement> ev = Events(json);
            Assert.Equal(
                [(1L, "spawn", 7u, "Metadata/Monsters/Daemon/SummonDaemon"), (2L, "spawn", 9u, "metadata/miscellaneousobjects/worlditem"), (3L, "remove", 7u, "Metadata/Monsters/Daemon/SummonDaemon")],
                ev.Select(e => (e.GetProperty("seq").GetInt64(), e.GetProperty("kind").GetString(), e.GetProperty("id").GetUInt32(), e.GetProperty("path").GetString())));
            Assert.Equal(10, ev[0].GetProperty("x").GetInt32());
            Assert.Equal(20, ev[0].GetProperty("y").GetInt32());
            Assert.Equal(ev[0].GetProperty("frame").GetInt64() + 1, ev[1].GetProperty("frame").GetInt64());
            double t0 = ev[0].GetProperty("tMs").GetDouble();
            Assert.True(t0 >= 0);
            Assert.True(ev[2].GetProperty("tMs").GetDouble() >= t0);
            Assert.True(json.GetProperty("nowMs").GetDouble() >= ev[2].GetProperty("tMs").GetDouble());
            Assert.Equal(3, json.GetProperty("next").GetInt64());
            Assert.Equal(3, json.GetProperty("last").GetInt64());
            Assert.Equal(0, json.GetProperty("dropped").GetInt64());
        });
    }

    [Fact]
    public async Task MissingPositionIsDistinctFromTheGridOrigin()
    {
        await WithServerAsync(async (bridge, _runtime, http) =>
        {
            await PostAsync(http, """{"entities":["spawn","remove"]}""");
            bridge.SimulateEntityLifecycle(1, true, Snap(1, "Doodad", int.MinValue, int.MinValue));
            bridge.SimulateEntityLifecycle(2, true, Snap(2, "Monster", 0, 0));
            bridge.SimulateEntityLifecycle(3, false, null);
            List<JsonElement> events = Events(await GetAsync(http));
            Assert.Equal([false, true, false], events.Select(e => e.GetProperty("hasPosition").GetBoolean()));
            Assert.All(events, e => Assert.Equal(0, e.GetProperty("x").GetInt32()));
            Assert.All(events, e => Assert.Equal(0, e.GetProperty("y").GetInt32()));
        });
    }

    [Fact]
    public async Task EntityKindsCanBeLimitedAndNoPrefixRecordsEverything()
    {
        await WithServerAsync(async (bridge, _runtime, http) =>
        {
            await PostAsync(http, """{"entities":["remove"]}""");
            bridge.SimulateEntityLifecycle(1, true, Snap(1, "A"));
            bridge.SimulateEntityLifecycle(1, false, Snap(1, "A"));
            bridge.SimulateEntityLifecycle(2, false, Snap(2, "B"));
            Assert.Equal(["A", "B"], Events(await GetAsync(http)).Select(e => e.GetProperty("path").GetString()));
        });
    }

    [Fact]
    public async Task PacketsWithListedOpcodesAreRecordedWithDirectionLengthAndPayloadPrefix()
    {
        await WithServerAsync(async (bridge, _runtime, http) =>
        {
            (HttpStatusCode st, _) = await PostAsync(http, """{"entities":[],"opcodes":[445,611],"payloadBytes":3}""");
            Assert.Equal(HttpStatusCode.OK, st);
            bridge.SimulateEntityLifecycle(1, true, Snap(1, "A"));
            bridge.SimulateObservedPacket(PacketDirection.ServerToClient, 0x01bd, new byte[] { 1, 2, 3, 4, 5 });
            bridge.SimulateObservedPacket(PacketDirection.ServerToClient, 0x0010, new byte[] { 9 });
            bridge.SimulateObservedPacket(PacketDirection.ClientToServer, 0x0263, new byte[] { 0xab, 0x8f });

            List<JsonElement> ev = Events(await GetAsync(http));
            Assert.Equal(2, ev.Count);
            Assert.Equal("packet", ev[0].GetProperty("kind").GetString());
            Assert.Equal("s2c", ev[0].GetProperty("dir").GetString());
            Assert.Equal(0x01bd, ev[0].GetProperty("opcode").GetInt32());
            Assert.Equal(5, ev[0].GetProperty("length").GetInt32());
            Assert.Equal("010203", ev[0].GetProperty("payload").GetString());
            Assert.Equal("c2s", ev[1].GetProperty("dir").GetString());
            Assert.Equal(0x0263, ev[1].GetProperty("opcode").GetInt32());
            Assert.Equal("ab8f", ev[1].GetProperty("payload").GetString());
        });
    }

    [Fact]
    public async Task DirectionFilterAndNoPayloadByDefault()
    {
        await WithServerAsync(async (bridge, _runtime, http) =>
        {
            await PostAsync(http, """{"entities":[],"opcodes":[611],"directions":"c2s"}""");
            bridge.SimulateObservedPacket(PacketDirection.ServerToClient, 0x0263, new byte[] { 1 });
            bridge.SimulateObservedPacket(PacketDirection.ClientToServer, 0x0263, new byte[] { 2 });
            JsonElement only = Assert.Single(Events(await GetAsync(http)));
            Assert.Equal("c2s", only.GetProperty("dir").GetString());
            Assert.False(only.TryGetProperty("payload", out _));
        });
    }

    [Fact]
    public async Task RearmingClearsTheLogAndOffStopsRecordingButKeepsIt()
    {
        await WithServerAsync(async (bridge, _runtime, http) =>
        {
            await PostAsync(http, "{}");
            bridge.SimulateEntityLifecycle(1, true, Snap(1, "A"));
            (_, JsonElement second) = await PostAsync(http, "{}");
            Assert.Equal(2, second.GetProperty("generation").GetInt64());
            Assert.Empty(Events(await GetAsync(http)));

            bridge.SimulateEntityLifecycle(2, true, Snap(2, "B"));
            (HttpStatusCode st, JsonElement off) = await PostAsync(http, """{"off":true}""");
            Assert.Equal(HttpStatusCode.OK, st);
            Assert.False(off.GetProperty("armed").GetBoolean());
            bridge.SimulateEntityLifecycle(3, true, Snap(3, "C"));

            JsonElement json = await GetAsync(http);
            Assert.False(json.GetProperty("armed").GetBoolean());
            Assert.Equal(["B"], Events(json).Select(e => e.GetProperty("path").GetString()));
        });
    }

    [Fact]
    public async Task CapacityDropsTheOldestAndAfterLimitPage()
    {
        await WithServerAsync(async (bridge, _runtime, http) =>
        {
            await PostAsync(http, """{"capacity":3}""");
            for (uint i = 1; i <= 5; i++)
            {
                bridge.SimulateEntityLifecycle(i, true, Snap(i, "P" + i));
            }

            JsonElement all = await GetAsync(http);
            Assert.Equal([3L, 4L, 5L], Events(all).Select(e => e.GetProperty("seq").GetInt64()));
            Assert.Equal(2, all.GetProperty("dropped").GetInt64());
            Assert.True(all.GetProperty("missed").GetBoolean());

            JsonElement page = await GetAsync(http, "?after=3&limit=1");
            Assert.Equal([4L], Events(page).Select(e => e.GetProperty("seq").GetInt64()));
            Assert.False(page.GetProperty("missed").GetBoolean());
            Assert.Equal(4, page.GetProperty("next").GetInt64());

            JsonElement ahead = await GetAsync(http, "?after=99");
            Assert.Equal(3, Events(ahead).Count);
        });
    }

    [Theory]
    [InlineData("""{"entities":"spawn"}""", "invalid_entities")]
    [InlineData("""{"entities":["born"]}""", "invalid_entities")]
    [InlineData("""{"prefixes":[""]}""", "invalid_prefixes")]
    [InlineData("""{"prefixes":"Metadata"}""", "invalid_prefixes")]
    [InlineData("""{"opcodes":[70000]}""", "invalid_opcodes")]
    [InlineData("""{"opcodes":["0x1bd"]}""", "invalid_opcodes")]
    [InlineData("""{"opcodes":[1],"directions":"up"}""", "invalid_directions")]
    [InlineData("""{"payloadBytes":257}""", "invalid_payload_bytes")]
    [InlineData("""{"capacity":0}""", "invalid_capacity")]
    [InlineData("""{"capacity":"10"}""", "invalid_capacity")]
    [InlineData("""{"payloadBytes":true}""", "invalid_payload_bytes")]
    [InlineData("""{"capacity":50001}""", "invalid_capacity")]
    [InlineData("""{"entities":[]}""", "nothing_to_record")]
    [InlineData("""{"off":1}""", "invalid_off")]
    [InlineData("""{"off":false}""", "invalid_off")]
    [InlineData("""{"off":"true"}""", "invalid_off")]
    [InlineData("""{"prefixes":["\ud800"]}""", "invalid_json")]
    [InlineData("""{"\ud800":1}""", "invalid_json")]
    public async Task BadArmRequestsAreRejectedAndLeaveTheRecorderAlone(string body, string error)
    {
        await WithServerAsync(async (bridge, _runtime, http) =>
        {
            await PostAsync(http, "{}");
            bridge.SimulateEntityLifecycle(1, true, Snap(1, "A"));
            (HttpStatusCode st, JsonElement json) = await PostAsync(http, body);
            Assert.Equal(HttpStatusCode.BadRequest, st);
            Assert.Equal(error, json.GetProperty("error").GetString());
            JsonElement log = await GetAsync(http);
            Assert.True(log.GetProperty("armed").GetBoolean());
            Assert.Single(Events(log));
        });
    }

    [Fact]
    public async Task NothingStaysSubscribedWhileDisarmed()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        var ctl = OverlayControlServer.Start(runtime, port: 0, explicitToken: new string('e', 40));
        ControlEventRecorder rec = ctl.EventRecorder;
        (int Packets, int Lifecycle) baseline = bridge.SimSubscriptionCounts;
        using (var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{ctl.Port}") })
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ctl.BearerToken);
            Assert.Equal((false, false, false), rec.Subscriptions);

            await PostAsync(http, """{"opcodes":[1]}""");
            Assert.Equal((true, true, true), rec.Subscriptions);
            Assert.Equal((baseline.Packets + 1, baseline.Lifecycle + 1), bridge.SimSubscriptionCounts);
            await PostAsync(http, """{"off":true}""");
            Assert.Equal((false, false, false), rec.Subscriptions);
            Assert.Equal(baseline, bridge.SimSubscriptionCounts);

            await PostAsync(http, """{"entities":[],"opcodes":[1]}""");
            Assert.Equal((false, false, true), rec.Subscriptions);
            await PostAsync(http, """{"entities":["remove"]}""");
            Assert.Equal((false, true, false), rec.Subscriptions);
        }

        ctl.Dispose();
        Assert.Equal((false, false, false), rec.Subscriptions);
        Assert.Equal(baseline, bridge.SimSubscriptionCounts);

        // A request still being handled when the server stops must not subscribe again.
        Assert.Null(ControlEventRecorder.TryParse(JsonDocument.Parse("{}").RootElement, out ControlEventRecorder.Settings? settings));
        Assert.Null(rec.Arm(settings!));
        Assert.Equal((false, false, false), rec.Subscriptions);
        Assert.Equal(baseline, bridge.SimSubscriptionCounts);
    }

    [Fact]
    public async Task EventsNeedTheToken()
    {
        await WithServerAsync(async (_, _, http) =>
        {
            using var anon = new HttpClient { BaseAddress = http.BaseAddress };
            using HttpResponseMessage get = await anon.GetAsync("/events");
            Assert.Equal(HttpStatusCode.Unauthorized, get.StatusCode);
            using HttpResponseMessage post = await anon.PostAsync("/events", new StringContent("{}", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Unauthorized, post.StatusCode);
        });
    }
}

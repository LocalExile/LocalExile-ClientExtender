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

public sealed class ControlActorTests
{
    private static async Task WithServerAsync(Action<SimulatedNativeBridge> setup, Func<HttpClient, Task> body)
    {
        var bridge = new SimulatedNativeBridge();
        setup(bridge);
        string tmpDir = Path.Combine(Path.GetTempPath(), "lece-actor-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var runtime = new ClientHostRuntime(bridge);
            runtime.Start();
            using var ctl = OverlayControlServer.Start(runtime, port: 0, explicitToken: new string('e', 40), tokenDirectory: tmpDir);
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
                await body(http);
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

    private static ActorSkillInfo Skill(ushort id, ushort actionTypeId, string internalId) =>
        new(id, actionTypeId, internalId, 0, 0, 0, 0, 0f, 0f, 0, 0, false, false);

    private static ActiveBuffInfo Buff(string id, string name, uint source) =>
        new(id, name, 0, 0f, 0f, 1f, source, 0, 1, 7, 0, false, false, false, false);

    [Fact]
    public Task ActorReportsCurrentSkillTargetSkillsAndBuffs() => WithServerAsync(
        bridge =>
        {
            // Flags 0x02 = executing an action; the current action is the action type id of skill 0x4002 (as the client has it).
            bridge.SetSimulatedActor(42, new ActorStateInfo(42, 9, 3, 0x02, 0, 0x8AF4, 5, 0, 77, 10, 20, 0, 2, 0),
                [Skill(0x4000, 0xB188, "melee"), Skill(0x4002, 0x8AF4, "monster_mortar")]);
            bridge.SetSimulatedEntityBuffs(42, [Buff("einhar_aura", "Einhar's Aura", 42)]);
        },
        async http =>
        {
            (HttpStatusCode status, JsonElement json) = await GetAsync(http, "/actor?id=42");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(42u, json.GetProperty("id").GetUInt32());
            Assert.Equal(9u, json.GetProperty("animation").GetUInt32());
            Assert.True(json.GetProperty("executingAction").GetBoolean());
            Assert.False(json.GetProperty("dead").GetBoolean());
            Assert.Equal(0x8AF4, json.GetProperty("actionId").GetInt32());
            Assert.Equal(0x4002, json.GetProperty("skillId").GetInt32());
            Assert.Equal("monster_mortar", json.GetProperty("skill").GetString());
            Assert.Equal(77u, json.GetProperty("targetId").GetUInt32());
            Assert.Equal(20, json.GetProperty("targetGridY").GetInt32());
            Assert.Equal(2, json.GetProperty("skills").GetArrayLength());
            Assert.Equal("melee", json.GetProperty("skills")[0].GetProperty("internalId").GetString());
            Assert.Equal(0xB188, json.GetProperty("skills")[0].GetProperty("actionTypeId").GetInt32());
            JsonElement buff = Assert.Single(json.GetProperty("buffs").EnumerateArray());
            Assert.Equal("einhar_aura", buff.GetProperty("id").GetString());
            Assert.Equal(42u, buff.GetProperty("sourceId").GetUInt32());
        });

    [Fact]
    public Task ActorWithoutActionOrKnownSkillHasNullSkill() => WithServerAsync(
        bridge =>
        {
            bridge.SetSimulatedActor(5, new ActorStateInfo(5, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0));
            // Executing action 0xC0B2 with a skill list that lacks it, and action 0x4000 = a skill id, not an action type id.
            bridge.SetSimulatedActor(6, new ActorStateInfo(6, 1, 0, 0x02, 0, 0xC0B2, 0, 0, 0, 0, 0, 0, 0, 0),
                [Skill(0x4000, 0xB188, "melee")]);
            bridge.SetSimulatedActor(8, new ActorStateInfo(8, 1, 0, 0x02, 0, 0x4000, 0, 0, 0, 0, 0, 0, 0, 0),
                [Skill(0x4000, 0xB188, "melee")]);
            // A granted basic action: in the skill list, with an empty internal id.
            bridge.SetSimulatedActor(9, new ActorStateInfo(9, 1, 0, 0x02, 0, 0xC0B2, 0, 0, 0, 0, 0, 0, 0, 0),
                [Skill(0x00B2, 0xC0B2, "")]);
        },
        async http =>
        {
            (_, JsonElement idle) = await GetAsync(http, "/actor?id=5");
            Assert.Equal(0, idle.GetProperty("actionId").GetInt32());
            Assert.Equal(JsonValueKind.Null, idle.GetProperty("skillId").ValueKind);
            Assert.Equal(JsonValueKind.Null, idle.GetProperty("skill").ValueKind);
            Assert.Equal(0, idle.GetProperty("buffs").GetArrayLength());

            // An action that is not in the actor's skill list is still reported by its action id.
            (_, JsonElement granted) = await GetAsync(http, "/actor?id=6");
            Assert.Equal(0xC0B2, granted.GetProperty("actionId").GetInt32());
            Assert.Equal(JsonValueKind.Null, granted.GetProperty("skillId").ValueKind);
            Assert.Equal(JsonValueKind.Null, granted.GetProperty("skill").ValueKind);

            (_, JsonElement bySkillId) = await GetAsync(http, "/actor?id=8");
            Assert.Equal(JsonValueKind.Null, bySkillId.GetProperty("skill").ValueKind);

            (_, JsonElement unnamed) = await GetAsync(http, "/actor?id=9");
            Assert.Equal(0x00B2, unnamed.GetProperty("skillId").GetInt32());
            Assert.Equal(JsonValueKind.Null, unnamed.GetProperty("skill").ValueKind);
            Assert.Equal(0, unnamed.GetProperty("skills")[0].GetProperty("internalId").GetString()!.Length);
        });

    [Theory]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NaN)]
    public Task ActorReportsAPermanentBuffWithNullTimeLeft(float timeLeft) => WithServerAsync(
        bridge =>
        {
            bridge.SetSimulatedActor(7, new ActorStateInfo(7, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0));
            bridge.SetSimulatedEntityBuffs(7, [Buff("einhar_aura", "Einhar's Aura", 7) with { TimeLeft = timeLeft }]);
        },
        async http =>
        {
            (HttpStatusCode status, JsonElement json) = await GetAsync(http, "/actor?id=7");
            Assert.Equal(HttpStatusCode.OK, status);
            JsonElement buff = Assert.Single(json.GetProperty("buffs").EnumerateArray());
            Assert.Equal(JsonValueKind.Null, buff.GetProperty("timeLeft").ValueKind);
        });

    [Theory]
    [InlineData("/actor", HttpStatusCode.BadRequest, "invalid_entity_id")]
    [InlineData("/actor?id=0", HttpStatusCode.BadRequest, "invalid_entity_id")]
    [InlineData("/actor?id=-1", HttpStatusCode.BadRequest, "invalid_entity_id")]
    [InlineData("/actor?id=999", HttpStatusCode.NotFound, "actor_not_found")]
    public Task ActorRejectsMissingOrUnknownIds(string path, HttpStatusCode expected, string error) => WithServerAsync(
        _ => { },
        async http =>
        {
            (HttpStatusCode status, JsonElement json) = await GetAsync(http, path);
            Assert.Equal(expected, status);
            Assert.Equal(error, json.GetProperty("error").GetString());
        });

    [Fact]
    public async Task ActorRequiresTheToken()
    {
        var bridge = new SimulatedNativeBridge();
        string tmpDir = Path.Combine(Path.GetTempPath(), "lece-actor-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var runtime = new ClientHostRuntime(bridge);
            runtime.Start();
            using var ctl = OverlayControlServer.Start(runtime, port: 0, explicitToken: new string('e', 40), tokenDirectory: tmpDir);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{ctl.Port}") };
            using HttpResponseMessage resp = await http.GetAsync("/actor?id=1");
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }
}

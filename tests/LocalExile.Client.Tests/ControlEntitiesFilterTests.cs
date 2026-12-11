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

public sealed class ControlEntitiesFilterTests
{
    private static async Task WithServerAsync(Func<SimulatedNativeBridge, HttpClient, Task> body)
    {
        var bridge = new SimulatedNativeBridge();
        string tmpDir = Path.Combine(Path.GetTempPath(), "lece-entities-test-" + Guid.NewGuid().ToString("N"));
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

    private static void Add(SimulatedNativeBridge bridge, uint id, string path, int x = 10, int y = 20) =>
        bridge.AddSimulatedEntity(new WorldEntitySnapshot(id, (nint)id, WorldEntityKind.None, path, x, y, default));

    private static uint[] Ids(JsonElement json) =>
        json.GetProperty("entities").EnumerateArray().Select(e => e.GetProperty("id").GetUInt32()).Order().ToArray();

    [Fact]
    public Task EntitiesDefaultsToTheFirst256() => WithServerAsync(async (bridge, http) =>
    {
        for (uint i = 1; i <= 300; i++)
        {
            Add(bridge, i, "Metadata/Terrain/Doodad");
        }

        (HttpStatusCode status, JsonElement json) = await GetAsync(http, "/entities");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(256, json.GetProperty("count").GetInt32());
        Assert.Equal(256, json.GetProperty("entities").GetArrayLength());
    });

    [Fact]
    public Task PrefixFindsAProjectileThatTheDefaultCapHides() => WithServerAsync(async (bridge, http) =>
    {
        for (uint i = 1; i <= 300; i++)
        {
            Add(bridge, i, "Metadata/Terrain/Doodad");
        }

        Add(bridge, 1000, "Metadata/Projectiles/Fireball", 510, 357);

        (HttpStatusCode status, JsonElement json) = await GetAsync(http, "/entities?prefix=Metadata/Projectiles/");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1, json.GetProperty("count").GetInt32());
        JsonElement fireball = json.GetProperty("entities")[0];
        Assert.Equal(1000u, fireball.GetProperty("id").GetUInt32());
        Assert.Equal("Metadata/Projectiles/Fireball", fireball.GetProperty("path").GetString());
        Assert.Equal(510, fireball.GetProperty("gridX").GetInt32());
        Assert.Equal(357, fireball.GetProperty("gridY").GetInt32());
    });

    [Fact]
    public Task PrefixIsUrlDecodedAndMatchesOnlyTheStart() => WithServerAsync(async (bridge, http) =>
    {
        Add(bridge, 1, "Metadata/Monsters/Zombie Boss");
        Add(bridge, 2, "Metadata/Monsters/Zombie");
        Add(bridge, 3, "Metadata/Effects/Metadata/Monsters/Zombie Boss");

        (_, JsonElement json) = await GetAsync(http, "/entities?prefix=Metadata%2FMonsters%2FZombie%20B");
        Assert.Equal([1u], Ids(json));
    });

    [Fact]
    public Task LimitCapsTheListAndIsClampedToItsRange() => WithServerAsync(async (bridge, http) =>
    {
        for (uint i = 1; i <= 300; i++)
        {
            Add(bridge, i, "Metadata/Terrain/Doodad");
        }

        (_, JsonElement three) = await GetAsync(http, "/entities?limit=3");
        Assert.Equal(3, three.GetProperty("count").GetInt32());

        (_, JsonElement all) = await GetAsync(http, "/entities?limit=1000");
        Assert.Equal(300, all.GetProperty("count").GetInt32());

        (_, JsonElement low) = await GetAsync(http, "/entities?limit=0");
        Assert.Equal(1, low.GetProperty("count").GetInt32());

        (_, JsonElement junk) = await GetAsync(http, "/entities?limit=many");
        Assert.Equal(256, junk.GetProperty("count").GetInt32());
    });

    [Fact]
    public Task LimitAbove4096IsClampedTo4096() => WithServerAsync(async (bridge, http) =>
    {
        for (uint i = 1; i <= 4100; i++)
        {
            Add(bridge, i, "Metadata/Terrain/Doodad");
        }

        (_, JsonElement json) = await GetAsync(http, "/entities?limit=999999");
        Assert.Equal(4096, json.GetProperty("count").GetInt32());

        (_, JsonElement huge) = await GetAsync(http, "/entities?limit=99999999999");
        Assert.Equal(4096, huge.GetProperty("count").GetInt32());
    });

    [Fact]
    public Task PrefixIsAppliedBeforeTheLimit() => WithServerAsync(async (bridge, http) =>
    {
        for (uint i = 1; i <= 300; i++)
        {
            Add(bridge, i, "Metadata/Terrain/Doodad");
        }

        for (uint i = 1001; i <= 1005; i++)
        {
            Add(bridge, i, "Metadata/Projectiles/Fireball");
        }

        (_, JsonElement json) = await GetAsync(http, "/entities?prefix=Metadata/Projectiles/&limit=2");
        Assert.Equal(2, json.GetProperty("count").GetInt32());
        Assert.All(json.GetProperty("entities").EnumerateArray(),
            e => Assert.Equal("Metadata/Projectiles/Fireball", e.GetProperty("path").GetString()));
    });

    [Theory]
    [InlineData("/entities?prefix=")]
    [InlineData("/entities?prefix")]
    [InlineData("/entities?prefix=Metadata%00x")]
    public Task EmptyOrNulPrefixIsRejected(string path) => WithServerAsync(async (bridge, http) =>
    {
        Add(bridge, 1, "Metadata/Terrain/Doodad");
        (HttpStatusCode status, JsonElement json) = await GetAsync(http, path);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_prefix", json.GetProperty("error").GetString());
    });

    [Fact]
    public Task PrefixLongerThanTheNativeQueryKeepsIsRejected() => WithServerAsync(async (bridge, http) =>
    {
        string ok = new('a', 127);
        string tooLong = new('a', 128);
        string multiByte = new('é', 64); // 128 UTF-8 bytes in 64 chars
        Add(bridge, 1, ok);

        (HttpStatusCode okStatus, JsonElement okJson) = await GetAsync(http, "/entities?prefix=" + ok);
        Assert.Equal(HttpStatusCode.OK, okStatus);
        Assert.Equal([1u], Ids(okJson));
        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync(http, "/entities?prefix=" + tooLong)).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await GetAsync(http, "/entities?prefix=" + Uri.EscapeDataString(multiByte))).Status);
    });
}

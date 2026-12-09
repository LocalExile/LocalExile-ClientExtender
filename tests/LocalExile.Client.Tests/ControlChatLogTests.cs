using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Protocol;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class ControlChatLogTests
{
    private static async Task WithServerAsync(Func<SimulatedNativeBridge, OverlayControlServer, HttpClient, Task> body)
    {
        var bridge = new SimulatedNativeBridge();
        string tmpDir = Path.Combine(Path.GetTempPath(), "lece-chat-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            using var runtime = new ClientHostRuntime(bridge);
            runtime.Start();
            using var ctl = OverlayControlServer.Start(runtime, port: 0, explicitToken: new string('c', 40), tokenDirectory: tmpDir);
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{ctl.Port}") };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ctl.BearerToken);
            await body(bridge, ctl, http);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static async Task<JsonElement> GetChatAsync(HttpClient http, string query = "")
    {
        using HttpResponseMessage resp = await http.GetAsync("/chat" + query);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement.Clone();
    }

    private static List<(long Seq, string Sender, string Text)> Lines(JsonElement json) =>
        json.GetProperty("lines").EnumerateArray()
            .Select(l => (l.GetProperty("seq").GetInt64(), l.GetProperty("sender").GetString()!, l.GetProperty("text").GetString()!))
            .ToList();

    [Fact]
    public async Task ChatReturnsReceivedLinesInOrderWithoutHidingThem()
    {
        await WithServerAsync(async (bridge, _, http) =>
        {
            JsonElement empty = await GetChatAsync(http);
            Assert.Empty(Lines(empty));
            Assert.Equal(0, empty.GetProperty("next").GetInt64());
            Assert.Equal(0, empty.GetProperty("last").GetInt64());
            Assert.False(empty.GetProperty("missed").GetBoolean());

            Assert.False(bridge.SimulateIncomingChat("Pony", "hello \"there\""));
            Assert.False(bridge.SimulateIncomingChat("", "You have entered Lioneye's Watch."));

            JsonElement json = await GetChatAsync(http);
            Assert.Equal(
                [(1L, "Pony", "hello \"there\""), (2L, "", "You have entered Lioneye's Watch.")],
                Lines(json));
            Assert.Equal(2, json.GetProperty("next").GetInt64());
            Assert.Equal(2, json.GetProperty("last").GetInt64());
        });
    }

    [Fact]
    public async Task ChatAfterAndLimitPageThroughTheLog()
    {
        await WithServerAsync(async (bridge, _, http) =>
        {
            for (int i = 1; i <= 5; i++)
            {
                bridge.SimulateIncomingChat("s", "line " + i);
            }

            JsonElement page = await GetChatAsync(http, "?after=1&limit=2");
            Assert.Equal(["line 2", "line 3"], Lines(page).Select(l => l.Text));
            Assert.Equal(3, page.GetProperty("next").GetInt64());
            Assert.Equal(5, page.GetProperty("last").GetInt64());

            JsonElement rest = await GetChatAsync(http, "?after=3");
            Assert.Equal(["line 4", "line 5"], Lines(rest).Select(l => l.Text));

            JsonElement none = await GetChatAsync(http, "?after=5");
            Assert.Empty(Lines(none));
            Assert.Equal(5, none.GetProperty("next").GetInt64());

            // A cursor from an earlier session (beyond the end) starts again from the oldest line.
            JsonElement ahead = await GetChatAsync(http, "?after=99");
            Assert.Equal(5, Lines(ahead).Count);
            Assert.Equal(1, Lines(ahead)[0].Seq);
            Assert.Equal(5, ahead.GetProperty("next").GetInt64());

            JsonElement clamped = await GetChatAsync(http, "?limit=0");
            Assert.Single(Lines(clamped));
        });
    }

    [Fact]
    public async Task ChatSkipsAndStillHidesNmProtocolLines()
    {
        await WithServerAsync(async (bridge, _, http) =>
        {
            Assert.True(bridge.SimulateIncomingChat("", "##NM env AAAA"));
            Assert.False(bridge.SimulateIncomingChat("", "##NMX not protocol"));

            JsonElement json = await GetChatAsync(http);
            Assert.Equal(["##NMX not protocol"], Lines(json).Select(l => l.Text));
        });
    }

    [Fact]
    public async Task ChatKeepsTheLast500LinesAndReportsMissedOnes()
    {
        await WithServerAsync(async (bridge, _, http) =>
        {
            for (int i = 1; i <= 503; i++)
            {
                bridge.SimulateIncomingChat("s", "line " + i);
            }

            JsonElement json = await GetChatAsync(http, "?limit=1000");
            List<(long Seq, string Sender, string Text)> lines = Lines(json);
            Assert.Equal(500, lines.Count);
            Assert.Equal(4, lines[0].Seq);
            Assert.Equal(503, lines[^1].Seq);
            Assert.True(json.GetProperty("missed").GetBoolean());

            Assert.True((await GetChatAsync(http, "?after=2")).GetProperty("missed").GetBoolean());
            Assert.False((await GetChatAsync(http, "?after=3")).GetProperty("missed").GetBoolean());
        });
    }

    [Fact]
    public void DisposingTheServerUnregistersTheChatInterceptor()
    {
        // The default HostRuleset passive listener does not claim an undecodable ##NM line (1.6.11 shows it);
        // ctl hides it while it runs, and after Dispose the line is back to the 1.6.11 behaviour.
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        runtime.Start();
        Assert.False(bridge.SimulateIncomingChat("", "##NM env AAAA"));
        var ctl = OverlayControlServer.Start(runtime, port: 0, explicitToken: new string('c', 40));
        try
        {
            Assert.True(bridge.SimulateIncomingChat("", "##NM env AAAA"));
        }
        finally
        {
            ctl.Dispose();
        }

        Assert.False(bridge.SimulateIncomingChat("", "##NM env AAAA"));
    }

    private sealed record Ping(int N);

    [Fact]
    public async Task ProtocolLinesStillReachTheChatFallbackTransport()
    {
        var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions { TransportKind = NetTransportKind.ChatFallback });
        runtime.Start();
        using var ctl = OverlayControlServer.Start(runtime, port: 0, explicitToken: new string('c', 40));
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{ctl.Port}") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ctl.BearerToken);
        int got = 0;
        using IDisposable sub = runtime.Router.CreateChannel("chat-test").On<Ping>(p => got = p.N);

        string line = MessageCodec.EncodeServerChatEnvelope(new ModEnvelope("chat-test", nameof(Ping), "{\"N\":5}"));
        Assert.StartsWith(MessageCodec.ServerChatPrefix, line, StringComparison.Ordinal);
        Assert.True(bridge.SimulateIncomingChat("", line));
        for (int i = 0; i < 20 && got == 0; i++)
        {
            runtime.TickFrame();
        }

        Assert.Equal(5, got);
        Assert.Empty(Lines(await GetChatAsync(http)));
    }

    [Fact]
    public async Task ChatCutsLongLinesAndNormalisesOddCursors()
    {
        await WithServerAsync(async (bridge, _, http) =>
        {
            bridge.SimulateIncomingChat("s", new string('x', 5000));
            bridge.SimulateIncomingChat("s", "two");
            bridge.SimulateIncomingChat("s", new string('y', 4095) + "\U0001F600tail");

            JsonElement all = await GetChatAsync(http, "?after=-1");
            Assert.False(all.GetProperty("missed").GetBoolean());
            Assert.Equal(4096, Lines(all)[0].Text.Length);
            Assert.Equal(3, Lines(all).Count);
            Assert.Equal(new string('y', 4095), Lines(all)[2].Text);

            JsonElement huge = await GetChatAsync(http, "?after=9223372036854775807");
            Assert.False(huge.GetProperty("missed").GetBoolean());
            Assert.Equal(3, Lines(huge).Count);
        });
    }

    [Fact]
    public async Task ChatNeedsTheToken()
    {
        await WithServerAsync(async (_, ctl, _) =>
        {
            using var anon = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{ctl.Port}") };
            using HttpResponseMessage resp = await anon.GetAsync("/chat");
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        });
    }
}

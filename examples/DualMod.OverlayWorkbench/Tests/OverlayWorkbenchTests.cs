using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text.Json;
using DualMod.OverlayWorkbench.Server;
using DualMod.OverlayWorkbench.Shared;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Protocol;
using LocalExile.Client.ServerBridge;
using Xunit;

namespace DualMod.OverlayWorkbench.Tests;

public sealed class OverlayWorkbenchTests
{
    private sealed class RecordingTransportSink : IGatewayPacketSink
    {
        public readonly List<(string ConnectionId, ushort Opcode, byte[] Payload)> SentPackets = [];
        public readonly List<(string ConnectionId, string Text)> SentChats = [];

        public Task SendPacketAsync(
            string connectionId,
            ushort opcode,
            ReadOnlyMemory<byte> payload,
            CancellationToken cancellationToken = default)
        {
            SentPackets.Add((connectionId, opcode, payload.ToArray()));
            return Task.CompletedTask;
        }

        public Task SendChatReplyAsync(string connectionId, string text, CancellationToken cancellationToken = default)
        {
            SentChats.Add((connectionId, text));
            return Task.CompletedTask;
        }
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "NativeMods.slnx")))
            {
                return dir;
            }

            dir = Directory.GetParent(dir)?.FullName;
        }

        throw new DirectoryNotFoundException("Could not locate NativeMods.slnx above test output directory.");
    }

    private static string StageWorkbenchModDirectory()
    {
        string root = FindRepoRoot();
        string modRoot = Path.Combine(root, "examples", "DualMod.OverlayWorkbench");
        string clientDll = Path.Combine(modRoot, "Client", "bin", "Release", "net10.0", "overlayworkbench.Client.dll");
        if (!File.Exists(clientDll))
        {
            clientDll = Path.Combine(modRoot, "Client", "bin", "Debug", "net10.0", "overlayworkbench.Client.dll");
        }

        Assert.True(File.Exists(clientDll), $"Expected built overlayworkbench.Client.dll at {clientDll}");

        string stage = Path.Combine(AppContext.BaseDirectory, "wb-alc-stage", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        File.Copy(Path.Combine(modRoot, "mod.json"), Path.Combine(stage, "mod.json"));
        File.Copy(clientDll, Path.Combine(stage, "overlayworkbench.Client.dll"));
        return stage;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ExerciseLoadedWorkbench(ClientHostRuntime runtime, SimulatedNativeBridge bridge, string stageDir)
    {
        // Load overlayworkbench.Client.dll inside a real collectible AssemblyLoadContext!
        var loaded = runtime.Loader.LoadModFromDirectory(stageDir);
        Assert.Equal(WorkbenchProtocol.ModId, loaded.Manifest.Id);

        // 1. Verify Mod-Tab Hub registration
        Assert.Contains(runtime.Overlay.RegisteredTabs, t => t.Descriptor.Id == WorkbenchProtocol.HubTabId);

        // 2. While main overlay is HIDDEN, both click-through BackgroundDrawList world markers
        //    and interactive DrawWhenHidden mini HUD must still emit LOV1 commands!
        runtime.Overlay.IsVisible = false;
        runtime.TickFrame();
        byte[] hiddenFrame = bridge.LastSubmittedOverlayFrame;
        Assert.True(hiddenFrame.Length > 32);
        Assert.Equal(0x31564F4Cu, BinaryPrimitives.ReadUInt32LittleEndian(hiddenFrame.AsSpan(0, 4)));
        uint hiddenCmdCount = BinaryPrimitives.ReadUInt32LittleEndian(hiddenFrame.AsSpan(4, 4));
        Assert.True(hiddenCmdCount >= 8u);

        // 3. Render the registered Mod-Tab Hub tab inside a visible shell window (exercises MenuBar,
        //    ImPlot Y1+Y2 charts, DDS icon, sortable clipped table, SelectableEx, DragDrop, Popups).
        runtime.Overlay.IsVisible = true;
        using IDisposable hubHost = runtime.Overlay.RegisterRenderer("test-hub-host", ui =>
        {
            ui.BeginWindow("Mod-Tab Hub");
            foreach (OverlayRegisteredTab tab in runtime.Overlay.RegisteredTabs)
            {
                tab.OnDraw(ui);
            }

            ui.EndWindow();
        }, priority: 0);

        runtime.TickFrame();
        byte[] visibleFrame = bridge.LastSubmittedOverlayFrame;
        Assert.True(visibleFrame.Length > hiddenFrame.Length);
        Assert.Equal(0x31564F4Cu, BinaryPrimitives.ReadUInt32LittleEndian(visibleFrame.AsSpan(0, 4)));
        uint visibleCmdCount = BinaryPrimitives.ReadUInt32LittleEndian(visibleFrame.AsSpan(4, 4));
        Assert.True(visibleCmdCount >= 40u);

        // 4. Verify mod-namespaced control action overlayworkbench/status responds cleanly!
        Assert.True(runtime.Overlay.TryInvokeControlAction("overlayworkbench/status", null, out string statusJson));
        using (JsonDocument doc = JsonDocument.Parse(statusJson))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(WorkbenchProtocol.ModId, doc.RootElement.GetProperty("modId").GetString());
            Assert.True(doc.RootElement.GetProperty("showWorldMarkers").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("pinCount").GetInt32() >= 4);
            Assert.Equal(16, doc.RootElement.GetProperty("iconWidth").GetInt32());
            Assert.Equal(16, doc.RootElement.GetProperty("iconHeight").GetInt32());
        }

        // 5. Verify pass-through hotkey F9 toggles world markers OFF and keeps F9 registered so a second F9 toggles back ON!
        byte[] f9Evt = new byte[10];
        f9Evt[0] = 0x0F; // EvtKind::PassthroughHotkey
        BinaryPrimitives.WriteUInt16LittleEndian(f9Evt.AsSpan(2, 2), 2);
        BinaryPrimitives.WriteUInt16LittleEndian(f9Evt.AsSpan(8, 2), WorkbenchProtocol.ToggleMarkersVirtualKey);
        bridge.EnqueueSimulatedOverlayEvents(f9Evt);
        runtime.TickFrame();

        Assert.True(runtime.Overlay.TryInvokeControlAction("overlayworkbench/status", null, out string toggledJson));
        using (JsonDocument doc = JsonDocument.Parse(toggledJson))
        {
            Assert.False(doc.RootElement.GetProperty("showWorldMarkers").GetBoolean());
        }

        // Verify F9 is STILL emitted in consolidated SetPassthroughHotkeys (0x01) even while showWorldMarkers == false!
        byte[] offFrame = bridge.LastSubmittedOverlayFrame;
        int ptTailLen = 4 + 1 + 2; // SetPassthroughHotkeys header + count(1) + VK_F9
        ReadOnlySpan<byte> ptTail = offFrame.AsSpan(offFrame.Length - ptTailLen, ptTailLen);
        Assert.Equal(0x01, ptTail[0]);
        Assert.Equal(1, ptTail[4]);
        Assert.Equal(WorkbenchProtocol.ToggleMarkersVirtualKey, BinaryPrimitives.ReadUInt16LittleEndian(ptTail.Slice(5, 2)));

        // Second F9 event toggles world markers back ON!
        bridge.EnqueueSimulatedOverlayEvents(f9Evt);
        runtime.TickFrame();
        Assert.True(runtime.Overlay.TryInvokeControlAction("overlayworkbench/status", null, out string toggledBackJson));
        using (JsonDocument doc = JsonDocument.Parse(toggledBackJson))
        {
            Assert.True(doc.RootElement.GetProperty("showWorldMarkers").GetBoolean());
        }

        // 6. Control action JSON body can toggle showWorldMarkers explicitly
        Assert.True(runtime.Overlay.TryInvokeControlAction(
            "overlayworkbench/status",
            """{"showWorldMarkers":false}""",
            out string disabledViaCtlJson));
        using (JsonDocument doc = JsonDocument.Parse(disabledViaCtlJson))
        {
            Assert.False(doc.RootElement.GetProperty("showWorldMarkers").GetBoolean());
        }

        Assert.True(runtime.Overlay.TryInvokeControlAction(
            "overlayworkbench/status",
            """{"showWorldMarkers":true}""",
            out string restoredJson));
        using (JsonDocument doc = JsonDocument.Parse(restoredJson))
        {
            Assert.True(doc.RootElement.GetProperty("showWorldMarkers").GetBoolean());
        }
    }

    [Fact]
    public async Task CollectibleAlcLoadTickHiddenHudHubTabControlActionAndCleanUnload()
    {
        string stageDir = StageWorkbenchModDirectory();
        try
        {
            var bridge = new SimulatedNativeBridge();
            using var runtime = new ClientHostRuntime(bridge);
            runtime.Start();

            ExerciseLoadedWorkbench(runtime, bridge, stageDir);

            // 7. Unload collectible AssemblyLoadContext and assert zero retained references!
            var unload = await runtime.Loader.UnloadModAsync(WorkbenchProtocol.ModId);
            Assert.True(unload.WasLoaded);
            Assert.True(unload.UnloadedCleanly);
            Assert.DoesNotContain(runtime.Overlay.RegisteredTabs, t => t.Descriptor.Id == WorkbenchProtocol.HubTabId);
            Assert.False(runtime.Overlay.TryInvokeControlAction("overlayworkbench/status", null, out _));
        }
        finally
        {
            if (Directory.Exists(stageDir))
            {
                Directory.Delete(stageDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ServerModRespondsToSyncRequestWithDpsSamplesAndWorldPins()
    {
        var sink = new RecordingTransportSink();
        var bridgeHost = new ClientBridgeHost(sink, new ClientBridgeOptions
        {
            HostRulesetId = IRulesetRegistry.DefaultHostChannelRulesetId,
            DefaultChannel = WorkbenchProtocol.ChannelName,
        });
        var backend = new InMemoryWorkbenchBackend();
        backend.SetArea("conn-1", "MapWorldsStrand");
        backend.AddDpsSample("conn-1", 4850f, 6.2f);
        backend.AddDpsSample("conn-1", 6120f, 7.4f);
        backend.UpsertPin("conn-1", new WorkbenchWorldPin(2001u, "Map Boss", 420f, 380f, 0f, 99f));

        using var serverMod = new WorkbenchServerMod(bridgeHost, backend);
        serverMod.Attach();

        string handshakeJson = JsonSerializer.Serialize(new ClientHandshake(
            ExtenderVersion: SdkVersion.Current,
            SdkVersion: SdkVersion.Current,
            Build: ClientBuildId.Build3293d,
            BuildVersion: "3.29.3d",
            ProtocolVersion: SdkVersion.ProtocolVersion,
            InstalledMods: [new InstalledClientModInfo(WorkbenchProtocol.ModId, "1.6.0")],
            Capabilities: ["ruleset.0x2c9"]));

        await bridgeHost.HandleIncomingEnvelopeAsync(
            "conn-1",
            new ModEnvelope(ClientBridgeHost.HostChannelId, nameof(ClientHandshake), handshakeJson),
            characterName: "WorkbenchTester");

        int beforeSync = sink.SentPackets.Count;
        await bridgeHost.HandleIncomingEnvelopeAsync(
            "conn-1",
            new ModEnvelope(WorkbenchProtocol.ChannelName, nameof(WorkbenchSyncRequest), WorkbenchJson.SerializeSyncRequest(new WorkbenchSyncRequest(16))));

        Assert.True(sink.SentPackets.Count > beforeSync);
        (_, ushort opcode, byte[] wirePacket) = sink.SentPackets[^1];
        Assert.Equal((ushort)0x02C9, opcode);
        Assert.True(MessageCodec.TryDecodeRulesetBody(wirePacket, out byte rulesetId, out ReadOnlyMemory<byte> body));
        Assert.Equal(IRulesetRegistry.DefaultHostChannelRulesetId, rulesetId);
        ModEnvelope envelope = MessageCodec.DecodeEnvelope(body.Span);
        Assert.Equal(WorkbenchProtocol.ChannelName, envelope.Channel);
        WorkbenchSyncResponse? resp = WorkbenchJson.DeserializeSyncResponse(envelope.PayloadJson);
        Assert.NotNull(resp);
        Assert.Equal("MapWorldsStrand", resp!.AreaId);
        Assert.Equal(2, resp.Samples.Count);
        Assert.Equal(6120f, resp.Samples[1].Dps);
        Assert.Single(resp.Pins);
        Assert.Equal("Map Boss", resp.Pins[0].Label);
    }

    [Fact]
    public async Task LoadsCleanlyWhileDisconnectedOnLoginScreen_AndSyncsOnAreaEntry()
    {
        string stageDir = StageWorkbenchModDirectory();
        try
        {
            using var bridge = new SimulatedNativeBridge
            {
                SimulateConnectionLifecycle = true,
                ActiveConnectionToken = 0, // Login screen: no InstanceClient socket yet!
            };
            var sentPayloads = new List<byte[]>();
            bridge.OnOutgoingRulesetPacket = (_, payload) =>
            {
                if (bridge.ActiveConnectionToken == 0)
                {
                    throw new InvalidOperationException("Native shim call SendRulesetPacket failed with status ErrNotSupportedOnPlatform (-14).");
                }

                sentPayloads.Add(payload.ToArray());
            };

            using var runtime = new ClientHostRuntime(bridge, new ClientHostOptions { AutoMountMergedCache = false });
            runtime.Start();

            Assert.False(runtime.Router.TransportInfo.IsConnected);

            // Must load cleanly on the Login screen without throwing SendRulesetPacket!
            var loaded = runtime.Loader.LoadModFromDirectory(stageDir);
            Assert.Equal(WorkbenchProtocol.ModId, loaded.Manifest.Id);
            Assert.False(loaded.IsDisabled);
            Assert.Equal(0, loaded.FaultCount);
            Assert.Empty(sentPayloads);

            // Once connected to an instance and entering town, WorkbenchSyncRequest is sent cleanly.
            bridge.ActiveConnectionToken = 0x1001UL;
            Assert.True(runtime.Router.TransportInfo.IsConnected);
            runtime.NotifyAreaEntered("1_1_town");
            Assert.NotEmpty(sentPayloads);

            var unload = await runtime.Loader.UnloadModAsync(WorkbenchProtocol.ModId);
            Assert.True(unload.WasLoaded);
            Assert.True(unload.UnloadedCleanly);
        }
        finally
        {
            if (Directory.Exists(stageDir))
            {
                Directory.Delete(stageDir, recursive: true);
            }
        }
    }

    [Fact]
    public void WorkbenchJsonRoundTripsRequestAndResponseWithoutReflectionSerializer()
    {
        string reqJson = WorkbenchJson.SerializeSyncRequest(new WorkbenchSyncRequest(48));
        Assert.Contains("48", reqJson, StringComparison.Ordinal);

        string sampleResp = """
            {
              "areaId": "1_3_town",
              "samples": [{"sequence": 1, "dps": 3250.5, "hitRatePerSecond": 4.2, "areaId": "1_3_town"}],
              "pins": [{"pinId": 77, "label": "Shrine", "worldX": 10.5, "worldY": 20.5, "worldZ": 0.0, "threatScore": 55.0}]
            }
            """;
        WorkbenchSyncResponse? parsed = WorkbenchJson.DeserializeSyncResponse(sampleResp);
        Assert.NotNull(parsed);
        Assert.Equal("1_3_town", parsed!.AreaId);
        Assert.Single(parsed.Samples);
        Assert.Equal(3250.5f, parsed.Samples[0].Dps, 2);
        Assert.Single(parsed.Pins);
        Assert.Equal(77u, parsed.Pins[0].PinId);
    }
}

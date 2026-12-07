using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.Json.Serialization;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Host.Services;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;
using LocalExile.Client.Sdk.Protocol;
using Xunit;

namespace LocalExile.Client.Tests;

[Collection("NativeEntryPointSerial")]
public sealed class Phase6PlatformAndDx160Tests
{
    private enum SampleCodecEnum
    {
        Alpha = 0,
        Beta = 1,
        Gamma = 2,
    }

    private sealed class RichCodecDto
    {
        [JsonPropertyName("display_name")]
        public string DisplayName { get; set; } = string.Empty;

        [JsonIgnore]
        public string IgnoredAlways { get; set; } = "secret";

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? OptionalNote { get; set; }

        [JsonConverter(typeof(JsonStringEnumConverter))]
        public SampleCodecEnum Mode { get; set; } = SampleCodecEnum.Beta;

        public HashSet<string> Tags { get; set; } = [];
        public ImmutableArray<int> Numbers { get; set; } = [];
        public TimeSpan Cooldown { get; set; }
        public Uri? Homepage { get; set; }
        public Dictionary<int, string> IntMap { get; set; } = [];
    }

    private sealed class SampleModConfig
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; } = true;

        [JsonPropertyName("radius")]
        public int Radius { get; set; } = 42;

        [JsonPropertyName("label")]
        public string Label { get; set; } = "Default";
    }

    private sealed class TestInProcessMod(Action<IClientContext> onLoad, Action? onUnload = null) : IClientMod
    {
        public void Load(IClientContext context) => onLoad(context);
        public void Unload() => onUnload?.Invoke();
    }

    private sealed record RpcPingRequest(string Payload, int Sequence);
    private sealed record RpcPingResponse(string Echo, int Sequence);

    private interface ISharedPriceContract
    {
        int QuoteChaos(string itemBase);
    }

    private sealed class SharedPriceService : ISharedPriceContract
    {
        public int QuoteChaos(string itemBase) => itemBase == "Divine Orb" ? 180 : 1;
    }

    // -------------------------------------------------------------------------
    // 1. Public CollectibleJsonCodec (extended types & attributes)
    // -------------------------------------------------------------------------

    [Fact]
    public void CollectibleJsonCodec_SupportsAttributesCollectionsNonStringDictsTimeSpanUriAndStringEnums()
    {
        var original = new RichCodecDto
        {
            DisplayName = "Harbinger",
            IgnoredAlways = "must-not-serialize",
            OptionalNote = null,
            Mode = SampleCodecEnum.Gamma,
            Tags = ["currency", "endgame"],
            Numbers = [10, 20, 30],
            Cooldown = TimeSpan.FromMilliseconds(1250),
            Homepage = new Uri("https://localexile.invalid/mods/harbinger"),
            IntMap = new Dictionary<int, string> { [7] = "seven", [42] = "forty-two" },
        };

        string json = CollectibleJsonCodec.Serialize(original);
        Assert.Contains("\"display_name\":\"Harbinger\"", json);
        Assert.DoesNotContain("must-not-serialize", json);
        Assert.DoesNotContain("OptionalNote", json);
        Assert.DoesNotContain("optionalNote", json);
        Assert.Contains("\"Gamma\"", json);

        RichCodecDto? roundTripped = CollectibleJsonCodec.Deserialize<RichCodecDto>(json);
        Assert.NotNull(roundTripped);
        Assert.Equal("Harbinger", roundTripped!.DisplayName);
        Assert.Equal("secret", roundTripped.IgnoredAlways);
        Assert.Null(roundTripped.OptionalNote);
        Assert.Equal(SampleCodecEnum.Gamma, roundTripped.Mode);
        Assert.Contains("currency", roundTripped.Tags);
        Assert.Contains("endgame", roundTripped.Tags);
        Assert.Equal([10, 20, 30], roundTripped.Numbers.ToArray());
        Assert.Equal(TimeSpan.FromMilliseconds(1250), roundTripped.Cooldown);
        Assert.Equal(new Uri("https://localexile.invalid/mods/harbinger"), roundTripped.Homepage);
        Assert.Equal("seven", roundTripped.IntMap[7]);
        Assert.Equal("forty-two", roundTripped.IntMap[42]);

        // UTF-8 byte round-trip + global WriteEnumsAsStrings option.
        byte[] utf8 = CollectibleJsonCodec.SerializeToUtf8Bytes(original, CollectibleJsonOptions.Default);
        RichCodecDto? fromBytes = CollectibleJsonCodec.Deserialize<RichCodecDto>(utf8);
        Assert.NotNull(fromBytes);
        Assert.Equal(SampleCodecEnum.Gamma, fromBytes!.Mode);
    }

    // -------------------------------------------------------------------------
    // 2. ModDataDirectory, Settings, ModRegistryService, Profiler, Built-in ImGui Tab
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ModPlatformDx_DataDirSettingsLazyImGuiTabAndProfilerStatsWorkEndToEnd()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"lece-160-dx-{Guid.NewGuid():N}");
        string modsRoot = Path.Combine(tempRoot, "Mods");
        string modDir = Path.Combine(modsRoot, "alpha-mod");
        Directory.CreateDirectory(modDir);

        File.WriteAllText(Path.Combine(modDir, "settings.json"), """
            {
              "version": 1,
              "settings": {
                "enabled": { "type": "bool", "label": "Enabled", "default": true, "description": "Master toggle" },
                "radius": { "type": "integer", "label": "Radius", "default": 42, "min": 10, "max": 200 },
                "label": { "type": "string", "label": "Label", "default": "Default" }
              }
            }
            """);

        try
        {
            using var bridge = new SimulatedNativeBridge();
            bridge.SetSimulatedOverlayState(new OverlayState(
                OverlayBackend.Dx12, true, true, false, false, false, false, false,
                1920, 1080, 1.0f, 60f, 16.6f, 0, 1, 0, 0));

            using var host = new ClientHostRuntime(bridge, new ClientHostOptions
            {
                ModsRootDirectory = modsRoot,
                AutoMountMergedCache = false,
                EnableModConfigMenu = false,
            });

            // Before any mod with settings loads, the built-in lece.mod_settings tab is NOT registered.
            Assert.DoesNotContain(host.Overlay.RegisteredTabs, t => t.Descriptor.Id == "lece.mod_settings");

            string? capturedDataDir = null;
            int settingsChangedCount = 0;
            SampleModConfig? loadedCfg = null;

            var manifest = new ClientModManifest(Id: "alpha.mod", Name: "Alpha Mod", Version: "1.2.3", Author: "Tester", SdkVersionRange: ">=1.0.0 <2.0.0");
            host.Loader.LoadInProcessMod(manifest, new TestInProcessMod(ctx =>
            {
                capturedDataDir = ctx.ModDataDirectory;
                ctx.Settings.Changed += () => settingsChangedCount++;
                loadedCfg = ctx.Settings.Load<SampleModConfig>();
                loadedCfg.Radius = 99;
                ctx.Settings.Save(loadedCfg);

                ctx.Game.Frame += _ => { double v = Math.Sqrt(12345.0); GC.KeepAlive(v); };
                ctx.Game.Input.OnKey(_ => { double v = Math.Sqrt(54321.0); GC.KeepAlive(v); });
                ctx.Game.Overlay.RegisterRenderer("alpha_hud", ui => ui.Text("hello"), drawWhenHidden: true);
            }), modDir);

            // ModDataDirectory lives under <ModsRoot>/.data/<modId>/ OUTSIDE ModDirectory.
            string expectedDataDir = Path.Combine(modsRoot, ".data", "alpha.mod");
            Assert.Equal(expectedDataDir, capturedDataDir);
            Assert.False(capturedDataDir!.StartsWith(modDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
            Assert.True(File.Exists(Path.Combine(expectedDataDir, "user-settings.json")));
            Assert.Equal(1, settingsChangedCount);

            // Built-in ImGui Mod Settings tab auto-registered once a mod with settings loaded!
            OverlayRegisteredTab settingsTab = Assert.Single(host.Overlay.RegisteredTabs, t => t.Descriptor.Id == "lece.mod_settings");
            Assert.Equal("Mod Settings", settingsTab.Descriptor.Label);

            // Trigger frame, input, and overlay draw so per-mod profiler stats increment.
            bridge.SimulateKeyEvent('F', KeyModifiers.Control, isDown: true);
            host.TickFrame(1f / 60f);

            ModInfo? info = host.Mods.GetMod("alpha.mod");
            Assert.NotNull(info);
            Assert.Equal("Alpha Mod", info!.Name);
            Assert.Equal(1, info.Generation);
            Assert.True(info.HasSettings);
            Assert.Equal(0, info.FaultCount);
            Assert.False(info.IsDisabled);
            Assert.True(info.Profiler.FrameCallbackCount >= 1);
            Assert.True(info.Profiler.InputCallbackCount >= 1);
            Assert.True(info.Profiler.OverlayCallbackCount >= 1);

            // Reset restores defaults and raises Changed.
            IModSettingsService? svc = host.Mods.GetModSettings("alpha.mod");
            Assert.NotNull(svc);
            svc!.Reset();
            Assert.Equal(2, settingsChangedCount);
            Assert.Equal(42, svc.Load<SampleModConfig>().Radius);

            // Unload removes built-in tab when no remaining mods expose settings.
            ModUnloadResult unload = await host.Loader.UnloadModAsync("alpha.mod");
            Assert.True(unload.WasLoaded);
            Assert.DoesNotContain(host.Overlay.RegisteredTabs, t => t.Descriptor.Id == "lece.mod_settings");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 3. Mod-to-Mod IPC (IServiceRegistry, IModEventBus), Manifest Ordering & Conflicts
    // -------------------------------------------------------------------------

    [Fact]
    public async Task ModIpc_ServiceRegistryAndEventBusDeliverAcrossModsAndCleanupOnUnload()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge, new ClientHostOptions { AutoMountMergedCache = false });

        var receivedTyped = new List<string>();
        var receivedJson = new List<string>();

        host.Loader.LoadInProcessMod(
            new ClientModManifest(Id: "provider.mod", Name: "Provider", Version: "1.0.0", Author: "Tester", SdkVersionRange: ">=1.0.0 <2.0.0"),
            new TestInProcessMod(ctx =>
            {
                ctx.Services.Register<ISharedPriceContract>(new SharedPriceService());
                ctx.Services.RegisterJsonContract("prices.quote", reqJson =>
                {
                    RpcPingRequest? req = CollectibleJsonCodec.Deserialize<RpcPingRequest>(reqJson);
                    return CollectibleJsonCodec.Serialize(new RpcPingResponse("priced:" + req?.Payload, req?.Sequence ?? 0));
                });
                ctx.Events.Subscribe<string>(msg => receivedTyped.Add(msg), "loot.alert");
                ctx.Events.SubscribeJson("loot.alert", json => receivedJson.Add(json));
            }));

        Assert.True(host.Services.TryGet<ISharedPriceContract>(out ISharedPriceContract? priceSvc));
        Assert.Equal(180, priceSvc!.QuoteChaos("Divine Orb"));
        Assert.True(host.Services.TryInvokeContract<RpcPingRequest, RpcPingResponse>("prices.quote", new RpcPingRequest("Mirror", 7), out RpcPingResponse? resp));
        Assert.Equal("priced:Mirror", resp!.Echo);
        Assert.Equal(7, resp.Sequence);

        host.Events.Publish("Divine dropped!", "loot.alert");
        Assert.Single(receivedTyped, "Divine dropped!");
        Assert.Single(receivedJson);

        // Unloading provider cleans up services, JSON contracts, and event subscriptions!
        await host.Loader.UnloadModAsync("provider.mod");
        Assert.False(host.Services.TryGet<ISharedPriceContract>(out _));
        Assert.False(host.Services.TryInvokeContract<RpcPingRequest, RpcPingResponse>("prices.quote", new RpcPingRequest("X", 1), out _));

        host.Events.Publish("After unload", "loot.alert");
        Assert.Single(receivedTyped);
    }

    [Fact]
    public void ManifestOrdering_EnforcesOptionalDependsConflictsLoadAfterLoadBeforeAndSoftCycleBreaking()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"lece-160-order-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        static void WriteManifest(string root, string folder, string json)
        {
            string dir = Path.Combine(root, folder);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "mod.json"), json);
        }

        try
        {
            // core loads before ext (via optionalDepends) and before early (via loadBefore on early -> core? No: early has loadBefore: ["core"]).
            WriteManifest(tempRoot, "early", """{ "id": "early", "name": "Early", "version": "1.0.0", "sdkVersionRange": ">=1.0.0 <2.0.0", "loadBefore": ["core"] }""");
            WriteManifest(tempRoot, "core", """{ "id": "core", "name": "Core", "version": "1.0.0", "sdkVersionRange": ">=1.0.0 <2.0.0" }""");
            WriteManifest(tempRoot, "ext", """{ "id": "ext", "name": "Ext", "version": "1.0.0", "sdkVersionRange": ">=1.0.0 <2.0.0", "optionalDepends": ["core", "nonexistent.mod"], "loadAfter": ["early"] }""");
            WriteManifest(tempRoot, "rival", """{ "id": "rival", "name": "Rival", "version": "1.0.0", "sdkVersionRange": ">=1.0.0 <2.0.0", "conflicts": ["core"] }""");
            WriteManifest(tempRoot, "softA", """{ "id": "softA", "name": "SoftA", "version": "1.0.0", "sdkVersionRange": ">=1.0.0 <2.0.0", "loadAfter": ["softB"] }""");
            WriteManifest(tempRoot, "softB", """{ "id": "softB", "name": "SoftB", "version": "1.0.0", "sdkVersionRange": ">=1.0.0 <2.0.0", "loadAfter": ["softA"] }""");

            using var bridge = new SimulatedNativeBridge();
            using var host = new ClientHostRuntime(bridge, new ClientHostOptions { AutoMountMergedCache = false });

            var loadOrder = new List<string>();
            host.Loader.ModLoaded += m => loadOrder.Add(m.Manifest.Id);

            IReadOnlyList<ModLoadDiagnostic> diags = host.Loader.LoadModsFromDirectory(tempRoot);

            Assert.Contains(diags, d => d.ModId == "rival" && d.Status == ModLoadStatus.Conflict);
            Assert.Contains(diags, d => d.ModId == "early" && d.Status == ModLoadStatus.Loaded);
            Assert.Contains(diags, d => d.ModId == "core" && d.Status == ModLoadStatus.Loaded);
            Assert.Contains(diags, d => d.ModId == "ext" && d.Status == ModLoadStatus.Loaded);
            // Soft cycle between softA and softB is broken safely rather than failing as CyclicDependency!
            Assert.Contains(diags, d => d.ModId == "softA" && d.Status == ModLoadStatus.Loaded);
            Assert.Contains(diags, d => d.ModId == "softB" && d.Status == ModLoadStatus.Loaded);

            Assert.True(loadOrder.IndexOf("early") < loadOrder.IndexOf("core"));
            Assert.True(loadOrder.IndexOf("core") < loadOrder.IndexOf("ext"));
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 4. Hot-Reload: Prefix Bug Fix, Cascade Reload, ReloadState Bag, Asset Hot-Reload, Unmanaged DLL Probe
    // -------------------------------------------------------------------------

    [Fact]
    public async Task HotReload_FixesPrefixBugCascadesDependentsPreservesReloadStateAndReloadsUiAssetsInPlace()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"lece-160-hot-{Guid.NewGuid():N}");
        string fooDir = Path.Combine(tempRoot, "foo");
        string fooBarDir = Path.Combine(tempRoot, "foo-bar");
        string fooFilesDir = Path.Combine(fooDir, "files", "Metadata", "UI", "Mods");
        Directory.CreateDirectory(fooFilesDir);
        Directory.CreateDirectory(Path.Combine(fooBarDir, "native"));

        string uiFile = Path.Combine(fooFilesDir, "LivePanel.ui");
        File.WriteAllText(uiFile, """
            // v1
            <DEFINITIONS>
            begin Frame
              id = live_panel;
              size = 200, 100;
              begin Label
                id = msg;
                text = "Version 1";
              end
            end
            """);

        File.WriteAllText(Path.Combine(fooDir, "mod.json"), """{ "id": "foo", "name": "Foo", "version": "1.0.0", "sdkVersionRange": ">=1.0.0 <2.0.0" }""");
        File.WriteAllText(Path.Combine(fooBarDir, "mod.json"), """{ "id": "foo-bar", "name": "FooBar", "version": "1.0.0", "sdkVersionRange": ">=1.0.0 <2.0.0", "depends": ["foo"] }""");
        File.WriteAllBytes(Path.Combine(fooBarDir, "native", "libhelper_test.so"), [0x7F, (byte)'E', (byte)'L', (byte)'F']);
        File.WriteAllBytes(Path.Combine(fooBarDir, "native", "helper_test.dll"), [0x4D, 0x5A]);

        try
        {
            using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
            using var host = new ClientHostRuntime(bridge, new ClientHostOptions
            {
                ModsRootDirectory = tempRoot,
                AutoMountMergedCache = false,
            });

            IReadOnlyList<ModLoadDiagnostic> diags = host.Loader.LoadModsFromDirectory(tempRoot);
            Assert.Equal(2, diags.Count(d => d.Status == ModLoadStatus.Loaded));

            // 1. Prefix bug fix: file inside foo-bar must resolve to "foo-bar", NOT "foo"!
            Assert.Equal("foo-bar", host.Loader.FindOwningModId(Path.Combine(fooBarDir, "mod.json")));
            Assert.Equal("foo", host.Loader.FindOwningModId(Path.Combine(fooDir, "mod.json")));

            // 2. LoadUnmanagedDll path resolution finds native helper inside <modDir>/native/.
            var alcProbe = new ClientModLoadContext("foo-bar", fooBarDir, Path.Combine(tempRoot, ".shadow"));
            try
            {
                Assert.NotNull(alcProbe.ResolveUnmanagedDllPath("helper_test"));
            }
            finally
            {
                alcProbe.Unload();
            }

            // 3. Asset hot-reload updates open UI window in-place WITHOUT incrementing mod generation!
            IUiWindow win = host.Ui.Load("Metadata/UI/Mods/LivePanel.ui", "live_panel");
            Assert.Equal("Version 1", win.Require<ILabel>("msg").Text);

            File.WriteAllText(uiFile, """
                // v2
                <DEFINITIONS>
                begin Frame
                  id = live_panel;
                  size = 200, 100;
                  begin Label
                    id = msg;
                    text = "Version 2";
                  end
                end
                """);

            string? hotAssetPath = null;
            host.Loader.AssetHotReloaded += (_, vp) => hotAssetPath = vp;
            host.Loader.HotReloadAssetOnGameThread("foo", "Metadata/UI/Mods/LivePanel.ui");

            Assert.Equal("metadata/ui/mods/livepanel.ui", hotAssetPath);
            Assert.Equal("Version 2", win.Require<ILabel>("msg").Text);
            Assert.Equal(1, host.Loader.GetMod("foo")!.Generation);

            // 4. ReloadState preservation + cascade reload of dependent "foo-bar"!
            host.Loader.GetMod("foo")!.ReloadState.Set("counter", 77);
            host.Loader.GetMod("foo-bar")!.ReloadState.Set("note", "survived");

            (ModUnloadResult unload, LoadedClientMod reloaded) = await host.Loader.ReloadModAsync("foo");
            Assert.True(unload.WasLoaded);
            Assert.Equal(2, reloaded.Generation);
            Assert.Equal(2, host.Loader.GetMod("foo-bar")!.Generation);
            Assert.True(reloaded.ReloadState.TryGet("counter", out int counter));
            Assert.Equal(77, counter);
            Assert.True(host.Loader.GetMod("foo-bar")!.ReloadState.TryGet("note", out string? note));
            Assert.Equal("survived", note);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // 5. Networking (OnGameThread, RequestAsync, NMCK Chunking, Handshake) & Scheduler Timers
    // -------------------------------------------------------------------------

    [Fact]
    public async Task NetworkingAndScheduler_SupportChunkedEnvelopesCorrelatedRpcHandshakeAndFrameTimers()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge, new ClientHostOptions { AutoMountMergedCache = false });

        var sentRulesetPackets = new List<(byte RulesetId, byte[] Payload)>();
        bridge.OnOutgoingRulesetPacket = (rid, payload) => sentRulesetPackets.Add((rid, payload.ToArray()));

        INetChannel ch = host.Router.CreateChannel("rpc.test");
        Assert.False(ch.IsHandshakeComplete);

        ServerHandshake? observedHs = null;
        ch.HandshakeCompleted += hs => observedHs = hs;

        // Simulate S->C ServerHandshake over HostRuleset (0x02C9).
        var serverHs = new ServerHandshake(
            ServerVersion: "1.6.0",
            BridgeVersion: "1.6.0",
            ProtocolVersion: 1,
            HostRulesetId: IRulesetRegistry.DefaultHostChannelRulesetId,
            PreferredTransport: NetTransportKind.HostRuleset,
            RequiredMods: [],
            ServerCapabilities: ["transport.chunking", "rpc.correlation"]);
        ModEnvelope hsEnv = MessageCodec.CreateTypedEnvelope(MessageCodec.SystemChannel, serverHs);
        bridge.SimulateIncomingRulesetPacket(IRulesetRegistry.DefaultHostChannelRulesetId, MessageCodec.EncodeEnvelope(hsEnv));

        Assert.True(ch.IsHandshakeComplete);
        Assert.NotNull(observedHs);

        // 1. > 65,535 B transparent NMCK chunking over HostRuleset (150 KB payload, delivered out of order!).
        string bigText = new('X', 150_000);
        string? receivedBig = null;
        using IDisposable bigSub = ch.On<string>(s => receivedBig = s, "BigBlob");

        ModEnvelope bigEnv = MessageCodec.CreateTypedEnvelope("rpc.test", bigText, "BigBlob");
        IReadOnlyList<byte[]> frames = MessageCodec.EncodeChunkedFrames(bigEnv);
        Assert.True(frames.Count >= 3);
        // Deliver out of order to verify reassembler ordering.
        for (int i = frames.Count - 1; i >= 0; i--)
        {
            bridge.SimulateIncomingRulesetPacket(IRulesetRegistry.DefaultHostChannelRulesetId, frames[i]);
        }

        Assert.Equal(bigText, receivedBig);

        // Outbound > 65,535 B splits transparently into NMCK frames on HostRuleset.
        sentRulesetPackets.Clear();
        ch.Send(bigText, "OutboundBig");
        Assert.True(sentRulesetPackets.Count >= 3);
        var verifyReassembler = new EnvelopeChunkReassembler();
        ModEnvelope? reassembledOutbound = null;
        foreach (var pkt in sentRulesetPackets)
        {
            if (verifyReassembler.TryProcessFrame(pkt.Payload, out ModEnvelope? done) && done is not null)
            {
                reassembledOutbound = done;
            }
        }
        Assert.NotNull(reassembledOutbound);
        Assert.Equal("OutboundBig", reassembledOutbound!.MessageType);

        // 2. ChatFallback chunking (> 2048 B) round-trip!
        host.SwitchTransport(NetTransportKind.ChatFallback);
        string mediumText = new('Y', 3200);
        string? receivedChatBig = null;
        using IDisposable chatBigSub = ch.On<string>(s => receivedChatBig = s, "ChatBig");
        ModEnvelope chatBigEnv = MessageCodec.CreateTypedEnvelope("rpc.test", mediumText, "ChatBig");
        IReadOnlyList<byte[]> chatChunks = MessageCodec.EncodeChunkedFrames(chatBigEnv, maxSingleFrameBytes: 2048, maxChunkSliceBytes: MessageCodec.DefaultChatChunkSliceBytes);
        Assert.True(chatChunks.Count >= 3);
        foreach (byte[] c in chatChunks)
        {
            Assert.True(bridge.SimulateIncomingChat("Server", MessageCodec.EncodeServerChatChunk(c)));
        }
        Assert.Equal(mediumText, receivedChatBig);

        // Switch back to HostRuleset for RPC & OnGameThread tests.
        host.SwitchTransport(NetTransportKind.HostRuleset);

        // 3. OnGameThread<T> marshals delivery to the game thread.
        string? gameThreadMsg = null;
        using IDisposable gtSub = ch.OnGameThread<string>(s => gameThreadMsg = s, "GtMsg");
        await Task.Run(() =>
        {
            ModEnvelope env = MessageCodec.CreateTypedEnvelope("rpc.test", "marshaled", "GtMsg");
            bridge.SimulateIncomingRulesetPacket(IRulesetRegistry.DefaultHostChannelRulesetId, MessageCodec.EncodeEnvelope(env));
        });
        host.TickFrame();
        Assert.Equal("marshaled", gameThreadMsg);

        // 4. Correlated RequestAsync<TReq, TResp> + OnRequest<TReq, TResp>.
        using IDisposable rpcHandler = ch.OnRequest<RpcPingRequest, RpcPingResponse>(r => new RpcPingResponse("pong:" + r.Payload, r.Sequence + 1));

        // Loop back outbound ruleset packets directly into incoming ruleset dispatch to verify full wire RPC round-trip!
        sentRulesetPackets.Clear();
        Task<RpcPingResponse> reqTask = ch.RequestAsync<RpcPingRequest, RpcPingResponse>(new RpcPingRequest("hello", 10), TimeSpan.FromSeconds(2));
        // Pump the outbound request packet back into the router, then pump the outbound response back in!
        Assert.Single(sentRulesetPackets);
        byte[] reqFrame = sentRulesetPackets[0].Payload;
        sentRulesetPackets.Clear();
        bridge.SimulateIncomingRulesetPacket(IRulesetRegistry.DefaultHostChannelRulesetId, reqFrame);
        Assert.Single(sentRulesetPackets);
        byte[] respFrame = sentRulesetPackets[0].Payload;
        bridge.SimulateIncomingRulesetPacket(IRulesetRegistry.DefaultHostChannelRulesetId, respFrame);

        RpcPingResponse rpcResp = await reqTask;
        Assert.Equal("pong:hello", rpcResp.Echo);
        Assert.Equal(11, rpcResp.Sequence);

        // 5. IModScheduler NextFrame / RunAfter / RunEvery.
        int nextFrameHits = 0;
        int runAfterHits = 0;
        int runEveryHits = 0;
        host.Scheduler.NextFrame(() => nextFrameHits++);
        using IDisposable afterHandle = host.Scheduler.RunAfter(TimeSpan.FromMilliseconds(100), () => runAfterHits++);
        IDisposable everyHandle = host.Scheduler.RunEvery(TimeSpan.FromMilliseconds(50), () => runEveryHits++);

        host.TickFrame(0.06f);
        Assert.Equal(1, nextFrameHits);
        Assert.Equal(0, runAfterHits);
        Assert.Equal(1, runEveryHits);

        host.TickFrame(0.06f);
        Assert.Equal(1, nextFrameHits);
        Assert.Equal(1, runAfterHits);
        Assert.Equal(2, runEveryHits);

        everyHandle.Dispose();
        host.TickFrame(0.10f);
        Assert.Equal(2, runEveryHits);

        // Disconnect resets IsHandshakeComplete.
        host.NotifyDisconnected("bye");
        Assert.False(ch.IsHandshakeComplete);
    }

    // -------------------------------------------------------------------------
    // 6. FileOverlay (TextEncoding, Fast Exists, EnumerateFiles, RegisterSprite, RegisterTextPatch) & IDatTableService
    // -------------------------------------------------------------------------

    [Fact]
    public void FileOverlayAndDatTables_SpritesTextPatchesEncodingFastExistsAndRuntimeDatc64Work()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge, new ClientHostOptions { AutoMountMergedCache = false });

        // ClientTextEncoding fixes: .txt & .xml use UTF-16LE BOM CRLF; art/uiimages1.txt uses UTF-16LE No-BOM CRLF.
        Assert.True(ClientTextEncoding.RequiresUtf16LeBomCrlf("Metadata/Custom/notes.txt"));
        Assert.True(ClientTextEncoding.RequiresUtf16LeBomCrlf("Metadata/Custom/data.xml"));
        Assert.False(ClientTextEncoding.RequiresUtf16LeBomCrlf("Art/UIImages1.txt"));
        Assert.True(ClientTextEncoding.RequiresUtf16LeNoBomCrlf("Art/UIImages1.txt"));

        // Seed stock files.
        bridge.AddStockFile("Art/UIImages1.txt", ClientTextEncoding.EncodeUtf16LeNoBomCrlf("\"StockIcon\" \"Art/stock.dds\" 0 0 31 31\r\n"));
        bridge.AddStockFile("Metadata/UI/CharacterPanel.ui", ClientTextEncoding.EncodeUtf16LeBomCrlf("begin Frame\r\n  id = char_panel;\r\nend\r\n"));

        // RegisterSprite across two mods merges cleanly into virtual Art/UIImages1.txt without BOM!
        IDisposable sp1 = host.FileOverlayService.RegisterSpriteForMod("modA", "ModA/Gem", "Art/2DArt/ModA/gem.dds", x1: 10, y1: 20, width: 64, height: 64);
        IDisposable sp2 = host.FileOverlayService.RegisterSpriteForMod("modB", "ModB/Orb", "Art/2DArt/ModB/orb.dds", width: 32, height: 32);

        byte[]? atlasRaw = host.FileOverlayService.ReadAllBytes("Art/UIImages1.txt");
        Assert.NotNull(atlasRaw);
        // Must NOT start with UTF-16LE BOM (0xFF 0xFE)!
        Assert.False(atlasRaw!.Length >= 2 && atlasRaw[0] == 0xFF && atlasRaw[1] == 0xFE);
        string atlasText = ClientTextEncoding.DecodeText(atlasRaw);
        Assert.Contains("\"StockIcon\" \"Art/stock.dds\" 0 0 31 31", atlasText);
        Assert.Contains("\"ModA/Gem\" \"Art/2DArt/ModA/gem.dds\" 10 20 73 83", atlasText);
        Assert.Contains("\"ModB/Orb\" \"Art/2DArt/ModB/orb.dds\" 0 0 31 31", atlasText);

        sp1.Dispose();
        string afterSp1Dispose = host.FileOverlayService.ReadAllText("Art/UIImages1.txt")!;
        Assert.DoesNotContain("ModA/Gem", afterSp1Dispose);
        Assert.Contains("ModB/Orb", afterSp1Dispose);
        sp2.Dispose();

        // RegisterTextPatch composes multi-mod patches in priority order without clobbering!
        IDisposable patch1 = host.FileOverlayService.RegisterTextPatchForMod("modA", "Metadata/UI/CharacterPanel.ui", t => t + "// patchA\r\n", priority: 10);
        IDisposable patch2 = host.FileOverlayService.RegisterTextPatchForMod("modB", "Metadata/UI/CharacterPanel.ui", t => t + "// patchB\r\n", priority: 20);

        string patched = host.FileOverlayService.ReadAllText("Metadata/UI/CharacterPanel.ui")!;
        Assert.Contains("id = char_panel;", patched);
        Assert.True(patched.IndexOf("// patchA", StringComparison.Ordinal) < patched.IndexOf("// patchB", StringComparison.Ordinal));

        patch1.Dispose();
        string patchedAfterUnload = host.FileOverlayService.ReadAllText("Metadata/UI/CharacterPanel.ui")!;
        Assert.DoesNotContain("// patchA", patchedAfterUnload);
        Assert.Contains("// patchB", patchedAfterUnload);
        patch2.Dispose();

        // Fast Exists & EnumerateFiles.
        Assert.True(host.FileOverlayService.Exists("Metadata/UI/CharacterPanel.ui"));
        Assert.False(host.FileOverlayService.Exists("Metadata/DoesNotExist.ui"));
        using IDisposable v1 = host.FileOverlayService.RegisterVirtualTextFile("Metadata/Mods/Demo/a.ui", "a");
        using IDisposable v2 = host.FileOverlayService.RegisterVirtualTextFile("Metadata/Mods/Demo/b.ui", "b");
        IReadOnlyList<string> listed = host.FileOverlayService.EnumerateFiles("Metadata/Mods/Demo/");
        Assert.Equal(2, listed.Count);

        // Runtime IDatTableService: embedded 3.29 schema + binary .datc64 parsing + ClientStrings + localization + invalidation.
        DatTableSchemaInfo? csSchema = host.DatTables.GetSchema("ClientStrings");
        Assert.NotNull(csSchema);
        Assert.True(csSchema!.RowStride >= 16);

        byte[] englishDat = BuildMinimalClientStringsDat64(csSchema.RowStride, [("GreetingKey", "Hello Exile!"), ("ByeKey", "Stay sane.")]);
        byte[] koreanDat = BuildMinimalClientStringsDat64(csSchema.RowStride, [("GreetingKey", "안녕 유배자!")]);

        using IDisposable datEn = host.FileOverlayService.RegisterVirtualFile("Data/ClientStrings.datc64", englishDat);
        using IDisposable datKo = host.FileOverlayService.RegisterVirtualFile("Data/Korean/ClientStrings.datc64", koreanDat);

        Assert.Equal("Hello Exile!", host.DatTables.GetClientString("GreetingKey"));
        Assert.Equal("Stay sane.", host.DatTables.GetClientString("ByeKey"));

        host.DatTables.SetLanguageOverride("Korean");
        Assert.Equal("Korean", host.DatTables.ActiveLanguage);
        Assert.Equal("안녕 유배자!", host.DatTables.GetClientString("GreetingKey"));
        host.DatTables.SetLanguageOverride(null);

        // Updating and invalidating refreshes DatTables cache automatically.
        byte[] englishDatV2 = BuildMinimalClientStringsDat64(csSchema.RowStride, [("GreetingKey", "Updated Greeting!")]);
        using IDisposable datEnV2 = host.FileOverlayService.RegisterVirtualFile("Data/ClientStrings.datc64", englishDatV2, priority: 200);
        host.FileOverlayService.Invalidate("Data/ClientStrings.datc64");
        Assert.Equal("Updated Greeting!", host.DatTables.GetClientString("GreetingKey"));
    }

    private static byte[] BuildMinimalClientStringsDat64(int rowStride, (string Id, string Text)[] rows)
    {
        // ClientStrings.datc64 layout in 3.29 schema: col0 = Id (string ptr @ +0), col1 = Text (string ptr @ +8), remaining bytes zeroed.
        var dataSection = new List<byte>();
        // Sentinel (8 bytes of 0xBB) marks start of variable data section.
        for (int i = 0; i < 8; i++) dataSection.Add(0xBB);

        ulong AppendUtf16String(string s)
        {
            ulong offset = (ulong)dataSection.Count;
            dataSection.AddRange(Encoding.Unicode.GetBytes(s));
            // UTF-16LE double-null terminator (4 zero bytes per PoE .datc64 convention).
            dataSection.AddRange([0, 0, 0, 0]);
            return offset;
        }

        byte[] fixedTable = new byte[rows.Length * rowStride];
        for (int i = 0; i < rows.Length; i++)
        {
            ulong idOff = AppendUtf16String(rows[i].Id);
            ulong txtOff = AppendUtf16String(rows[i].Text);
            int rowBase = i * rowStride;
            BinaryPrimitives.WriteUInt64LittleEndian(fixedTable.AsSpan(rowBase, 8), idOff);
            BinaryPrimitives.WriteUInt64LittleEndian(fixedTable.AsSpan(rowBase + 8, 8), txtOff);
        }

        byte[] result = new byte[4 + fixedTable.Length + dataSection.Count];
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(0, 4), rows.Length);
        Buffer.BlockCopy(fixedTable, 0, result, 4, fixedTable.Length);
        dataSection.CopyTo(result, 4 + fixedTable.Length);
        return result;
    }

    // -------------------------------------------------------------------------
    // 7. UI, Screens, ItemGrid, Coordinates, Toasts, Tooltips & Input Fixes
    // -------------------------------------------------------------------------

    [Fact]
    public void UiScreensGridToastsTooltipsAndInput_All160FixesWorkAccurately()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        bridge.SimulatedCameraState = new CameraState(
            IsValid: true,
            Position: new WorldPosition3D(0, 0, 0),
            Target: new WorldPosition3D(0, 0, 0),
            Zoom: 1f,
            ZoomOverride: -1f,
            ZoomTarget: 1f,
            Fov: 0.785f,
            ViewportWidth: 1920f,
            ViewportHeight: 1080f,
            ViewProjectionMatrix: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]);
        bridge.SetSimulatedOverlayState(new OverlayState(
            OverlayBackend.Dx12, true, false, false, false, false, false, false,
            2560, 1440, 1.0f, 60f, 16.6f, 0, 0, 0, 0));

        string tempKb = Path.Combine(Path.GetTempPath(), $"lece-160-kb-{Guid.NewGuid():N}.json");
        try
        {
            using var host = new ClientHostRuntime(bridge, new ClientHostOptions
            {
                KeybindsPath = tempKb,
                AutoMountMergedCache = false,
            });

            // Coordinate helpers: 1920x1080 -> 1600p virtual UI & 2560x1440 swapchain.
            Assert.True(host.Camera.TryClientPixelsToVirtualUi(960f, 540f, out float uiX, out float uiY));
            Assert.Equal(800f, uiY, 2);
            Assert.True(host.Camera.TryVirtualUiToClientPixels(uiX, uiY, out float backX, out float backY));
            Assert.Equal(960f, backX, 2);
            Assert.Equal(540f, backY, 2);
            Assert.True(host.Camera.TryClientPixelsToSwapchain(960f, 540f, out float swX, out float swY));
            Assert.Equal(1280f, swX, 2);
            Assert.Equal(720f, swY, 2);

            // SlotFlowLayoutEngine MaxSpan wrapping.
            UiRect[] rects = SlotFlowLayoutEngine.ComputeRects(
                new SlotFlowLayoutEngine.SlotLayoutSpec(OriginX: 0f, OriginY: 0f, MaxSpan: 220f, DefaultItemWidth: 100f, DefaultItemHeight: 40f, IsVertical: false),
                [
                    new SlotFlowLayoutEngine.SlotFlowItem("a", 100f, 40f, 10f),
                    new SlotFlowLayoutEngine.SlotFlowItem("b", 100f, 40f, 10f),
                    new SlotFlowLayoutEngine.SlotFlowItem("c", 100f, 40f, 10f),
                ]);
            Assert.Equal(0f, rects[0].Y);
            Assert.Equal(0f, rects[1].Y);
            Assert.True(rects[2].Y > 0f); // Wrapped to second row because 100+10+100+10+100 > 220!

            // ISlotAttachment Mounted / Unmounted events + Tooltip wiring + EscapeMenu panel enum.
            var invCtrl = bridge.RegisterSimulatedStockControl("inventory_panel", vtableAddress: 0x1000);
            bridge.SimulatedActivePanels = GamePanel.Inventory | GamePanel.EscapeMenu;
            bridge.SetSimulatedPanelHandle(GamePanel.Inventory, invCtrl.Handle);
            int mountedEvents = 0;
            int unmountedEvents = 0;
            ISlotAttachment slotBtn = host.Screens.RegisterSlotButton(
                ScreenSlot.InventoryToolbar,
                "btn_sort",
                "Sort",
                () => { },
                new SlotAttachmentOptions(Tooltip: "Sort inventory items"));
            slotBtn.Mounted += _ => mountedEvents++;
            slotBtn.Unmounted += () => unmountedEvents++;
            host.TickFrame();
            Assert.Equal(1, mountedEvents);
            Assert.True(host.Screens.IsPanelOpen(GamePanel.EscapeMenu));
            slotBtn.Dispose();
            Assert.Equal(1, unmountedEvents);

            // UiItemGridControl: 1080p client pixels -> 1600p virtual UI hit-test + SetCellBlocked + UpdateItem + drag-drop!
            using IDisposable gridWinUi = host.FileOverlayService.RegisterVirtualTextFile("Metadata/UI/Mods/GridHost.ui", """
                // grid host
                <DEFINITIONS>
                begin Frame
                  id = grid_win;
                  location = 0, 0;
                  size = 400, 400;
                end
                """);
            IUiWindow gridWin = host.Ui.Load("Metadata/UI/Mods/GridHost.ui", "grid_win");
            IUiItemGrid grid = host.Ui.CreateItemGrid(gridWin, new UiItemGridOptions(Columns: 4, Rows: 4, CellSize: 50f), "my_grid");
            grid.SetPosition(100f, 100f);

            grid.SetCellBlocked(3, 3, true);
            Assert.True(grid.IsCellBlocked(3, 3));
            Assert.False(grid.PlaceItem(new UiGridItem("blocked", 3, 3, 1, 1)));
            var orbItem = new UiGridItem("orb", 1, 1, 1, 1, StackSize: 5, Title: "Chaos");
            Assert.True(grid.PlaceItem(orbItem));
            Assert.True(grid.UpdateItem(orbItem with { StackSize = 12 }));
            Assert.Equal(12, grid.GetItemAt(1, 1)!.StackSize);

            // Cell (1, 1) in virtual UI is at X in [152, 202), Y in [152, 202) (CellSize=50 + CellPadding=2).
            // At 1080p viewport, client pixel = virtual * (1080 / 1600) -> 175 * 0.675 = 118.125 -> (118, 118).
            UiGridCellEventArgs? clickedCell = null;
            grid.CellRightClicked += a => clickedCell = a;
            bool handled = bridge.SimulateMouseEvent(MouseButton.Right, InputEventKind.Down, 118, 118);
            Assert.True(handled);
            Assert.NotNull(clickedCell);
            Assert.Equal(1, clickedCell!.Col);
            Assert.Equal(1, clickedCell.Row);
            Assert.Equal("orb", clickedCell.Item?.ItemId);

            // Drag-drop via TriggerItemDrop.
            UiGridDragEventArgs? dropped = null;
            grid.ItemDropped += a => dropped = a;
            grid.TriggerItemDrop(1, 1, 2, 2);
            Assert.NotNull(dropped);
            Assert.Equal(2, dropped!.TargetCol);
            Assert.Equal(2, dropped.TargetRow);

            // ToastService: empty overlay reserves 0px (OverlayControl == null); click-to-dismiss works!
            Assert.Null(host.Toasts.OverlayControl);
            ulong toastId = host.Toasts.Show("Notice", "Click x to dismiss", ToastSeverity.Info, TimeSpan.FromSeconds(30));
            Assert.NotNull(host.Toasts.OverlayControl);
            IButton dismissBtn = host.Toasts.OverlayControl!.Require<IButton>("toast_0.dismiss_btn");
            bridge.SimulateNativeUiClick(dismissBtn.NativeHandle);
            Assert.Empty(host.Toasts.ActiveToasts);
            Assert.Null(host.Toasts.OverlayControl);
            Assert.False(host.Toasts.Dismiss(toastId));

            // TooltipService: word wrapping, edge clamping, RgbaColor, Prepend & Replace modes.
            var longLine = new TooltipLine("This is an intentionally very long tooltip description line that exceeds forty-six characters by quite a bit.", RgbaColor: 0xFF8040FFu);
            host.Tooltips.ShowTooltip(new TooltipContent("Edge Tip", [new TooltipSection([longLine])]), 5000f, 5000f);
            Assert.True(host.Tooltips.CustomTooltipPosition.X < 2845f);
            Assert.True(host.Tooltips.CustomTooltipPosition.Y < 1600f);
            Assert.Equal("rgb(255, 128, 64)", host.Tooltips.OverlayWindow!.Require<ILabel>("line_0").ForegroundColor);
            Assert.True(host.Tooltips.OverlayWindow.Require<ILabel>("line_1").Visible);

            using IDisposable augAppend = host.Tooltips.RegisterItemTooltipAugmenter(_ => [new TooltipSection([new TooltipLine("Appended")])], TooltipAugmentMode.Append, priority: 10);
            using IDisposable augPrepend = host.Tooltips.RegisterItemTooltipAugmenter(_ => [new TooltipSection([new TooltipLine("Prepended")])], TooltipAugmentMode.Prepend, priority: 20);
            var sampleItem = new HoveredItemInfo(1, 1, 1, 1, 0, 0, 1, 1, "Metadata/Items/Currency/Chaos", "Chaos", 1, 20, ItemRarity.Normal, true, false);
            IReadOnlyList<TooltipSection> sections = host.Tooltips.EvaluateItemTooltipAugmenters(new ItemTooltipContext(sampleItem, false));
            Assert.Equal("Prepended", sections[0].Lines[0].Text);
            Assert.Equal("Appended", sections[1].Lines[0].Text);

            using (host.Tooltips.RegisterItemTooltipAugmenter(_ => [new TooltipSection([new TooltipLine("ReplacedAll")])], TooltipAugmentMode.Replace, priority: 30))
            {
                IReadOnlyList<TooltipSection> replaced = host.Tooltips.EvaluateItemTooltipAugmenters(new ItemTooltipContext(sampleItem, false));
                TooltipSection only = Assert.Single(replaced);
                Assert.Equal("ReplacedAll", only.Lines[0].Text);
            }

            // InputService & KeybindRegistry: conditional suppression, Wheel, OEM/Numpad, Release/Hold, IsKeyDown, OnChar, KeyDown->KeyUp parity, Stock conflict warning!
            Assert.True(KeyChord.TryParse("Ctrl+Shift+WheelUp", out KeyChord wheelChord));
            Assert.Equal("Ctrl+Shift+WheelUp", wheelChord.ToString());
            Assert.True(KeyChord.TryParse("Alt+Numpad5", out KeyChord numChord));
            Assert.Equal("Alt+Numpad5", numChord.ToString());
            Assert.True(KeyChord.TryParse("Ctrl+OemTilde", out KeyChord oemChord));
            Assert.Equal("Ctrl+Tilde", oemChord.ToString());

            // Conditional Func<bool> suppression + KeyDown->KeyUp parity.
            bool shouldSuppress = true;
            int condHits = 0;
            using IDisposable kbCond = host.Input.Keybinds.Register("test.cond", "Conditional", KeyChord.FromKey('K', KeyModifiers.Control), () => { condHits++; return shouldSuppress; });
            Assert.True(bridge.SimulateKeyEvent('K', KeyModifiers.Control, isDown: true));
            Assert.True(host.Input.IsKeyDown('K'));
            Assert.True(bridge.SimulateKeyEvent('K', KeyModifiers.Control, isDown: false)); // KeyUp suppressed for parity!
            Assert.False(host.Input.IsKeyDown('K'));
            Assert.Equal(1, condHits);

            shouldSuppress = false;
            Assert.False(bridge.SimulateKeyEvent('K', KeyModifiers.Control, isDown: true));
            Assert.False(bridge.SimulateKeyEvent('K', KeyModifiers.Control, isDown: false));
            Assert.Equal(2, condHits);

            // Wheel chord dispatch.
            int wheelHits = 0;
            using IDisposable kbWheel = host.Input.Keybinds.Register("test.wheel", "Wheel Action", wheelChord, () => { wheelHits++; return true; });
            Assert.True(bridge.SimulateMouseEvent(MouseButton.None, InputEventKind.Wheel, 100, 100, KeyModifiers.Control | KeyModifiers.Shift, wheelDelta: 120));
            Assert.Equal(1, wheelHits);

            // Release & Hold trigger modes.
            int releaseHits = 0;
            int holdHits = 0;
            using IDisposable kbRel = host.Input.Keybinds.Register("test.rel", "On Release", KeyChord.FromKey('J', KeyModifiers.Alt), () => { releaseHits++; return false; }, KeybindTriggerMode.Release);
            using IDisposable kbHold = host.Input.Keybinds.Register("test.hold", "On Hold", KeyChord.FromKey('L', KeyModifiers.Alt), () => { holdHits++; return false; }, KeybindTriggerMode.Hold, TimeSpan.FromMilliseconds(200));

            bridge.SimulateKeyEvent('J', KeyModifiers.Alt, isDown: true);
            Assert.Equal(0, releaseHits);
            bridge.SimulateKeyEvent('J', KeyModifiers.Alt, isDown: false);
            Assert.Equal(1, releaseHits);

            bridge.SimulateKeyEvent('L', KeyModifiers.Alt, isDown: true);
            host.TickFrame(0.10f);
            Assert.Equal(0, holdHits);
            host.TickFrame(0.15f);
            Assert.Equal(1, holdHits);
            bridge.SimulateKeyEvent('L', KeyModifiers.Alt, isDown: false);

            // OnChar dispatch.
            char capturedChar = '\0';
            using IDisposable charSub = host.Input.OnChar(e => { capturedChar = e.Character; e.Handled = true; });
            Assert.True(bridge.SimulateCharEvent('Z'));
            Assert.Equal('Z', capturedChar);

            // Stock PoE bind conflict warning on bare 'I' (Inventory).
            var stockConflicts = new List<KeybindConflict>();
            host.Input.Keybinds.ConflictDetected += stockConflicts.Add;
            using IDisposable kbStock = host.Input.Keybinds.Register("test.bare_i", "Bare I", KeyChord.FromKey('I'), () => { });
            KeybindConflict stockWarning = Assert.Single(stockConflicts, c => c.IsStockConflict);
            Assert.Equal("stock:Inventory", stockWarning.ConflictingKeybindId);

            // InputOptionsKeybindRows multi-modifier label formatting & capture.
            KeybindEntry multiEntry = new("m", "mod", "My Action", KeyChord.FromKey('X', KeyModifiers.Control | KeyModifiers.Shift), KeyChord.FromKey('X', KeyModifiers.Control | KeyModifiers.Shift));
            Assert.Equal("My Action [Ctrl+Shift+X]", InputOptionsKeybindRows.FormatDisplayLabel(multiEntry));
            KeyChord capturedMulti = InputOptionsKeybindRows.ToChord('X', 17, KeyModifiers.Shift);
            Assert.Equal(KeyChord.FromKey('X', KeyModifiers.Control | KeyModifiers.Shift), capturedMulti);

            // IChatService.AddLocalMessage emits local chat with ZERO C->S network SendChatLine traffic.
            bridge.SentChatLines.Clear();
            host.Chat.AddLocalMessage("LECE v1.6.0 Ready", "System", 0xFF80FF80u);
            Assert.Empty(bridge.SentChatLines);
            var localMsg = Assert.Single(bridge.LocalChatMessages);
            Assert.Equal("LECE v1.6.0 Ready", localMsg.Text);
            Assert.Equal(0xFF80FF80u, localMsg.ArgbColor);
        }
        finally
        {
            if (File.Exists(tempKb)) File.Delete(tempKb);
        }
    }

    // -------------------------------------------------------------------------
    // 8. ServerBridgeTier1Handler 1.6.0 Stage 1 Parity (Overlay, Clipboard, Chat, Files, Scripts, UI, Stats, Audio, Toasts)
    // -------------------------------------------------------------------------

    [Fact]
    public void ServerBridgeTier1Handler_160_HandlesOverlayClipboardChatFilesScriptsUiStatsAudioToastsAndCleansUp()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge, new ClientHostOptions { AutoMountMergedCache = false });

        var sentToServer = new List<ModEnvelope>();
        bridge.OnOutgoingRulesetPacket = (_, payload) => sentToServer.Add(MessageCodec.DecodeEnvelope(payload.Span));

        void PumpServerToClient(string messageType, string payloadJson)
        {
            var env = new ModEnvelope(MessageCodec.SystemChannel, messageType, payloadJson, SdkVersion.ProtocolVersion, 1);
            bridge.SimulateIncomingRulesetPacket(IRulesetRegistry.DefaultHostChannelRulesetId, MessageCodec.EncodeEnvelope(env));
            host.TickFrame();
        }

        // Overlay tab registration + content update + visibility + state + logs + control action.
        using IDisposable ctlAction = host.Overlay.RegisterControlAction("test.echo", req => $"{{\"ok\":true,\"in\":{req ?? "null"}}}");
        PumpServerToClient("Tier1RegisterOverlayTab", """{"id":"srv.panel","label":"Server Panel","group":"SERVER","order":10,"elements":[{"kind":0,"id":"t1","text":"Hello"}]}""");
        Assert.Contains(host.Overlay.RegisteredTabs, t => t.Descriptor.Id == "srv.panel");

        PumpServerToClient("Tier1SetOverlayVisible", """{"visible":true}""");
        Assert.True(host.Overlay.IsVisible);

        PumpServerToClient("Tier1QueryOverlayState", """{"requestId":"ov1"}""");
        Assert.Contains(sentToServer, e => e.MessageType == "Tier1OverlayStateResponse" && e.PayloadJson.Contains("ov1"));

        PumpServerToClient("Tier1InvokeControlAction", """{"requestId":"ca1","actionName":"test.echo","requestJson":"{\"x\":1}"}""");
        Assert.Contains(sentToServer, e => e.MessageType == "Tier1InvokeControlActionResponse" && e.PayloadJson.Contains("\"found\":true"));

        // Clipboard
        PumpServerToClient("Tier1SetClipboardText", """{"text":"copied-from-server"}""");
        Assert.Equal("copied-from-server", host.Clipboard.GetText());
        PumpServerToClient("Tier1GetClipboardText", """{"requestId":"cb1"}""");
        Assert.Contains(sentToServer, e => e.MessageType == "Tier1ClipboardTextResponse" && e.PayloadJson.Contains("copied-from-server"));

        // Chat filter (suppress + forward) & send
        PumpServerToClient("Tier1RegisterChatFilter", """{"id":"f1","textContains":"secret","suppress":true,"forwardToServer":true,"ignoreCase":true}""");
        Assert.True(bridge.SimulateIncomingChat("Exile", "My SECRET whisper"));
        host.TickFrame();
        Assert.Contains(sentToServer, e => e.MessageType == "Tier1ChatMessageMatched" && e.PayloadJson.Contains("f1"));

        // Files virtual + stock read
        bridge.AddStockFile("Metadata/Stock/hello.txt", ClientTextEncoding.EncodeUtf16LeBomCrlf("stock-hello"));
        PumpServerToClient("Tier1RegisterVirtualTextFile", """{"virtualPath":"Metadata/Server/v.txt","text":"virt-body","priority":150}""");
        Assert.Equal("virt-body", host.FileOverlayService.ReadAllText("Metadata/Server/v.txt")?.Trim());
        PumpServerToClient("Tier1ReadStockGameFile", """{"requestId":"fs1","virtualPath":"Metadata/Stock/hello.txt","asText":true}""");
        Assert.Contains(sentToServer, e => e.MessageType == "Tier1ReadStockGameFileResponse" && e.PayloadJson.Contains("stock-hello"));

        // Scripts invoke + builtins
        using IDisposable builtin = host.Scripts.Register("AddTwo", (_, args) => GealValue.FromInt(args.Int(0) + args.Int(1)));
        PumpServerToClient("Tier1InvokeGealFunction", """{"requestId":"sc1","objectId":1,"functionName":"AddTwo","arguments":[{"kind":1,"intValue":19},{"kind":1,"intValue":23}],"isEvent":false}""");
        Assert.Contains(sentToServer, e => e.MessageType == "Tier1InvokeGealFunctionResponse" && e.PayloadJson.Contains("42"));
        PumpServerToClient("Tier1QueryGealBuiltins", """{"requestId":"sc2"}""");
        Assert.Contains(sentToServer, e => e.MessageType == "Tier1GealBuiltinsResponse" && e.PayloadJson.Contains("AddTwo"));

        // Toasts with id / dismiss
        PumpServerToClient("Tier1ShowToastWithId", """{"requestId":"t1","title":"Srv","message":"Hi","severity":0,"durationMs":5000}""");
        Assert.Single(host.Toasts.ActiveToasts);
        ulong serverToastId = host.Toasts.ActiveToasts[0].Id;
        PumpServerToClient("Tier1DismissToast", $"{{\"toastId\":{serverToastId}}}");
        Assert.Empty(host.Toasts.ActiveToasts);

        // Disconnect tears down server overlay tabs, chat filters, and virtual files!
        host.NotifyDisconnected("session-ended");
        host.TickFrame();
        Assert.DoesNotContain(host.Overlay.RegisteredTabs, t => t.Descriptor.Id == "srv.panel");
        Assert.False(bridge.SimulateIncomingChat("Exile", "My SECRET whisper"));
        Assert.False(host.FileOverlayService.Exists("Metadata/Server/v.txt"));
    }

    // -------------------------------------------------------------------------
    // 9. Collectible ALC Zero-Pinning Proof for ALL New 1.6.0 Platform Features
    // -------------------------------------------------------------------------

    [Fact]
    public async Task CollectibleAlcMod_New160ServicesCodecSettingsIpcAndDynamicControlsUnloadCleanly()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"lece-160-alc-{Guid.NewGuid():N}");
        string modsRoot = Path.Combine(tempDir, "Mods");
        string modDir = Path.Combine(modsRoot, "alc160");
        Directory.CreateDirectory(modDir);
        string dllPath = Path.Combine(modDir, "Alc160Mod.dll");

        Emit160CollectibleModAssembly(dllPath, "Alc160Mod");

        try
        {
            using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
            var stockParent = bridge.RegisterSimulatedStockControl("stock_hud_root");
            using var host = new ClientHostRuntime(bridge, new ClientHostOptions
            {
                ModsRootDirectory = modsRoot,
                AutoMountMergedCache = false,
            });

            var manifest = new ClientModManifest(Id: "alc.160.test", Name: "ALC 160 Test", Version: "1.0.0", Author: "Tester", SdkVersionRange: ">=1.6.0 <2.0.0");
            LoadedClientMod loaded = host.Loader.LoadMod(manifest, modDir, dllPath);
            Assert.NotNull(loaded.LoadContext);

            // Exercise registered services & events before unload.
            Assert.True(host.Services.TryInvokeContract<string, string>("alc160.ping", "hi", out string? pong));
            Assert.Equal("alc160:hi", pong);
            host.Events.Publish("ping", "alc160.topic");
            bridge.SimulateCharEvent('A');
            host.TickFrame(0.05f);

            // Unload and verify collectible ALC GC collection (ZERO pinning!).
            ModUnloadResult unload = await host.Loader.UnloadModAsync("alc.160.test", maxGcPasses: 12);
            Assert.True(unload.WasLoaded);
            Assert.True(unload.UnloadedCleanly, $"Collectible ALC was pinned after {unload.GcPasses} GC passes!");

            // Reload state survived unload without pinning the old ALC!
            Assert.False(host.Services.TryInvokeContract<string, string>("alc160.ping", "hi", out _));
            Assert.False(host.FileOverlayService.ReadAllText("Art/UIImages1.txt")?.Contains("Alc160/Icon", StringComparison.Ordinal) ?? false);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void Emit160CollectibleModAssembly(string outputPath, string assemblyName)
    {
        var ab = new PersistedAssemblyBuilder(new AssemblyName(assemblyName), typeof(object).Assembly);
        ModuleBuilder mb = ab.DefineDynamicModule(assemblyName);

        // Emit a collectible-ALC settings/DTO class with [JsonPropertyName] + TimeSpan + HashSet<string>
        // to prove CollectibleJsonCodec's ConditionalWeakTable never pins the collectible ALC!
        TypeBuilder dtoType = mb.DefineType($"{assemblyName}.ModDto", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);
        FieldBuilder titleField = dtoType.DefineField("_title", typeof(string), FieldAttributes.Private);
        PropertyBuilder titleProp = dtoType.DefineProperty("Title", PropertyAttributes.None, typeof(string), null);
        titleProp.SetCustomAttribute(new CustomAttributeBuilder(typeof(JsonPropertyNameAttribute).GetConstructor([typeof(string)])!, ["mod_title"]));

        MethodBuilder getTitle = dtoType.DefineMethod("get_Title", MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig, typeof(string), Type.EmptyTypes);
        ILGenerator gIl = getTitle.GetILGenerator();
        gIl.Emit(OpCodes.Ldarg_0);
        gIl.Emit(OpCodes.Ldfld, titleField);
        gIl.Emit(OpCodes.Ret);

        MethodBuilder setTitle = dtoType.DefineMethod("set_Title", MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig, typeof(void), [typeof(string)]);
        ILGenerator sIl = setTitle.GetILGenerator();
        sIl.Emit(OpCodes.Ldarg_0);
        sIl.Emit(OpCodes.Ldarg_1);
        sIl.Emit(OpCodes.Stfld, titleField);
        sIl.Emit(OpCodes.Ret);

        titleProp.SetGetMethod(getTitle);
        titleProp.SetSetMethod(setTitle);

        ConstructorBuilder dtoCtor = dtoType.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes);
        ILGenerator cIl = dtoCtor.GetILGenerator();
        cIl.Emit(OpCodes.Ldarg_0);
        cIl.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
        cIl.Emit(OpCodes.Ldarg_0);
        cIl.Emit(OpCodes.Ldstr, "AlcDefault");
        cIl.Emit(OpCodes.Stfld, titleField);
        cIl.Emit(OpCodes.Ret);

        Type createdDto = dtoType.CreateType()!;

        // Emit public sealed class ModEntry : IClientMod
        TypeBuilder modType = mb.DefineType(
            $"{assemblyName}.ModEntry",
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class,
            typeof(object),
            [typeof(IClientMod)]);

        // Static helper: string PingHandler(string reqJson) => "\"alc160:hi\"";
        MethodBuilder pingMethod = modType.DefineMethod("PingHandler", MethodAttributes.Private | MethodAttributes.Static, typeof(string), [typeof(string)]);
        ILGenerator pIl = pingMethod.GetILGenerator();
        pIl.Emit(OpCodes.Ldstr, "\"alc160:hi\"");
        pIl.Emit(OpCodes.Ret);

        // Static helper: void NoopStr(string s) { }
        MethodBuilder noopStr = modType.DefineMethod("NoopStr", MethodAttributes.Private | MethodAttributes.Static, typeof(void), [typeof(string)]);
        noopStr.GetILGenerator().Emit(OpCodes.Ret);

        // Static helper: void NoopChar(CharEventArgs e) { }
        MethodBuilder noopChar = modType.DefineMethod("NoopChar", MethodAttributes.Private | MethodAttributes.Static, typeof(void), [typeof(CharEventArgs)]);
        noopChar.GetILGenerator().Emit(OpCodes.Ret);

        // Static helper: void Noop() { }
        MethodBuilder noop = modType.DefineMethod("Noop", MethodAttributes.Private | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
        noop.GetILGenerator().Emit(OpCodes.Ret);

        // Static helper: bool KeyCond() => false;
        MethodBuilder keyCond = modType.DefineMethod("KeyCond", MethodAttributes.Private | MethodAttributes.Static, typeof(bool), Type.EmptyTypes);
        ILGenerator kIl = keyCond.GetILGenerator();
        kIl.Emit(OpCodes.Ldc_I4_0);
        kIl.Emit(OpCodes.Ret);

        // Static helper: string PatchText(string s) => s;
        MethodBuilder patchText = modType.DefineMethod("PatchText", MethodAttributes.Private | MethodAttributes.Static, typeof(string), [typeof(string)]);
        ILGenerator ptIl = patchText.GetILGenerator();
        ptIl.Emit(OpCodes.Ldarg_0);
        ptIl.Emit(OpCodes.Ret);

        // Load(IClientContext ctx)
        MethodBuilder loadMethod = modType.DefineMethod(
            nameof(IClientMod.Load),
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final,
            typeof(void),
            [typeof(IClientContext)]);
        ILGenerator il = loadMethod.GetILGenerator();
        LocalBuilder dtoLocal = il.DeclareLocal(createdDto);

        // var dto = ctx.Settings.Load<ModDto>(); ctx.Settings.Save<ModDto>(dto);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(IClientContext).GetProperty(nameof(IClientContext.Settings))!.GetGetMethod()!);
        il.Emit(OpCodes.Callvirt, typeof(IModSettingsService).GetMethod(nameof(IModSettingsService.Load))!.MakeGenericMethod(createdDto));
        il.Emit(OpCodes.Stloc, dtoLocal);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(IClientContext).GetProperty(nameof(IClientContext.Settings))!.GetGetMethod()!);
        il.Emit(OpCodes.Ldloc, dtoLocal);
        il.Emit(OpCodes.Callvirt, typeof(IModSettingsService).GetMethod(nameof(IModSettingsService.Save))!.MakeGenericMethod(createdDto));

        // ctx.ReloadState.Set<ModDto>("saved", dto);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(IClientContext).GetProperty(nameof(IClientContext.ReloadState))!.GetGetMethod()!);
        il.Emit(OpCodes.Ldstr, "saved");
        il.Emit(OpCodes.Ldloc, dtoLocal);
        il.Emit(OpCodes.Callvirt, typeof(IModReloadState).GetMethod(nameof(IModReloadState.Set))!.MakeGenericMethod(createdDto));

        // ctx.Services.RegisterJsonContract("alc160.ping", PingHandler);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(IClientContext).GetProperty(nameof(IClientContext.Services))!.GetGetMethod()!);
        il.Emit(OpCodes.Ldstr, "alc160.ping");
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldftn, pingMethod);
        il.Emit(OpCodes.Newobj, typeof(Func<string, string?>).GetConstructor([typeof(object), typeof(nint)])!);
        il.Emit(OpCodes.Callvirt, typeof(IServiceRegistry).GetMethod(nameof(IServiceRegistry.RegisterJsonContract))!);
        il.Emit(OpCodes.Pop);

        // ctx.Events.Subscribe<string>(NoopStr, "alc160.topic");
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(IClientContext).GetProperty(nameof(IClientContext.Events))!.GetGetMethod()!);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldftn, noopStr);
        il.Emit(OpCodes.Newobj, typeof(Action<string>).GetConstructor([typeof(object), typeof(nint)])!);
        il.Emit(OpCodes.Ldstr, "alc160.topic");
        il.Emit(OpCodes.Callvirt, typeof(IModEventBus).GetMethod(nameof(IModEventBus.Subscribe))!.MakeGenericMethod(typeof(string)));
        il.Emit(OpCodes.Pop);

        // ctx.Scheduler.RunEvery(TimeSpan.FromMilliseconds(10), Noop);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(IClientContext).GetProperty(nameof(IClientContext.Scheduler))!.GetGetMethod()!);
        il.Emit(OpCodes.Ldc_R8, 10.0);
        il.Emit(OpCodes.Call, typeof(TimeSpan).GetMethod(nameof(TimeSpan.FromMilliseconds), [typeof(double)])!);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldftn, noop);
        il.Emit(OpCodes.Newobj, typeof(Action).GetConstructor([typeof(object), typeof(nint)])!);
        il.Emit(OpCodes.Callvirt, typeof(IModScheduler).GetMethod(nameof(IModScheduler.RunEvery))!);
        il.Emit(OpCodes.Pop);

        // ctx.Game.Files.RegisterSprite("Alc160/Icon", "Art/icon.dds", 0, 0, 0, 0, 32, 32);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(IClientContext).GetProperty(nameof(IClientContext.Game))!.GetGetMethod()!);
        il.Emit(OpCodes.Callvirt, typeof(IGameServices).GetProperty(nameof(IGameServices.Files))!.GetGetMethod()!);
        il.Emit(OpCodes.Ldstr, "Alc160/Icon");
        il.Emit(OpCodes.Ldstr, "Art/icon.dds");
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldc_I4, 32);
        il.Emit(OpCodes.Ldc_I4, 32);
        il.Emit(OpCodes.Callvirt, typeof(IFileOverlayService).GetMethod(nameof(IFileOverlayService.RegisterSprite))!);
        il.Emit(OpCodes.Pop);

        // ctx.Game.Files.RegisterTextPatch("Metadata/UI/Test.ui", PatchText, 0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(IClientContext).GetProperty(nameof(IClientContext.Game))!.GetGetMethod()!);
        il.Emit(OpCodes.Callvirt, typeof(IGameServices).GetProperty(nameof(IGameServices.Files))!.GetGetMethod()!);
        il.Emit(OpCodes.Ldstr, "Metadata/UI/Test.ui");
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldftn, patchText);
        il.Emit(OpCodes.Newobj, typeof(Func<string, string>).GetConstructor([typeof(object), typeof(nint)])!);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, typeof(IFileOverlayService).GetMethod(nameof(IFileOverlayService.RegisterTextPatch))!);
        il.Emit(OpCodes.Pop);

        // ctx.Game.Input.OnChar(NoopChar, 0, false);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(IClientContext).GetProperty(nameof(IClientContext.Game))!.GetGetMethod()!);
        il.Emit(OpCodes.Callvirt, typeof(IGameServices).GetProperty(nameof(IGameServices.Input))!.GetGetMethod()!);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldftn, noopChar);
        il.Emit(OpCodes.Newobj, typeof(Action<CharEventArgs>).GetConstructor([typeof(object), typeof(nint)])!);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, typeof(IInputService).GetMethod(nameof(IInputService.OnChar))!);
        il.Emit(OpCodes.Pop);

        // ctx.Game.Input.Keybinds.Register("alc160.kb", "ALC KB", KeyChord.FromKey('Y', KeyModifiers.Control), KeyCond, false);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(IClientContext).GetProperty(nameof(IClientContext.Game))!.GetGetMethod()!);
        il.Emit(OpCodes.Callvirt, typeof(IGameServices).GetProperty(nameof(IGameServices.Input))!.GetGetMethod()!);
        il.Emit(OpCodes.Callvirt, typeof(IInputService).GetProperty(nameof(IInputService.Keybinds))!.GetGetMethod()!);
        il.Emit(OpCodes.Ldstr, "alc160.kb");
        il.Emit(OpCodes.Ldstr, "ALC KB");
        il.Emit(OpCodes.Ldc_I4, (int)'Y');
        il.Emit(OpCodes.Ldc_I4, (int)KeyModifiers.Control);
        il.Emit(OpCodes.Call, typeof(KeyChord).GetMethod(nameof(KeyChord.FromKey))!);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldftn, keyCond);
        il.Emit(OpCodes.Newobj, typeof(Func<bool>).GetConstructor([typeof(object), typeof(nint)])!);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Callvirt, typeof(IKeybindRegistry).GetMethod(
            nameof(IKeybindRegistry.Register),
            [typeof(string), typeof(string), typeof(KeyChord), typeof(Func<bool>), typeof(bool)])!);
        il.Emit(OpCodes.Pop);

        // Stock-parented dynamic IButton with Clicked handler -> destroyed & native subscriptions cleaned on unload!
        LocalBuilder rootCtrl = il.DeclareLocal(typeof(IUiControl));
        LocalBuilder dynBtn = il.DeclareLocal(typeof(IButton));
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(IClientContext).GetProperty(nameof(IClientContext.Game))!.GetGetMethod()!);
        il.Emit(OpCodes.Callvirt, typeof(IGameServices).GetProperty(nameof(IGameServices.Ui))!.GetGetMethod()!);
        il.Emit(OpCodes.Callvirt, typeof(IUiService).GetMethod(nameof(IUiService.GetRootControl))!);
        il.Emit(OpCodes.Stloc, rootCtrl);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, typeof(IClientContext).GetProperty(nameof(IClientContext.Game))!.GetGetMethod()!);
        il.Emit(OpCodes.Callvirt, typeof(IGameServices).GetProperty(nameof(IGameServices.Ui))!.GetGetMethod()!);
        il.Emit(OpCodes.Ldloc, rootCtrl);
        il.Emit(OpCodes.Ldstr, "Dynamic");
        il.Emit(OpCodes.Ldstr, "alc160_btn");
        il.Emit(OpCodes.Callvirt, typeof(IUiService).GetMethod(nameof(IUiService.CreateButton))!);
        il.Emit(OpCodes.Stloc, dynBtn);

        il.Emit(OpCodes.Ldloc, dynBtn);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldftn, noop);
        il.Emit(OpCodes.Newobj, typeof(Action).GetConstructor([typeof(object), typeof(nint)])!);
        il.Emit(OpCodes.Callvirt, typeof(IButton).GetEvent(nameof(IButton.Clicked))!.GetAddMethod()!);

        il.Emit(OpCodes.Ret);

        // Unload()
        MethodBuilder unloadMethod = modType.DefineMethod(
            nameof(IClientMod.Unload),
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final,
            typeof(void),
            Type.EmptyTypes);
        unloadMethod.GetILGenerator().Emit(OpCodes.Ret);

        modType.CreateType();
        ab.Save(outputPath);
    }

    private sealed class ImmutableNullAndJsonCtorDto
    {
        public ImmutableArray<int> Items { get; set; }
        public string Tag { get; set; } = string.Empty;
        public bool UsedJsonConstructor { get; }

        public ImmutableNullAndJsonCtorDto()
        {
            UsedJsonConstructor = false;
        }

        [JsonConstructor]
        public ImmutableNullAndJsonCtorDto(ImmutableArray<int> items, string tag)
        {
            Items = items;
            Tag = tag;
            UsedJsonConstructor = true;
        }
    }

    private sealed class RpcCleanupTestMod : IClientMod
    {
        public Task<string>? PendingRpc { get; private set; }

        public void Load(IClientContext context)
        {
            PendingRpc = context.Net.RequestAsync<string, string>("ping", timeout: TimeSpan.FromSeconds(30));
        }
    }

    private sealed class ReentrantSchemaSettings
    {
        public bool Enabled { get; set; } = true;
        public int Threshold { get; set; } = 42;
    }

    [Fact]
    public async Task Regression64_ImmutableArrayNullJsonConstructorRpcUnloadDatSmallColsAndSettingsLockHygiene()
    {
        // 1. CollectibleJsonCodec: null ImmutableArray<T> returns ImmutableArray<T>.Empty (no NRE)
        //    AND explicit [JsonConstructor] takes precedence over a parameterless constructor!
        ImmutableNullAndJsonCtorDto? dto = CollectibleJsonCodec.Deserialize<ImmutableNullAndJsonCtorDto>(
            """{"items": null, "tag": "alpha"}""");
        Assert.NotNull(dto);
        Assert.True(dto!.UsedJsonConstructor);
        Assert.True(dto.Items.IsEmpty);
        Assert.Equal("alpha", dto.Tag);

        // 2. ClientNetChannel RPC subscriptions (__rpc_resp:*) and in-flight RPCs clean up cleanly on mod unload!
        using var bridge = new SimulatedNativeBridge();
        using var runtime = new ClientHostRuntime(bridge);
        var rpcMod = new RpcCleanupTestMod();
        runtime.Loader.LoadInProcessMod(new ClientModManifest("rpc-cleanup-mod", "RPC Cleanup", "1.0.0"), rpcMod);

        Assert.NotNull(rpcMod.PendingRpc);
        Assert.True(runtime.Router.GetSubscriptionCount("rpc-cleanup-mod", "__rpc_resp:") > 0);

        await runtime.Loader.UnloadModAsync("rpc-cleanup-mod");
        Assert.Equal(0, runtime.Router.GetSubscriptionCount("rpc-cleanup-mod", "__rpc_resp:"));
        await Assert.ThrowsAsync<TaskCanceledException>(async () => await rpcMod.PendingRpc!);

        // 3. DatTableService.TryReadInt32Interval handles < 4-byte columns (e.g., 1B Bool) without ArgumentOutOfRangeException!
        DatTableSchemaInfo? statsSchema = runtime.DatTables.GetSchema("Stats");
        Assert.NotNull(statsSchema);
        DatColumnInfo boolCol = Assert.Single(statsSchema!.Columns.Where(c => !c.IsArray && !c.IsInterval && c.Size == 1).Take(1));
        byte[] datBytes = new byte[4 + statsSchema.RowStride + 8];
        BitConverter.GetBytes(1u).CopyTo(datBytes, 0); // 1 row
        datBytes[4 + boolCol.Offset] = 1;
        for (int i = 0; i < 8; i++) datBytes[4 + statsSchema.RowStride + i] = 0xBB; // 0xBB sentinel

        using IDisposable datReg = runtime.FileOverlayService.RegisterVirtualFile("Data/Stats.datc64", datBytes);
        IDatTable? statsTable = runtime.DatTables.GetTable("Stats");
        Assert.NotNull(statsTable);
        Assert.Equal((1, 1), statsTable!.Rows[0].GetInt32Interval(boolCol.Name));

        // 4. ModSettingsService invokes onSchemaAvailable OUTSIDE _gate (re-entering from another thread cannot deadlock!).
        string tempRoot = Path.Combine(Path.GetTempPath(), $"lece-settings-lock-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            ModSettingsService? svc = null;
            bool callbackRan = false;
            bool crossThreadReadOk = false;
            svc = new ModSettingsService(
                "lock-hygiene-mod",
                "Lock Hygiene",
                tempRoot,
                Path.Combine(tempRoot, ".data"),
                onSchemaAvailable: () =>
                {
                    callbackRan = true;
                    // Acquire _gate on a worker thread and wait synchronously: would deadlock if _gate were held!
                    Task t = Task.Run(() =>
                    {
                        ModSettingsSchema? s = svc!.Schema;
                        crossThreadReadOk = s is not null && s.Fields.Count == 2;
                    });
                    Assert.True(t.Wait(TimeSpan.FromSeconds(5)), "Deadlock detected: onSchemaAvailable was invoked while holding _gate.");
                });

            ReentrantSchemaSettings loaded = svc.Load<ReentrantSchemaSettings>();
            Assert.True(loaded.Enabled);
            Assert.True(callbackRan);
            Assert.True(crossThreadReadOk);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ScreensService_PreTickHudTopRightMount_DoesNotDoubleMountOrUseAfterFreeAcrossZonesAndDisconnect()
    {
        using var bridge = new SimulatedNativeBridge { EnableSimulatedNativeUi = true };
        using var host = new ClientHostRuntime(bridge);

        // 1. Mod registers a HudTopRight button at Login screen before InGameUI exists (like LootTools).
        int btnMounted = 0;
        int btnUnmounted = 0;
        using ISlotAttachment hudBtn = host.Screens.RegisterSlotButton(
            ScreenSlot.HudTopRight,
            "loot_magnet",
            "Magnet",
            () => { });
        hudBtn.Mounted += _ => btnMounted++;
        hudBtn.Unmounted += () => btnUnmounted++;
        Assert.False(hudBtn.IsAttached);

        // 2. Native engine creates InGameUI #1; BEFORE ScreensService.Tick() runs, an engine callback
        //    (e.g. ItemFilterLoaded) calls Toasts.Show(), which triggers RegisterSlot -> SyncSlotAttachments(HudTopRight).
        var hud1 = bridge.RegisterSimulatedStockControl("InGameUI_1");
        bridge.SimulatedPreGameScreen = PreGameScreen.InGame;
        bridge.SimulatedInGameUiHandle = hud1.Handle;
        bridge.SetSimulatedPanelHandle(GamePanel.Hud, hud1.Handle);

        host.Toasts.Show("Item Filter", "Loaded filter", ToastSeverity.Info, TimeSpan.FromSeconds(30));

        Assert.True(hudBtn.IsAttached);
        Assert.NotNull(host.Toasts.OverlayControl);
        Assert.Equal(1, btnMounted);
        Assert.Equal(0, btnUnmounted);
        nint btnHandle1 = hudBtn.Control!.NativeHandle;
        nint toastHandle1 = host.Toasts.OverlayControl!.NativeHandle;
        Assert.Equal(2, bridge.GetNativeUiChildren(hud1.Handle).Count);

        // 3. First ScreensService.Tick() after world entry MUST NOT invalidate or double-mount live hud1 controls!
        host.TickFrame();

        Assert.True(hudBtn.IsAttached);
        Assert.Equal(1, btnMounted);
        Assert.Equal(0, btnUnmounted);
        Assert.Equal(btnHandle1, hudBtn.Control!.NativeHandle);
        Assert.Equal(toastHandle1, host.Toasts.OverlayControl!.NativeHandle);
        Assert.Equal(2, bridge.GetNativeUiChildren(hud1.Handle).Count);

        // 4. Showing a second toast resizes the existing HudTopRight toast slot in place without destroying/reloading it.
        host.Toasts.Show("Loot Tools", "Second toast", ToastSeverity.Success, TimeSpan.FromSeconds(30));
        Assert.Equal(toastHandle1, host.Toasts.OverlayControl!.NativeHandle);
        Assert.Equal(2, bridge.GetNativeUiChildren(hud1.Handle).Count);
        Assert.DoesNotContain(toastHandle1, bridge.DestroyedNativeUiHandles);

        // 5. Zone transition (hud1 -> hud2): callback triggers SyncSlotAttachments BEFORE Tick().
        //    Old hud1 controls must be invalidated with destroyNative:false (no UAF), and hud2 mounted ONCE.
        var hud2 = bridge.RegisterSimulatedStockControl("InGameUI_2");
        bridge.SimulatedInGameUiHandle = hud2.Handle;
        bridge.SetSimulatedPanelHandle(GamePanel.Hud, hud2.Handle);

        host.Toasts.Show("Zone B", "Entered new zone", ToastSeverity.Info, TimeSpan.FromSeconds(30));

        Assert.True(hudBtn.IsAttached);
        Assert.Equal(2, btnMounted);
        Assert.Equal(1, btnUnmounted);
        nint btnHandle2 = hudBtn.Control!.NativeHandle;
        nint toastHandle2 = host.Toasts.OverlayControl!.NativeHandle;
        Assert.NotEqual(btnHandle1, btnHandle2);
        Assert.NotEqual(toastHandle1, toastHandle2);
        Assert.DoesNotContain(btnHandle1, bridge.DestroyedNativeUiHandles);
        Assert.DoesNotContain(toastHandle1, bridge.DestroyedNativeUiHandles);
        Assert.Equal(2, bridge.GetNativeUiChildren(hud2.Handle).Count);

        // Subsequent TickFrame on hud2 must keep the exact same mounted controls without remounting.
        host.TickFrame();
        Assert.Equal(2, btnMounted);
        Assert.Equal(1, btnUnmounted);
        Assert.Equal(btnHandle2, hudBtn.Control!.NativeHandle);
        Assert.Equal(toastHandle2, host.Toasts.OverlayControl!.NativeHandle);
        Assert.Equal(2, bridge.GetNativeUiChildren(hud2.Handle).Count);

        // 6. Same-height pre-Tick() zone transition (hud2 -> hud3) while ActiveToasts is already capped at MaxVisibleToasts:
        //    Toasts.Show() queues a new toast without changing desiredHeight; EnsureOverlayMounted must still sync InGameUI
        //    so SyncOverlayVisuals() writes to fresh hud3 controls instead of stale hud2 pointers.
        host.Toasts.MaxVisibleToasts = host.Toasts.ActiveToasts.Count;
        var hud3 = bridge.RegisterSimulatedStockControl("InGameUI_3");
        bridge.SimulatedInGameUiHandle = hud3.Handle;
        bridge.SetSimulatedPanelHandle(GamePanel.Hud, hud3.Handle);

        host.Toasts.Show("Zone C", "Queued same-height toast", ToastSeverity.Info, TimeSpan.FromSeconds(30));

        Assert.True(hudBtn.IsAttached);
        Assert.Equal(3, btnMounted);
        Assert.Equal(2, btnUnmounted);
        nint btnHandle3 = hudBtn.Control!.NativeHandle;
        nint toastHandle3 = host.Toasts.OverlayControl!.NativeHandle;
        Assert.NotEqual(btnHandle2, btnHandle3);
        Assert.NotEqual(toastHandle2, toastHandle3);
        Assert.DoesNotContain(btnHandle2, bridge.DestroyedNativeUiHandles);
        Assert.DoesNotContain(toastHandle2, bridge.DestroyedNativeUiHandles);
        Assert.Equal(2, bridge.GetNativeUiChildren(hud3.Handle).Count);

        host.TickFrame();
        Assert.Equal(3, btnMounted);
        Assert.Equal(2, btnUnmounted);
        Assert.Equal(btnHandle3, hudBtn.Control!.NativeHandle);
        Assert.Equal(toastHandle3, host.Toasts.OverlayControl!.NativeHandle);

        // 7. Logout tears down InGameUI (handle -> 0) and fires Disconnect BEFORE Tick().
        //    Toast teardown must NOT call native destroy on already-freed hud3 control.
        bridge.SimulatedPreGameScreen = PreGameScreen.Login;
        bridge.SimulatedInGameUiHandle = nint.Zero;
        bridge.SetSimulatedPanelHandle(GamePanel.Hud, nint.Zero);

        host.NotifyDisconnected("logout");
        Assert.Null(host.Toasts.OverlayControl);
        Assert.DoesNotContain(toastHandle3, bridge.DestroyedNativeUiHandles);

        host.TickFrame();
        Assert.False(hudBtn.IsAttached);
        Assert.Equal(3, btnUnmounted);
        Assert.DoesNotContain(btnHandle3, bridge.DestroyedNativeUiHandles);
    }
}

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Engine;
using LocalExile.Client.Sdk.Extend;
using LocalExile.Client.Sdk.Protocol;
using LocalExile.Client.ServerBridge;
using LocalExile.Client.ServerBridge.Lite;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class ServerBridge160Tests
{
    private const string ConnId = "player-sb160-conn";
    private static readonly string[] SampleGealBuiltins = ["PlaySound", "SpawnEffect"];

    private sealed class FakePlayer(string id)
    {
        public string Id { get; } = id;
        public bool Closed { get; set; }
    }

    private sealed record RpcPing(int Seq, string Message);
    private sealed record RpcPong(int Seq, string Reply);
    private sealed record LargeBlobMsg(string Tag, byte[] Data);

    private enum SampleColor { Red = 1, Green = 2, Blue = 3 }

    private sealed record ComplexLiteDto(
        [property: JsonPropertyName("custom_name")] string Name,
        SampleColor Color,
        TimeSpan Elapsed,
        Uri Endpoint,
        Guid Id,
        byte[] Bytes,
        HashSet<string> Tags,
        ImmutableArray<int> Scores,
        Dictionary<int, string> Lookup,
        [property: JsonIgnore] string Secret = "hidden",
        int OptionalWithDefault = 42);

    /// <summary>
    /// Full-duplex wire simulator with chunking/reassembly supporting both <c>HostRuleset</c> and <c>ChatFallback</c>,
    /// allowing deterministic testing of every ServerBridge 1.6.0 wire message, chunking, and RPC contract.
    /// </summary>
    private sealed class WirePeerHarness : IDisposable
    {
        private readonly ServerBridgeChunkReassembler _clientReassembler;
        private readonly List<(ushort Opcode, byte[] Payload)> _sentPackets = [];
        private readonly List<string> _sentChatLines = [];
        private readonly List<ModEnvelope> _receivedByClient = [];
        private uint _clientTransferId;
        private long _clientSeq;

        public ClientBridgeHost Host { get; }
        public IClientSession Session { get; }
        public NetTransportKind Transport { get; }
        public List<(ushort Opcode, byte[] Payload)> SentPackets => _sentPackets;
        public List<string> SentChatLines => _sentChatLines;
        public List<ModEnvelope> ReceivedByClient => _receivedByClient;
        public Func<ModEnvelope, Task>? OnClientEnvelopeReceived { get; set; }
        public bool ReverseIncomingChunks { get; set; }

        public WirePeerHarness(
            NetTransportKind transport = NetTransportKind.HostRuleset,
            ClientBridgeOptions? options = null)
        {
            Transport = transport;
            ClientBridgeOptions opts = options ?? new ClientBridgeOptions
            {
                DefaultTransport = transport,
                HostRulesetId = IRulesetRegistry.DefaultHostChannelRulesetId,
            };

            _clientReassembler = new ServerBridgeChunkReassembler(opts.MaxReassembledEnvelopeBytes);
            var sink = new CapturingSink(this);
            Host = new ClientBridgeHost(sink, opts);
            Session = Host.For(ConnId);
        }

        public async Task SendFromClientAsync<T>(string channel, T payload, string? messageType = null)
        {
            ModEnvelope env = MessageCodec.CreateTypedEnvelope(channel, payload, messageType, Interlocked.Increment(ref _clientSeq));
            await SendRawEnvelopeFromClientAsync(env);
        }

        public async Task SendRawEnvelopeFromClientAsync(ModEnvelope env)
        {
            byte[] encoded = MessageCodec.EncodeEnvelope(env);
            if (Transport == NetTransportKind.ChatFallback)
            {
                if (encoded.Length <= Host.Options.MaxChatChunkPayloadBytes)
                {
                    await Host.HandleIncomingChatCommandAsync(ConnId, MessageCodec.EncodeClientChatEnvelope(env));
                    return;
                }

                byte[][] chatChunks = ServerBridgeChunkCodec.SplitEnvelopeBytes(encoded, ++_clientTransferId, Host.Options.MaxChatChunkPayloadBytes);
                if (ReverseIncomingChunks)
                {
                    Array.Reverse(chatChunks);
                }

                foreach (byte[] chunk in chatChunks)
                {
                    await Host.HandleIncomingChatCommandAsync(ConnId, ServerBridgeChunkCodec.EncodeClientChatChunk(chunk));
                }

                return;
            }

            if (encoded.Length <= MessageCodec.MaxRulesetPayloadBytes)
            {
                byte[] body = MessageCodec.EncodeRulesetBody(Host.Options.HostRulesetId, encoded);
                await Host.HandleIncomingPacketAsync(ConnId, IOpcodeRegistry.ClientRulesetOpcode, body);
                return;
            }

            byte[][] chunks = ServerBridgeChunkCodec.SplitEnvelopeBytes(encoded, ++_clientTransferId, Host.Options.MaxRulesetChunkPayloadBytes);
            if (ReverseIncomingChunks)
            {
                Array.Reverse(chunks);
            }

            foreach (byte[] chunk in chunks)
            {
                byte[] body = MessageCodec.EncodeRulesetBody(Host.Options.HostRulesetId, chunk);
                await Host.HandleIncomingPacketAsync(ConnId, IOpcodeRegistry.ClientRulesetOpcode, body);
            }
        }

        public Task CompleteHandshakeAsync()
        {
            var hs = new ClientHandshake(
                ExtenderVersion: "1.6.0",
                SdkVersion: "1.6.0",
                Build: ClientBuildId.Build3293d,
                BuildVersion: "3.29.3d",
                ProtocolVersion: 1,
                InstalledMods: [new InstalledClientModInfo("test.mod", "1.0.0", "abc123")],
                Capabilities: ["transport.chunking", "rpc.correlation", "overlay.imgui"]);
            return SendFromClientAsync(MessageCodec.SystemChannel, hs);
        }

        private async Task HandleServerPacketAsync(ushort opcode, ReadOnlyMemory<byte> payload)
        {
            _sentPackets.Add((opcode, payload.ToArray()));
            if (opcode != IOpcodeRegistry.ServerRulesetOpcode ||
                !MessageCodec.TryDecodeRulesetBody(payload, out byte rulesetId, out ReadOnlyMemory<byte> inner) ||
                rulesetId != Host.Options.HostRulesetId)
            {
                return;
            }

            if (ServerBridgeChunkCodec.IsChunkFrame(inner.Span))
            {
                if (!_clientReassembler.TryFeedChunk(inner, out byte[]? reassembled) || reassembled is null)
                {
                    return;
                }

                inner = reassembled;
            }

            ModEnvelope env = MessageCodec.DecodeEnvelope(inner.Span);
            _receivedByClient.Add(env);
            if (OnClientEnvelopeReceived is { } cb)
            {
                await cb(env);
            }
        }

        private async Task HandleServerChatAsync(string text)
        {
            _sentChatLines.Add(text);
            ModEnvelope? env;
            if (!MessageCodec.TryDecodeServerChatEnvelope(text, out env) || env is null)
            {
                if (!ServerBridgeChunkCodec.TryDecodeServerChatChunk(text, out byte[] chunkFrame) ||
                    !_clientReassembler.TryFeedChunk(chunkFrame, out byte[]? reassembled) ||
                    reassembled is null)
                {
                    return;
                }

                env = MessageCodec.DecodeEnvelope(reassembled);
            }

            _receivedByClient.Add(env);
            if (OnClientEnvelopeReceived is { } cb)
            {
                await cb(env);
            }
        }

        public void Dispose() => Host.Dispose();

        private sealed class CapturingSink(WirePeerHarness owner) : IGatewayPacketSink
        {
            public Task SendPacketAsync(string connectionId, ushort opcode, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) =>
                owner.HandleServerPacketAsync(opcode, payload);

            public Task SendChatReplyAsync(string connectionId, string text, CancellationToken cancellationToken = default) =>
                owner.HandleServerChatAsync(text);
        }
    }

    // =========================================================================
    // 1. ServerBridgeLite — Zero-Dependency Source, ALC Unload, Bus & Interop
    // =========================================================================

    [Fact]
    public void ServerBridgeLite_SourceExport_IsZeroDependencyAndSupportsNamespaceAndVisibilityRewrite()
    {
        string internalSource = ServerBridgeLiteSource.GetSource("LocalExile.Mods.DeathRecap", makeInternal: true);
        Assert.Contains("namespace LocalExile.Mods.DeathRecap;", internalSource, StringComparison.Ordinal);
        Assert.Contains("using System;", internalSource, StringComparison.Ordinal);
        Assert.Contains("internal sealed class ServerBridgeLite<TClient>", internalSource, StringComparison.Ordinal);
        Assert.Contains("internal static class LiteJsonCodec", internalSource, StringComparison.Ordinal);
        Assert.Contains("internal static class LiteWireCodec", internalSource, StringComparison.Ordinal);

        // Strict zero-dependency & zero-STJ-caching invariants
        Assert.DoesNotContain("LocalExile.Client.Sdk", internalSource, StringComparison.Ordinal);
        Assert.DoesNotContain("LocalExile.Client.ServerBridge", internalSource, StringComparison.Ordinal);
        Assert.DoesNotContain("JsonSerializer.", internalSource, StringComparison.Ordinal);

        string publicSource = ServerBridgeLiteSource.GetSource(targetNamespace: null, makeInternal: false);
        Assert.Contains("namespace LocalExile.Client.ServerBridge.Lite;", publicSource, StringComparison.Ordinal);
        Assert.Contains("public sealed class ServerBridgeLite<TClient>", publicSource, StringComparison.Ordinal);

        string tempPath = Path.Combine(Path.GetTempPath(), $"lece-lite-export-{Guid.NewGuid():N}", "ServerBridgeLite.cs");
        try
        {
            ServerBridgeLiteSource.WriteToFile(tempPath, "LocalExile.Mods.Idols", makeInternal: true);
            Assert.True(File.Exists(tempPath));
            string written = File.ReadAllText(tempPath);
            Assert.Contains("namespace LocalExile.Mods.Idols;", written, StringComparison.Ordinal);
        }
        finally
        {
            string? dir = Path.GetDirectoryName(tempPath);
            if (dir is not null && Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void ServerBridgeLite_JsonCodec_RoundTripsComplexTypesAndAttributes()
    {
        var original = new ComplexLiteDto(
            Name: "Exalted",
            Color: SampleColor.Blue,
            Elapsed: TimeSpan.FromSeconds(12.5),
            Endpoint: new Uri("https://example.local/poe"),
            Id: Guid.NewGuid(),
            Bytes: [1, 2, 3, 250, 255],
            Tags: ["currency", "rare"],
            Scores: [10, 20, 30],
            Lookup: new Dictionary<int, string> { [1] = "one", [2] = "two" },
            Secret: "must-not-serialize");

        string json = LiteJsonCodec.Serialize(original);
        Assert.Contains("\"custom_name\":\"Exalted\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("must-not-serialize", json, StringComparison.Ordinal);

        ComplexLiteDto? roundTripped = LiteJsonCodec.Deserialize<ComplexLiteDto>(json);
        Assert.NotNull(roundTripped);
        Assert.Equal("Exalted", roundTripped!.Name);
        Assert.Equal(SampleColor.Blue, roundTripped.Color);
        Assert.Equal(TimeSpan.FromSeconds(12.5), roundTripped.Elapsed);
        Assert.Equal(original.Endpoint, roundTripped.Endpoint);
        Assert.Equal(original.Id, roundTripped.Id);
        Assert.Equal(original.Bytes, roundTripped.Bytes);
        Assert.True(roundTripped.Tags.SetEquals(["currency", "rare"]));
        Assert.Equal([10, 20, 30], roundTripped.Scores.ToArray());
        Assert.Equal("two", roundTripped.Lookup[2]);
        Assert.Equal("hidden", roundTripped.Secret);
        Assert.Equal(42, roundTripped.OptionalWithDefault);

        // String enum deserialization also works
        string stringEnumJson = json.Replace("\"color\":3", "\"color\":\"Green\"", StringComparison.Ordinal);
        ComplexLiteDto? parsedStrEnum = LiteJsonCodec.Deserialize<ComplexLiteDto>(stringEnumJson);
        Assert.Equal(SampleColor.Green, parsedStrEnum!.Color);
    }

    [Fact]
    public void ServerBridgeLite_CollectibleAlc_ZeroStjPinning_UnloadsCleanly()
    {
        WeakReference alcRef = RunCollectibleAlcLiteRoundTrip();

        for (int i = 0; i < 16 && alcRef.IsAlive; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        Assert.False(alcRef.IsAlive, "Collectible ALC was pinned after LiteJsonCodec / ServerBridgeLite serialization!");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference RunCollectibleAlcLiteRoundTrip()
    {
        var ab = new PersistedAssemblyBuilder(new AssemblyName($"LiteCollectibleTest_{Guid.NewGuid():N}"), typeof(object).Assembly);
        ModuleBuilder mb = ab.DefineDynamicModule("Main");
        TypeBuilder tb = mb.DefineType("DynamicModMessage", TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class);

        FieldBuilder nameField = tb.DefineField("_name", typeof(string), FieldAttributes.Private);
        PropertyBuilder nameProp = tb.DefineProperty("Name", PropertyAttributes.None, typeof(string), null);
        MethodBuilder getter = tb.DefineMethod("get_Name", MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig, typeof(string), Type.EmptyTypes);
        ILGenerator getIl = getter.GetILGenerator();
        getIl.Emit(OpCodes.Ldarg_0);
        getIl.Emit(OpCodes.Ldfld, nameField);
        getIl.Emit(OpCodes.Ret);
        MethodBuilder setter = tb.DefineMethod("set_Name", MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig, null, [typeof(string)]);
        ILGenerator setIl = setter.GetILGenerator();
        setIl.Emit(OpCodes.Ldarg_0);
        setIl.Emit(OpCodes.Ldarg_1);
        setIl.Emit(OpCodes.Stfld, nameField);
        setIl.Emit(OpCodes.Ret);
        nameProp.SetGetMethod(getter);
        nameProp.SetSetMethod(setter);
        tb.CreateType();

        using var peStream = new MemoryStream();
        ab.Save(peStream);
        peStream.Position = 0;

        var alc = new AssemblyLoadContext("LiteCollectibleProbe", isCollectible: true);
        var weakRef = new WeakReference(alc, trackResurrection: true);
        try
        {
            Assembly loaded = alc.LoadFromStream(peStream);
            Type dynType = loaded.GetType("DynamicModMessage")!;
            object instance = Activator.CreateInstance(dynType)!;
            dynType.GetProperty("Name")!.SetValue(instance, "zero-pin");

            string json = LiteJsonCodec.Serialize(instance, dynType);
            Assert.Equal("{\"name\":\"zero-pin\"}", json);

            object? restored = LiteJsonCodec.Deserialize(json, dynType);
            Assert.NotNull(restored);
            Assert.Equal("zero-pin", dynType.GetProperty("Name")!.GetValue(restored));
        }
        finally
        {
            alc.Unload();
        }

        return weakRef;
    }

    [Fact]
    public async Task ServerBridgeLite_InteropWithClientHost_DedupesHandshakesHydratesAndHandlesTypedRpcAndChunking()
    {
        string busKey = $"Test.LiteBus.{Guid.NewGuid():N}";
        string tempDir = Path.Combine(Path.GetTempPath(), $"lece-lite-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            using var simBridge = new SimulatedNativeBridge(ClientBuildId.Build3293d);
            using var clientHost = new ClientHostRuntime(simBridge, new ClientHostOptions
            {
                TransportKind = NetTransportKind.HostRuleset,
                HostRulesetId = LiteWireCodec.DefaultHostRulesetId,
                KeybindsPath = Path.Combine(tempDir, "keybinds.json"),
            });
            clientHost.Start();

            var player = new FakePlayer("conn-lite-1");
            int serverHandshakeCount = 0;
            var sentServerPackets = new List<byte[]>();

            Task SendToClient(FakePlayer p, byte[] fullPacket, string _)
            {
                sentServerPackets.Add(fullPacket);
                ushort opcode = BinaryPrimitives.ReadUInt16BigEndian(fullPacket.AsSpan(0, 2));
                if (opcode == LiteWireCodec.ServerRulesetOpcode &&
                    LiteWireCodec.TryDecodeRulesetBody(fullPacket.AsMemory(2), out byte rid, out ReadOnlyMemory<byte> inner))
                {
                    if (LiteWireCodec.TryDecodeEnvelope(inner.Span, out LiteEnvelope? env) &&
                        env is { Channel: LiteWireCodec.SystemChannel, MessageType: LiteWireCodec.ServerHandshakeType })
                    {
                        serverHandshakeCount++;
                    }

                    simBridge.SimulateIncomingRulesetPacket(rid, inner);
                }

                return Task.CompletedTask;
            }

            using var modA = new ServerBridgeLite<FakePlayer>(
                new LiteBridgeOptions { Channel = "deathrecap", ClientModId = "deathrecap", GatewayBusDomainKey = busKey },
                SendToClient,
                isClientClosed: p => p.Closed,
                getConnectionKey: p => p.Id);

            using var modB = new ServerBridgeLite<FakePlayer>(
                new LiteBridgeOptions { Channel = "idols", ClientModId = "idols", GatewayBusDomainKey = busKey },
                SendToClient,
                isClientClosed: p => p.Closed,
                getConnectionKey: p => p.Id);

            int modAReady = 0;
            int modBReady = 0;
            modA.OnClientReady((_, _) => modAReady++);
            modB.OnClientReady((_, _) => modBReady++);

            var modAReceived = new List<RpcPing>();
            modA.On<RpcPing>((_, msg) => modAReceived.Add(msg));
            modA.OnRequest<RpcPing, RpcPong>((_, req) => new RpcPong(req.Seq, $"lite-echo:{req.Message}"));

            simBridge.OnOutgoingRulesetPacket = (rulesetId, innerPayload) =>
            {
                byte[] fullPacket = LiteWireCodec.EncodeFullRulesetPacket(LiteWireCodec.ClientRulesetOpcode, rulesetId, innerPayload.Span);
                // Simulate LocalExile GameEvents.Packet(0x02CA) fan-out across two separate mods!
                bool handledA = modA.TryHandleRulesetActionAsync(player, fullPacket).GetAwaiter().GetResult();
                if (!handledA)
                {
                    _ = modB.TryHandleRulesetActionAsync(player, fullPacket).GetAwaiter().GetResult();
                }
            };

            // 1. Handshake fans out to BOTH lite mods, but emits ONLY ONE ServerHandshake!
            clientHost.SendHandshake();
            Assert.Equal(1, serverHandshakeCount);
            Assert.Equal(1, modAReady);
            Assert.Equal(1, modBReady);
            Assert.True(modA.IsClientReady(player));
            Assert.True(modB.IsClientReady(player));
            Assert.NotNull(clientHost.LastServerHandshake);

            // 2. Third lite mod loaded AFTER handshake immediately hydrates from shared GatewayBus cache!
            using var hotReloadedMod = new ServerBridgeLite<FakePlayer>(
                new LiteBridgeOptions { Channel = "stashqol", GatewayBusDomainKey = busKey },
                SendToClient,
                getConnectionKey: p => p.Id);
            Assert.True(hotReloadedMod.IsClientReady(player));
            Assert.Equal("3.29.3d", hotReloadedMod.GetHandshake(player)?.BuildVersion);

            // 3. Typed C->S and S->C message on modA channel
            INetChannel clientDeathRecap = clientHost.Router.CreateChannel("deathrecap");
            var clientReceived = new List<RpcPong>();
            using IDisposable clientSub = clientDeathRecap.On<RpcPong>(p => clientReceived.Add(p));

            clientDeathRecap.Send(new RpcPing(7, "hello-lite"));
            Assert.Single(modAReceived);
            Assert.Equal((7, "hello-lite"), (modAReceived[0].Seq, modAReceived[0].Message));

            await modA.SendAsync(player, new RpcPong(7, "welcome"));
            Assert.Single(clientReceived);
            Assert.Equal("welcome", clientReceived[0].Reply);

            // 4. Reconnect after Remove(player) emits a fresh ServerHandshake (not stuck in dedupe cache!)
            modA.Remove(player);
            modB.Remove(player);
            clientHost.SendHandshake();
            Assert.Equal(2, serverHandshakeCount);

            // 5. Coexistence with full ClientBridgeHost attached to GatewayBridgeBus:
            //    lite mods suppress their ServerHandshake so full bus emits the single deduplicated reply!
            int fullBusHandshakes = 0;
            var fullSink = new DelegateGatewaySink(
                (connId, opcode, payload) =>
                {
                    if (opcode == IOpcodeRegistry.ServerRulesetOpcode &&
                        MessageCodec.TryDecodeRulesetBody(payload, out _, out ReadOnlyMemory<byte> inner) &&
                        MessageCodec.DecodeEnvelope(inner.Span).MessageType == nameof(ServerHandshake))
                    {
                        fullBusHandshakes++;
                    }
                });
            using var fullHost = new ClientBridgeHost(fullSink);
            using GatewayBridgeRegistration busReg = fullHost.AttachToGatewayBus("full-mod", domainKey: busKey);
            modA.Remove(player);
            modB.Remove(player);

            byte[] hsBody = MessageCodec.EncodeRulesetBody(
                LiteWireCodec.DefaultHostRulesetId,
                MessageCodec.EncodeEnvelope(MessageCodec.CreateTypedEnvelope(
                    MessageCodec.SystemChannel,
                    new ClientHandshake("1.6.0", "1.6.0", ClientBuildId.Build3293d, "3.29.3d", 1, [new InstalledClientModInfo("deathrecap", "1.0.0")], []),
                    sequence: 99)));
            await modA.TryHandleRulesetActionAsync(player, hsBody);
            await fullHost.HandleIncomingPacketAsync(player.Id, IOpcodeRegistry.ClientRulesetOpcode, hsBody);
            Assert.Equal(2, serverHandshakeCount); // lite did NOT send a duplicate handshake!
            Assert.Equal(1, fullBusHandshakes);    // full bus sent the single handshake!
            Assert.True(modA.IsPluginReady(player));
        }
        finally
        {
            GatewayBridgeBus.Clear(busKey);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ServerBridgeLite_ChatFallback_SupportsSmallAndChunkedEnvelopes()
    {
        string busKey = $"Test.LiteChat.{Guid.NewGuid():N}";
        try
        {
            var player = new FakePlayer("conn-chat-lite");
            var sentChat = new List<string>();
            using var lite = new ServerBridgeLite<FakePlayer>(
                new LiteBridgeOptions { Channel = "loottools", ClientModId = "loottools", GatewayBusDomainKey = busKey },
                (_, _, _) => Task.CompletedTask,
                getConnectionKey: p => p.Id,
                sendChatReplyAsync: (_, line) => { sentChat.Add(line); return Task.CompletedTask; });

            var received = new List<LargeBlobMsg>();
            lite.On<LargeBlobMsg>((_, m) => received.Add(m));

            // Handshake over /nm env -> replies via ##NM env
            byte[] hsBytes = LiteWireCodec.EncodeEnvelope(
                LiteWireCodec.SystemChannel,
                LiteWireCodec.ClientHandshakeType,
                "{\"extenderVersion\":\"1.6.0\",\"sdkVersion\":\"1.6.0\",\"build\":1,\"buildVersion\":\"3.29.3d\",\"protocolVersion\":1,\"installedMods\":[{\"id\":\"loottools\",\"version\":\"1.0.0\"}],\"capabilities\":[]}",
                sequence: 1);
            await lite.TryHandleChatCommandAsync(player, $"/nm env {Convert.ToBase64String(hsBytes)}");
            Assert.True(lite.IsPluginReady(player));
            Assert.Single(sentChat);
            Assert.StartsWith("##NM env ", sentChat[0], StringComparison.Ordinal);

            // Large C->S payload over /nm chk -> reassembled & delivered!
            byte[] bigData = new byte[3_000];
            Array.Fill(bigData, (byte)0x7E);
            byte[] bigEnv = LiteWireCodec.EncodeEnvelope("loottools", nameof(LargeBlobMsg), LiteJsonCodec.Serialize(new LargeBlobMsg("chat-big", bigData)), sequence: 2);
            byte[][] chunks = LiteWireCodec.SplitEnvelopeBytes(bigEnv, transferId: 12, maxChunkPayloadBytes: 1_200);
            Assert.True(chunks.Length >= 3);
            foreach (byte[] c in chunks)
            {
                await lite.TryHandleChatCommandAsync(player, $"/nm chk {Convert.ToBase64String(c)}");
            }

            Assert.Single(received);
            Assert.Equal(bigData, received[0].Data);

            // Large S->C payload -> emitted as ##NM chk lines!
            sentChat.Clear();
            await lite.SendAsync(player, new LargeBlobMsg("s2c-chat-big", bigData));
            Assert.True(sentChat.Count >= 3);
            Assert.All(sentChat, line => Assert.StartsWith("##NM chk ", line, StringComparison.Ordinal));
        }
        finally
        {
            GatewayBridgeBus.Clear(busKey);
        }
    }

    [Fact]
    public async Task ServerBridgeLite_ChunkingAndBidirectionalRpc_RoundTripOver65535Bytes()
    {
        string busKey = $"Test.LiteChunk.{Guid.NewGuid():N}";
        try
        {
            var player = new FakePlayer("conn-chunk");
            var clientReassembler = new LiteChunkReassembler();
            var outboundFrames = new List<byte[]>();
            ServerBridgeLite<FakePlayer>? liteRef = null;

            Task SendToClient(FakePlayer p, byte[] fullPacket, string _)
            {
                outboundFrames.Add(fullPacket);
                Assert.True(LiteWireCodec.TryDecodeRulesetBody(fullPacket.AsMemory(2), out byte rid, out ReadOnlyMemory<byte> inner));
                Assert.Equal(LiteWireCodec.DefaultHostRulesetId, rid);
                Assert.True(inner.Length <= LiteWireCodec.MaxRulesetPayloadBytes);

                if (LiteWireCodec.IsChunkFrame(inner.Span))
                {
                    if (!clientReassembler.TryFeedChunk(inner, out byte[]? reassembled) || reassembled is null)
                    {
                        return Task.CompletedTask;
                    }

                    inner = reassembled;
                }

                Assert.True(LiteWireCodec.TryDecodeEnvelope(inner.Span, out LiteEnvelope? env));
                if (env!.MessageType.StartsWith(LiteWireCodec.RpcRequestPrefix, StringComparison.Ordinal))
                {
                    Assert.True(ServerBridgeRpcCodec.TryParseRequestWrapperJson(env.PayloadJson, out string corrId, out _, out string respType, out string reqJson));
                    LargeBlobMsg req = LiteJsonCodec.Deserialize<LargeBlobMsg>(reqJson)!;
                    var resp = new LargeBlobMsg($"ack:{req.Tag}", req.Data);
                    string respWrapper = ServerBridgeRpcCodec.EncodeResponseWrapperJson(corrId, true, null, LiteJsonCodec.Serialize(resp));
                    byte[] respBytes = LiteWireCodec.EncodeEnvelope(env.Channel, $"{LiteWireCodec.RpcResponsePrefix}{respType}", respWrapper, 99);
                    byte[][] respChunks = LiteWireCodec.SplitEnvelopeBytes(respBytes, transferId: 777);
                    // Deliver chunks in REVERSE order to prove out-of-order reassembly!
                    Array.Reverse(respChunks);
                    foreach (byte[] c in respChunks)
                    {
                        byte[] pkt = LiteWireCodec.EncodeFullRulesetPacket(LiteWireCodec.ClientRulesetOpcode, LiteWireCodec.DefaultHostRulesetId, c);
                        liteRef!.TryHandleRulesetActionAsync(p, pkt).GetAwaiter().GetResult();
                    }
                }

                return Task.CompletedTask;
            }

            using var lite = new ServerBridgeLite<FakePlayer>(
                new LiteBridgeOptions { Channel = "bulk", GatewayBusDomainKey = busKey },
                SendToClient,
                getConnectionKey: p => p.Id);
            liteRef = lite;

            // 120 KB raw binary -> ~160 KB Base64 JSON -> 3 NMCK chunks each direction!
            byte[] payload = new byte[120_000];
            for (int i = 0; i < payload.Length; i++)
            {
                payload[i] = (byte)((i * 31) & 0xFF);
            }

            LargeBlobMsg reply = await lite.RequestAsync<LargeBlobMsg, LargeBlobMsg>(
                player,
                new LargeBlobMsg("big-upload", payload),
                timeout: TimeSpan.FromSeconds(5));

            Assert.True(outboundFrames.Count >= 3, $"Expected >=3 NMCK frames, got {outboundFrames.Count}.");
            Assert.Equal("ack:big-upload", reply.Tag);
            Assert.Equal(payload, reply.Data);
        }
        finally
        {
            GatewayBridgeBus.Clear(busKey);
        }
    }

    // =========================================================================
    // 2. NMCK Chunking — Exact Boundaries, DoS Guards, ChatFallback & Bus Fan-Out
    // =========================================================================

    [Theory]
    [InlineData(NetTransportKind.HostRuleset, false)]
    [InlineData(NetTransportKind.HostRuleset, true)]
    [InlineData(NetTransportKind.ChatFallback, false)]
    [InlineData(NetTransportKind.ChatFallback, true)]
    public async Task Chunking_BidirectionalLargeEnvelopes_RoundTripInOrderAndOutOfOrder(NetTransportKind transport, bool reverseOrder)
    {
        using var harness = new WirePeerHarness(transport) { ReverseIncomingChunks = reverseOrder };
        await harness.CompleteHandshakeAsync();

        var receivedByServer = new List<LargeBlobMsg>();
        harness.Session.On<LargeBlobMsg>("bulk", (_, m) => receivedByServer.Add(m));

        // Ruleset > 65,535 B (90 KB raw -> ~120 KB JSON); ChatFallback > 1,200 B (4 KB raw -> ~5.5 KB JSON)
        int byteCount = transport == NetTransportKind.HostRuleset ? 90_000 : 4_000;
        byte[] data = new byte[byteCount];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(i % 251);
        }

        // Server -> Client chunked
        int packetsBefore = transport == NetTransportKind.HostRuleset ? harness.SentPackets.Count : harness.SentChatLines.Count;
        await harness.Session.SendAsync("bulk", new LargeBlobMsg("s2c", data));
        int packetsAfter = transport == NetTransportKind.HostRuleset ? harness.SentPackets.Count : harness.SentChatLines.Count;
        Assert.True(packetsAfter - packetsBefore >= 2, "Expected multi-chunk outbound delivery.");

        ModEnvelope lastClientEnv = harness.ReceivedByClient[^1];
        Assert.Equal("bulk", lastClientEnv.Channel);
        LargeBlobMsg decodedAtClient = MessageCodec.DeserializePayload<LargeBlobMsg>(lastClientEnv);
        Assert.Equal("s2c", decodedAtClient.Tag);
        Assert.Equal(data, decodedAtClient.Data);

        // Client -> Server chunked (optionally reversed)
        await harness.SendFromClientAsync("bulk", new LargeBlobMsg("c2s", data));
        Assert.Single(receivedByServer);
        Assert.Equal("c2s", receivedByServer[0].Tag);
        Assert.Equal(data, receivedByServer[0].Data);
    }

    [Fact]
    public async Task Chunking_Exact65535BoundaryUsesSingleNmod_65536UsesNmck_AndBatchingChunksCleanly()
    {
        using var harness = new WirePeerHarness(NetTransportKind.HostRuleset);
        await harness.CompleteHandshakeAsync();

        // Small envelope <= 65535 -> single NMOD packet
        int before = harness.SentPackets.Count;
        await harness.Session.SendAsync("test", new RpcPing(1, new string('a', 60_000)));
        Assert.Equal(before + 1, harness.SentPackets.Count);
        Assert.True(MessageCodec.TryDecodeRulesetBody(harness.SentPackets[^1].Payload, out _, out ReadOnlyMemory<byte> smallInner));
        Assert.False(ServerBridgeChunkCodec.IsChunkFrame(smallInner.Span));

        // Envelope > 65535 inside a batch -> automatically split into NMCK chunks on flush!
        int beforeBatch = harness.SentPackets.Count;
        await harness.Session.BatchAsync(async s =>
        {
            await s.SendAsync("test", new RpcPing(2, new string('b', 70_000)));
            await s.SendAsync("test", new RpcPing(3, "tail"));
        });
        Assert.True(harness.SentPackets.Count - beforeBatch >= 3);
        Assert.Equal("tail", MessageCodec.DeserializePayload<RpcPing>(harness.ReceivedByClient[^1]).Message);
    }

    [Fact]
    public void ChunkReassembler_EnforcesBoundsDuplicatesConflictsPendingCapAndStaleEviction()
    {
        long nowTicks = DateTime.UtcNow.Ticks;
        var reassembler = new ServerBridgeChunkReassembler(
            maxReassembledBytes: 4096,
            maxPendingTransfers: 2,
            transferTimeout: TimeSpan.FromSeconds(10),
            utcTicksProvider: () => nowTicks);

        // 1. Oversized TotalBytes (> maxReassembledBytes) rejected immediately
        byte[] oversized = ServerBridgeChunkCodec.EncodeChunkFrame(1, 0, 1, 8192, new byte[10]);
        Assert.False(reassembler.TryFeedChunk(oversized, out _));
        Assert.Equal(0, reassembler.PendingTransferCount);

        // 2. Duplicate chunk accepted idempotently; tampered duplicate length rejected
        byte[] original = new byte[100];
        Array.Fill(original, (byte)0x5A);
        byte[][] chunks = ServerBridgeChunkCodec.SplitEnvelopeBytes(original, transferId: 10, maxChunkPayloadBytes: 60);
        Assert.Equal(2, chunks.Length);
        Assert.True(reassembler.TryFeedChunk(chunks[0], out byte[]? done));
        Assert.Null(done);
        Assert.True(reassembler.TryFeedChunk(chunks[0], out done)); // exact duplicate ok
        Assert.Null(done);
        byte[] tamperedDup = ServerBridgeChunkCodec.EncodeChunkFrame(10, 0, 2, 100, new byte[10]);
        Assert.False(reassembler.TryFeedChunk(tamperedDup, out _));
        Assert.True(reassembler.TryFeedChunk(chunks[1], out done));
        Assert.Equal(original, done);

        // 3. Max pending transfers cap (2) + stale eviction after 10s
        byte[][] t1 = ServerBridgeChunkCodec.SplitEnvelopeBytes(original, transferId: 20, maxChunkPayloadBytes: 60);
        byte[][] t2 = ServerBridgeChunkCodec.SplitEnvelopeBytes(original, transferId: 21, maxChunkPayloadBytes: 60);
        byte[][] t3 = ServerBridgeChunkCodec.SplitEnvelopeBytes(original, transferId: 22, maxChunkPayloadBytes: 60);
        Assert.True(reassembler.TryFeedChunk(t1[0], out _));
        Assert.True(reassembler.TryFeedChunk(t2[0], out _));
        Assert.False(reassembler.TryFeedChunk(t3[0], out _)); // cap hit!

        nowTicks += TimeSpan.FromSeconds(11).Ticks;
        Assert.True(reassembler.TryFeedChunk(t3[0], out _)); // stale transfers evicted!
        Assert.Equal(1, reassembler.PendingTransferCount);
    }

    [Fact]
    public async Task GatewayBridgeBus_FansOutChunkedPacketsAcrossMultipleHosts()
    {
        string busKey = $"Test.ChunkBus.{Guid.NewGuid():N}";
        try
        {
            var sink = new NullGatewaySink();
            using var host1 = new ClientBridgeHost(sink);
            using var host2 = new ClientBridgeHost(sink);
            using GatewayBridgeRegistration reg1 = host1.AttachToGatewayBus("mod-1", domainKey: busKey);
            using GatewayBridgeRegistration reg2 = host2.AttachToGatewayBus("mod-2", domainKey: busKey);

            var received1 = new List<LargeBlobMsg>();
            var received2 = new List<LargeBlobMsg>();
            host1.On<LargeBlobMsg>("shared", (_, m) => received1.Add(m));
            host2.On<LargeBlobMsg>("shared", (_, m) => received2.Add(m));

            byte[] data = new byte[80_000];
            Array.Fill(data, (byte)0xAB);
            ModEnvelope env = MessageCodec.CreateTypedEnvelope("shared", new LargeBlobMsg("bus-big", data), sequence: 1);
            bool handled = await host1.HandleIncomingEnvelopeAsync(ConnId, env);

            Assert.True(handled);
            Assert.Single(received1);
            Assert.Single(received2);
            Assert.Equal(data, received1[0].Data);
            Assert.Equal(data, received2[0].Data);
        }
        finally
        {
            GatewayBridgeBus.Clear(busKey);
        }
    }

    // =========================================================================
    // 3. IServerModChannel & Correlated Bidirectional RequestAsync / OnRequest
    // =========================================================================

    [Fact]
    public async Task ServerModChannel_RequestAsync_CorrelatesConcurrentRequestsPropagatesErrorsTimeoutsAndCancel()
    {
        using var harness = new WirePeerHarness();
        await harness.CompleteHandshakeAsync();

        IServerModChannel channel = harness.Host.GetChannel(ConnId, "trade");
        var delayedReplies = new Dictionary<int, TaskCompletionSource<string>>();

        harness.OnClientEnvelopeReceived = async env =>
        {
            if (env.Channel != "trade" || !ServerBridgeRpcCodec.TryExtractRequestType(env.MessageType, out _))
            {
                return;
            }

            Assert.True(ServerBridgeRpcCodec.TryParseRequestWrapperJson(env.PayloadJson, out string corrId, out _, out string respType, out string reqJson));
            RpcPing ping = MessageCodec.DeserializePayload<RpcPing>(new ModEnvelope("trade", nameof(RpcPing), reqJson));

            if (ping.Message == "fail")
            {
                string errJson = ServerBridgeRpcCodec.EncodeResponseWrapperJson(corrId, succeeded: false, error: "Client rejected trade.", payloadJson: null);
                await harness.SendRawEnvelopeFromClientAsync(new ModEnvelope("trade", ServerBridgeRpcCodec.FormatResponseMessageType(respType), errJson));
                return;
            }

            if (ping.Message == "hang")
            {
                return; // Intentionally never reply to test timeout/cancel.
            }

            if (delayedReplies.TryGetValue(ping.Seq, out var gate))
            {
                _ = Task.Run(async () =>
                {
                    string replyText = await gate.Task;
                    ModEnvelope respEnv = MessageCodec.CreateTypedEnvelope("trade", new RpcPong(ping.Seq, replyText));
                    string okJson = ServerBridgeRpcCodec.EncodeResponseWrapperJson(corrId, true, null, respEnv.PayloadJson);
                    await harness.SendRawEnvelopeFromClientAsync(new ModEnvelope("trade", ServerBridgeRpcCodec.FormatResponseMessageType(respType), okJson));
                });
            }
        };

        // 1. Concurrent out-of-order correlation
        delayedReplies[1] = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        delayedReplies[2] = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<RpcPong> req1 = channel.RequestAsync<RpcPing, RpcPong>(new RpcPing(1, "first"));
        Task<RpcPong> req2 = channel.RequestAsync<RpcPing, RpcPong>(new RpcPing(2, "second"));

        delayedReplies[2].SetResult("reply-two");
        delayedReplies[1].SetResult("reply-one");

        RpcPong pong2 = await req2;
        RpcPong pong1 = await req1;
        Assert.Equal((1, "reply-one"), (pong1.Seq, pong1.Reply));
        Assert.Equal((2, "reply-two"), (pong2.Seq, pong2.Reply));

        // 2. Remote error propagation (fails immediately!)
        InvalidOperationException remoteEx = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            channel.RequestAsync<RpcPing, RpcPong>(new RpcPing(3, "fail")));
        Assert.Contains("Client rejected trade", remoteEx.Message, StringComparison.Ordinal);

        // 3. Timeout
        await Assert.ThrowsAsync<TimeoutException>(() =>
            channel.RequestAsync<RpcPing, RpcPong>(new RpcPing(4, "hang"), timeout: TimeSpan.FromMilliseconds(80)));

        // 4. Cancellation
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            channel.RequestAsync<RpcPing, RpcPong>(new RpcPing(5, "hang"), timeout: TimeSpan.FromSeconds(5), cancellationToken: cts.Token));

        // 5. Client -> Server OnRequest handler
        using IDisposable serverHandler = channel.OnRequest<RpcPing, RpcPong>(req => new RpcPong(req.Seq, $"server-ack:{req.Message}"));
        string c2sReqWrapper = ServerBridgeRpcCodec.EncodeRequestWrapperJson("c-corr-99", nameof(RpcPing), nameof(RpcPong), "{\"seq\":99,\"message\":\"from-client\"}");
        await harness.SendRawEnvelopeFromClientAsync(new ModEnvelope("trade", ServerBridgeRpcCodec.FormatRequestMessageType(nameof(RpcPing)), c2sReqWrapper));

        ModEnvelope serverReply = harness.ReceivedByClient[^1];
        Assert.True(ServerBridgeRpcCodec.IsResponseMessageType(serverReply.MessageType));
        Assert.True(ServerBridgeRpcCodec.TryParseResponseWrapperJson(serverReply.PayloadJson, out string rCorr, out bool ok, out _, out string rJson));
        Assert.Equal("c-corr-99", rCorr);
        Assert.True(ok);
        Assert.Equal("server-ack:from-client", MessageCodec.DeserializePayload<RpcPong>(new ModEnvelope("trade", nameof(RpcPong), rJson)).Reply);
    }

    // =========================================================================
    // 4. Tier 1 Overlay Session (IClientOverlaySession)
    // =========================================================================

    [Fact]
    public async Task Tier1Overlay_160_TabsWidgetsTablesPlotsCanvasChunkedScreenshotLogsAndControlAction()
    {
        using var harness = new WirePeerHarness();
        await harness.CompleteHandshakeAsync();

        byte[] fakeLargePng = new byte[95_000];
        fakeLargePng[0] = 0x89;
        fakeLargePng[1] = 0x50;
        fakeLargePng[2] = 0x4E;
        fakeLargePng[3] = 0x47;
        for (int i = 4; i < fakeLargePng.Length; i++)
        {
            fakeLargePng[i] = (byte)(i % 239);
        }

        var recordedTypes = new List<string>();
        harness.OnClientEnvelopeReceived = async env =>
        {
            if (env.Channel != MessageCodec.SystemChannel)
            {
                return;
            }

            recordedTypes.Add(env.MessageType);
            using JsonDocument doc = JsonDocument.Parse(env.PayloadJson);
            JsonElement root = doc.RootElement;
            string reqId = root.TryGetProperty("requestId", out JsonElement ridEl) ? ridEl.GetString() ?? string.Empty : string.Empty;

            switch (env.MessageType)
            {
                case Tier1MessageTypes.QueryOverlayState:
                {
                    var state = new OverlayState(OverlayBackend.Dx12, true, true, false, false, false, false, false, 2560, 1440, 1.25f, 144f, 6.94f, 12, 5000, 0x1234, 0);
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, state }, Tier1MessageTypes.OverlayStateResponse);
                    break;
                }
                case Tier1MessageTypes.CaptureScreenshot:
                {
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, succeeded = true, pngBytes = fakeLargePng }, Tier1MessageTypes.CaptureScreenshotResponse);
                    break;
                }
                case Tier1MessageTypes.QueryRecentLogs:
                {
                    OverlayLogEntry[] logs = [new OverlayLogEntry(1, "host", "INFO", "LECE 1.6.0 ready")];
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, entries = logs }, Tier1MessageTypes.RecentLogsResponse);
                    break;
                }
                case Tier1MessageTypes.InvokeControlAction:
                {
                    string? reqJson = root.TryGetProperty("requestJson", out JsonElement rj) && rj.ValueKind == JsonValueKind.String ? rj.GetString() : null;
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, found = true, responseJson = $"{{\"echo\":{reqJson ?? "null"}}}" }, Tier1MessageTypes.InvokeControlActionResponse);
                    break;
                }
            }
        };

        // 1. Register declarative overlay tab with widgets, table, ImPlot chart, and DrawList canvas
        var elements = new ServerOverlayElement[]
        {
            ServerOverlayElement.CreateSeparatorText("Server Telemetry"),
            ServerOverlayElement.CreateBadge("ONLINE", OverlayColors.ChipOkBg, OverlayColors.Ok),
            ServerOverlayElement.CreateProgressBar(0.75f, "75%"),
            ServerOverlayElement.CreateButton("btn_refresh", "Refresh"),
            ServerOverlayElement.CreateCheckbox("chk_auto", "Auto-Refresh", true),
            ServerOverlayElement.CreateSliderFloat("sld_rate", "Rate", 2.5f, 0.5f, 10f),
            ServerOverlayElement.CreateTable(new ServerOverlayTableData("tbl_stats", ["Metric", "Value"], [["DPS", "1.4M"], ["Ping", "12ms"]])),
            ServerOverlayElement.CreatePlot(new ServerOverlayPlotData("DPS History", [new ServerOverlayPlotSeries(ServerOverlayPlotSeriesKind.Line, "DPS", OverlayColors.Accent, Values: [100f, 250f, 400f], Shaded: true)])),
            ServerOverlayElement.CreateCanvas(new ServerOverlayCanvasData("minimap", 200f, 200f, OverlayColors.CanvasBg, [new ServerOverlayDrawPrimitive(ServerOverlayDrawPrimitiveKind.Circle, X0: 100f, Y0: 100f, Radius: 6f, ColorAbgr: OverlayColors.Gold, Filled: true)])),
        };

        await using ServerOverlayTabHandle tabHandle = await harness.Session.RegisterOverlayTabAsync(
            new ServerOverlayTab("srv.telemetry", "Server Telemetry", "MODS", 10, "Live metrics", elements));
        Assert.True(tabHandle.IsRegistered);

        var widgetEvents = new List<ClientOverlayWidgetEvent>();
        using IDisposable exactSub = await tabHandle.OnWidgetEventAsync("btn_refresh", (_, e) => widgetEvents.Add(e));
        using IDisposable wildSub = await harness.Session.OnOverlayWidgetEventAsync("srv.telemetry", "*", (_, e) => widgetEvents.Add(e));

        await harness.SendFromClientAsync(
            MessageCodec.SystemChannel,
            new ClientOverlayWidgetEvent("srv.telemetry", "btn_refresh", "Clicked"),
            Tier1MessageTypes.OverlayWidgetEvent);
        Assert.Equal(2, widgetEvents.Count);

        await tabHandle.UpdateContentAsync([ServerOverlayElement.CreateText("Updated!")]);
        await harness.Session.SetOverlayVisibleAsync(true);

        // 2. Queries (including 95 KB chunked PNG screenshot!)
        OverlayState state = await harness.Session.QueryOverlayStateAsync();
        Assert.Equal(OverlayBackend.Dx12, state.Backend);
        Assert.Equal(2560u, state.DisplayWidth);

        ClientScreenshotResult shot = await harness.Session.CaptureScreenshotAsync(includeOverlay: true, timeoutMs: 2500);
        Assert.True(shot.Succeeded);
        Assert.Equal(fakeLargePng, shot.PngBytes);

        IReadOnlyList<OverlayLogEntry> logs = await harness.Session.QueryRecentLogsAsync(100);
        Assert.Single(logs);
        Assert.Equal("LECE 1.6.0 ready", logs[0].Message);

        ClientControlActionResult ctl = await harness.Session.InvokeControlActionAsync("mod.ping", "{\"x\":1}");
        Assert.True(ctl.Found);
        Assert.Contains("\"x\":1", ctl.ResponseJson, StringComparison.Ordinal);

        await tabHandle.DisposeAsync();
        Assert.False(tabHandle.IsRegistered);
        Assert.Contains(Tier1MessageTypes.RegisterOverlayTab, recordedTypes);
        Assert.Contains(Tier1MessageTypes.UpdateOverlayTabContent, recordedTypes);
        Assert.Contains(Tier1MessageTypes.SetOverlayVisible, recordedTypes);
        Assert.Contains(Tier1MessageTypes.UnregisterOverlayTab, recordedTypes);
    }

    // =========================================================================
    // 5. Tier 1 GameState Session (IClientGameStateSession)
    // =========================================================================

    [Fact]
    public async Task Tier1GameState_160_InventoryStashItemsBuffsPlayerActorTerrainPassivesAndRefCountedEvents()
    {
        using var harness = new WirePeerHarness();
        await harness.CompleteHandshakeAsync();

        byte[] largeWalkabilityGrid = new byte[85_000];
        for (int i = 0; i < largeWalkabilityGrid.Length; i++)
        {
            largeWalkabilityGrid[i] = (byte)(i & 0x0F);
        }

        var playerSubToggles = new List<bool>();
        var entitySubToggles = new List<bool>();
        bool closedPanels = false;

        harness.OnClientEnvelopeReceived = async env =>
        {
            if (env.Channel != MessageCodec.SystemChannel)
            {
                return;
            }

            using JsonDocument doc = JsonDocument.Parse(env.PayloadJson);
            JsonElement root = doc.RootElement;
            string reqId = root.TryGetProperty("requestId", out JsonElement ridEl) ? ridEl.GetString() ?? string.Empty : string.Empty;

            switch (env.MessageType)
            {
                case Tier1MessageTypes.QueryInventoryItems:
                {
                    uint invId = root.GetProperty("inventoryId").GetUInt32();
                    var snap = new ClientInventorySnapshot(invId, 12, 5, [
                        new ClientInventoryItemSnapshot(101, invId, 0, 0, 2, 3, "Metadata/Items/Armours/BodyArmours/BodyStr1", "Plate Vest", Rarity: ItemRarity.Rare, Quality: 20, SocketCount: 6),
                    ]);
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, snapshot = snap }, Tier1MessageTypes.InventoryItemsResponse);
                    break;
                }
                case Tier1MessageTypes.QueryStashTabs:
                {
                    StashTabInfo[] tabs = [new StashTabInfo(0, 10u, StashTabType.Currency, "Currency"), new StashTabInfo(1, 11u, StashTabType.Quad, "Dump")];
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, tabs }, Tier1MessageTypes.StashTabsResponse);
                    break;
                }
                case Tier1MessageTypes.SelectStashTab:
                {
                    int tabIdx = root.GetProperty("tabIndex").GetInt32();
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, succeeded = tabIdx == 1 }, Tier1MessageTypes.SelectStashTabResponse);
                    break;
                }
                case Tier1MessageTypes.QueryItemDetails:
                {
                    uint invId = root.GetProperty("inventoryId").GetUInt32();
                    uint itemId = root.GetProperty("itemId").GetUInt32();
                    var details = new ClientItemDetailsSnapshot(
                        itemId, invId, 0, 0, 2, 3,
                        "Metadata/Items/Armours/BodyArmours/BodyStr1", "Astral Plate", "Victory Shell",
                        Rarity: ItemRarity.Rare, ItemLevel: 86, RequiredLevel: 68, Quality: 20,
                        Influences: ["Shaper", "Hunter"],
                        ImplicitMods: [new ClientItemModEntry("AllResistancesImplicit", "+12% to all Elemental Resistances", [12])],
                        ExplicitMods: [new ClientItemModEntry("IncreasedLife11", "+118 to maximum Life", [118], Tier: 1, IsPrefix: true)],
                        CraftedMods: [new ClientItemModEntry("CraftedAvoidAilments", "25% chance to Avoid Elemental Ailments", [25], IsSuffix: true)],
                        Sockets: [new ClientItemSocketInfo(0, "R", new ClientSocketedGemInfo("Metadata/Items/Gems/SkillGemCyclone", "Cyclone", Level: 21, Quality: 20))],
                        Armour: 1420);
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, item = details }, Tier1MessageTypes.ItemDetailsResponse);
                    break;
                }
                case Tier1MessageTypes.QueryEntityBuffs:
                {
                    uint entityId = root.GetProperty("entityId").GetUInt32();
                    ClientBuffSnapshot[] buffs = [new ClientBuffSnapshot("flask_utility_sprint", "Quicksilver Flask", Stacks: 1, Duration: 6.0f, TimeLeft: 4.2f, IsFlask: true)];
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, entityId, buffs }, Tier1MessageTypes.EntityBuffsResponse);
                    break;
                }
                case Tier1MessageTypes.QueryPlayerIdentity:
                {
                    var pid = new ClientPlayerIdentitySnapshot(42u, "ExileOne", 1, "Marauder", 2, "Juggernaut", 95, 2_500_000_000UL, false, 777u);
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, player = pid }, Tier1MessageTypes.PlayerIdentityResponse);
                    break;
                }
                case Tier1MessageTypes.QueryActorSkills:
                {
                    var actor = new ClientActorSkillsSnapshot(42u, 128, 99u, "Cyclone", [new ClientActorSkillInfo(0x1001, "cyclone", "Cyclone", ManaCost: 14, CanBeUsed: true)], [501u, 502u]);
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, actor }, Tier1MessageTypes.ActorSkillsResponse);
                    break;
                }
                case Tier1MessageTypes.QueryTerrainGrid:
                {
                    var grid = new ClientTerrainGridSnapshot("1_1_town", 0xABCDu, 340, 250, largeWalkabilityGrid, [new ClientMinimapIconSnapshot(99u, "Waypoint", 120, 80)]);
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, terrain = grid }, Tier1MessageTypes.TerrainGridResponse);
                    break;
                }
                case Tier1MessageTypes.QueryAllocatedPassives:
                {
                    bool isAtlas = root.GetProperty("atlasTree").GetBoolean();
                    var tree = new ClientPassiveTreeSnapshot(isAtlas, isAtlas ? [1001, 1002] : [50, 51, 52], UnspentPoints: 3, AscendancyPoints: 8);
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, tree }, Tier1MessageTypes.AllocatedPassivesResponse);
                    break;
                }
                case Tier1MessageTypes.QueryHoveredWorldEntity:
                {
                    var entity = new ClientWorldEntitySnapshot(888u, 0x9000UL, WorldEntityKind.Monster | WorldEntityKind.Alive, "Metadata/Monsters/Hillock", 10, 20, new WorldPosition3D(100, 200, 0), 500, 1000, ItemRarity.Unique);
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, entity }, Tier1MessageTypes.HoveredWorldEntityResponse);
                    break;
                }
                case Tier1MessageTypes.CloseAllPanels:
                    closedPanels = true;
                    break;
                case Tier1MessageTypes.SetPlayerLifecycleSubscription:
                    playerSubToggles.Add(root.GetProperty("enabled").GetBoolean());
                    break;
                case Tier1MessageTypes.SetEntityLifecycleSubscription:
                    entitySubToggles.Add(root.GetProperty("enabled").GetBoolean());
                    break;
            }
        };

        ClientInventorySnapshot inv = await harness.Session.QueryInventoryItemsAsync(1u);
        Assert.Single(inv.Items);
        Assert.Equal(20, inv.Items[0].Quality);

        IReadOnlyList<StashTabInfo> tabs = await harness.Session.QueryStashTabsAsync(includeGuild: true);
        Assert.Equal(2, tabs.Count);
        Assert.True(await harness.Session.SelectStashTabAsync(1));

        ClientItemDetailsSnapshot? details = await harness.Session.QueryItemDetailsAsync(1u, 101u);
        Assert.NotNull(details);
        Assert.Equal("Victory Shell", details!.DisplayName);
        Assert.Equal(["Shaper", "Hunter"], details.Influences);
        Assert.Equal("Cyclone", details.Sockets![0].Gem!.BaseName);
        Assert.Equal(1420, details.Armour);

        IReadOnlyList<ClientBuffSnapshot> buffs = await harness.Session.QueryEntityBuffsAsync();
        Assert.Single(buffs);
        Assert.True(buffs[0].IsFlask);

        ClientPlayerIdentitySnapshot? pid = await harness.Session.QueryPlayerIdentityAsync();
        Assert.Equal("Juggernaut", pid!.AscendancyName);

        ClientActorSkillsSnapshot? actor = await harness.Session.QueryActorSkillsAsync();
        Assert.Equal("Cyclone", actor!.Skills[0].DisplayName);
        Assert.Equal([501u, 502u], actor.DeployedObjectIds);

        // 85 KB walkability grid chunked transparently!
        ClientTerrainGridSnapshot? terrain = await harness.Session.QueryTerrainGridAsync();
        Assert.NotNull(terrain);
        Assert.Equal(largeWalkabilityGrid, terrain!.WalkabilityBytes);
        Assert.Single(terrain.MinimapIcons);

        ClientPassiveTreeSnapshot passiveTree = await harness.Session.QueryAllocatedPassivesAsync(atlasTree: false);
        ClientPassiveTreeSnapshot atlasTree = await harness.Session.QueryAllocatedPassivesAsync(atlasTree: true);
        Assert.Equal([50, 51, 52], passiveTree.AllocatedNodeIds);
        Assert.True(atlasTree.IsAtlasTree);
        Assert.Equal([1001, 1002], atlasTree.AllocatedNodeIds);

        ClientWorldEntitySnapshot? hovered = await harness.Session.QueryHoveredWorldEntityAsync();
        Assert.Equal(888u, hovered!.EntityId);

        await harness.Session.CloseAllPanelsAsync();
        Assert.True(closedPanels);

        // Ref-counted PlayerDied + PlayerRespawned + EntitySpawned + EntityRemoved (both Async API and C# events!)
        var diedEvents = new List<ClientPlayerDiedEvent>();
        var respawnEvents = new List<ClientPlayerRespawnedEvent>();
        var spawnEvents = new List<ClientWorldEntitySnapshot>();
        var removedEvents = new List<ClientEntityRemovedEvent>();

        IDisposable diedSub = await harness.Session.OnPlayerDiedAsync((_, e) => diedEvents.Add(e));
        Action<IClientSession, ClientPlayerRespawnedEvent> respawnHandler = (_, e) => respawnEvents.Add(e);
        harness.Session.PlayerRespawned += respawnHandler;
        Assert.Equal([true], playerSubToggles); // ref-counted: enabled once!

        await harness.SendFromClientAsync(MessageCodec.SystemChannel, new ClientPlayerDiedEvent(42u, "2_6_1", new WorldPosition3D(1, 2, 3), "Kitava", 900u), Tier1MessageTypes.PlayerDied);
        await harness.SendFromClientAsync(MessageCodec.SystemChannel, new ClientPlayerRespawnedEvent(42u, "2_6_town", new WorldPosition3D(0, 0, 0)), Tier1MessageTypes.PlayerRespawned);
        Assert.Single(diedEvents);
        Assert.Equal("Kitava", diedEvents[0].KillerName);
        Assert.Single(respawnEvents);

        diedSub.Dispose();
        Assert.Equal([true], playerSubToggles); // still 1 subscriber (PlayerRespawned)
        harness.Session.PlayerRespawned -= respawnHandler;
        Assert.Equal([true, false], playerSubToggles); // refcount -> 0 => disabled!

        IDisposable spawnSub = await harness.Session.OnEntitySpawnedAsync((_, e) => spawnEvents.Add(e));
        IDisposable removeSub = await harness.Session.OnEntityRemovedAsync((_, e) => removedEvents.Add(e));
        Assert.Equal([true], entitySubToggles);

        await harness.SendFromClientAsync(MessageCodec.SystemChannel, hovered, Tier1MessageTypes.EntitySpawned);
        await harness.SendFromClientAsync(MessageCodec.SystemChannel, new ClientEntityRemovedEvent(888u, WorldEntityKind.Monster), Tier1MessageTypes.EntityRemoved);
        Assert.Single(spawnEvents);
        Assert.Single(removedEvents);

        spawnSub.Dispose();
        removeSub.Dispose();
        Assert.Equal([true, false], entitySubToggles);
    }

    // =========================================================================
    // 6. Tier 1 Phase 5 Gaps (IClientPhase5Session)
    // =========================================================================

    [Fact]
    public async Task Tier1Phase5Gaps_160_ClipboardChatFilesGealUiStatsAudioToastsFilterCamera()
    {
        using var harness = new WirePeerHarness();
        await harness.CompleteHandshakeAsync();

        string clipboard = "initial-clip";
        var sentCommands = new List<string>();
        byte[] stockBin = new byte[75_000];
        Array.Fill(stockBin, (byte)0x3C);

        harness.OnClientEnvelopeReceived = async env =>
        {
            if (env.Channel != MessageCodec.SystemChannel)
            {
                return;
            }

            sentCommands.Add(env.MessageType);
            using JsonDocument doc = JsonDocument.Parse(env.PayloadJson);
            JsonElement root = doc.RootElement;
            string reqId = root.TryGetProperty("requestId", out JsonElement ridEl) ? ridEl.GetString() ?? string.Empty : string.Empty;

            switch (env.MessageType)
            {
                case Tier1MessageTypes.GetClipboardText:
                {
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, text = clipboard }, Tier1MessageTypes.ClipboardTextResponse);
                    break;
                }
                case Tier1MessageTypes.SetClipboardText:
                    clipboard = root.GetProperty("text").GetString() ?? string.Empty;
                    break;
                case Tier1MessageTypes.ReadStockGameFile:
                {
                    string vpath = root.GetProperty("virtualPath").GetString() ?? string.Empty;
                    bool asText = root.GetProperty("asText").GetBoolean();
                    if (asText)
                    {
                        await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, found = true, virtualPath = vpath, text = "begin Frame\nend" }, Tier1MessageTypes.ReadStockGameFileResponse);
                    }
                    else
                    {
                        await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, found = true, virtualPath = vpath, rawBytes = stockBin }, Tier1MessageTypes.ReadStockGameFileResponse);
                    }

                    break;
                }
                case Tier1MessageTypes.InvokeGealFunction:
                {
                    ClientGealValue[] args = JsonSerializer.Deserialize<ClientGealValue[]>(root.GetProperty("arguments").GetRawText(), MessageCodec.JsonOptions)!;
                    Assert.Equal(5, args.Length);
                    Assert.Equal(42L, args[0].ToGealValue().IntValue);
                    Assert.Equal(1.5f, args[1].ToGealValue().FloatValue);
                    Assert.True(args[2].ToGealValue().BoolValue);
                    Assert.Equal("dance", args[3].ToGealValue().StringValue);
                    Assert.Equal(999u, args[4].ToGealValue().ObjectIdValue);
                    await harness.SendFromClientAsync(
                        MessageCodec.SystemChannel,
                        new { requestId = reqId, succeeded = true, returnValue = ClientGealValue.FromGealValue(GealValue.FromString("ok-geal")) },
                        Tier1MessageTypes.InvokeGealFunctionResponse);
                    break;
                }
                case Tier1MessageTypes.QueryGealBuiltins:
                {
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, builtins = SampleGealBuiltins }, Tier1MessageTypes.GealBuiltinsResponse);
                    break;
                }
                case Tier1MessageTypes.QueryAudioChannelPlaying:
                {
                    int handle = root.GetProperty("channelHandle").GetInt32();
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, isPlaying = handle == 7 }, Tier1MessageTypes.AudioChannelPlayingResponse);
                    break;
                }
                case Tier1MessageTypes.ShowToastWithId:
                {
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, toastId = 555UL }, Tier1MessageTypes.ShowToastWithIdResponse);
                    break;
                }
                case Tier1MessageTypes.ListItemFilters:
                {
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, filters = new[] { new ClientItemFilterEntry("Strict", "Strict.filter", IsActive: true) } }, Tier1MessageTypes.ListItemFiltersResponse);
                    break;
                }
                case Tier1MessageTypes.SelectItemFilter:
                {
                    string filter = root.GetProperty("filterNameOrPath").GetString() ?? string.Empty;
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, succeeded = filter == "Strict.filter" }, Tier1MessageTypes.SelectItemFilterResponse);
                    break;
                }
                case Tier1MessageTypes.ScreenToWorld:
                {
                    await harness.SendFromClientAsync(MessageCodec.SystemChannel, new { requestId = reqId, hit = true, worldPosition = new WorldPosition3D(1200f, 800f, 10f), gridX = 52, gridY = 34 }, Tier1MessageTypes.ScreenToWorldResponse);
                    break;
                }
            }
        };

        // Clipboard
        Assert.Equal("initial-clip", await harness.Session.GetClipboardTextAsync());
        await harness.Session.SetClipboardTextAsync("updated-clip");
        Assert.Equal("updated-clip", await harness.Session.GetClipboardTextAsync());

        // Chat
        await harness.Session.SendChatLineAsync("/remaining");
        await using ServerChatFilterHandle filterHandle = await harness.Session.RegisterChatFilterAsync(
            new ServerChatFilterRule("trade-bot", TextContains: "WTB", Suppress: true, ForwardToServer: true));
        var matchedChats = new List<ClientChatMessageMatchedEvent>();
        using IDisposable chatSub = await filterHandle.OnMatchedAsync((_, evt) => matchedChats.Add(evt));
        await harness.SendFromClientAsync(MessageCodec.SystemChannel, new ClientChatMessageMatchedEvent("trade-bot", "Buyer", "WTB Mageblood", true), Tier1MessageTypes.ChatMessageMatched);
        Assert.Single(matchedChats);
        Assert.Equal("Buyer", matchedChats[0].Sender);
        await filterHandle.DisposeAsync();

        // Files (including 75 KB chunked binary read!)
        await using ServerVirtualFileHandle vfHandle = await harness.Session.RegisterVirtualTextFileAsync("Metadata/UI/Mods/Test.ui", "begin Frame\nend");
        ClientGameFileReadResult textFile = await harness.Session.ReadStockGameFileAsync("Metadata/UI/Mods/Test.ui", asText: true);
        Assert.True(textFile.Found);
        Assert.Contains("begin Frame", textFile.Text, StringComparison.Ordinal);

        ClientGameFileReadResult binFile = await harness.Session.ReadStockGameFileAsync("Art/Textures/Large.dds", asText: false);
        Assert.True(binFile.Found);
        Assert.Equal(stockBin, binFile.RawBytes);

        await harness.Session.InvalidateAssetAsync("Metadata/UI/Mods/Test.ui");
        await vfHandle.DisposeAsync();

        // Scripts (GEAL)
        GealInvocationResult gealRes = await harness.Session.InvokeGealFunctionAsync(
            123u,
            "MaxwellDance",
            [GealValue.FromInt(42), GealValue.FromFloat(1.5f), GealValue.FromBool(true), GealValue.FromString("dance"), GealValue.FromObjectId(999u)]);
        Assert.True(gealRes.Succeeded);
        Assert.Equal(GealValueKind.String, gealRes.ReturnValue.Kind);
        Assert.Equal("ok-geal", gealRes.ReturnValue.StringValue);
        Assert.Equal(["PlaySound", "SpawnEffect"], await harness.Session.QueryGealBuiltinsAsync());

        // UI Control Gaps
        await harness.Session.CreateControlAsync("win1", "root", UiControlKind.Button, "btn1", "Click");
        await harness.Session.SetControlPositionAsync("win1", "btn1", 10f, 20f);
        await harness.Session.SetControlSizeAsync("win1", "btn1", 120f, 32f);
        await harness.Session.SetControlEnabledAsync("win1", "btn1", false);
        await harness.Session.AddComboBoxItemAsync("win1", "combo1", "Option A", true, 9u);
        await harness.Session.AddTabAsync("win1", "tabs1", "Overview", "Art/Icon.dds");
        await harness.Session.ClearTabsAsync("win1", "tabs1");
        await harness.Session.DestroyControlAsync("win1", "btn1");

        // Stats, Audio, Toasts, ItemFilter, Camera
        await harness.Session.SetLocalStatAsync(10001, 500, entityId: 0);
        await harness.Session.SetLocalStatAsync("custom_stat_key", 77);
        await harness.Session.SetAudioChannelVolumeAsync(new AudioChannelHandle(7), 0.4f);
        Assert.True(await harness.Session.QueryAudioChannelPlayingAsync(new AudioChannelHandle(7)));
        Assert.False(await harness.Session.QueryAudioChannelPlayingAsync(new AudioChannelHandle(8)));

        ulong toastId = await harness.Session.ShowToastWithIdAsync("Hello", "World", ToastSeverity.Success);
        Assert.Equal(555UL, toastId);
        await harness.Session.DismissToastAsync(toastId);
        await harness.Session.ClearToastsAsync();

        IReadOnlyList<ClientItemFilterEntry> filters = await harness.Session.ListItemFiltersAsync();
        Assert.Single(filters);
        Assert.True(await harness.Session.SelectItemFilterAsync("Strict.filter"));

        await harness.Session.SetCameraRotationAsync(0.5f, offsetX: 10f, offsetY: -5f, offsetZ: 0f);
        ClientScreenToWorldResult s2w = await harness.Session.ScreenToWorldAsync(960f, 540f);
        Assert.True(s2w.Hit);
        Assert.Equal((52, 34), (s2w.GridX, s2w.GridY));

        // Verify all command messages were emitted
        Assert.Contains(Tier1MessageTypes.CreateControl, sentCommands);
        Assert.Contains(Tier1MessageTypes.SetControlPosition, sentCommands);
        Assert.Contains(Tier1MessageTypes.SetControlSize, sentCommands);
        Assert.Contains(Tier1MessageTypes.SetControlEnabled, sentCommands);
        Assert.Contains(Tier1MessageTypes.DestroyControl, sentCommands);
        Assert.Contains(Tier1MessageTypes.AddComboBoxItem, sentCommands);
        Assert.Contains(Tier1MessageTypes.AddTab, sentCommands);
        Assert.Contains(Tier1MessageTypes.ClearTabs, sentCommands);
        Assert.Contains(Tier1MessageTypes.SetLocalStat, sentCommands);
        Assert.Contains(Tier1MessageTypes.SetAudioChannelVolume, sentCommands);
        Assert.Contains(Tier1MessageTypes.DismissToast, sentCommands);
        Assert.Contains(Tier1MessageTypes.ClearToasts, sentCommands);
        Assert.Contains(Tier1MessageTypes.SetCameraRotation, sentCommands);
    }

    // =========================================================================
    // 7. Capabilities & 100% Backward Compatibility
    // =========================================================================

    [Fact]
    public async Task Handshake_160_AdvertisesAllNewCapabilitiesAndBackwardCompatStubCompiles()
    {
        using var harness = new WirePeerHarness();
        await harness.CompleteHandshakeAsync();

        ServerHandshake hs = MessageCodec.DeserializePayload<ServerHandshake>(harness.ReceivedByClient[0]);
        Assert.Contains("transport.chunking", hs.ServerCapabilities);
        Assert.Contains("rpc.correlation", hs.ServerCapabilities);
        Assert.Contains("tier1.overlay", hs.ServerCapabilities);
        Assert.Contains("tier1.gamestate", hs.ServerCapabilities);
        Assert.Contains("tier1.inventory", hs.ServerCapabilities);
        Assert.Contains("tier1.clipboard", hs.ServerCapabilities);
        Assert.Contains("tier1.chat", hs.ServerCapabilities);
        Assert.Contains("tier1.files", hs.ServerCapabilities);
        Assert.Contains("tier1.scripts", hs.ServerCapabilities);
        Assert.Contains("tier1.ui-ex", hs.ServerCapabilities);
        Assert.Contains("tier1.phase5", hs.ServerCapabilities);

        // Verify a legacy pre-1.6.0 IClientSession mock works cleanly via default interface implementations!
        IClientSession legacy = new LegacyPre160SessionStub();
        Assert.Equal(OverlayState.Empty, await legacy.QueryOverlayStateAsync());
        Assert.Empty(await legacy.QueryStashTabsAsync());
        Assert.Null(await legacy.GetClipboardTextAsync());
        Assert.Equal("test", legacy.GetChannel("test").ChannelId);
    }

    // =========================================================================
    // 8. Security, Validation & Lifecycle Regression Tests
    // =========================================================================

    [Fact]
    public async Task ServerBridgeLite_Rpc_RejectsCrossClientSpoofingAndFailsImmediatelyOnRemoveClearDispose()
    {
        string busKey = $"Test.LiteSec.{Guid.NewGuid():N}";
        try
        {
            var playerA = new FakePlayer("player-a");
            var playerB = new FakePlayer("player-b");
            var playerC = new FakePlayer("player-c");
            var capturedCorrIds = new Dictionary<string, string>(StringComparer.Ordinal);

            Task CaptureOutbound(FakePlayer p, byte[] fullPacket, string logLabel)
            {
                _ = logLabel;
                if (LiteWireCodec.TryDecodeRulesetBody(fullPacket.AsMemory(2), out _, out ReadOnlyMemory<byte> inner) &&
                    LiteWireCodec.TryDecodeEnvelope(inner.Span, out LiteEnvelope? env) &&
                    env is not null &&
                    env.MessageType.StartsWith(LiteWireCodec.RpcRequestPrefix, StringComparison.Ordinal) &&
                    ServerBridgeRpcCodec.TryParseRequestWrapperJson(env.PayloadJson, out string corrId, out _, out _, out _))
                {
                    capturedCorrIds[p.Id] = corrId;
                }

                return Task.CompletedTask;
            }

            static byte[] BuildRpcResponsePacket(string channel, string corrId, RpcPong pong)
            {
                string respWrapper = ServerBridgeRpcCodec.EncodeResponseWrapperJson(corrId, succeeded: true, error: null, LiteJsonCodec.Serialize(pong));
                byte[] envBytes = LiteWireCodec.EncodeEnvelope(channel, $"{LiteWireCodec.RpcResponsePrefix}{nameof(RpcPong)}", respWrapper, sequence: 10);
                return LiteWireCodec.EncodeFullRulesetPacket(LiteWireCodec.ClientRulesetOpcode, LiteWireCodec.DefaultHostRulesetId, envBytes);
            }

            using var lite = new ServerBridgeLite<FakePlayer>(
                new LiteBridgeOptions { Channel = "trade", GatewayBusDomainKey = busKey },
                CaptureOutbound,
                getConnectionKey: p => p.Id);

            // 1. Cross-client RPC spoofing: playerB sends playerA's correlationId — MUST be ignored!
            Task<RpcPong> reqA = lite.RequestAsync<RpcPing, RpcPong>(playerA, new RpcPing(1, "secret"), timeout: TimeSpan.FromSeconds(30));
            Assert.True(capturedCorrIds.TryGetValue(playerA.Id, out string? corrA));

            await lite.TryHandleRulesetActionAsync(playerB, BuildRpcResponsePacket("trade", corrA!, new RpcPong(1, "spoofed-by-B")));
            Assert.False(reqA.IsCompleted, "Cross-client RPC response from playerB must not complete playerA's request.");

            // Genuine response from playerA still succeeds!
            await lite.TryHandleRulesetActionAsync(playerA, BuildRpcResponsePacket("trade", corrA!, new RpcPong(1, "real-from-A")));
            RpcPong resolvedA = await reqA.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal("real-from-A", resolvedA.Reply);

            // 2. Remove(playerA) immediately fails playerA's in-flight RPC without affecting playerB
            Task<RpcPong> reqA2 = lite.RequestAsync<RpcPing, RpcPong>(playerA, new RpcPing(2, "wait"), timeout: TimeSpan.FromSeconds(30));
            Task<RpcPong> reqB = lite.RequestAsync<RpcPing, RpcPong>(playerB, new RpcPing(3, "wait"), timeout: TimeSpan.FromSeconds(30));

            lite.Remove(playerA);
            await Assert.ThrowsAsync<InvalidOperationException>(() => reqA2.WaitAsync(TimeSpan.FromSeconds(1)));
            Assert.False(reqB.IsCompleted, "Removing playerA must not fail playerB's in-flight RPC.");

            // 3. Clear() immediately fails all remaining clients' in-flight RPCs
            lite.Clear();
            await Assert.ThrowsAsync<InvalidOperationException>(() => reqB.WaitAsync(TimeSpan.FromSeconds(1)));

            // 4. Dispose() immediately fails in-flight RPCs with ObjectDisposedException
            Task<RpcPong> reqC = lite.RequestAsync<RpcPing, RpcPong>(playerC, new RpcPing(4, "dispose"), timeout: TimeSpan.FromSeconds(30));
            lite.Dispose();
            await Assert.ThrowsAsync<ObjectDisposedException>(() => reqC.WaitAsync(TimeSpan.FromSeconds(1)));
        }
        finally
        {
            GatewayBridgeBus.Clear(busKey);
        }
    }

    [Fact]
    public void ServerBridgeLite_ChunkingAndOptions_RejectInvalidArguments()
    {
        // LiteWireCodec.SplitEnvelopeBytes validation
        Assert.Throws<ArgumentException>(() => LiteWireCodec.SplitEnvelopeBytes(ReadOnlySpan<byte>.Empty, transferId: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => LiteWireCodec.SplitEnvelopeBytes(new byte[16], transferId: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => LiteWireCodec.SplitEnvelopeBytes(new byte[16], transferId: 1, maxChunkPayloadBytes: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => LiteWireCodec.SplitEnvelopeBytes(new byte[16], transferId: 1, maxChunkPayloadBytes: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => LiteWireCodec.SplitEnvelopeBytes(new byte[16], transferId: 1, maxChunkPayloadBytes: LiteWireCodec.MaxRulesetChunkPayloadBytes + 1));
        Assert.Throws<ArgumentException>(() => LiteWireCodec.SplitEnvelopeBytes(new byte[ushort.MaxValue + 1], transferId: 1, maxChunkPayloadBytes: 1));

        // Exact max boundary (65,513 B payload + 22 B header == 65,535 B) succeeds
        byte[][] maxFrames = LiteWireCodec.SplitEnvelopeBytes(new byte[LiteWireCodec.MaxRulesetChunkPayloadBytes], transferId: 1, maxChunkPayloadBytes: LiteWireCodec.MaxRulesetChunkPayloadBytes);
        Assert.Single(maxFrames);
        Assert.Equal(LiteWireCodec.MaxRulesetPayloadBytes, maxFrames[0].Length);

        // ServerBridgeLite ctor validation
        static Task NoOpSend(FakePlayer _, byte[] __, string ___) => Task.CompletedTask;
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServerBridgeLite<FakePlayer>(new LiteBridgeOptions { Channel = "x", MaxRulesetChunkPayloadBytes = 0 }, NoOpSend));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServerBridgeLite<FakePlayer>(new LiteBridgeOptions { Channel = "x", MaxRulesetChunkPayloadBytes = LiteWireCodec.MaxRulesetChunkPayloadBytes + 1 }, NoOpSend));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServerBridgeLite<FakePlayer>(new LiteBridgeOptions { Channel = "x", MaxChatChunkPayloadBytes = 0 }, NoOpSend));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServerBridgeLite<FakePlayer>(new LiteBridgeOptions { Channel = "x", MaxChatChunkPayloadBytes = LiteWireCodec.MaxRulesetChunkPayloadBytes + 1 }, NoOpSend));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServerBridgeLite<FakePlayer>(new LiteBridgeOptions { Channel = "x", MaxReassembledBytes = 0 }, NoOpSend));
    }

    [Fact]
    public async Task ClientBridgeHost_RemoveSession_ImmediatelyFailsInFlightRpcOverlayGameStateAndPhase5Queries()
    {
        using var harness = new WirePeerHarness();
        await harness.CompleteHandshakeAsync();

        IServerModChannel channel = harness.Session.GetChannel("trade");
        TimeSpan longTimeout = TimeSpan.FromSeconds(30);

        Task<RpcPong> rpcTask = channel.RequestAsync<RpcPing, RpcPong>(new RpcPing(1, "hang"), timeout: longTimeout);
        Task<OverlayState> overlayTask = harness.Session.QueryOverlayStateAsync(timeout: longTimeout);
        Task<ClientInventorySnapshot> gameStateTask = harness.Session.QueryInventoryItemsAsync(1u, timeout: longTimeout);
        Task<string?> phase5Task = harness.Session.GetClipboardTextAsync(timeout: longTimeout);

        // Closing the session must fail all in-flight queries immediately (well before the 30s timeout).
        Assert.True(harness.Host.RemoveSession(ConnId));

        await Assert.ThrowsAsync<InvalidOperationException>(() => rpcTask.WaitAsync(TimeSpan.FromSeconds(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => overlayTask.WaitAsync(TimeSpan.FromSeconds(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => gameStateTask.WaitAsync(TimeSpan.FromSeconds(1)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => phase5Task.WaitAsync(TimeSpan.FromSeconds(1)));

        // Subsequent calls on the closed session fail immediately as well.
        await Assert.ThrowsAsync<InvalidOperationException>(() => channel.RequestAsync<RpcPing, RpcPong>(new RpcPing(2, "after-close"), timeout: longTimeout));
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Session.QueryOverlayStateAsync(timeout: longTimeout));
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Session.QueryInventoryItemsAsync(1u, timeout: longTimeout));
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Session.GetClipboardTextAsync(timeout: longTimeout));
    }

    private sealed class NullGatewaySink : IGatewayPacketSink
    {
        public Task SendPacketAsync(string connectionId, ushort opcode, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendChatReplyAsync(string connectionId, string text, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class DelegateGatewaySink(Action<string, ushort, ReadOnlyMemory<byte>> onPacket) : IGatewayPacketSink
    {
        public Task SendPacketAsync(string connectionId, ushort opcode, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            onPacket(connectionId, opcode, payload);
            return Task.CompletedTask;
        }

        public Task SendChatReplyAsync(string connectionId, string text, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class LegacyPre160SessionStub : IClientSession
    {
        public string ConnectionId => "legacy";
        public bool HasNativeHost => false;
        public ClientHandshake? Handshake => null;
        public NetTransportKind ActiveTransport => NetTransportKind.HostRuleset;
        public ClientBuildId ClientBuild => ClientBuildId.Unknown;
        public string? ExtenderVersion => null;
        public string? ClientSdkVersion => null;
        public string? ClientContentRowMapDigest => null;
        public string? ExpectedContentRowMapDigest => null;
        public bool? IsContentRowMapDigestMatched => null;
        public IReadOnlyCollection<InstalledClientModInfo> InstalledMods => [];
        public IReadOnlyCollection<string> ClientMods => [];
        public IClientUiSession Ui => throw new NotImplementedException();
        public IClientPhase1Session Phase1 => this;
        public IClientPhase2Session Phase2 => this;
        public IClientPhase4Session Phase4 => this;
        public bool HasClientMod(string modId, string? expectedPayloadHash = null) => false;
        public Task SendAsync<T>(string channel, T message, string? messageType = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SendAsync<T>(T message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public IDisposable On<T>(string channel, Action<IClientSession, T> handler, string? messageType = null) => throw new NotImplementedException();
        public IDisposable On<T>(string channel, Func<IClientSession, T, Task> handler, string? messageType = null) => throw new NotImplementedException();
        public IDisposable On<T>(string channel, Func<IClientSession, T, CancellationToken, Task> handler, string? messageType = null) => throw new NotImplementedException();
        public IDisposable On<T>(Action<IClientSession, T> handler, string? messageType = null) => throw new NotImplementedException();
        public IDisposable On<T>(Func<IClientSession, T, Task> handler, string? messageType = null) => throw new NotImplementedException();
        public IDisposable On<T>(Func<IClientSession, T, CancellationToken, Task> handler, string? messageType = null) => throw new NotImplementedException();
        public IClientCommandBatch BeginBatch() => throw new NotImplementedException();
        public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task BatchAsync(Func<IClientSession, Task> action, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task BatchAsync(Func<IClientSession, CancellationToken, Task> action, CancellationToken cancellationToken = default) => Task.CompletedTask;

        // Pre-1.6.0 IClientPhase1Session / Phase2 / Phase4 required members
        public Task<ServerSlotButtonHandle> RegisterSlotButtonAsync(ScreenSlot slot, string id, string text, SlotAttachmentOptions? options = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ServerSlotButtonHandle> RegisterSlotButtonAsync(ScreenSlot slot, string id, string text, Action<IClientSession> onClick, SlotAttachmentOptions? options = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ServerSlotButtonHandle> RegisterSlotButtonAsync(ScreenSlot slot, string id, string text, Func<IClientSession, Task> onClick, SlotAttachmentOptions? options = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ServerSlotButtonHandle> RegisterSlotButtonAsync(ScreenSlot slot, string id, string text, Func<IClientSession, CancellationToken, Task> onClick, SlotAttachmentOptions? options = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RemoveSlotButtonAsync(ScreenSlot slot, string id, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IDisposable> OnSlotButtonClickAsync(ScreenSlot slot, string id, Action<IClientSession> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IDisposable> OnSlotButtonClickAsync(ScreenSlot slot, string id, Func<IClientSession, Task> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IDisposable> OnSlotButtonClickAsync(ScreenSlot slot, string id, Func<IClientSession, CancellationToken, Task> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task ShowToastAsync(string title, string message, ToastSeverity severity = ToastSeverity.Info, int durationMs = 4000, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ServerHotkeyHandle> RegisterHotkeyAsync(string id, string displayName, KeyChord defaultChord, bool allowWhenTextInputFocused = false, bool suppressGameInput = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ServerHotkeyHandle> RegisterHotkeyAsync(string id, string displayName, string defaultChord, bool allowWhenTextInputFocused = false, bool suppressGameInput = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ServerHotkeyHandle> RegisterHotkeyAsync(string id, string displayName, KeyChord defaultChord, Func<IClientSession, ClientHotkeyTriggeredEvent, CancellationToken, Task> onTriggered, bool allowWhenTextInputFocused = false, bool suppressGameInput = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ServerHotkeyHandle> RegisterHotkeyAsync(string id, string displayName, string defaultChord, Func<IClientSession, ClientHotkeyTriggeredEvent, CancellationToken, Task> onTriggered, bool allowWhenTextInputFocused = false, bool suppressGameInput = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IDisposable> OnHotkeyAsync(string id, Action<IClientSession, ClientHotkeyTriggeredEvent> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IDisposable> OnHotkeyAsync(string id, Func<IClientSession, ClientHotkeyTriggeredEvent, Task> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IDisposable> OnHotkeyAsync(string id, Func<IClientSession, ClientHotkeyTriggeredEvent, CancellationToken, Task> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task UnregisterHotkeyAsync(string id, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ClientScreenStateSnapshot> QueryScreenStateAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ClientHoverStateSnapshot> QueryHoverStateAsync(bool refresh = true, TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IDisposable> OnScreenChangedAsync(Action<IClientSession, ClientScreenChangedEvent> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IDisposable> OnScreenChangedAsync(Func<IClientSession, ClientScreenChangedEvent, Task> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IDisposable> OnScreenChangedAsync(Func<IClientSession, ClientScreenChangedEvent, CancellationToken, Task> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IDisposable> OnHoverChangedAsync(Action<IClientSession, ClientHoverStateSnapshot> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IDisposable> OnHoverChangedAsync(Func<IClientSession, ClientHoverStateSnapshot, Task> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IDisposable> OnHoverChangedAsync(Func<IClientSession, ClientHoverStateSnapshot, CancellationToken, Task> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<ClientWorldEntitySnapshot>> QueryVisibleGroundItemsAsync(float? maxDistance = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<ClientWorldEntitySnapshot>> QueryWorldEntitiesAsync(ClientWorldEntityQuery? query = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ClientWorldEntitySnapshot?> QueryLocalPlayerAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ClientEntityStatsSnapshot> QueryEntityStatsAsync(uint entityId = 0, TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ClientStatValueSnapshot> QueryStatAsync(int statId, uint entityId = 0, TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AreaInfo?> QueryAreaInfoAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IDisposable> OnAreaChangedAsync(Action<IClientSession, ClientAreaChangedEvent> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IDisposable> OnAreaChangedAsync(Func<IClientSession, ClientAreaChangedEvent, Task> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IDisposable> OnAreaChangedAsync(Func<IClientSession, ClientAreaChangedEvent, CancellationToken, Task> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ItemFilterState> QueryItemFilterStateAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> ReloadItemFilterAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ItemFilterResult> EvaluateWorldItemFilterAsync(uint entityId, bool liveEvaluate = false, TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IDisposable> OnFilterReloadedAsync(Action<IClientSession, ItemFilterReloadedEventArgs> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IDisposable> OnFilterReloadedAsync(Func<IClientSession, ItemFilterReloadedEventArgs, Task> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IDisposable> OnFilterReloadedAsync(Func<IClientSession, ItemFilterReloadedEventArgs, CancellationToken, Task> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<CameraState> QueryCameraStateAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task SetCameraZoomOverrideAsync(float? zoomOverride, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ShowTooltipAsync(TooltipContent content, float screenX, float screenY, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task HideTooltipAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ServerItemTooltipRuleHandle> RegisterItemTooltipRuleAsync(ServerItemTooltipRule rule, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RemoveItemTooltipRuleAsync(string ruleId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<ServerStashAffinityRouteHandle> RegisterStashAffinityRouteAsync(ServerStashAffinityRouteRule rule, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ServerStashAffinityRouteHandle> RegisterStashAffinityRouteAsync(string id, ushort targetTabIndex, string? metadataPrefix = null, uint? itemClassId = null, StashKind? stashKind = null, bool replaceStockTargets = false, byte affinityId = 0, int priority = 0, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RemoveStashAffinityRouteAsync(string routeId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetPictureTextureAsync(string windowId, string controlPath, string texturePath, bool resizeToImage = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetComboBoxSelectedAsync(string windowId, string controlPath, int selectedIndex, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SelectTabAsync(string windowId, string controlPath, int tabIndex, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CreateItemGridAsync(string windowId, string parentControlPath, string gridId, UiItemGridOptions options, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetGridItemAsync(string windowId, string gridPath, ServerGridItem item, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveGridItemAsync(string windowId, string gridPath, string itemId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ClearGridAsync(string windowId, string gridPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IDisposable> OnGridCellClickAsync(string windowId, string gridPath, Action<IClientSession, ClientGridCellClickedEvent> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IDisposable> OnGridCellClickAsync(string windowId, string gridPath, Func<IClientSession, ClientGridCellClickedEvent, Task> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IDisposable> OnGridCellClickAsync(string windowId, string gridPath, Func<IClientSession, ClientGridCellClickedEvent, CancellationToken, Task> handler, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AudioChannelHandle> PlayAudioExAsync(string pathOrEvent, float volume = 1f, bool loop = false, TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task StopAudioAsync(AudioChannelHandle channel, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AudioChannelHandle> PlaySoundAtPositionAsync(string pathOrEvent, float x, float y, float z, float volume = 1f, float maxDistance = 1200f, bool loop = false, TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task SetAudioPositionAsync(AudioChannelHandle channel, float x, float y, float z, float maxDistance = 1200f, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<uint> SpawnClientObjectAsync(string metadataPath, float x, float y, float z = 0f, float rotationRadians = 0f, float scale = 1f, TimeSpan? timeout = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task RemoveClientObjectAsync(uint objectId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetExtendedU32StacksAsync(bool enabled, bool? formatMillions = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetEntityStackOverrideAsync(uint entityId, uint stackSize, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetCompactSocketsAsync(bool enabled, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}

using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Addresses;
using LocalExile.Client.Sdk.Extend;
using LocalExile.Client.Sdk.Protocol;
using LocalExile.Client.ServerBridge;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class GatewaySessionTransitionTests
{
    [Fact]
    public async Task PlayerLeaving_DuringAreaTransition_EvictsSessionEvenWhenPlayerNotYetClosed()
    {
        var adapter = new StubGatewayAdapter();
        string domainKey = $"area-transition-{Guid.NewGuid():N}";

        using LocalExileGatewayHost host = LocalExileGatewayHost.Create(new StubModContext("test-mod"), b => b
            .WithAdapter(adapter)
            .WithBus(attach: true, domainKey: domainKey));

        var area1Player = new StubPlayer("127.0.0.1:50001", 1, "ExileOne");
        string conn1 = adapter.GetConnectionId(area1Player);
        await adapter.FirePlayerEnteredAsync(area1Player);
        await SendHandshakeAsync(adapter, area1Player);

        Assert.Single(host.Bridge.Sessions);
        Assert.Equal(conn1, host.Bridge.Sessions.Single().ConnectionId);
        Assert.True(host.TryGetPlayer(conn1, out _));

        // Simulate LocalExile Gateway Travel.ChangeArea: PlayerLeaving("left the area") fires BEFORE
        // player.Closed is set to true, and Gateway never fires PlayerLeaving again when the old socket closes.
        Assert.False(area1Player.Closed);
        await adapter.FirePlayerLeavingAsync(area1Player, "left the area");

        Assert.Empty(host.Bridge.Sessions);
        Assert.False(host.TryGetPlayer(conn1, out _));

        // Client reconnects on a new socket in the destination area.
        var area2Player = new StubPlayer("127.0.0.1:50002", 2, "ExileOne");
        string conn2 = adapter.GetConnectionId(area2Player);
        await adapter.FirePlayerEnteredAsync(area2Player);
        await SendHandshakeAsync(adapter, area2Player);

        Assert.Single(host.Bridge.Sessions);
        Assert.Equal(conn2, host.Bridge.Sessions.Single().ConnectionId);
        Assert.True(host.TryGetPlayer(conn2, out _));
        Assert.False(host.TryGetPlayer(conn1, out _));

        GatewayBridgeBus.Clear(domainKey);
    }

    [Fact]
    public async Task PlayerEntered_PrunesPreviouslyClosedStaleSessions()
    {
        var adapter = new StubGatewayAdapter();
        string domainKey = $"prune-closed-{Guid.NewGuid():N}";

        using LocalExileGatewayHost host = LocalExileGatewayHost.Create(new StubModContext("test-mod"), b => b
            .WithAdapter(adapter)
            .WithBus(attach: true, domainKey: domainKey));

        var stalePlayer = new StubPlayer("127.0.0.1:51001", 10, "ExileOne");
        string staleConn = adapter.GetConnectionId(stalePlayer);
        await adapter.FirePlayerEnteredAsync(stalePlayer);
        await SendHandshakeAsync(adapter, stalePlayer);
        Assert.Single(host.Bridge.Sessions);

        // Old socket closes without PlayerLeaving firing.
        stalePlayer.Closed = true;

        var livePlayer = new StubPlayer("127.0.0.1:51002", 11, "ExileOne");
        string liveConn = adapter.GetConnectionId(livePlayer);
        await adapter.FirePlayerEnteredAsync(livePlayer);
        await SendHandshakeAsync(adapter, livePlayer);

        Assert.Single(host.Bridge.Sessions);
        Assert.Equal(liveConn, host.Bridge.Sessions.Single().ConnectionId);
        Assert.False(host.TryGetPlayer(staleConn, out _));
        Assert.True(host.TryGetPlayer(liveConn, out _));

        GatewayBridgeBus.Clear(domainKey);
    }

    [Fact]
    public async Task RemoveSessionOnDisconnect_False_PreservesSessionOnPlayerLeaving()
    {
        var adapter = new StubGatewayAdapter();
        string domainKey = $"keep-session-{Guid.NewGuid():N}";

        var bridge = new ClientBridgeHost(new LocalExileGatewaySink(_ => null, adapter));
        using IDisposable attached = LocalExileGatewayHost.Attach(
            new StubModContext("test-mod"),
            bridge,
            new LocalExileGatewayHostOptions
            {
                Adapter = adapter,
                AttachToBus = true,
                BusDomainKey = domainKey,
                RemoveSessionOnDisconnect = false,
            });

        var player = new StubPlayer("127.0.0.1:52001", 20, "ExileOne");
        string conn = adapter.GetConnectionId(player);
        await adapter.FirePlayerEnteredAsync(player);
        await SendHandshakeAsync(adapter, player);

        await adapter.FirePlayerLeavingAsync(player, "left the area");

        Assert.Single(bridge.Sessions);
        Assert.Equal(conn, bridge.Sessions.Single().ConnectionId);

        GatewayBridgeBus.Clear(domainKey);
    }

    [Fact]
    public async Task PlayerEntered_IsolatesFaultingStalePeerDuringPruning()
    {
        var adapter = new StubGatewayAdapter();
        string domainKey = $"prune-fault-{Guid.NewGuid():N}";
        var entered = new List<string>();

        using LocalExileGatewayHost host = LocalExileGatewayHost.Create(new StubModContext("test-mod"), b => b
            .WithAdapter(adapter)
            .WithBus(attach: true, domainKey: domainKey)
            .OnPlayerEntered(ctx => { entered.Add(ctx.ConnectionId); return Task.CompletedTask; }));

        var faultingStale = new StubPlayer("127.0.0.1:53001", 30, "StaleFault");
        var closedStale = new StubPlayer("127.0.0.1:53002", 31, "StaleClosed");
        string closedConn = adapter.GetConnectionId(closedStale);

        await adapter.FirePlayerEnteredAsync(faultingStale);
        await SendHandshakeAsync(adapter, faultingStale);
        await adapter.FirePlayerEnteredAsync(closedStale);
        await SendHandshakeAsync(adapter, closedStale);

        faultingStale.ThrowOnClosedCheck = true;
        closedStale.Closed = true;

        var livePlayer = new StubPlayer("127.0.0.1:53003", 32, "LiveExile");
        string liveConn = adapter.GetConnectionId(livePlayer);
        await adapter.FirePlayerEnteredAsync(livePlayer);
        await SendHandshakeAsync(adapter, livePlayer);

        Assert.Contains(liveConn, entered);
        Assert.False(host.TryGetPlayer(closedConn, out _));
        Assert.DoesNotContain(host.Bridge.Sessions, s => s.ConnectionId == closedConn);
        Assert.Contains(host.Bridge.Sessions, s => s.ConnectionId == liveConn);

        GatewayBridgeBus.Clear(domainKey);
    }

    [Fact]
    public async Task PlayerLeaving_LateEventForReplacedConnectionId_DoesNotEvictReplacementPlayer()
    {
        var adapter = new StubGatewayAdapter();
        string domainKey = $"late-leave-{Guid.NewGuid():N}";

        using LocalExileGatewayHost host = LocalExileGatewayHost.Create(new StubModContext("test-mod"), b => b
            .WithAdapter(adapter)
            .WithBus(attach: true, domainKey: domainKey));

        var oldPlayer = new StubPlayer("127.0.0.1:54001", 40, "ExileOld");
        var replacementPlayer = new StubPlayer("127.0.0.1:54001", 40, "ExileNew");
        string connId = adapter.GetConnectionId(oldPlayer);

        await adapter.FirePlayerEnteredAsync(oldPlayer);
        await SendHandshakeAsync(adapter, oldPlayer);

        // Replacement player takes over the same ConnectionId before oldPlayer's leave completes.
        await adapter.FirePlayerEnteredAsync(replacementPlayer);
        await SendHandshakeAsync(adapter, replacementPlayer);

        await adapter.FirePlayerLeavingAsync(oldPlayer, "left the area");

        Assert.True(host.TryGetPlayer(connId, out object? tracked));
        Assert.Same(replacementPlayer, tracked);
        Assert.Single(host.Bridge.Sessions);
        Assert.Equal(connId, host.Bridge.Sessions.Single().ConnectionId);

        GatewayBridgeBus.Clear(domainKey);
    }

    [Fact]
    public async Task PlayerEntered_PreservesActiveCoopPeer_AndLogsPruneFaultToModContextLogger()
    {
        var adapter = new StubGatewayAdapter();
        string domainKey = $"coop-prune-log-{Guid.NewGuid():N}";
        var modContext = new StubModContext("test-mod");

        using LocalExileGatewayHost host = LocalExileGatewayHost.Create(modContext, b => b
            .WithAdapter(adapter)
            .WithBus(attach: true, domainKey: domainKey));

        var activeCoopPeer = new StubPlayer("127.0.0.1:55001", 50, "CoopFriend");
        var faultingStale = new StubPlayer("127.0.0.1:55002", 51, "StaleFault");
        var closedStale = new StubPlayer("127.0.0.1:55003", 52, "StaleClosed");
        string coopConn = adapter.GetConnectionId(activeCoopPeer);
        string closedConn = adapter.GetConnectionId(closedStale);

        await adapter.FirePlayerEnteredAsync(activeCoopPeer);
        await SendHandshakeAsync(adapter, activeCoopPeer);
        await adapter.FirePlayerEnteredAsync(faultingStale);
        await SendHandshakeAsync(adapter, faultingStale);
        await adapter.FirePlayerEnteredAsync(closedStale);
        await SendHandshakeAsync(adapter, closedStale);

        faultingStale.ThrowOnClosedCheck = true;
        closedStale.Closed = true;

        var enteringPlayer = new StubPlayer("127.0.0.1:55004", 53, "NewExile");
        string enteringConn = adapter.GetConnectionId(enteringPlayer);
        await adapter.FirePlayerEnteredAsync(enteringPlayer);
        await SendHandshakeAsync(adapter, enteringPlayer);

        Assert.True(host.TryGetPlayer(coopConn, out _));
        Assert.Contains(host.Bridge.Sessions, s => s.ConnectionId == coopConn);
        Assert.False(host.TryGetPlayer(closedConn, out _));
        Assert.DoesNotContain(host.Bridge.Sessions, s => s.ConnectionId == closedConn);
        Assert.True(host.TryGetPlayer(enteringConn, out _));
        Assert.Contains(modContext.Logs, msg => msg.Contains("Failed to prune stale session", StringComparison.Ordinal));

        GatewayBridgeBus.Clear(domainKey);
    }

    private static Task SendHandshakeAsync(StubGatewayAdapter adapter, StubPlayer player)
    {
        ModEnvelope hsEnv = MessageCodec.CreateTypedEnvelope(MessageCodec.SystemChannel, new ClientHandshake(
            SdkVersion.Current, SdkVersion.Current, ClientBuildId.Build3293d, "3.29.3d", SdkVersion.ProtocolVersion,
            [], ["ruleset.0x2c9"]), sequence: 1);
        byte[] inner = MessageCodec.EncodeEnvelope(hsEnv);
        return adapter.FireRulesetAsync(player, IRulesetRegistry.DefaultHostChannelRulesetId, inner);
    }

    private sealed class StubModContext(string id)
    {
        public string Id { get; } = id;
        public List<string> Logs { get; } = [];
        public void Log(string message) => Logs.Add(message);
    }

    private sealed class StubPlayer(string remote, int id, string characterName)
    {
        public string Remote { get; } = remote;
        public int Id { get; } = id;
        public string CharacterName { get; } = characterName;
        public bool Closed { get; set; }
        public bool ThrowOnClosedCheck { get; set; }
    }

    private sealed class StubGatewayAdapter : ILocalExileGatewayAdapter
    {
        private readonly List<(byte RulesetId, Func<object, string, ReadOnlyMemory<byte>, Task<bool>> Handler)> _rulesetHandlers = [];
        private readonly List<Func<object, Task>> _enteredHandlers = [];
        private readonly List<Func<object, string, Task>> _leavingHandlers = [];

        public bool SupportsCoreClientChannel => true;
        public string? TryGetOwnerId(object modContext) => (modContext as StubModContext)?.Id;
        public Action<string>? TryGetLogger(object modContext) =>
            modContext is StubModContext ctx ? ctx.Log : null;
        public string GetConnectionId(object player) { var p = (StubPlayer)player; return $"{p.Remote}#{p.Id}"; }
        public string GetCharacterName(object player) => ((StubPlayer)player).CharacterName;
        public bool IsPlayerClosed(object player)
        {
            var p = (StubPlayer)player;
            if (p.ThrowOnClosedCheck)
            {
                throw new InvalidOperationException("Simulated disposed player reflection fault.");
            }

            return p.Closed;
        }
        public object? TryGetClientChannel(object player) => null;
        public Task SendPacketAsync(object player, ushort opcode, ReadOnlyMemory<byte> payload, string? log, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task SendChatReplyAsync(object player, string text, CancellationToken cancellationToken) => Task.CompletedTask;

        public IDisposable SubscribeRuleset(string ownerId, byte rulesetId, Func<object, string, ReadOnlyMemory<byte>, Task<bool>> onRuleset)
        {
            _rulesetHandlers.Add((rulesetId, onRuleset));
            return NoopDisposable.Instance;
        }

        public IDisposable SubscribeClientCommand(string ownerId, Func<object, string, string, Task<bool>> onClientCommand) => NoopDisposable.Instance;
        public IDisposable SubscribePacket(string ownerId, ushort opcode, Func<object, byte[], Task<bool>> onPacket) => NoopDisposable.Instance;
        public IDisposable SubscribeCommand(string ownerId, string name, string usage, Func<object, string[], Task> onCommand) => NoopDisposable.Instance;

        public IDisposable SubscribePlayerEntered(string ownerId, Func<object, Task> onEntered)
        {
            _enteredHandlers.Add(onEntered);
            return NoopDisposable.Instance;
        }

        public IDisposable SubscribePlayerLeaving(string ownerId, Func<object, string, Task> onLeaving)
        {
            _leavingHandlers.Add(onLeaving);
            return NoopDisposable.Instance;
        }

        public IDisposable? SubscribeClientReady(string ownerId, Func<object, Task> onClientReady) => NoopDisposable.Instance;
        public IDisposable? SubscribeClientMessage(string ownerId, Func<GatewayClientMessageContext, Task<bool>> onClientMessage) => NoopDisposable.Instance;
        public IDisposable? SubscribeCosmeticChanged(string ownerId, Func<GatewayCosmeticChangeContext, Task> onCosmeticChanged) => NoopDisposable.Instance;
        public IDisposable? SubscribeCharacterCreated(string ownerId, Func<GatewayCharacterCreatedContext, Task> onCharacterCreated) => NoopDisposable.Instance;

        public async Task FirePlayerEnteredAsync(StubPlayer player)
        {
            foreach (var h in _enteredHandlers)
            {
                await h(player).ConfigureAwait(false);
            }
        }

        public async Task FirePlayerLeavingAsync(StubPlayer player, string reason)
        {
            foreach (var h in _leavingHandlers)
            {
                await h(player, reason).ConfigureAwait(false);
            }
        }

        public async Task FireRulesetAsync(StubPlayer player, byte rulesetId, byte[] innerPayload)
        {
            string connId = GetConnectionId(player);
            foreach (var (rid, h) in _rulesetHandlers)
            {
                if (rid == rulesetId)
                {
                    await h(player, connId, innerPayload).ConfigureAwait(false);
                }
            }
        }

        private sealed class NoopDisposable : IDisposable
        {
            public static NoopDisposable Instance { get; } = new();
            public void Dispose() { }
        }
    }
}

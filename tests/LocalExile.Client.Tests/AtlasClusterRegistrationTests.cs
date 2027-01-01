using LocalExile.Client.Host.Native;
using Xunit;

namespace LocalExile.Client.Host.Tests;

public sealed class AtlasClusterRegistrationTests
{
    [Fact]
    public void UninitializedBridgeChecksInitializationBeforeRewriteInputValidation()
    {
        var bridge = (NativeShimBridge)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(NativeShimBridge));
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.RegisterAtlasClusterEmptyNodeRewrite(null!, "target"));
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.RegisterAtlasClusterEmptyNodeRewrite("src_", null!));
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.RegisterAtlasClusterEmptyNodeRewrite("", "target"));
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.RegisterAtlasClusterEmptyNodeRewrite("src_", ""));
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.RegisterAtlasClusterEmptyNodeRewrite("src_\0x", "target"));
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.RegisterAtlasClusterEmptyNodeRewrite("src_", "target\0x"));
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.RegisterAtlasClusterEmptyNodeRewrite(new string('a', 129), "target"));
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.RegisterAtlasClusterEmptyNodeRewrite("src_", new string('b', 129)));
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.RegisterAtlasClusterEmptyNodeRewrite("\uD800", "target"));
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.RegisterAtlasClusterEmptyNodeRewrite("src_", "\uDC00"));
    }

    [Fact]
    public void UninitializedBridgeReturnsErrNotInitializedAndZeroMarker()
    {
        var bridge = (NativeShimBridge)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(NativeShimBridge));
        Assert.False(bridge.SupportsAtlasClusterRegistration);
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.RegisterAtlasClusterAlsoGrant(100u, 200u));
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.ClearAtlasClusterAlsoGrants());
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.RegisterAtlasClusterEmptyNodeRewrite("src_", "dst_"));
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.ClearAtlasClusterEmptyNodeRewrites());
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.SetAtlasClusterMarkerStatId(12345u));
        Assert.Equal(0u, bridge.GetAtlasClusterMarkerStatId());
    }

    [Fact]
    public void SimulatedBridgeImplementsINativeBridgeAtlasClusterRegistration()
    {
        // Intentionally verify dispatch through INativeBridge rather than the concrete type.
#pragma warning disable CA1859
        var sim = new SimulatedNativeBridge();
        INativeBridge bridge = sim;
        using (bridge)
        {
            Assert.True(bridge.SupportsAtlasClusterRegistration);
            Assert.Equal(0u, bridge.GetAtlasClusterMarkerStatId());
            Assert.Equal(NmStatus.Ok, bridge.SetAtlasClusterMarkerStatId(12345u));
            Assert.Equal(12345u, bridge.GetAtlasClusterMarkerStatId());
            // 0 is a no-op (matches Core LE#2579 SetMarkerStatId).
            Assert.Equal(NmStatus.Ok, bridge.SetAtlasClusterMarkerStatId(0u));
            Assert.Equal(12345u, bridge.GetAtlasClusterMarkerStatId());
            // Stacked override: removing mod B restores mod A instead of clearing to 0.
            Assert.Equal(NmStatus.Ok, bridge.SetAtlasClusterMarkerStatId(54321u));
            Assert.Equal(54321u, bridge.GetAtlasClusterMarkerStatId());
            sim.RemoveAtlasClusterMarkerStatId(54321u);
            Assert.Equal(12345u, bridge.GetAtlasClusterMarkerStatId());
            sim.RemoveAtlasClusterMarkerStatId(12345u);
            Assert.Equal(0u, bridge.GetAtlasClusterMarkerStatId());

            Assert.Equal(NmStatus.ErrInvalidArg, bridge.RegisterAtlasClusterAlsoGrant(0u, 200u));
            Assert.Equal(NmStatus.ErrInvalidArg, bridge.RegisterAtlasClusterAlsoGrant(100u, 0u));
            Assert.Equal(NmStatus.ErrInvalidArg, bridge.RegisterAtlasClusterAlsoGrant(100u, 100u));
            Assert.Equal(NmStatus.Ok, bridge.RegisterAtlasClusterAlsoGrant(100u, 200u));
            Assert.Equal(NmStatus.Ok, bridge.ClearAtlasClusterAlsoGrants());

            Assert.Equal(NmStatus.ErrInvalidArg, bridge.RegisterAtlasClusterEmptyNodeRewrite(null!, "dst_"));
            Assert.Equal(NmStatus.ErrInvalidArg, bridge.RegisterAtlasClusterEmptyNodeRewrite("src_", null!));
            Assert.Equal(NmStatus.ErrInvalidArg, bridge.RegisterAtlasClusterEmptyNodeRewrite("", "dst_"));
            Assert.Equal(NmStatus.ErrInvalidArg, bridge.RegisterAtlasClusterEmptyNodeRewrite("src_", ""));
            Assert.Equal(NmStatus.ErrInvalidArg, bridge.RegisterAtlasClusterEmptyNodeRewrite(new string('a', 129), "dst_"));
            Assert.Equal(NmStatus.ErrInvalidArg, bridge.RegisterAtlasClusterEmptyNodeRewrite("\uD800", "dst_"));
            Assert.Equal(NmStatus.ErrInvalidArg, bridge.RegisterAtlasClusterEmptyNodeRewrite("src_", "\uDC00"));
            Assert.Equal(NmStatus.Ok, bridge.RegisterAtlasClusterEmptyNodeRewrite("src_", "dst_"));
            Assert.Equal(NmStatus.Ok, bridge.ClearAtlasClusterEmptyNodeRewrites());

            // Also-grants are unbounded (matching Core LE#2579 ordered registration semantics).
            for (uint i = 1; i <= 300; i++)
            {
                Assert.Equal(NmStatus.Ok, bridge.RegisterAtlasClusterAlsoGrant(i, i + 10000u));
            }

            Assert.Equal(NmStatus.Ok, bridge.RegisterAtlasClusterAlsoGrant(1u, 20001u)); // upsert existing allowed

            // Bounds cap: 256 empty-node rewrites.
            for (int i = 0; i < 256; i++)
            {
                Assert.Equal(NmStatus.Ok, bridge.RegisterAtlasClusterEmptyNodeRewrite($"p_{i}_", $"t_{i}"));
            }

            Assert.Equal(NmStatus.ErrQueueFull, bridge.RegisterAtlasClusterEmptyNodeRewrite("overflow_", "t"));
            Assert.Equal(NmStatus.Ok, bridge.RegisterAtlasClusterEmptyNodeRewrite("p_0_", "t_0_updated"));
        }

        // Post-dispose guards.
        Assert.False(bridge.SupportsAtlasClusterRegistration);
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.RegisterAtlasClusterAlsoGrant(1u, 2u));
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.ClearAtlasClusterAlsoGrants());
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.RegisterAtlasClusterEmptyNodeRewrite("a_", "b_"));
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.ClearAtlasClusterEmptyNodeRewrites());
        Assert.Equal(NmStatus.ErrNotInitialized, bridge.SetAtlasClusterMarkerStatId(55u));
        Assert.Equal(0u, bridge.GetAtlasClusterMarkerStatId());
    }
}

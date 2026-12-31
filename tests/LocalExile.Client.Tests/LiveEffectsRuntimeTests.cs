using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using LocalExile.Client.AssetPipeline.Mesh;
using LocalExile.Client.Host;
using LocalExile.Client.Host.Loading;
using LocalExile.Client.Host.Native;
using LocalExile.Client.Sdk;
using LocalExile.Client.Sdk.Engine;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class LiveEffectsRuntimeTests
{
    [Fact]
    public unsafe void Abi0110_LayoutAndOffsetsMatchNativeHeader()
    {
        Assert.Equal(0x00000C00u, NativeShimConstants.AbiVersion);
        Assert.Equal(1936, sizeof(NmAbiTable));
        Assert.Equal(64, sizeof(NmActorState));
        Assert.Equal(40, sizeof(NmEffectPlacement));
        Assert.Equal(0x30, (int)Marshal.OffsetOf<NmActorState>(nameof(NmActorState.AnimationElapsedTime)));
        Assert.Equal(0x34, (int)Marshal.OffsetOf<NmActorState>(nameof(NmActorState.AnimationDuration)));
        Assert.Equal(0x38, (int)Marshal.OffsetOf<NmActorState>(nameof(NmActorState.AnimationPlaybackSpeed)));
        Assert.Equal(0x3C, (int)Marshal.OffsetOf<NmActorState>(nameof(NmActorState.AnimationNormalizedProgress)));
        Assert.Equal(8 + 233 * 8, (int)Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.WorldPlayEffectEx)));
        Assert.Equal(8 + 234 * 8, (int)Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.WorldEffectSetTransform)));
        Assert.Equal(8 + 235 * 8, (int)Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.WorldEffectSetParam)));
        Assert.Equal(8 + 236 * 8, (int)Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.WorldEffectStop)));
        Assert.Equal(8 + 237 * 8, (int)Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.WorldPreloadEffect)));
        Assert.Equal(8 + 238 * 8, (int)Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.SetShaderDiagCallback)));
        Assert.Equal(8 + 239 * 8, (int)Marshal.OffsetOf<NmAbiTable>(nameof(NmAbiTable.WorldGetBoneWorldPosition)));
    }

    [Fact]
    public void EffectHandle_And_EffectPlacement_WorkAsExpected()
    {
        Assert.False(EffectHandle.Invalid.IsValid);
        Assert.True(new EffectHandle(42).IsValid);

        var worldPt = EffectPlacement.AtWorldPoint(
            new WorldPosition3D(10f, 20f, 30f), rotationRadians: 1.5f, scale: 2f);
        Assert.Equal(new WorldPosition3D(10f, 20f, 30f), worldPt.WorldPosition);
        Assert.Null(worldPt.EntityId);
        Assert.Equal(1.5f, worldPt.RotationRadians);
        Assert.Equal(2f, worldPt.Scale);

        var entityPt = EffectPlacement.AtEntity(
            entityId: 77, boneName: "head", offset: new WorldPosition3D(0f, 0f, 5f));
        Assert.Null(entityPt.WorldPosition);
        Assert.Equal(77u, entityPt.EntityId);
        Assert.Equal("head", entityPt.BoneName);
        Assert.Equal(new WorldPosition3D(0f, 0f, 5f), entityPt.Offset);
    }

    [Fact]
    public void WorldService_EffectLifecycle_And_AreaCleanup()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);

        Assert.True(host.World.PreloadEffect("Metadata/Effects/BossBeam.ao"));
        Assert.True(bridge.IsEffectPreloaded("Metadata/Effects/BossBeam.ao"));

        EffectHandle h1 = host.World.PlayEffect(
            "Metadata/Effects/BossBeam.ao",
            EffectPlacement.AtWorldPoint(new WorldPosition3D(1f, 2f, 3f)));
        Assert.True(h1.IsValid);
        Assert.Equal(1, bridge.ActiveSimulatedEffectCount);

        Assert.True(host.World.SetTransform(h1, new WorldPosition3D(4f, 5f, 6f), 0.75f, 1.5f));
        Assert.True(host.World.SetParameter(h1, "BeamIntensity", 2.0f, 1.0f, 0.5f, 1.0f));
        Assert.False(host.World.SetTransform(EffectHandle.Invalid, default, 0f));
        Assert.False(host.World.SetParameter(h1, "", 1f));

        host.World.Stop(h1, letParticlesFinish: true);
        Assert.Equal(0, bridge.ActiveSimulatedEffectCount);

        EffectHandle h2 = host.World.PlayEffect("Metadata/Effects/Aura.ao", EffectPlacement.AtEntity(0));
        Assert.True(h2.IsValid);
        Assert.Equal(1, bridge.ActiveSimulatedEffectCount);

        // AreaEntered must NOT wipe effects already spawned in the current area (live r9 race).
        bridge.SimulateAreaEntered(
            new AreaInfo("1_1_town", "Lioneye's Watch", 1, 1, 1, 0x0011, true, false, false, []));
        Assert.Equal(1, bridge.ActiveSimulatedEffectCount);

        // AreaLeft automatically cleans up live effect handles.
        bridge.SimulateAreaLeft("1_1_town");
        Assert.Equal(0, bridge.ActiveSimulatedEffectCount);
    }

    [Fact]
    public void WorldService_Dispose_StopsActiveEffects_UnsubscribesAreaLeft_AndRejectsPlayEffect()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);

        EffectHandle h1 = host.World.PlayEffect(
            "Metadata/Effects/Beam.ao",
            EffectPlacement.AtWorldPoint(new WorldPosition3D(1f, 2f, 3f)));
        Assert.True(h1.IsValid);
        Assert.Equal(1, bridge.ActiveSimulatedEffectCount);

        ((IDisposable)host.World).Dispose();
        Assert.Equal(0, bridge.ActiveSimulatedEffectCount);

        // AreaLeft after dispose must not throw or touch disposed state.
        bridge.SimulateAreaLeft("1_1_town");
        Assert.Equal(0, bridge.ActiveSimulatedEffectCount);

        // Post-dispose PlayEffect returns Invalid and does not leak handles.
        EffectHandle afterDispose = host.World.PlayEffect(
            "Metadata/Effects/Beam.ao",
            EffectPlacement.AtWorldPoint(new WorldPosition3D(1f, 2f, 3f)));
        Assert.False(afterDispose.IsValid);
        Assert.Equal(0, bridge.ActiveSimulatedEffectCount);
    }

    [Fact]
    public void BoneWorldPosition_And_ActorAnimationTiming()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);

        bridge.SetSimulatedBoneWorldPosition(123u, "right_hand", new WorldPosition3D(12f, 34f, 56f));
        Assert.True(host.World.TryGetBoneWorldPosition(123u, "right_hand", out WorldPosition3D pos));
        Assert.Equal(new WorldPosition3D(12f, 34f, 56f), pos);
        Assert.Equal(new WorldPosition3D(12f, 34f, 56f), host.World.GetBoneWorldPosition(123u, "right_hand"));
        Assert.Null(host.World.GetBoneWorldPosition(123u, "missing_bone"));

        var defaultActor = new ActorStateInfo(1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        Assert.Equal(0f, defaultActor.AnimationElapsedTime);
        Assert.Equal(0f, defaultActor.AnimationDuration);
        Assert.Equal(0f, defaultActor.AnimationPlaybackSpeed);
        Assert.Equal(0f, defaultActor.AnimationNormalizedProgress);

        var timedActor = new ActorStateInfo(1, 10, 9, 0x02, 0, 100, 1, 0, 0, 0, 0, 0, 1, 0)
        {
            AnimationElapsedTime = 0.5f,
            AnimationDuration = 2.0f,
            AnimationPlaybackSpeed = 1.25f,
            AnimationNormalizedProgress = 0.25f,
        };
        Assert.Equal(0.5f, timedActor.AnimationElapsedTime);
        Assert.Equal(2.0f, timedActor.AnimationDuration);
        Assert.Equal(1.25f, timedActor.AnimationPlaybackSpeed);
        Assert.Equal(0.25f, timedActor.AnimationNormalizedProgress);

        // Preserve SDK 1.9.0 binary ABI: primary constructor and Deconstruct must stay 14-parameter.
        var ctors = typeof(ActorStateInfo).GetConstructors();
        Assert.Contains(ctors, c => c.GetParameters().Length == 14);
        var deconstructs = typeof(ActorStateInfo).GetMethods().Where(m => m.Name == "Deconstruct").ToArray();
        Assert.Contains(deconstructs, m => m.GetParameters().Length == 14);
    }

    [Fact]
    public void ShaderDiagnostic_RoutesToHostLog()
    {
        var logs = new List<(string Level, string Category, string Message)>();
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge, new ClientHostOptions
        {
            LogSink = (lvl, cat, msg) => logs.Add((lvl, cat, msg)),
        });

        bridge.SimulateShaderDiagnostic(
            0x13CB2F72u, 1u, "Failed to create effect graph node \"TestNode\" in graph \"MyMod.fxgraph\"");
        bridge.SimulateShaderDiagnostic(0x8299791Fu, 2u, "[DXC] Shader compiled with errors: bad token");

        Assert.Contains(logs, l => l.Level == "WARN" && l.Message.Contains("Failed to create effect graph node"));
        Assert.Contains(logs, l => l.Level == "ERROR" && l.Message.Contains("[DXC] Shader compiled with errors"));
    }

    [Fact]
    public void PoeAstWriter_Allows255Bones_AndRejects256()
    {
        static AstBone MakeBone(int i) => new($"Bone_{i}", i == 0 ? -1 : 0, Matrix4x4.Identity);
        static AstAnimationClip MakeClip() => new("idle", 30, (byte)'l', [new AstBoneTrack(0, [], [], [])]);

        AstBone[] bones255 = Enumerable.Range(0, 255).Select(MakeBone).ToArray();
        byte[] ast255 = PoeAstWriter.WriteV7(bones255, [MakeClip()]);
        AstValidationInfo info = PoeAstWriter.ValidateV7(ast255);
        Assert.Equal(255, info.BoneCount);

        AstBone[] bones256 = Enumerable.Range(0, 256).Select(MakeBone).ToArray();
        Assert.Throws<ArgumentException>(() => PoeAstWriter.WriteV7(bones256, [MakeClip()]));
    }

    [Fact]
    public void SimulatedNativeBridge_RejectsNonFiniteFloatsInPlayTransformAndParam()
    {
        using var bridge = new SimulatedNativeBridge();

        Assert.False(bridge.PlayEffect(
            "Metadata/Effects/Test.ao",
            EffectPlacement.AtWorldPoint(new WorldPosition3D(float.NaN, 0f, 0f))).IsValid);
        Assert.False(bridge.PlayEffect(
            "Metadata/Effects/Test.ao",
            EffectPlacement.AtWorldPoint(
                new WorldPosition3D(0f, 0f, 0f), rotationRadians: float.PositiveInfinity)).IsValid);
        Assert.False(bridge.PlayEffect(
            "Metadata/Effects/Test.ao",
            EffectPlacement.AtWorldPoint(
                new WorldPosition3D(0f, 0f, 0f), scale: float.NaN)).IsValid);
        Assert.Equal(0, bridge.ActiveSimulatedEffectCount);

        EffectHandle valid = bridge.PlayEffect(
            "Metadata/Effects/Test.ao",
            EffectPlacement.AtWorldPoint(new WorldPosition3D(1f, 2f, 3f)));
        Assert.True(valid.IsValid);

        Assert.False(bridge.SetEffectTransform(
            valid, new WorldPosition3D(float.PositiveInfinity, 0f, 0f), 0f, 1f));
        Assert.False(bridge.SetEffectParameter(valid, "Intensity", float.NaN));
        Assert.False(bridge.SetEffectParameter(valid, "Color", 1f, float.PositiveInfinity, 0f, 1f));
        Assert.True(bridge.SetEffectParameter(valid, "Color", 1f, 0.5f, 0f, 1f));
    }

    [Theory]
    [InlineData("Metadata/Effects/Aura.epk")]
    [InlineData("Metadata/Effects/Aura.EPK")]
    public void WorldService_RejectsEpk_AndAcceptsAo(string epkPath)
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);

        Assert.False(host.World.PlayEffect(epkPath, EffectPlacement.AtEntity(0)).IsValid);
        Assert.False(host.World.PreloadEffect(epkPath));
        Assert.Throws<ArgumentException>(() => host.World.PlayEffect(1u, epkPath));
        Assert.Equal(0, bridge.ActiveSimulatedEffectCount);
        Assert.False(bridge.IsEffectPreloaded(epkPath));
        Assert.Empty(bridge.PlayedEffects);

        const string aoPath = "Metadata/Effects/Aura.ao";
        Assert.True(host.World.PlayEffect(aoPath, EffectPlacement.AtEntity(0)).IsValid);
        Assert.True(host.World.PreloadEffect(aoPath));
        host.World.PlayEffect(1u, aoPath);
        Assert.Equal((1u, aoPath), Assert.Single(bridge.PlayedEffects));
    }

    // The native shim test checks the same paths against Phase5Services::is_effect_asset_path.
    [Theory]
    [InlineData(" \\Metadata\\Effects\\Aura.AO\r\n", true)]
    [InlineData(".ao", false)]
    [InlineData("dir/.ao", false)]
    [InlineData("dir/a.ao/", false)]
    [InlineData("./a.ao", false)]
    [InlineData("../a.ao", false)]
    [InlineData("a//b.ao", false)]
    [InlineData("a.ao\u00A0", false)]
    public void SimulatedNativeBridge_MatchesNativeEffectAssetPathRule(string path, bool accepted)
    {
        using var bridge = new SimulatedNativeBridge();

        Assert.Equal(accepted, bridge.PlayEffect(path, EffectPlacement.AtEntity(0)).IsValid);
        Assert.Equal(accepted, bridge.PreloadEffect(path));
    }

    [Fact]
    public void SimulatedNativeBridge_PlayEffect_RejectsNullAndBlankPaths()
    {
        using var bridge = new SimulatedNativeBridge();

        Assert.Throws<ArgumentNullException>(() => bridge.PlayEffect(1u, null!));
        Assert.Throws<ArgumentException>(() => bridge.PlayEffect(1u, " "));
        Assert.Empty(bridge.PlayedEffects);
    }

    [Fact]
    public void TrackedWorldService_DisposePreventsEffectLeak_AndAreaChangeClearsOwned()
    {
        using var bridge = new SimulatedNativeBridge();
        using var host = new ClientHostRuntime(bridge);
        using var tracked = new ScopedGameServices.TrackedWorldService(
            host.World, host.Lifecycle, loader: null, modId: "test-mod");

        EffectHandle h1 = tracked.PlayEffect(
            "Metadata/Effects/Aura.ao", EffectPlacement.AtEntity(0));
        Assert.True(h1.IsValid);
        Assert.Equal(1, tracked.OwnedEffectCount);
        Assert.Equal(1, bridge.ActiveSimulatedEffectCount);

        // AreaEntered must NOT clear owned effects already spawned in the current area.
        bridge.SimulateAreaEntered(
            new AreaInfo("1_1_town", "Lioneye's Watch", 1, 1, 1, 0x0011, true, false, false, []));
        Assert.Equal(1, bridge.ActiveSimulatedEffectCount);
        Assert.Equal(1, tracked.OwnedEffectCount);

        // AreaLeft clears both WorldService active effects and TrackedWorldService owned set.
        bridge.SimulateAreaLeft("1_1_town");
        Assert.Equal(0, bridge.ActiveSimulatedEffectCount);
        Assert.Equal(0, tracked.OwnedEffectCount);

        // Spawn another effect, then dispose: effect is stopped and subsequent PlayEffect returns Invalid.
        EffectHandle h2 = tracked.PlayEffect(
            "Metadata/Effects/Beam.ao", EffectPlacement.AtWorldPoint(new WorldPosition3D(1f, 2f, 3f)));
        Assert.True(h2.IsValid);
        Assert.Equal(1, tracked.OwnedEffectCount);

        tracked.Dispose();
        Assert.Equal(0, tracked.OwnedEffectCount);
        Assert.Equal(0, bridge.ActiveSimulatedEffectCount);

        EffectHandle afterDispose = tracked.PlayEffect(
            "Metadata/Effects/Beam.ao", EffectPlacement.AtWorldPoint(new WorldPosition3D(1f, 2f, 3f)));
        Assert.False(afterDispose.IsValid);
        Assert.Equal(0, bridge.ActiveSimulatedEffectCount);

        // All ABI 0.11.0 wrappers on TrackedWorldService honor _disposed.
        Assert.False(tracked.SetTransform(h2, new WorldPosition3D(1f, 2f, 3f), 0f, 1f));
        Assert.False(tracked.SetParameter(h2, "Intensity", 1f));
        tracked.Stop(h2);
        Assert.False(tracked.PreloadEffect("Metadata/Effects/AfterDispose.ao"));
        Assert.False(bridge.IsEffectPreloaded("Metadata/Effects/AfterDispose.ao"));
        Assert.False(tracked.TryGetBoneWorldPosition(1, "head", out _));
        Assert.Null(tracked.GetBoneWorldPosition(1, "head"));
    }

    [Fact]
    public void WorldService_DisposedGuards_AndNonPositiveScaleNormalization()
    {
        using var bridge = new SimulatedNativeBridge();
        bridge.SetSimulatedBoneWorldPosition(1, "head", new WorldPosition3D(1f, 2f, 3f));
        using var host = new ClientHostRuntime(bridge);

        // Non-positive scale normalizes cleanly to 1f in SimulatedNativeBridge.PlayEffect.
        EffectHandle h = host.World.PlayEffect(
            "Metadata/Effects/Norm.ao",
            EffectPlacement.AtWorldPoint(new WorldPosition3D(1f, 2f, 3f), scale: 0f));
        Assert.True(h.IsValid);
        EffectHandle hNeg = host.World.PlayEffect(
            "Metadata/Effects/Norm.ao",
            EffectPlacement.AtWorldPoint(new WorldPosition3D(1f, 2f, 3f), scale: -2f));
        Assert.True(hNeg.IsValid);

        host.Dispose();
        Assert.False(host.World.SetTransform(h, new WorldPosition3D(4f, 5f, 6f), 0f, 1f));
        Assert.False(host.World.SetParameter(h, "Intensity", 1f));
        host.World.Stop(h);
        Assert.False(host.World.PreloadEffect("Metadata/Effects/AfterHostDispose.ao"));
        Assert.False(bridge.IsEffectPreloaded("Metadata/Effects/AfterHostDispose.ao"));
        Assert.False(host.World.TryGetBoneWorldPosition(1, "head", out _));
    }

    private static unsafe delegate* unmanaged[Cdecl]<uint, uint, byte*, void*, void> s_shaderDiagNativeCb;
    private static unsafe void* s_shaderDiagNativeUd;
    private static int s_shaderDiagRegisterCalls;
    private static int s_shaderDiagUnregisterCalls;
    private static NmStatus s_shaderDiagUnregisterStatus;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe NmStatus MockSetShaderDiagCallback(
        delegate* unmanaged[Cdecl]<uint, uint, byte*, void*, void> cb,
        void* userData)
    {
        if (cb is not null)
        {
            s_shaderDiagRegisterCalls++;
            s_shaderDiagNativeCb = cb;
            s_shaderDiagNativeUd = userData;
            return NmStatus.Ok;
        }

        s_shaderDiagUnregisterCalls++;
        s_shaderDiagNativeCb = null;
        s_shaderDiagNativeUd = null;
        return s_shaderDiagUnregisterStatus;
    }

    [Fact]
    public unsafe void NativeShimBridge_ShaderDiagDrainTimeout_AllowsReregister_AndRetriesOnDispose()
    {
        s_shaderDiagNativeCb = null;
        s_shaderDiagNativeUd = null;
        s_shaderDiagRegisterCalls = 0;
        s_shaderDiagUnregisterCalls = 0;
        s_shaderDiagUnregisterStatus = NmStatus.ErrQueueFull;

        NmAbiTable table = new()
        {
            AbiVersion = NativeShimConstants.AbiVersion,
            StructSize = (uint)sizeof(NmAbiTable),
            SetShaderDiagCallback = &MockSetShaderDiagCallback,
        };

        FieldInfo selfHandleField = typeof(NativeShimBridge).GetField(
            "_selfCallbackHandle", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // 1. Drain timeout on SetShaderDiagCallback(null) clears _shaderDiagHooked so re-register works,
        //    and Dispose retries drain and frees _selfCallbackHandle once drain succeeds.
        using (var bridge = new NativeShimBridge((nint)(&table)))
        {
            var received = new List<string>();
            bridge.SetShaderDiagCallback((_, _, msg) => received.Add("A:" + msg));
            Assert.Equal(1, s_shaderDiagRegisterCalls);
            Assert.True(s_shaderDiagNativeCb is not null);

            // Native clears callback pointer before returning QueueFull.
            bridge.SetShaderDiagCallback(null);
            Assert.Equal(1, s_shaderDiagUnregisterCalls);
            Assert.True(s_shaderDiagNativeCb is null);

            // Re-registration must invoke native SetShaderDiagCallback again.
            bridge.SetShaderDiagCallback((_, _, msg) => received.Add("B:" + msg));
            Assert.Equal(2, s_shaderDiagRegisterCalls);
            Assert.True(s_shaderDiagNativeCb is not null);

            byte[] msgUtf8 = Encoding.UTF8.GetBytes("[SHADER] Compilation error: test\0");
            fixed (byte* pMsg = msgUtf8)
            {
                s_shaderDiagNativeCb(1u, 2u, pMsg, s_shaderDiagNativeUd);
            }
            Assert.Single(received);
            Assert.Equal("B:[SHADER] Compilation error: test", received[0]);

            // Unhook again with QueueFull, then let Dispose retry drain and succeed.
            bridge.SetShaderDiagCallback(null);
            Assert.Equal(2, s_shaderDiagUnregisterCalls);

            s_shaderDiagUnregisterStatus = NmStatus.Ok;
            bridge.Dispose();
            Assert.Equal(3, s_shaderDiagUnregisterCalls);
            var h = (GCHandle)selfHandleField.GetValue(bridge)!;
            Assert.False(h.IsAllocated);
        }

        // 2. If Dispose retry also returns QueueFull (e.g. re-entrant unregister), _selfCallbackHandle stays alive.
        s_shaderDiagUnregisterStatus = NmStatus.ErrQueueFull;
        var bridge2 = new NativeShimBridge((nint)(&table));
        try
        {
            bridge2.SetShaderDiagCallback((_, _, _) => { });
            bridge2.SetShaderDiagCallback(null);
            int callsBeforeDispose = s_shaderDiagUnregisterCalls;
            bridge2.Dispose();
            Assert.Equal(callsBeforeDispose + 1, s_shaderDiagUnregisterCalls);
            var h2 = (GCHandle)selfHandleField.GetValue(bridge2)!;
            Assert.True(h2.IsAllocated);
        }
        finally
        {
            var h2 = (GCHandle)selfHandleField.GetValue(bridge2)!;
            if (h2.IsAllocated)
            {
                h2.Free();
            }
        }
    }
}

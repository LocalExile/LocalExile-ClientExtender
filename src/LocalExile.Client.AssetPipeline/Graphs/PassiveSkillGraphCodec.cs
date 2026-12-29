using System.Buffers.Binary;
using System.Collections.ObjectModel;
using LocalExile.Client.AssetPipeline.Codecs;

namespace LocalExile.Client.AssetPipeline.Graphs;

/// <summary>
/// A single node in a packed version-3 Path of Exile passive skill graph (<c>.psg</c>).
/// </summary>
public sealed record PassiveSkillGraphNode(
    uint Id,
    uint Orbit,
    uint OrbitIndex,
    IReadOnlyList<uint> Connections);

/// <summary>
/// A positioned node group in a packed version-3 Path of Exile passive skill graph (<c>.psg</c>).
/// </summary>
public sealed record PassiveSkillGraphGroup(
    float X,
    float Y,
    uint Association,
    uint BackgroundOverride,
    byte JewelPositionReference,
    IReadOnlyList<PassiveSkillGraphNode> Nodes);

/// <summary>
/// Structured in-memory representation of a Path of Exile version-3 <c>.psg</c> file.
/// </summary>
public sealed record PassiveSkillGraphDocument(
    byte Version,
    byte Kind,
    IReadOnlyList<byte> Orbits,
    IReadOnlyList<uint> Roots,
    IReadOnlyList<PassiveSkillGraphGroup> Groups)
{
    /// <summary>Expected binary format version for PoE 1 / 3.29 <c>.psg</c> files.</summary>
    public const byte ExpectedVersion = 3;

    /// <summary>Builds a lookup dictionary of all nodes by <see cref="PassiveSkillGraphNode.Id"/>.</summary>
    public IReadOnlyDictionary<uint, PassiveSkillGraphNode> BuildNodeIndex()
    {
        var map = new Dictionary<uint, PassiveSkillGraphNode>();
        foreach (PassiveSkillGraphGroup group in Groups)
        {
            foreach (PassiveSkillGraphNode node in group.Nodes)
            {
                map.TryAdd(node.Id, node);
            }
        }

        return new ReadOnlyDictionary<uint, PassiveSkillGraphNode>(map);
    }

    /// <summary>Builds each node's sorted undirected adjacency list (combining outgoing and incoming drawing edges).</summary>
    public IReadOnlyDictionary<uint, uint[]> BuildAdjacency()
    {
        var nodes = BuildNodeIndex();
        var adjacent = nodes.Keys.ToDictionary(id => id, _ => new SortedSet<uint>());
        foreach (PassiveSkillGraphNode node in nodes.Values)
        {
            foreach (uint target in node.Connections)
            {
                if (adjacent.TryGetValue(target, out SortedSet<uint>? targetSet))
                {
                    adjacent[node.Id].Add(target);
                    targetSet.Add(node.Id);
                }
            }
        }

        return new ReadOnlyDictionary<uint, uint[]>(adjacent.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray()));
    }
}

/// <summary>
/// Lossless binary version-3 <c>.psg</c> (PassiveSkillGraph) reader, writer, and validator.
/// </summary>
/// <remarks>
/// Binary layout (all multi-byte integers and floats little-endian, matching <c>GameServer.Data.PassiveSkillGraph</c>):
/// <list type="bullet">
///   <item><description><c>u8 version</c> (3), <c>u8 kind</c>, <c>u8 orbitCount</c>, <c>u8[orbitCount] orbits</c>.</description></item>
///   <item><description><c>u32 rootCount</c>, <c>u32[rootCount] roots</c>.</description></item>
///   <item><description><c>u32 groupCount</c>, followed by groups: <c>f32 x</c>, <c>f32 y</c>, <c>u32 association</c>,
///   <c>u32 backgroundOverride</c>, <c>u8 jewelPositionReference</c>, <c>u32 nodeCount</c>.</description></item>
///   <item><description>Each node: <c>u32 id</c>, <c>u32 orbit</c>, <c>u32 orbitIndex</c>, <c>u32 connectionCount</c>, <c>u32[connectionCount] connections</c>.</description></item>
/// </list>
/// </remarks>
public sealed class PassiveSkillGraphCodec : IAssetCodec<PassiveSkillGraphDocument>
{
    /// <summary>Shared stateless singleton instance.</summary>
    public static PassiveSkillGraphCodec Instance { get; } = new();

    /// <inheritdoc/>
    public PassiveSkillGraphDocument Parse(ReadOnlyMemory<byte> bytes, string path)
        => Parse(bytes.Span);

    /// <summary>Parses a version-3 <c>.psg</c> binary payload.</summary>
    public static PassiveSkillGraphDocument Parse(ReadOnlySpan<byte> bytes)
    {
        int pos = 0;
        byte version = ReadByte(bytes, ref pos);
        if (version != PassiveSkillGraphDocument.ExpectedVersion)
        {
            throw new InvalidDataException($"Unsupported passive graph version {version}; expected {PassiveSkillGraphDocument.ExpectedVersion}.");
        }

        byte kind = ReadByte(bytes, ref pos);
        byte orbitCount = ReadByte(bytes, ref pos);
        EnsureRemaining(bytes, pos, orbitCount);
        byte[] orbits = bytes.Slice(pos, orbitCount).ToArray();
        pos += orbitCount;

        int rootCount = ReadBoundedCount(bytes, ref pos, minimumBytesPerElement: 4);
        var roots = new uint[rootCount];
        for (int i = 0; i < rootCount; i++)
        {
            roots[i] = ReadUInt32(bytes, ref pos);
        }

        int groupCount = ReadBoundedCount(bytes, ref pos, minimumBytesPerElement: 21);
        var groups = new PassiveSkillGraphGroup[groupCount];
        for (int i = 0; i < groupCount; i++)
        {
            float x = ReadSingle(bytes, ref pos);
            float y = ReadSingle(bytes, ref pos);
            uint association = ReadUInt32(bytes, ref pos);
            uint backgroundOverride = ReadUInt32(bytes, ref pos);
            byte jewelPositionReference = ReadByte(bytes, ref pos);
            int nodeCount = ReadBoundedCount(bytes, ref pos, minimumBytesPerElement: 16);
            var nodes = new PassiveSkillGraphNode[nodeCount];
            for (int j = 0; j < nodeCount; j++)
            {
                uint id = ReadUInt32(bytes, ref pos);
                uint orbit = ReadUInt32(bytes, ref pos);
                uint orbitIndex = ReadUInt32(bytes, ref pos);
                int connectionCount = ReadBoundedCount(bytes, ref pos, minimumBytesPerElement: 4);
                var connections = new uint[connectionCount];
                for (int k = 0; k < connectionCount; k++)
                {
                    connections[k] = ReadUInt32(bytes, ref pos);
                }

                nodes[j] = new PassiveSkillGraphNode(id, orbit, orbitIndex, connections);
            }

            groups[i] = new PassiveSkillGraphGroup(x, y, association, backgroundOverride, jewelPositionReference, nodes);
        }

        if (pos != bytes.Length)
        {
            throw new InvalidDataException($"Trailing bytes in passive graph ({bytes.Length - pos} unexpected bytes).");
        }

        return new PassiveSkillGraphDocument(version, kind, orbits, roots, groups);
    }

    /// <inheritdoc/>
    public byte[] Write(PassiveSkillGraphDocument model)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(model.Orbits);
        ArgumentNullException.ThrowIfNull(model.Roots);
        ArgumentNullException.ThrowIfNull(model.Groups);
        if (model.Version != PassiveSkillGraphDocument.ExpectedVersion)
        {
            throw new InvalidDataException($"Unsupported passive graph version {model.Version}; expected {PassiveSkillGraphDocument.ExpectedVersion}.");
        }

        if (model.Orbits.Count > byte.MaxValue)
        {
            throw new InvalidDataException($"Too many passive graph orbits ({model.Orbits.Count}; max {byte.MaxValue}).");
        }

        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write(model.Version);
        writer.Write(model.Kind);
        writer.Write((byte)model.Orbits.Count);
        foreach (byte orbit in model.Orbits)
        {
            writer.Write(orbit);
        }

        writer.Write((uint)model.Roots.Count);
        foreach (uint root in model.Roots)
        {
            writer.Write(root);
        }

        writer.Write((uint)model.Groups.Count);
        foreach (PassiveSkillGraphGroup group in model.Groups)
        {
            ArgumentNullException.ThrowIfNull(group);
            ArgumentNullException.ThrowIfNull(group.Nodes);
            writer.Write(group.X);
            writer.Write(group.Y);
            writer.Write(group.Association);
            writer.Write(group.BackgroundOverride);
            writer.Write(group.JewelPositionReference);
            writer.Write((uint)group.Nodes.Count);
            foreach (PassiveSkillGraphNode node in group.Nodes)
            {
                ArgumentNullException.ThrowIfNull(node);
                ArgumentNullException.ThrowIfNull(node.Connections);
                writer.Write(node.Id);
                writer.Write(node.Orbit);
                writer.Write(node.OrbitIndex);
                writer.Write((uint)node.Connections.Count);
                foreach (uint target in node.Connections)
                {
                    writer.Write(target);
                }
            }
        }

        return output.ToArray();
    }

    /// <inheritdoc/>
    public IReadOnlyList<AssetDiagnostic> Validate(PassiveSkillGraphDocument model, string? path = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        var diagnostics = new List<AssetDiagnostic>();

        if (model.Version != PassiveSkillGraphDocument.ExpectedVersion)
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Error,
                "PSG001",
                $"Unsupported passive graph version {model.Version}; expected {PassiveSkillGraphDocument.ExpectedVersion}.",
                path,
                "header.version"));
        }

        if (model.Orbits is null)
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Error,
                "PSG008",
                "Passive graph Orbits collection is null.",
                path,
                "header.orbits"));
        }
        else if (model.Orbits.Count > byte.MaxValue)
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Error,
                "PSG002",
                $"Orbit count {model.Orbits.Count} exceeds uint8 maximum ({byte.MaxValue}).",
                path,
                "header.orbits"));
        }

        if (model.Roots is null)
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Error,
                "PSG008",
                "Passive graph Roots collection is null.",
                path,
                "roots"));
        }

        if (model.Groups is null)
        {
            diagnostics.Add(new AssetDiagnostic(
                AssetDiagnosticSeverity.Error,
                "PSG008",
                "Passive graph Groups collection is null.",
                path,
                "groups"));
            return diagnostics;
        }

        int orbitCount = model.Orbits?.Count ?? 0;
        var seenNodes = new Dictionary<uint, int>();
        for (int g = 0; g < model.Groups.Count; g++)
        {
            PassiveSkillGraphGroup? group = model.Groups[g];
            if (group is null)
            {
                diagnostics.Add(new AssetDiagnostic(
                    AssetDiagnosticSeverity.Error,
                    "PSG008",
                    $"Group {g} is null.",
                    path,
                    $"groups[{g}]"));
                continue;
            }

            if (!float.IsFinite(group.X) || !float.IsFinite(group.Y))
            {
                diagnostics.Add(new AssetDiagnostic(
                    AssetDiagnosticSeverity.Error,
                    "PSG003",
                    $"Group {g} has non-finite coordinates ({group.X}, {group.Y}).",
                    path,
                    $"groups[{g}]"));
            }

            if (group.Nodes is null)
            {
                diagnostics.Add(new AssetDiagnostic(
                    AssetDiagnosticSeverity.Error,
                    "PSG008",
                    $"Group {g} Nodes collection is null.",
                    path,
                    $"groups[{g}].nodes"));
                continue;
            }

            for (int n = 0; n < group.Nodes.Count; n++)
            {
                PassiveSkillGraphNode? node = group.Nodes[n];
                if (node is null)
                {
                    diagnostics.Add(new AssetDiagnostic(
                        AssetDiagnosticSeverity.Error,
                        "PSG008",
                        $"Node {n} in group {g} is null.",
                        path,
                        $"groups[{g}].nodes[{n}]"));
                    continue;
                }

                if (!seenNodes.TryAdd(node.Id, g))
                {
                    diagnostics.Add(new AssetDiagnostic(
                        AssetDiagnosticSeverity.Error,
                        "PSG004",
                        $"Duplicate passive graph node ID {node.Id} (already defined in group {seenNodes[node.Id]}).",
                        path,
                        $"groups[{g}].nodes[{n}]"));
                }

                if (model.Orbits is not null && node.Orbit >= (uint)orbitCount)
                {
                    diagnostics.Add(new AssetDiagnostic(
                        AssetDiagnosticSeverity.Warning,
                        "PSG007",
                        $"Node {node.Id} references orbit {node.Orbit}, which is outside orbit table length {orbitCount}.",
                        path,
                        $"node:{node.Id}"));
                }
            }
        }

        if (model.Roots is not null)
        {
            for (int r = 0; r < model.Roots.Count; r++)
            {
                uint rootId = model.Roots[r];
                if (!seenNodes.ContainsKey(rootId))
                {
                    diagnostics.Add(new AssetDiagnostic(
                        AssetDiagnosticSeverity.Error,
                        "PSG005",
                        $"Passive graph root {rootId} does not exist in any group.",
                        path,
                        $"roots[{r}]"));
                }
            }
        }

        for (int g = 0; g < model.Groups.Count; g++)
        {
            PassiveSkillGraphGroup? group = model.Groups[g];
            if (group?.Nodes is null)
            {
                continue;
            }

            for (int n = 0; n < group.Nodes.Count; n++)
            {
                PassiveSkillGraphNode? node = group.Nodes[n];
                if (node is null)
                {
                    continue;
                }

                if (node.Connections is null)
                {
                    diagnostics.Add(new AssetDiagnostic(
                        AssetDiagnosticSeverity.Error,
                        "PSG008",
                        $"Node {node.Id} Connections collection is null.",
                        path,
                        $"node:{node.Id}"));
                    continue;
                }

                foreach (uint target in node.Connections)
                {
                    if (!seenNodes.ContainsKey(target))
                    {
                        diagnostics.Add(new AssetDiagnostic(
                            AssetDiagnosticSeverity.Error,
                            "PSG006",
                            $"Passive graph edge {node.Id} -> {target} references missing target node {target}.",
                            path,
                            $"node:{node.Id}"));
                    }
                }
            }
        }

        return diagnostics;
    }

    private static byte ReadByte(ReadOnlySpan<byte> bytes, ref int pos)
    {
        EnsureRemaining(bytes, pos, 1);
        return bytes[pos++];
    }

    private static uint ReadUInt32(ReadOnlySpan<byte> bytes, ref int pos)
    {
        EnsureRemaining(bytes, pos, 4);
        uint value = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(pos, 4));
        pos += 4;
        return value;
    }

    private static float ReadSingle(ReadOnlySpan<byte> bytes, ref int pos)
    {
        EnsureRemaining(bytes, pos, 4);
        float value = BinaryPrimitives.ReadSingleLittleEndian(bytes.Slice(pos, 4));
        pos += 4;
        return value;
    }

    private static int ReadBoundedCount(ReadOnlySpan<byte> bytes, ref int pos, int minimumBytesPerElement)
    {
        uint count = ReadUInt32(bytes, ref pos);
        int remaining = bytes.Length - pos;
        if (count > (uint)(remaining / minimumBytesPerElement))
        {
            throw new InvalidDataException($"Passive graph count {count} exceeds remaining file size ({remaining} bytes).");
        }

        return (int)count;
    }

    private static void EnsureRemaining(ReadOnlySpan<byte> bytes, int pos, int needed)
    {
        if (needed < 0 || needed > bytes.Length - pos)
        {
            throw new InvalidDataException("Truncated passive graph.");
        }
    }
}

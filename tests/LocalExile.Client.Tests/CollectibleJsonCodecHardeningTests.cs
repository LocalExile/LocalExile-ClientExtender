using LocalExile.Client.Sdk.Protocol;
using Xunit;

namespace LocalExile.Client.Tests;

public sealed class CollectibleJsonCodecHardeningTests
{
    private sealed class CyclicNode
    {
        public string Name { get; set; } = string.Empty;
        public CyclicNode? Next { get; set; }
    }

    private sealed class DagContainer
    {
        public CyclicNode? First { get; set; }
        public CyclicNode? Second { get; set; }
    }

    [Flags]
    private enum BigFlags : ulong
    {
        None = 0,
        High = 1UL << 63,
        All = ulong.MaxValue,
    }

    [Fact]
    public void Serialize_SelfReferentialList_ThrowsCatchableInvalidOperationException()
    {
        var list = new List<object>();
        list.Add(list);

        var ex = Assert.Throws<InvalidOperationException>(() => CollectibleJsonCodec.Serialize(list));
        Assert.Contains("Circular reference", ex.Message, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<InvalidOperationException>(() => CollectibleJsonCodec.SerializeToUtf8Bytes(list));
    }

    [Fact]
    public void Serialize_SelfReferentialDictionary_ThrowsCatchableInvalidOperationException()
    {
        var dict = new Dictionary<string, object>();
        dict["self"] = dict;

        var ex = Assert.Throws<InvalidOperationException>(() => CollectibleJsonCodec.Serialize(dict));
        Assert.Contains("Circular reference", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Serialize_SelfReferentialPoco_ThrowsCatchableInvalidOperationException()
    {
        var node = new CyclicNode { Name = "root" };
        node.Next = node;

        var ex = Assert.Throws<InvalidOperationException>(() => CollectibleJsonCodec.Serialize(node));
        Assert.Contains("Circular reference", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Serialize_DeepNonCyclicChainExceedingMaxDepth_ThrowsInvalidOperationException()
    {
        var root = new CyclicNode { Name = "n0" };
        CyclicNode cur = root;
        for (int i = 1; i <= 70; i++)
        {
            var next = new CyclicNode { Name = $"n{i}" };
            cur.Next = next;
            cur = next;
        }

        Assert.Throws<InvalidOperationException>(() => CollectibleJsonCodec.Serialize(root));
    }

    [Fact]
    public void Serialize_SharedNonCyclicDagReference_SucceedsWithoutFalsePositive()
    {
        var shared = new CyclicNode { Name = "shared" };
        var container = new DagContainer { First = shared, Second = shared };

        string json = CollectibleJsonCodec.Serialize(container);
        Assert.Contains("\"first\":{\"name\":\"shared\"", json, StringComparison.Ordinal);
        Assert.Contains("\"second\":{\"name\":\"shared\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void SerializeAndDeserialize_UlongEnumWithBit63Set_RoundTripsCleanly()
    {
        string highJson = CollectibleJsonCodec.Serialize(BigFlags.High);
        Assert.Equal("9223372036854775808", highJson);
        Assert.Equal(BigFlags.High, CollectibleJsonCodec.Deserialize<BigFlags>(highJson));

        string maxJson = CollectibleJsonCodec.Serialize(BigFlags.All);
        Assert.Equal("18446744073709551615", maxJson);
        Assert.Equal(BigFlags.All, CollectibleJsonCodec.Deserialize<BigFlags>(maxJson));
    }
}

using Douze.Nodes;
using Douze.Workflow;
using Douze.Workflow.Cache;
using Xunit;

namespace Douze.Tests;

public class NodeObjectTests
{
    // Below and above the number of properties that are looked up with an index.
    [Theory]
    [InlineData(3)]
    [InlineData(NodeObject.IndexThreshold)]
    [InlineData(NodeObject.IndexThreshold + 1)]
    [InlineData(200)]
    public void PropertiesOfAnySize(int count)
    {
        var node = new NodeObject();

        for (var i = 0; i < count; i++)
        {
            node.Add("k" + i, i);
        }

        Assert.Equal(count, node.Count);
        Assert.Equal(Enumerable.Range(0, count).Select(x => "k" + x), node.Select(x => x.Key));
        Assert.Throws<ArgumentException>(() => node.Add("k1", 5));

        // A replaced value keeps its place.
        node["k1"] = 100;
        Assert.Equal("k1", node.ElementAt(1).Key);
        Assert.Equal(100, node["k1"]!.GetValue<int>());

        // A copy is independent of the object.
        var copy = node.ShallowClone();
        Assert.True(node.Remove("k0"));
        Assert.False(node.Remove("k0"));
        node["new"] = 1;
        copy["copy"] = 1;

        Assert.False(node.ContainsKey("k0"));
        Assert.Null(node["k0"]);
        Assert.Equal(count - 1, node["k" + (count - 1)]!.GetValue<int>());
        Assert.Equal(1, node["new"]!.GetValue<int>());
        Assert.False(node.ContainsKey("copy"));
        Assert.Equal(count + 1, copy.Count);
        Assert.Equal(0, copy["k0"]!.GetValue<int>());
        Assert.Null(copy["new"]);

        node.Clear();
        Assert.Empty(node);
        Assert.False(node.ContainsKey("k2"));
    }

    [Fact]
    public void TheHashDoesNotDependOnTheOrderNorOnTheSize()
    {
        var names = Enumerable.Range(0, 60).Select(x => "k" + x).ToArray();
        var node = new NodeObject(names.Select(x => new KeyValuePair<string, Node?>(x, x)));
        var reversed = new NodeObject(names.Reverse().Select(x => new KeyValuePair<string, Node?>(x, x)));

        Assert.Equal(NodeHash.Of(node), NodeHash.Of(reversed));
        reversed.Remove("k5");
        Assert.NotEqual(NodeHash.Of(node), NodeHash.Of(reversed));
    }

    [Fact]
    public void ALargeValueIsReadWhenItsPropertyIs()
    {
        var store = new Store();
        var large = new NodeObject { ["text"] = new string('x', 5000), ["n"] = 1 };
        var node = new NodeObject { ["title"] = "Title", ["item"] = large };
        var hash = NodeHash.Of(node);
        var bytes = store.Write(node);

        var read = store.Read(bytes);

        // The title, the hash and a copy with another property: what a step that passes a page on needs.
        Assert.Equal("Title", read["title"]!.GetValue<string>());
        Assert.True(read.ContainsKey("item"));
        Assert.Equal(hash, NodeHash.Of(read));
        var copy = read.ShallowClone();
        copy["url"] = "/a/";
        var again = store.Read(store.Write(copy));
        Assert.Equal(0, store.Loaded);

        // Every way to read the value gives the value.
        Assert.Equal(1, read["item"]!["n"]!.GetValue<int>());
        Assert.Equal(1, store.Loaded);
        Assert.IsType<NodeObject>(again["item"]);
        Assert.IsType<NodeObject>(again.Single(x => x.Key == "item").Value);
        Assert.Contains(((IDictionary<string, Node?>)again).Values, x => x is NodeObject);
        Assert.IsType<NodeObject>(((NodeObject)again.Clone())["item"]);
        Assert.Equal(NodeHash.Of(large), NodeHash.Of(again["item"]));
    }

    private sealed class Store : INodeStore, INodeSource
    {
        private readonly Dictionary<Hash128, byte[]> _nodes = [];

        public int Loaded { get; private set; }

        public byte[] Write(Node node)
        {
            using var memory = new MemoryStream();
            using var writer = new BinaryWriter(memory);
            NodeSerializer.Write(writer, node, this);
            return memory.ToArray();
        }

        public NodeObject Read(byte[] bytes) => (NodeObject)NodeSerializer.Read(new BinaryReader(new MemoryStream(bytes)), this)!;

        public void PutNode(Node node, Hash128 hash)
        {
            if (!_nodes.ContainsKey(hash))
            {
                _nodes[hash] = Write(node);
            }
        }

        public void PutMetadata(Metadata metadata) => throw new NotSupportedException();

        public Node GetNode(Hash128 hash)
        {
            Loaded++;
            return Read(_nodes[hash]);
        }

        public Metadata GetMetadata(Hash128 hash) => throw new NotSupportedException();
    }
}

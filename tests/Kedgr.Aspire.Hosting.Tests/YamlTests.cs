using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;

namespace Kedgr.Aspire.Hosting.Tests;

public class YamlTests
{
    // Probe on YamlDotNet 18.1.0: WithAttemptingUnquotedStringTypeDeserialization types a plain 8080 as
    // Int16, so this theory asserts the deserialized value is a string equal to the input.
    [Theory]
    [InlineData("8080")]
    [InlineData("1.0")]
    [InlineData("2026-01-01")]
    [InlineData(".inf")]
    [InlineData("-1")]
    [InlineData("0x10")]
    [InlineData("1e3")]
    [InlineData("true")]
    [InlineData("False")]
    [InlineData("yes")]
    [InlineData("NO")]
    [InlineData("on")]
    [InlineData("off")]
    [InlineData("y")]
    [InlineData("n")]
    [InlineData("null")]
    [InlineData("~")]
    [InlineData("")]
    [InlineData(" lead")]
    [InlineData("trail ")]
    [InlineData("a: b")]
    [InlineData("a #b")]
    [InlineData("#x")]
    [InlineData("-x")]
    [InlineData("@x")]
    [InlineData("`x")]
    [InlineData("*x")]
    [InlineData("&x")]
    [InlineData("!x")]
    [InlineData("%x")]
    [InlineData("|x")]
    [InlineData(">x")]
    [InlineData("'x")]
    [InlineData("\"x")]
    [InlineData("{x")]
    [InlineData("[x")]
    [InlineData("a\"b\\c\nd")]
    [InlineData("café")]
    [InlineData("ghcr.io/acme/api")]
    public void A_string_value_reads_back_as_the_same_string(string v)
    {
        var yaml = Yaml.Write(new YMap().Add("k", new YScalar(v)));
        var map = new DeserializerBuilder()
            .WithAttemptingUnquotedStringTypeDeserialization()
            .Build()
            .Deserialize<Dictionary<string, object>>(yaml);

        Assert.IsType<string>(map["k"]);
        Assert.Equal(v, (string)map["k"]);
    }

    [Theory]
    [InlineData("123")]
    [InlineData("1.5")]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("null")]
    public void A_key_YAML_would_read_as_a_number_or_boolean_is_quoted(string key)
    {
        var yaml = Yaml.Write(new YMap().Add(key, new YMap()));
        Assert.NotEqual(ScalarStyle.Plain, KeyStyle(yaml));
    }

    [Theory]
    [InlineData("ghcr.io")]
    [InlineData("web")]
    [InlineData("ConnectionStrings__x")]
    public void A_plain_key_stays_plain(string key)
    {
        var yaml = Yaml.Write(new YMap().Add(key, new YMap()));
        Assert.Equal(ScalarStyle.Plain, KeyStyle(yaml));
    }

    [Theory]
    [InlineData("abc\n")]
    [InlineData("ab\ncd")]
    public void ReadsAsString_is_false_when_the_value_holds_a_newline(string value)
    {
        Assert.False(Yaml.ReadsAsString(value));
    }

    [Fact]
    public void Typed_values_are_plain()
    {
        var yaml = Yaml.Write(new YMap().Add("port", 8080).AddTrue("x", true));
        var map = new DeserializerBuilder()
            .WithAttemptingUnquotedStringTypeDeserialization()
            .Build()
            .Deserialize<Dictionary<string, object>>(yaml);

        // YamlDotNet 18.1.0 types a plain 8080 as Int16; Convert.ToInt32 would also accept a quoted "8080".
        Assert.IsType<short>(map["port"]);
        Assert.Equal((short)8080, (short)map["port"]);
        Assert.IsType<bool>(map["x"]);
        Assert.True((bool)map["x"]);
    }

    [Fact]
    public void The_output_is_one_implicit_document_with_no_tags_or_anchors()
    {
        AssertOneImplicitDocument(Yaml.Write(new YMap().Add("k", "v")));
    }

    [Fact]
    public void A_long_value_stays_on_one_line()
    {
        var value = string.Join(' ', Enumerable.Repeat("word", 75));
        Assert.True(value.Length >= 300);
        var text = Yaml.Write(new YMap().Add("k", new YScalar(value)));
        Assert.Single(text.TrimEnd('\n').Split('\n'));
    }

    private static void AssertOneImplicitDocument(string text)
    {
        Assert.False(text.StartsWith("---", StringComparison.Ordinal));

        var starts = new List<DocumentStart>();
        var parser = new Parser(new StringReader(text));
        while (parser.MoveNext())
        {
            Assert.IsNotType<AnchorAlias>(parser.Current);
            if (parser.Current is DocumentStart start)
            {
                starts.Add(start);
            }

            if (parser.Current is NodeEvent node)
            {
                Assert.True(node.Anchor.IsEmpty);
                Assert.True(node.Tag.IsEmpty);
            }
        }

        var document = Assert.Single(starts);
        Assert.True(document.IsImplicit);
    }

    private static ScalarStyle KeyStyle(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        var root = Assert.IsType<YamlMappingNode>(stream.Documents[0].RootNode);
        var key = Assert.IsType<YamlScalarNode>(root.Children.Keys.Single());
        return key.Style;
    }
}

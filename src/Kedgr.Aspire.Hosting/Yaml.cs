using System.Globalization;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Kedgr.Aspire.Hosting;

// A small YAML tree written through YamlDotNet's emitter, so the output is one implicit document with no
// anchors or tags (Kedgr refuses both) and with every value that could be read as a number, boolean or
// null quoted (Kedgr refuses a number where it wants a string).

internal abstract class YNode;

internal sealed class YScalar(string value, bool forceQuote = false, bool typed = false) : YNode
{
    public string Value { get; } = value;
    public bool ForceQuote { get; } = forceQuote;

    /// <summary>A number or boolean, written plain so YAML reads it as one.</summary>
    public bool Typed { get; } = typed;
}

internal sealed class YSeq(IEnumerable<YNode> items, bool flow = false) : YNode
{
    public List<YNode> Items { get; } = [.. items];
    public bool Flow { get; } = flow;
}

internal sealed class YMap : YNode
{
    public List<(string Key, YNode Value)> Entries { get; } = [];

    public YMap Add(string key, YNode? value)
    {
        if (value is not null)
        {
            Entries.Add((key, value));
        }

        return this;
    }

    public YMap Add(string key, string? value) => value is null ? this : Add(key, new YScalar(value));

    public YMap Add(string key, int? value) =>
        value is null ? this : Add(key, new YScalar(value.Value.ToString(CultureInfo.InvariantCulture), typed: true));

    public YMap AddTrue(string key, bool value) => value ? Add(key, new YScalar("true", typed: true)) : this;

    public bool IsEmpty => Entries.Count == 0;
}

internal static partial class Yaml
{
    public static YSeq Strings(IEnumerable<string> values, bool flow = true) =>
        new(values.Select(v => new YScalar(v, forceQuote: true)), flow);

    public static string Write(YNode root)
    {
        var writer = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
        var emitter = new Emitter(writer, EmitterSettings.Default.WithBestWidth(int.MaxValue).WithNewLine("\n"));
        emitter.Emit(new StreamStart());
        emitter.Emit(new DocumentStart(null, null, isImplicit: true));
        Emit(emitter, root);
        emitter.Emit(new DocumentEnd(isImplicit: true));
        emitter.Emit(new StreamEnd());
        return writer.ToString();
    }

    private static void Emit(IEmitter emitter, YNode node)
    {
        switch (node)
        {
            case YScalar scalar:
                var plain = scalar.Typed || (!scalar.ForceQuote && ReadsAsString(scalar.Value));
                var style = plain ? ScalarStyle.Plain : ScalarStyle.DoubleQuoted;
                emitter.Emit(new Scalar(AnchorName.Empty, TagName.Empty, scalar.Value, style, true, true));
                break;
            case YSeq seq:
                emitter.Emit(new SequenceStart(AnchorName.Empty, TagName.Empty, true, seq.Flow ? SequenceStyle.Flow : SequenceStyle.Block));
                foreach (var item in seq.Items)
                {
                    Emit(emitter, item);
                }

                emitter.Emit(new SequenceEnd());
                break;
            case YMap map:
                emitter.Emit(new MappingStart(AnchorName.Empty, TagName.Empty, true, MappingStyle.Block));
                foreach (var (key, value) in map.Entries)
                {
                    Emit(emitter, new YScalar(key));
                    Emit(emitter, value);
                }

                emitter.Emit(new MappingEnd());
                break;
        }
    }

    /// <summary>
    /// True when a plain scalar with this text reads back as this same string: starts with a letter, holds only
    /// letters, digits, '_', '.', '/' and '-', and is not a word YAML reads as a boolean or null.
    /// </summary>
    internal static bool ReadsAsString(string value) =>
        PlainSafe().IsMatch(value) && !Reserved.Contains(value);

    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
    {
        "true", "false", "yes", "no", "on", "off", "y", "n", "null", "~",
    };

    // Plain only for values that start with a letter and hold no YAML indicator, so "8080", "1.0" and
    // "2026-01-01" are quoted. \z (not $) so a trailing newline does not count as the end.
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_./-]*\z")]
    private static partial Regex PlainSafe();
}

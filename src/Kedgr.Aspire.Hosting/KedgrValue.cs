using System.Text;

namespace Kedgr.Aspire.Hosting;

/// <summary>
/// A value as Kedgr can hold it: literal text and references to secrets, which the agent fills in at deploy time.
/// </summary>
internal sealed class KedgrValue
{
    private KedgrValue(IReadOnlyList<Part> parts) => Parts = parts;

    public IReadOnlyList<Part> Parts { get; }

    public static KedgrValue Literal(string text) => new([new Part(text, null)]);

    public static KedgrValue Secret(string name) => new([new Part(null, name)]);

    public static KedgrValue Concat(IEnumerable<KedgrValue> values) => new([.. values.SelectMany(v => v.Parts)]);

    public bool HasSecret => Parts.Any(p => p.SecretName is not null);

    /// <summary>The secret this value is, when it is exactly one secret and nothing else.</summary>
    public string? WholeSecret
    {
        get
        {
            var nonEmpty = Parts.Where(p => p.SecretName is not null || p.Text!.Length > 0).ToList();
            return nonEmpty is [{ SecretName: { } name }] ? name : null;
        }
    }

    public IEnumerable<string> SecretNames => Parts.Where(p => p.SecretName is not null).Select(p => p.SecretName!);

    /// <summary>The text of a value with no secret.</summary>
    public string Text => string.Concat(Parts.Select(p => p.Text ?? throw new InvalidOperationException("The value holds a secret.")));

    /// <summary>Kedgr's template syntax: <c>${NAME}</c> for a secret, <c>$$</c> for a literal dollar.</summary>
    public string Template
    {
        get
        {
            var sb = new StringBuilder();
            foreach (var part in Parts)
            {
                sb.Append(part.SecretName is { } name ? $"${{{name}}}" : part.Text!.Replace("$", "$$", StringComparison.Ordinal));
            }

            return sb.ToString();
        }
    }

    internal sealed record Part(string? Text, string? SecretName);
}

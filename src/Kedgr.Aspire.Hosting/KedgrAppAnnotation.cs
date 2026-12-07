using Aspire.Hosting.ApplicationModel;

namespace Kedgr.Aspire.Hosting;

/// <summary>How one Aspire resource becomes a Kedgr app.</summary>
public sealed class KedgrAppAnnotation : IResourceAnnotation
{
    /// <summary>The role name of an image app. Default: <c>web</c> with an HTTP endpoint, <c>worker</c> without.</summary>
    public string? Role { get; set; }

    /// <summary>Callbacks that change the generated app.</summary>
    internal List<Action<KedgrApp>> Callbacks { get; } = [];
}

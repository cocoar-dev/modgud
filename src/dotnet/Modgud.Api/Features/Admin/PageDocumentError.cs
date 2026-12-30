namespace Modgud.Api.Features.Admin;

/// <summary>
/// Why a page cannot be published. This is the body of the 400 answer: <see cref="Code"/> and the
/// element tell the page editor what to say in the author's language, <see cref="Message"/> is the
/// English text for API clients.
/// </summary>
public sealed record PageDocumentError(string Code, string Message)
{
    /// <summary>The element at fault; <c>null</c> when the document as a whole is.</summary>
    public string? ElementId { get; init; }

    /// <summary>The name the author sees in the editor, where the element has one.</summary>
    public string? ElementName { get; init; }

    public string? ElementType { get; init; }

    /// <summary>What was refused (an action, a data source, a composition) or the limit that was exceeded.</summary>
    public string? Value { get; init; }
}

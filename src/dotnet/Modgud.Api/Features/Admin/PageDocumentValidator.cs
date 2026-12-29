using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Modgud.Api.Features.Admin;

/// <summary>
/// Server-owned publish boundary for tenant-authored PageBuilder documents.
/// Browser validation improves authoring UX; this validator is the authority
/// that decides which JSON may reach anonymous authentication surfaces.
/// </summary>
public static partial class PageDocumentValidator
{
    private const int MinimumSchemaVersion = 4;

    /// <summary>
    /// Page Builder 3.0 stamps saved documents as 6. The only document change is
    /// <c>repeat.props.source</c> → <c>repeat.props.contextPath</c>, which the
    /// package migrates on every ingest path — so a stored v4/v5 document still
    /// opens, and both spellings can arrive here (see the repeat check below).
    /// </summary>
    private const int CurrentSchemaVersion = 6;
    private const int MaxNodes = 500;
    private const int MaxDepth = 30;
    private const int MaxCodeLength = 64 * 1024;
    private const int MaxVisualHtmlLength = 100_000;
    private const int MaxVisualCssLength = 50_000;

    private static readonly string[] PageCodeProperties = ["stateCode", "rootCode"];

    private static readonly HashSet<string> Slots =
        ["login", "password-forgot", "logout", "consent"];

    private static readonly HashSet<string> ElementTypes =
    [
        "page", "stack", "repeat", "card", "section", "divider", "spacer",
        "heading", "paragraph", "note", "feedback", "text-input",
        "password-input", "otp-input", "checkbox", "button", "link", "image",
        "visual-markup",
        "modgud-brand-header",
    ];

    private static readonly Dictionary<string, HashSet<string>> Actions = new(StringComparer.Ordinal)
    {
        ["login"] =
        [
            "auth:login", "auth:passkey", "auth:magic-link",
            "auth:request-login-code", "auth:verify-login-code",
            "auth:resend-login-code", "auth:back-to-email", "auth:toggle-language",
            "auth:forgot-password", "auth:register", "auth:external-provider",
            "legal:terms", "legal:privacy",
        ],
        ["password-forgot"] =
        [
            "auth:send-reset-link", "auth:back-to-login",
            "legal:terms", "legal:privacy",
        ],
        ["logout"] = ["auth:back-to-login", "legal:terms", "legal:privacy"],
        ["consent"] =
        [
            "auth:consent-deny", "auth:consent-allow",
            "legal:terms", "legal:privacy",
        ],
    };

    public static bool Validate(string slug, string schema, out string error)
    {
        if (!Slots.Contains(slug))
        {
            error = $"Unsupported page slot '{slug}'.";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(schema, new JsonDocumentOptions
            {
                MaxDepth = MaxDepth + 8,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
            });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !StringProperty(root, "type", out var rootType)
                || rootType != "page")
            {
                error = "Root node must be an object with type 'page'.";
                return false;
            }
            // B10-PA05 — TryGetInt32 throws on a non-number value instead of returning false.
            if (!root.TryGetProperty("schemaVersion", out var version)
                || version.ValueKind != JsonValueKind.Number
                || !version.TryGetInt32(out var schemaVersion)
                || schemaVersion is < MinimumSchemaVersion or > CurrentSchemaVersion)
            {
                error = $"Page schemaVersion must be between {MinimumSchemaVersion} and {CurrentSchemaVersion}.";
                return false;
            }

            var ids = new HashSet<string>(StringComparer.Ordinal);
            var nodeCount = 0;
            var validationError = string.Empty;

            bool Walk(JsonElement node, int depth)
            {
                if (depth > MaxDepth) { validationError = $"Document exceeds maximum depth {MaxDepth}."; return false; }
                if (++nodeCount > MaxNodes) { validationError = $"Document exceeds maximum node count {MaxNodes}."; return false; }
                if (node.ValueKind != JsonValueKind.Object) { validationError = "Every node must be an object."; return false; }
                if (!StringProperty(node, "id", out var id) || string.IsNullOrWhiteSpace(id))
                { validationError = "Every node needs a non-empty id."; return false; }
                if (!ids.Add(id)) { validationError = $"Duplicate node id '{id}'."; return false; }
                if (!StringProperty(node, "type", out var type) || !ElementTypes.Contains(type))
                { validationError = $"Node '{id}' uses a disallowed type."; return false; }
                if (depth > 0 && type == "page") { validationError = "Only the root may have type 'page'."; return false; }

                if (node.TryGetProperty("name", out var nameElement)
                    && nameElement.ValueKind == JsonValueKind.String
                    && nameElement.GetString() is "__proto__" or "prototype" or "constructor")
                { validationError = $"Node '{id}' uses an unsafe field name."; return false; }

                if (node.TryGetProperty("elementCode", out var elementCode)
                    && (elementCode.ValueKind != JsonValueKind.String
                        || elementCode.GetString()!.Length > MaxCodeLength))
                { validationError = $"Node '{id}' has invalid or oversized Element Code."; return false; }
                foreach (var pageCode in depth == 0 ? PageCodeProperties : [])
                {
                    if (node.TryGetProperty(pageCode, out var code)
                        && (code.ValueKind != JsonValueKind.String || code.GetString()!.Length > MaxCodeLength))
                    { validationError = $"Page code '{pageCode}' is invalid or oversized."; return false; }
                }

                var hasProps = node.TryGetProperty("props", out var props);
                if (hasProps && props.ValueKind != JsonValueKind.Object)
                { validationError = $"Node '{id}' props must be an object."; return false; }

                // What the page runs with: a value set in the properties panel lives in the
                // Element Code and wins over the same property in props.
                var panel = PanelProperties(elementCode);
                bool Effective(string name, out JsonElement value) =>
                    panel.TryGetValue(name, out value) || (hasProps && props.TryGetProperty(name, out value));

                if (Effective("action", out var action) && action.ValueKind == JsonValueKind.String
                    && !Actions[slug].Contains(action.GetString()!))
                { validationError = $"Node '{id}' references disallowed action '{action.GetString()}'."; return false; }
                if (type == "repeat")
                {
                    // schemaVersion 6 renamed this to contextPath. Accept the new
                    // spelling first and fall back to the old one, mirroring the
                    // package's own migration: it skips when the new key is already
                    // present. Documents authored before the rename are still
                    // submittable because MinimumSchemaVersion is unchanged.
                    if (!(Effective("contextPath", out var source) && source.ValueKind == JsonValueKind.String)
                        && !(Effective("source", out source) && source.ValueKind == JsonValueKind.String)
                        || slug switch
                        {
                            "login" => source.GetString() != "auth.externalProviders",
                            "consent" => source.GetString() != "consent.requestedScopes",
                            _ => true,
                        })
                    { validationError = $"Node '{id}' references a disallowed repeat source."; return false; }
                    if (Effective("maxItems", out var maxItems)
                        && (maxItems.ValueKind != JsonValueKind.Number
                            || !maxItems.TryGetInt32(out var max) || max is < 1 or > 100))
                    { validationError = $"Node '{id}' repeat maxItems must be between 1 and 100."; return false; }
                }
                if (hasProps)
                {
                    if (type == "visual-markup")
                    {
                        if (!StringProperty(props, "html", out var html)
                            || html.Length > MaxVisualHtmlLength)
                        { validationError = $"Node '{id}' visual HTML is missing or exceeds {MaxVisualHtmlLength} characters."; return false; }
                        if (props.TryGetProperty("css", out var css)
                            && (css.ValueKind != JsonValueKind.String
                                || css.GetString()!.Length > MaxVisualCssLength))
                        { validationError = $"Node '{id}' visual CSS exceeds {MaxVisualCssLength} characters."; return false; }
                    }
                }

                if (!node.TryGetProperty("children", out var children)) return true;
                if (children.ValueKind != JsonValueKind.Array)
                { validationError = $"Node '{id}' children must be an array."; return false; }
                foreach (var child in children.EnumerateArray())
                {
                    if (!Walk(child, depth + 1)) return false;
                }
                return true;
            }

            if (!Walk(root, 0))
            {
                error = validationError;
                return false;
            }
            // B10-PA03 — consent pages need no document-owned unverified-client warning: the
            // consent host renders it above every custom page, where a document cannot reword,
            // restyle or hide it.

            error = string.Empty;
            return true;
        }
        catch (JsonException ex)
        {
            error = $"Schema is not valid JSON: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// The <c>props.*</c> values the Page Builder's properties panel keeps in Element Code: one
    /// locked line each, ending in <c>@quick:&lt;path&gt; @value:&lt;JSON&gt;</c>, both URI-encoded. The
    /// format is part of the document format ("Reading panel values on the server" in the
    /// package's IDP_INTEGRATION.md) and this reads it exactly like the package's
    /// <c>readElementQuickProperties</c>: damaged lines are ignored, the last line of a path wins.
    /// What an author's own code assigns cannot be read here; the page can only call the actions
    /// its host passes to it.
    /// </summary>
    private static Dictionary<string, JsonElement> PanelProperties(JsonElement elementCode)
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (elementCode.ValueKind != JsonValueKind.String) return values;
        foreach (var line in elementCode.GetString()!.Split('\n'))
        {
            var entry = PanelLine().Match(line);
            if (!entry.Success
                || DecodeUriComponent(entry.Groups["path"].Value) is not { } path
                || !PanelPropsPath().IsMatch(path)
                || DecodeUriComponent(entry.Groups["value"].Value) is not { } json) continue;
            try
            {
                using var value = JsonDocument.Parse(json);
                values[path["props.".Length..]] = value.RootElement.Clone();
            }
            catch (JsonException) { }
        }
        return values;
    }

    /// <summary>JavaScript's <c>decodeURIComponent</c>, with <c>null</c> where that throws;
    /// <see cref="Uri.UnescapeDataString(string)"/> keeps a malformed escape instead.</summary>
    private static string? DecodeUriComponent(string encoded)
    {
        var source = Encoding.UTF8.GetBytes(encoded);
        var decoded = new List<byte>(source.Length);
        for (var i = 0; i < source.Length; i++)
        {
            if (source[i] != '%') { decoded.Add(source[i]); continue; }
            if (i + 2 >= source.Length || !char.IsAsciiHexDigit((char)source[i + 1]) || !char.IsAsciiHexDigit((char)source[i + 2]))
                return null;
            decoded.Add(Convert.ToByte($"{(char)source[i + 1]}{(char)source[i + 2]}", 16));
            i += 2;
        }
        try { return StrictUtf8.GetString([.. decoded]); }
        catch (DecoderFallbackException) { return null; }
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // Only at the end of the line: a text set in the panel may itself look like the marker.
    [GeneratedRegex(@"//\s*@locked\s+@quick:(?<path>\S+)\s+@value:(?<value>\S+)\s*\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PanelLine();

    [GeneratedRegex(@"^props\.[A-Za-z_$][A-Za-z0-9_$]*\z", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PanelPropsPath();

    private static bool StringProperty(JsonElement element, string name, out string value)
    {
        value = string.Empty;
        if (!element.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
            return false;
        value = property.GetString() ?? string.Empty;
        return true;
    }
}

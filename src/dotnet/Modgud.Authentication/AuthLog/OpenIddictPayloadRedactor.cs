using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Serilog.Core;
using Serilog.Events;

namespace Modgud.Authentication.AuthLog;

/// <summary>
/// OpenIddict logs every request and response as JSON. It blanks the secrets of the
/// protocol it knows, but not our own grant parameters nor personal data in responses.
/// This enricher keeps the values of an allowlist of harmless protocol fields and blanks
/// all others, so a parameter added later is hidden without anybody remembering it.
/// </summary>
public sealed class OpenIddictPayloadRedactor : ILogEventEnricher
{
    private const string Redacted = "[redacted]";

    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "acr_values", "active", "audience", "client_id", "code_challenge_method", "display", "error",
        "error_description", "error_uri", "expires_in", "grant_type", "interval", "iss", "issued_token_type",
        "issuer", "max_age", "post_logout_redirect_uri", "prompt", "redirect_uri", "requested_token_type",
        "resource", "response_mode", "response_type", "scope", "step_up", "sub", "subject_token_type",
        "token_type", "token_type_hint", "ui_locales",
    };

    private static readonly JsonSerializerOptions Format = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        if (!logEvent.Properties.TryGetValue(Constants.SourceContextPropertyName, out var source)
            || source is not ScalarValue { Value: string category }
            || !category.StartsWith("OpenIddict", StringComparison.Ordinal))
            return;

        foreach (var (name, value) in logEvent.Properties.ToArray())
        {
            if (value is ScalarValue { Value: { } raw } && raw.ToString() is { } text && text.AsSpan().TrimStart().StartsWith("{"))
                logEvent.AddOrUpdateProperty(new LogEventProperty(name, new ScalarValue(Redact(text))));
        }
    }

    internal static string Redact(string payload)
    {
        JsonObject? message;
        try
        {
            message = JsonNode.Parse(payload) as JsonObject;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            message = null;
        }
        if (message is null) return Redacted;

        try
        {
            foreach (var key in message.Select(p => p.Key).ToArray())
                if (!IsAllowed(key)) message[key] = Redacted;
            return message.ToJsonString(Format);
        }
        catch (ArgumentException)
        {
            return Redacted; // duplicate keys
        }
    }

    // The last two are the discovery document: public, and only addresses and lists of features.
    private static bool IsAllowed(string key) =>
        Allowed.Contains(key)
        || key.EndsWith("_supported", StringComparison.Ordinal)
        || key.EndsWith("_endpoint", StringComparison.Ordinal);
}

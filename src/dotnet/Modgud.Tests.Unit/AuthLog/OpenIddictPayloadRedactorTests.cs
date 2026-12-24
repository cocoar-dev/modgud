using Microsoft.Extensions.Logging;
using Modgud.Authentication.AuthLog;
using OpenIddict.Abstractions;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace Modgud.Tests.Unit.AuthLog;

public class OpenIddictPayloadRedactorTests
{
    private const string Category = "OpenIddict.Server.OpenIddictServerDispatcher";

    private sealed class Sink : ILogEventSink
    {
        public List<string> Lines { get; } = [];
        public void Emit(LogEvent logEvent) =>
            Lines.Add(logEvent.RenderMessage() + string.Join(' ', logEvent.Properties.Select(p => p.Value)));
    }

    /// <summary>The way a message takes in the application: ILogger, Serilog, sinks.</summary>
    private static string Log(OpenIddictMessage message, bool redact = true, string category = Category)
    {
        var sink = new Sink();
        var config = new LoggerConfiguration().WriteTo.Sink(sink);
        if (redact) config = config.Enrich.With(new OpenIddictPayloadRedactor());
        using var factory = new SerilogLoggerFactory(config.CreateLogger(), dispose: true);
        factory.CreateLogger(category).LogInformation("The token request was successfully extracted: {Request}.", message);
        return Assert.Single(sink.Lines);
    }

    private static OpenIddictRequest TokenRequest(params (string Key, string Value)[] parameters)
    {
        var request = new OpenIddictRequest { GrantType = "urn:cocoar:otp", ClientId = "app-ios", Username = "jane@example.test" };
        foreach (var (key, value) in parameters) request.SetParameter(key, value);
        return request;
    }

    [Fact]
    public void Without_the_redactor_the_address_and_the_code_are_logged()
    {
        var line = Log(TokenRequest(("otp_code", "482913")), redact: false);
        Assert.Contains("jane@example.test", line);
        Assert.Contains("482913", line);
    }

    [Theory]
    [InlineData("otp_code")]
    [InlineData("totp_code")]
    [InlineData("magic_token")]
    [InlineData("user_id")]
    [InlineData("mfa_token")]
    [InlineData("assertion")]
    [InlineData("ceremony_id")]
    [InlineData("a_parameter_of_tomorrow")]
    public void A_token_request_is_logged_without_address_and_credentials(string parameter)
    {
        var line = Log(TokenRequest((parameter, "s3cr3t-value")));
        Assert.DoesNotContain("jane@example.test", line);
        Assert.DoesNotContain("s3cr3t-value", line);
        // Still useful for diagnosis.
        Assert.Contains("urn:cocoar:otp", line);
        Assert.Contains("app-ios", line);
        Assert.Contains(parameter, line);
    }

    [Fact]
    public void Personal_data_in_a_response_is_redacted_too()
    {
        var response = new OpenIddictResponse { Error = "invalid_grant" };
        response.SetParameter("email", "jane@example.test");
        var line = Log(response);
        Assert.DoesNotContain("jane@example.test", line);
        Assert.Contains("invalid_grant", line);
    }

    [Fact]
    public void Other_loggers_are_left_alone() =>
        Assert.Contains("jane@example.test", Log(TokenRequest(), category: "Modgud.Something"));

    [Fact]
    public void An_unreadable_payload_is_hidden_as_a_whole() =>
        Assert.Equal("[redacted]", OpenIddictPayloadRedactor.Redact("{ \"username\": \"jane@exam"));
}

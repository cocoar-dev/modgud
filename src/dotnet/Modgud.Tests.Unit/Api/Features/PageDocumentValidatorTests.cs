using Modgud.Api.Features.Admin;

namespace Modgud.Tests.Unit.Api.Features;

public class PageDocumentValidatorTests
{
    /// <summary>B10-PA05 — a non-number schemaVersion or maxItems made TryGetInt32 throw
    /// InvalidOperationException (a 500) instead of a validation error.</summary>
    [Theory]
    [InlineData("""{"id":"p","type":"page","schemaVersion":"4","children":[]}""")]
    [InlineData("""{"id":"p","type":"page","schemaVersion":4,"children":[{"id":"r","type":"repeat","props":{"contextPath":"auth.externalProviders","maxItems":"5"}}]}""")]
    public void Login_RejectsNonNumberIntegersWithoutThrowing(string schema)
    {
        Assert.False(PageDocumentValidator.Validate("login", schema, out var error));
        Assert.False(string.IsNullOrEmpty(error.Message));
    }

    [Fact]
    public void Login_AcceptsBoundedSchemaV4Document()
    {
        const string schema = """
        {
          "id":"auth-page","type":"page","schemaVersion":4,
          "children":[
            {"id":"card","type":"card","props":{},"children":[
              {"id":"username","type":"text-input","name":"username","props":{}},
              {"id":"submit","type":"button","props":{"action":"auth:login"}}
            ]}
          ]
        }
        """;

        Assert.True(PageDocumentValidator.Validate("login", schema, out var error), error?.Message);
    }

    [Fact]
    public void Login_AcceptsCompositionAuthoringSchemaV5AfterCompilation()
    {
        const string schema = """
        {"id":"p","type":"page","schemaVersion":5,"children":[
          {"id":"heading","type":"heading","name":"heading","props":{"text":"Hello"}}
        ]}
        """;

        Assert.True(PageDocumentValidator.Validate("login", schema, out var error), error?.Message);
    }

    [Fact]
    public void Login_AcceptsHostedOtpAndPageOwnedLanguageActions()
    {
        const string schema = """
        {
          "id":"auth-page","type":"page","schemaVersion":4,
          "children":[
            {"id":"email","type":"text-input","name":"email","props":{}},
            {"id":"send","type":"button","props":{"action":"auth:request-login-code"}},
            {"id":"code","type":"otp-input","name":"otpCode","props":{}},
            {"id":"verify","type":"button","props":{"action":"auth:verify-login-code"}},
            {"id":"resend","type":"button","props":{"action":"auth:resend-login-code"}},
            {"id":"back","type":"button","props":{"action":"auth:back-to-email"}},
            {"id":"language","type":"button","props":{"action":"auth:toggle-language"}}
          ]
        }
        """;

        Assert.True(PageDocumentValidator.Validate("login", schema, out var error), error?.Message);
    }

    [Fact]
    public void Login_AcceptsBoundedDecorativeVisualMarkup()
    {
        const string schema = """
        {
          "id":"auth-page","type":"page","schemaVersion":4,
          "children":[
            {
              "id":"brand-visual","type":"visual-markup","name":"brandVisual",
              "props":{"html":"<div><svg viewBox=\"0 0 10 10\"><circle cx=\"5\" cy=\"5\" r=\"4\" /></svg></div>","css":"svg { animation: pulse 1s both; } @keyframes pulse { to { opacity: .5; } }"}
            }
          ]
        }
        """;

        Assert.True(PageDocumentValidator.Validate("login", schema, out var error), error?.Message);
    }

    [Fact]
    public void Login_RejectsOversizedDecorativeVisualMarkup()
    {
        const string template = """
        {
          "id":"auth-page","type":"page","schemaVersion":4,
          "children":[
            {"id":"brand-visual","type":"visual-markup","props":{"html":"__HTML__"}}
          ]
        }
        """;
        var schema = template.Replace(
            "\"__HTML__\"",
            System.Text.Json.JsonSerializer.Serialize(new string('x', 100_001)),
            StringComparison.Ordinal);

        Assert.False(PageDocumentValidator.Validate("login", schema, out var error));
        Assert.Contains("visual HTML", error.Message);
    }

    [Fact]
    public void RejectsDisallowedHostAction()
    {
        const string schema = """
        {"id":"p","type":"page","schemaVersion":4,"children":[
          {"id":"x","type":"button","props":{"action":"admin:delete-realm"}}
        ]}
        """;

        Assert.False(PageDocumentValidator.Validate("login", schema, out var error));
        Assert.Contains("disallowed action", error.Message);
    }

    /// <summary>
    /// B10-PA03 — the unverified-client warning is rendered by the consent host above every
    /// custom page; a document can neither provide nor hide it, so the validator no longer
    /// asks for a document element (whose text and visibility it could not lock anyway).
    /// </summary>
    [Fact]
    public void Consent_does_not_need_a_document_owned_client_warning()
    {
        const string withoutWarning = """
        {"id":"p","type":"page","schemaVersion":4,"children":[
          {"id":"consent-card","type":"card","props":{},"children":[
            {"id":"allow","type":"button","props":{"action":"auth:consent-allow"}}
          ]}
        ]}
        """;

        Assert.True(PageDocumentValidator.Validate("consent", withoutWarning, out var error), error?.Message);
    }

    [Fact]
    public void Consent_AcceptsAllowlistedScopeRepeatAndSecurityWarning()
    {
        const string schema = """
        {"id":"p","type":"page","schemaVersion":4,"children":[
          {"id":"consent-card","type":"card","props":{},"children":[
            {"id":"unverified-client-warning","type":"note","props":{}},
            {"id":"scopes","type":"repeat","props":{"source":"consent.requestedScopes","maxItems":100},"children":[
              {"id":"scope","type":"checkbox","name":"$selection","props":{}}
            ]},
            {"id":"allow","type":"button","props":{"action":"auth:consent-allow"}}
          ]}
        ]}
        """;

        Assert.True(PageDocumentValidator.Validate("consent", schema, out var error), error?.Message);
    }

    [Fact]
    public void Consent_AcceptsSchemaV6WithRenamedRepeatContextPath()
    {
        // Page Builder 3.0 stamps documents as 6 and renames repeat.props.source
        // to contextPath. Without both changes the builder's own output is
        // rejected by this validator.
        const string schema = """
        {"id":"p","type":"page","schemaVersion":6,"children":[
          {"id":"consent-card","type":"card","props":{},"children":[
            {"id":"unverified-client-warning","type":"note","props":{}},
            {"id":"scopes","type":"repeat","props":{"contextPath":"consent.requestedScopes","maxItems":100},"children":[
              {"id":"scope","type":"checkbox","name":"$selection","props":{}}
            ]},
            {"id":"allow","type":"button","props":{"action":"auth:consent-allow"}}
          ]}
        ]}
        """;

        Assert.True(PageDocumentValidator.Validate("consent", schema, out var error), error?.Message);
    }

    [Fact]
    public void Login_StillAcceptsPreRenameRepeatSource()
    {
        // MinimumSchemaVersion is unchanged, so documents stored before the
        // rename must keep validating.
        const string schema = """
        {"id":"p","type":"page","schemaVersion":5,"children":[
          {"id":"providers","type":"repeat","props":{"source":"auth.externalProviders"},"children":[
            {"id":"provider","type":"button","props":{"action":"auth:external-provider"}}
          ]}
        ]}
        """;

        Assert.True(PageDocumentValidator.Validate("login", schema, out var error), error?.Message);
    }

    [Fact]
    public void Login_RejectsDisallowedRepeatContextPath()
    {
        // The allowlist must still bite through the new spelling.
        const string schema = """
        {"id":"p","type":"page","schemaVersion":6,"children":[
          {"id":"providers","type":"repeat","props":{"contextPath":"auth.secrets"},"children":[
            {"id":"provider","type":"button","props":{"action":"auth:external-provider"}}
          ]}
        ]}
        """;

        Assert.False(PageDocumentValidator.Validate("login", schema, out var error));
        Assert.Contains("repeat source", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Login_RejectsSchemaVersionAboveCurrent()
    {
        const string schema = """
        {"id":"p","type":"page","schemaVersion":7,"children":[
          {"id":"heading","type":"heading","name":"heading","props":{"text":"Hello"}}
        ]}
        """;

        Assert.False(PageDocumentValidator.Validate("login", schema, out var error));
        Assert.Contains("schemaVersion", error.Message, StringComparison.Ordinal);
    }

    // ── Values set in the Page Builder's properties panel (5.0 on) live in Element Code ──

    /// <summary>Element Code as <c>setElementQuickProperty</c> of the package writes it, one
    /// line per panel value.</summary>
    private static string PanelCode(params string[] panelLines) => string.Join('\n',
    [
        "defineElement({ // @locked",
        "  compute(element, page) { // @locked",
        "    // Properties Panel values // @locked @quick:start",
        .. panelLines,
        "    // Custom code (overrides values above) // @locked @quick:end @slot:compute",
        "  }, // @locked",
        "}) // @locked",
    ]);

    private const string PanelProviders =
        "    element.props.contextPath = \"auth.externalProviders\"; // @locked @quick:props.contextPath @value:%22auth.externalProviders%22";
    private const string PanelProviderAction =
        "    element.props.action = \"auth:external-provider\"; // @locked @quick:props.action @value:%22auth%3Aexternal-provider%22";

    private static string PageWith(string type, string? props, string? elementCode) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            id = "p",
            type = "page",
            schemaVersion = 6,
            children = new[]
            {
                new Dictionary<string, object?>
                {
                    ["id"] = "x",
                    ["type"] = type,
                    ["props"] = System.Text.Json.JsonDocument.Parse(props ?? "{}").RootElement,
                    ["elementCode"] = elementCode ?? "",
                },
            },
        });

    [Fact]
    public void Login_AcceptsARepeaterWhoseSourceWasPickedInThePanel()
    {
        var schema = PageWith("repeat", """{"contextPath":""}""", PanelCode(PanelProviders));

        Assert.True(PageDocumentValidator.Validate("login", schema, out var error), error?.Message);
    }

    [Theory]
    [InlineData("login", """{"contextPath":""}""", null)]
    [InlineData("login", """{"contextPath":"auth.externalProviders"}""",
        "    element.props.contextPath = \"auth.secrets\"; // @locked @quick:props.contextPath @value:%22auth.secrets%22")]
    [InlineData("consent", """{"contextPath":"consent.requestedScopes"}""", PanelProviders)]
    [InlineData("logout", """{"contextPath":""}""", PanelProviders)]
    public void TheEffectiveRepeatSourceMustBeAllowed(string slug, string props, string? panelLine)
    {
        var schema = PageWith("repeat", props, panelLine is null ? null : PanelCode(panelLine));

        Assert.False(PageDocumentValidator.Validate(slug, schema, out var error));
        Assert.Contains("repeat source", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void APanelMaxItemsIsBounded()
    {
        var schema = PageWith("repeat", null, PanelCode(PanelProviders,
            "    element.props.maxItems = 5000; // @locked @quick:props.maxItems @value:5000"));

        Assert.False(PageDocumentValidator.Validate("login", schema, out var error));
        Assert.Contains("maxItems", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnActionPickedInThePanelIsChecked()
    {
        Assert.True(PageDocumentValidator.Validate(
            "login", PageWith("button", null, PanelCode(PanelProviderAction)), out var accepted), accepted?.Message);

        // The panel's value replaces the one in props, so the allowed one there does not help.
        Assert.False(PageDocumentValidator.Validate("login", PageWith("button", """{"action":"auth:login"}""", PanelCode(
            "    element.props.action = \"auth:consent-allow\"; // @locked @quick:props.action @value:%22auth%3Aconsent-allow%22")),
            out var refused));
        Assert.Contains("auth:consent-allow", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>Each line reads the same as in the package's <c>readElementQuickProperties</c>.</summary>
    [Theory]
    [InlineData("x // @locked @quick:props.contextPath @value:%7Bbroken")]                          // no JSON
    [InlineData("x // @locked @quick:props.contextPath @value:%22auth.externalProviders%ZZ%22")]    // broken escape
    [InlineData("x // @locked @quick:props.contextPath @value:%22%FF%22")]                          // no UTF-8
    [InlineData("x // @locked @quick:props.contextPath.x @value:%22auth.externalProviders%22")]     // not a panel path
    [InlineData("x // @quick:props.contextPath @value:%22auth.externalProviders%22")]               // not locked
    [InlineData("x // @locked @quick:props.contextPath @value:%22auth.externalProviders%22 more")]  // not at the end
    // A text set in the panel that looks like the marker is text; the marker is at the end.
    [InlineData("element.props.text = \"// @locked @quick:props.contextPath @value:%22auth.externalProviders%22 !\"; // @locked @quick:props.text @value:%22x%22")]
    public void ALineThePageBuilderIgnoresIsIgnored(string line)
    {
        Assert.True(PageDocumentValidator.Validate("login",
            PageWith("repeat", """{"contextPath":"auth.externalProviders"}""", PanelCode(line)), out var error), error?.Message);
        Assert.False(PageDocumentValidator.Validate("login", PageWith("repeat", null, PanelCode(line)), out _));
    }

    [Theory]
    [InlineData("x // @locked @quick:props%2EcontextPath @value:%22auth.externalProviders%22")]     // encoded path
    [InlineData("x // @locked @quick:props.contextPath @value:1\r\ny // @locked @quick:props.contextPath @value:%22auth.externalProviders%22\r")]  // the last one wins, CRLF
    public void ALineThePageBuilderReadsIsRead(string line) =>
        Assert.True(PageDocumentValidator.Validate("login", PageWith("repeat", null, PanelCode(line)), out var error), error?.Message);

    [Theory]
    [InlineData("stateCode")]
    [InlineData("rootCode")]
    public void OversizedPageCodeIsRefused(string property)
    {
        var schema = $$"""{"id":"p","type":"page","schemaVersion":6,"{{property}}":"{{new string('x', 64 * 1024 + 1)}}","children":[]}""";

        Assert.False(PageDocumentValidator.Validate("login", schema, out var error));
        Assert.Contains(property, error.Message, StringComparison.Ordinal);
    }

    /// <summary>The page editor builds its message from these; the text alone names an internal id.</summary>
    [Theory]
    [InlineData("""{"id":"x1","type":"repeat","name":"providers","props":{"contextPath":""}}""", "Page.RepeatSourceMissing", "providers", "repeat", null)]
    [InlineData("""{"id":"x1","type":"repeat","name":"providers"}""", "Page.RepeatSourceMissing", "providers", "repeat", null)]
    [InlineData("""{"id":"x1","type":"repeat","name":"providers","props":{"contextPath":"consent.requestedScopes"}}""", "Page.RepeatSource", "providers", "repeat", "consent.requestedScopes")]
    [InlineData("""{"id":"x1","type":"button","name":"go","props":{"action":"evil:action"}}""", "Page.Action", "go", "button", "evil:action")]
    [InlineData("""{"id":"x1","type":"login-providers"}""", "Page.ElementType", null, "login-providers", "login-providers")]
    public void ARefusalNamesTheElement(string element, string code, string? name, string type, string? value)
    {
        var schema = $$"""{"id":"p","type":"page","schemaVersion":6,"children":[{{element}}]}""";

        Assert.False(PageDocumentValidator.Validate("login", schema, out var error));
        Assert.Equal((code, "x1", name, type, value),
            (error.Code, error.ElementId, error.ElementName, error.ElementType, error.Value));
    }

    /// <summary>
    /// B10-PA02 — the templates the page builder ships (login now including the e-mail code
    /// steps) must pass the same validator that gates publishing, or a page created from them
    /// could not go live.
    /// </summary>
    [Theory]
    [InlineData("login")]
    [InlineData("consent")]
    [InlineData("logout")]
    [InlineData("password-forgot")]
    public void The_shipped_page_templates_pass_the_publish_validator(string slug)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "frontend-vue")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var schema = File.ReadAllText(Path.Combine(dir.FullName, "src", "frontend-vue", "src", "page-builder", "documents", $"{slug}.json"));

        Assert.True(PageDocumentValidator.Validate(slug, schema, out var error), error?.Message);
    }
}

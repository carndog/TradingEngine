using System.Net;
using System.Net.Http.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using TradingEngine.Client.Components;
using TradingEngine.Client.Pages;
using TradingEngine.Contracts.WatchedInstruments;

namespace TradingEngine.Client.Tests.Components;

[TestFixture]
public sealed class InstrumentVerificationTests
{
    private BunitContext _context = null!;
    private StubHttpMessageHandler _http = null!;

    [SetUp]
    public void SetUp()
    {
        _context = new BunitContext();
        _http = new StubHttpMessageHandler();
        _context.Services.AddSingleton(new TradingEngineApiClient(new HttpClient(_http)
            { BaseAddress = new Uri("http://localhost/") }, TimeSpan.FromSeconds(30), []));
        _context.JSInterop.Mode = JSRuntimeMode.Loose;
    }

    [TearDown]
    public void TearDown() => _context.Dispose();

    [Test]
    public void VerifyAsync_MissingInputs_DisablesCheckAndExplainsInitialState()
    {
        IRenderedComponent<InstrumentVerification> cut = _context.Render<InstrumentVerification>();

        Assert.That(cut.Find("button").HasAttribute("disabled"), Is.True);
        Assert.That(cut.Find("[role=status]").TextContent, Does.Contain("Not checked"));
        Assert.That(cut.Find("[role=status]").GetAttribute("aria-live"), Is.EqualTo("polite"));
    }

    [Test]
    public async Task VerifyAsync_RecognisedDelayedOneSidedQuote_ShowsNativeUnitsAndTimestamps()
    {
        VerifyInstrumentRequest? submitted = null;
        _http.Enqueue(async (request, token) =>
        {
            submitted = await request.Content!.ReadFromJsonAsync<VerifyInstrumentRequest>(token);
            return Json(Recognised());
        });
        IRenderedComponent<InstrumentVerification> cut = Render();

        await cut.Find("button").ClickAsync(new());

        Assert.That(submitted, Is.EqualTo(new VerifyInstrumentRequest("DEMO-2", "XTEST", "USD")));
        Assert.That(cut.Markup, Does.Contain("Recognised"));
        Assert.That(cut.Markup, Does.Contain("Synthetic Demo"));
        Assert.That(cut.Markup, Does.Contain("Test Exchange"));
        Assert.That(cut.Markup, Does.Contain("Bid: 12.345"));
        Assert.That(cut.Markup, Does.Contain("Ask: Unavailable"));
        Assert.That(cut.Markup, Does.Contain("USD"));
        Assert.That(cut.Markup, Does.Contain("2026-01-02 12:00:00 UTC"));
        Assert.That(cut.Markup, Does.Contain("delayed"));
        Assert.That(cut.Markup, Does.Contain("not a live stream"));
    }

    [TestCase("not-found", "market_data.instrument_mapping_unresolved", "Not found", "exact listing")]
    [TestCase("ambiguous", "market_data.instrument_mapping_ambiguous", "Multiple matches", "administrator")]
    [TestCase("unsupported-venue", "market_data.exchange_mapping_unconfigured", "Unable to check", "provider mapping")]
    [TestCase("unavailable", "market_data.provider_throttled", "Unable to check", "request limit")]
    public async Task VerifyAsync_ProviderCannotResolve_ShowsActionableState(
        string state, string code, string heading, string guidance)
    {
        _http.Enqueue(Json(Recognised() with { ResolutionState = state, ResolutionDetailCode = code, Quote = null }));
        IRenderedComponent<InstrumentVerification> cut = Render();

        await cut.Find("button").ClickAsync(new());

        Assert.That(cut.Markup, Does.Contain(heading));
        Assert.That(cut.Markup, Does.Contain(guidance));
    }

    [TestCase("price_collection.holiday", "closed for a trading holiday")]
    [TestCase("price_collection.exceptional_closure", "exceptional closure")]
    [TestCase("price_collection.outside_replacement_session", "adjusted trading hours")]
    [TestCase("price_collection.session_closed", "session is closed")]
    [TestCase(null, "session is closed")]
    public async Task VerifyAsync_ClosedSession_ShowsReasonAndPreservesRecognition(string? code, string guidance)
    {
        _http.Enqueue(Json(Recognised() with { SessionStatus = "closed", SessionDetailCode = code, Quote = null }));
        IRenderedComponent<InstrumentVerification> cut = Render();

        await cut.Find("button").ClickAsync(new());

        Assert.That(cut.Markup, Does.Contain("Recognised"));
        Assert.That(cut.Markup, Does.Contain("Ready for monitoring after registration"));
        Assert.That(cut.Markup, Does.Contain(guidance));
        Assert.That(cut.Markup, Does.Contain("No quote available"));
        Assert.That(cut.Markup, Does.Not.Contain("Bid:"));
    }

    [TestCase("symbol")]
    [TestCase("exchange")]
    [TestCase("currency")]
    [TestCase("native")]
    public async Task VerifyAsync_InputChanges_ClearsPreviouslyRecognisedResult(string input)
    {
        _http.Enqueue(Json(Recognised()));
        IRenderedComponent<InstrumentVerification> cut = Render();
        await cut.Find("button").ClickAsync(new());

        await cut.InvokeAsync(() => cut.Instance.SetParametersAsync(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                [nameof(InstrumentVerification.Symbol)] = input == "symbol" ? "NEW-1" : "DEMO-2",
                [nameof(InstrumentVerification.Exchange)] = input == "exchange" ? "XNEW" : "XTEST",
                [nameof(InstrumentVerification.QuoteCurrency)] = input == "currency" ? "GBP" : "USD",
                [nameof(InstrumentVerification.NativeQuoteCurrency)] = input == "native" ? "GBP" : ""
            })));

        Assert.That(cut.Markup, Does.Contain("Not checked"));
        Assert.That(cut.Markup, Does.Not.Contain("Synthetic Demo"));
    }

    [Test]
    public async Task VerifyAsync_EditedInputsDuringSlowRequest_CancelsAndIgnoresLateResponse()
    {
        TaskCompletionSource<HttpResponseMessage> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken requestToken = default;
        _http.Enqueue((_, token) =>
        {
            requestToken = token;
            return pending.Task;
        });
        _http.Enqueue(Json(Recognised() with { Symbol = "NEW-1", ProviderSymbol = "NEW-1", DisplayName = "New listing" }));
        IRenderedComponent<InstrumentVerification> cut = Render();

        Task first = cut.Find("button").ClickAsync(new());
        cut.WaitForAssertion(() => Assert.That(cut.Find("button").HasAttribute("disabled"), Is.True));
        await cut.Find("button").ClickAsync(new());
        Assert.That(_http.RequestCount, Is.EqualTo(1));
        await cut.InvokeAsync(() => cut.Instance.SetParametersAsync(ParameterView.FromDictionary(
            new Dictionary<string, object?> { [nameof(InstrumentVerification.Symbol)] = "NEW-1" })));
        Assert.That(requestToken.IsCancellationRequested, Is.True);
        await cut.Find("button").ClickAsync(new());
        pending.SetResult(Json(Recognised()));
        await first;

        Assert.That(cut.Markup, Does.Contain("New listing"));
        Assert.That(cut.Markup, Does.Not.Contain("Synthetic Demo"));
        Assert.That(_http.RequestCount, Is.EqualTo(2));
    }

    [Test]
    public async Task VerifyAsync_DisposedComponent_CancelsRequest()
    {
        TaskCompletionSource<HttpResponseMessage> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken requestToken = default;
        _http.Enqueue((_, token) =>
        {
            requestToken = token;
            return pending.Task;
        });
        IRenderedComponent<InstrumentVerification> cut = Render();

        Task request = cut.Find("button").ClickAsync(new());
        cut.WaitForAssertion(() => Assert.That(_http.RequestCount, Is.EqualTo(1)));
        await _context.DisposeComponentsAsync();
        pending.SetResult(Json(Recognised()));
        await request;

        Assert.That(requestToken.IsCancellationRequested, Is.True);
    }

    [Test]
    public async Task VerifyAsync_FailedCheckOnCreatePage_PreservesFormAndCanRetry()
    {
        _http.Enqueue(StubHttpMessageHandler.Json(HttpStatusCode.ServiceUnavailable, "{\"detail\":\"synthetic-private-detail\"}"));
        _http.Enqueue(Json(Recognised()));
        IRenderedComponent<InstrumentCreatePage> cut = _context.Render<InstrumentCreatePage>();
        cut.Find("input[aria-label='Symbol']").Input("DEMO-2");
        cut.Find("input[aria-label='Exchange']").Input("XTEST");
        cut.Find("input[aria-label='Quote currency']").Input("USD");
        cut.Find("input[aria-label='Lower bound']").Input("10");
        cut.Find("input[aria-label='Level']").Input("11");
        cut.Find("input[aria-label='Upper bound']").Input("12");

        await cut.Find("section[aria-label='Instrument verification'] button").ClickAsync(new());

        Assert.That(cut.Markup, Does.Contain("Unable to check"));
        Assert.That(cut.Markup, Does.Not.Contain("synthetic-private-detail"));
        Assert.That(cut.Find("input[aria-label='Lower bound']").GetAttribute("value"), Is.EqualTo("10"));
        Assert.That(cut.Find("input[aria-label='Level']").GetAttribute("value"), Is.EqualTo("11"));
        Assert.That(cut.Find("input[aria-label='Upper bound']").GetAttribute("value"), Is.EqualTo("12"));
        await cut.Find("section[aria-label='Instrument verification'] button").ClickAsync(new());
        Assert.That(cut.Markup, Does.Contain("Recognised"));
        Assert.That(_http.RequestCount, Is.EqualTo(2));
    }

    [Test]
    public async Task VerifyAsync_SessionExpired_OffersSignInWithoutClearingInputs()
    {
        _http.Enqueue(StubHttpMessageHandler.Json(HttpStatusCode.Unauthorized, "{}"));
        IRenderedComponent<InstrumentVerification> cut = Render();

        await cut.Find("button").ClickAsync(new());

        Assert.That(cut.Find("a").TextContent, Is.EqualTo("Sign in again"));
        Assert.That(cut.Markup, Does.Contain("session has expired"));
    }

    [TestCase("open", true)]
    [TestCase("closed", false)]
    public async Task VerifyAsync_RecognisedOnCreatePage_AutofillsAndRetainsOtherFields(string session, bool quote)
    {
        InstrumentVerificationResponse response = Recognised() with { SessionStatus = session };
        if (quote is false)
        {
            response = response with { Quote = null };
        }

        _http.Enqueue(Json(response));
        IRenderedComponent<InstrumentCreatePage> cut = CreatePage(" demo-2 ", " xtest ", "");
        cut.Find("input[aria-label='Lower bound']").Input("10");
        cut.Find("input[aria-label='Level']").Input("11");
        cut.Find("input[aria-label='Upper bound']").Input("12");
        cut.Find("input[aria-label='Sampling interval seconds']").Input("300");
        cut.Find("select[aria-label='Monitoring state']").Input("monitored");

        await VerifyPageAsync(cut);

        Assert.That(Field(cut, "Symbol"), Is.EqualTo("DEMO-2"));
        Assert.That(Field(cut, "Exchange"), Is.EqualTo("XTEST"));
        Assert.That(Field(cut, "Quote currency"), Is.EqualTo("USD"));
        Assert.That(Field(cut, "Native quote unit"), Is.EqualTo("USD"));
        Assert.That(Field(cut, "Lower bound"), Is.EqualTo("10"));
        Assert.That(Field(cut, "Level"), Is.EqualTo("11"));
        Assert.That(Field(cut, "Upper bound"), Is.EqualTo("12"));
        Assert.That(Field(cut, "Sampling interval seconds"), Is.EqualTo("300"));
        Assert.That(cut.Markup, Does.Contain("Recognised"));
        Assert.That(cut.Markup, Does.Contain("Synthetic Demo"));
        Assert.That(_http.RequestCount, Is.EqualTo(1));
    }

    [TestCase(null, "market_data.quote_currency_unconfigured")]
    [TestCase(null, "market_data.quote_currency_source_conflict")]
    public async Task VerifyAsync_UntrustedUnit_LeavesCurrencyUnfilled(string? native, string code)
    {
        _http.Enqueue(Json(Recognised() with
        {
            QuoteCurrency = "", NativeQuoteCurrency = native, ReadinessDetailCode = code,
            ReadyForMonitoring = false, Quote = null
        }));
        IRenderedComponent<InstrumentCreatePage> cut = CreatePage(" demo-2 ", " xtest ", "");

        await VerifyPageAsync(cut);

        Assert.That(Field(cut, "Symbol"), Is.EqualTo("DEMO-2"));
        Assert.That(Field(cut, "Quote currency"), Is.Empty);
        Assert.That(Field(cut, "Native quote unit"), Is.Empty);
        Assert.That(cut.FindAll("section[aria-label='Instrument verification'] button"), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task CorrectUnitsAsync_ExplicitCorrection_RechecksWithoutConvertingZones()
    {
        _http.Enqueue(Json(Recognised() with
        {
            QuoteCurrency = "GBP", ReadinessDetailCode = "market_data.quote_currency_conflict",
            ReadyForMonitoring = false, Quote = null
        }));
        VerifyInstrumentRequest? corrected = null;
        _http.Enqueue(async (request, token) =>
        {
            corrected = await request.Content!.ReadFromJsonAsync<VerifyInstrumentRequest>(token);
            return Json(Recognised());
        });
        IRenderedComponent<InstrumentCreatePage> cut = CreatePage("DEMO-2", "XTEST", " gbp ");
        cut.Find("input[aria-label='Native quote unit']").Input("gbp");
        cut.Find("input[aria-label='Level']").Input("11");
        await VerifyPageAsync(cut);
        Assert.That(Field(cut, "Quote currency"), Is.EqualTo("GBP"));
        Assert.That(Field(cut, "Native quote unit"), Is.EqualTo("GBP"));

        await cut.FindAll("section[aria-label='Instrument verification'] button")[1].ClickAsync(new());

        Assert.That(corrected, Is.EqualTo(new VerifyInstrumentRequest("DEMO-2", "XTEST", "USD", "USD")));
        Assert.That(Field(cut, "Quote currency"), Is.EqualTo("USD"));
        Assert.That(Field(cut, "Native quote unit"), Is.EqualTo("USD"));
        Assert.That(Field(cut, "Level"), Is.EqualTo("11"));
        Assert.That(cut.Markup, Does.Contain("Recognised"));
        Assert.That(cut.FindAll("section[aria-label='Instrument verification'] button"), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task VerifyAsync_ExistingListing_BlocksRegistrationAcrossCurrencyEditsUntilIdentityChanges()
    {
        Guid existingId = Guid.Parse("11111111-1111-1111-1111-111111111111");
        _http.Enqueue(Json(Recognised() with { ResolutionState = "unavailable", ExistingInstrumentId = existingId, Quote = null }));
        IRenderedComponent<InstrumentCreatePage> cut = CreatePage("DEMO-2", "XTEST", "USD");

        await VerifyPageAsync(cut);

        Assert.That(cut.Markup, Does.Contain("Already added"));
        Assert.That(cut.Find("section[aria-label='Instrument verification'] a").GetAttribute("href"),
            Is.EqualTo($"instruments/{existingId}"));
        Assert.That(cut.Find("button.te-primary").HasAttribute("disabled"), Is.True);
        cut.Find("input[aria-label='Quote currency']").Input("GBP");
        Assert.That(cut.Markup, Does.Contain("Already added"));
        Assert.That(cut.Find("button.te-primary").HasAttribute("disabled"), Is.True);
        await cut.Find("button.te-primary").ClickAsync(new());
        Assert.That(_http.RequestCount, Is.EqualTo(1));
        cut.Find("input[aria-label='Symbol']").Input("NEW-1");
        Assert.That(cut.Markup, Does.Not.Contain("Already added"));
        Assert.That(cut.Find("button.te-primary").HasAttribute("disabled"), Is.False);
        cut.Find("input[aria-label='Symbol']").Input("DEMO-2");
        Assert.That(cut.Find("button.te-primary").HasAttribute("disabled"), Is.False);
    }

    [TestCase("ambiguous")]
    [TestCase("not-found")]
    [TestCase("unavailable")]
    public async Task VerifyAsync_UnrecognisedResult_DoesNotAutofill(string state)
    {
        _http.Enqueue(Json(Recognised() with { ResolutionState = state }));
        IRenderedComponent<InstrumentCreatePage> cut = CreatePage(" demo-2 ", " xtest ", "");

        await VerifyPageAsync(cut);

        Assert.That(Field(cut, "Symbol"), Is.EqualTo(" demo-2 "));
        Assert.That(Field(cut, "Quote currency"), Is.Empty);
        Assert.That(Field(cut, "Native quote unit"), Is.Empty);
    }

    [Test]
    public async Task VerifyAsync_LateResponseOnCreatePage_DoesNotOverwriteEdits()
    {
        TaskCompletionSource<HttpResponseMessage> pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _http.Enqueue((_, _) => pending.Task);
        IRenderedComponent<InstrumentCreatePage> cut = CreatePage("DEMO-2", "XTEST", "USD");
        Task checking = VerifyPageAsync(cut);
        cut.WaitForAssertion(() => Assert.That(_http.RequestCount, Is.EqualTo(1)));

        cut.Find("input[aria-label='Symbol']").Input("NEW-1");
        cut.Find("input[aria-label='Quote currency']").Input("GBP");
        pending.SetResult(Json(Recognised()));
        await checking;

        Assert.That(Field(cut, "Symbol"), Is.EqualTo("NEW-1"));
        Assert.That(Field(cut, "Quote currency"), Is.EqualTo("GBP"));
        Assert.That(Field(cut, "Native quote unit"), Is.Empty);
        Assert.That(cut.Markup, Does.Not.Contain("Synthetic Demo"));
    }

    private IRenderedComponent<InstrumentCreatePage> CreatePage(string symbol, string exchange, string currency)
    {
        IRenderedComponent<InstrumentCreatePage> cut = _context.Render<InstrumentCreatePage>();
        cut.Find("input[aria-label='Symbol']").Input(symbol);
        cut.Find("input[aria-label='Exchange']").Input(exchange);
        cut.Find("input[aria-label='Quote currency']").Input(currency);
        return cut;
    }

    private static Task VerifyPageAsync(IRenderedComponent<InstrumentCreatePage> cut) =>
        cut.Find("section[aria-label='Instrument verification'] button").ClickAsync(new());

    private static string? Field(IRenderedComponent<InstrumentCreatePage> cut, string label) =>
        cut.Find($"input[aria-label='{label}']").GetAttribute("value");

    private IRenderedComponent<InstrumentVerification> Render() => _context.Render<InstrumentVerification>(parameters => parameters
        .Add(component => component.Symbol, "DEMO-2")
        .Add(component => component.Exchange, "XTEST")
        .Add(component => component.QuoteCurrency, "USD"));

    private static HttpResponseMessage Json(InstrumentVerificationResponse response) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(response)
    };

    private static InstrumentVerificationResponse Recognised() => new("DEMO-2", "XTEST", "USD", "resolved", null,
        "eToro", "DEMO-2", "Test Exchange", 5, "Synthetic Demo", "USD", true, null, "open", null,
        new VerificationQuoteDto(12.345m, null, "USD", DateTimeOffset.Parse("2026-01-02T12:00:00Z"),
            DateTimeOffset.Parse("2026-01-02T11:45:00Z"), "delayed"), null);
}

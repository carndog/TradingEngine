# eToro market-data adapter

**Status:** Implemented, read-only.  
**Scope:** Retrieves current bid/ask quotes for watched instruments through the eToro Public API. No order placement, no WebSocket subscriptions, no write endpoints.

## Architecture

`TradingEngine.Application` owns the broker-neutral port and its types:

| Type | Role |
| --- | --- |
| `IMarketDataProvider` (`Ports`) | Single-quote and batch-quote retrieval, with a provider-advertised `MaxBatchSize` |
| `MarketInstrumentIdentity` | Exchange, symbol and quote currency the caller wants priced |
| `MarketQuote` | Provider name, provider instrument ID, nullable `Bid`/`Ask` decimals, `ProviderObservedAt`, `RetrievedAt`, `MarketQuoteTimeliness`, `ProviderRequestId` |
| `MarketDataErrors` | `market_data.*` error catalogue |

`TradingEngine.Infrastructure.MarketData` owns the eToro adapter, its HTTP DTOs, authentication, mapping, caching and provider-specific policies. Domain is untouched: `SamplingIntervalSeconds` remains a plain per-instrument cadence, and provider rate-limit mapping lives entirely in Infrastructure.

Two instants are kept distinct: `ProviderObservedAt` is the provider's `date` field (nullable — it can be absent or delayed), while `RetrievedAt` is the local `IClock` capture when the quote was mapped.

## Pre-registration verification

The Add Instrument page offers **Verify with eToro** after symbol and exchange are entered. Quote currency is optional for verification; when trusted native-unit information exists it supplies the missing currency. The `POST /api/watched-instruments/verify` endpoint accepts those fields plus the optional proposed native unit. It requires a trusted principal in platform-authenticated mode. When `Authentication:EasyAuth:TrustPlatformHeaders` is false, it follows the application's existing local-development mode without requiring an Easy Auth sign-in. It first checks for an existing active exchange/symbol and returns `ExistingInstrumentId` without calling eToro when found. Otherwise, it resolves the exact listing through the existing provider adapter, then uses the existing native-unit and monitoring-readiness checks. No watched-instrument ID is required.

Recognition, readiness and quote availability are independent. A recognised listing can have unconfirmed or conflicting units, missing session/calendar configuration, a closed session, or no available quote. Entering a native unit does not verify it: existing persisted/deployment configuration or authoritative provider metadata must establish the unit before a quote check. An operator can still register an incomplete instrument as Configured and use the existing confirmation workflow. Registration validates again and accepts no verification flag.

Unexpected failures are sanitised against the stage being checked: listing, readiness, session or quote. A readiness failure does not become a quote failure, and a session-policy exception reports unavailable calendar coverage instead of escaping as an unhandled error. Closed-session guidance distinguishes ordinary closures, trading holidays, exceptional closures and adjusted trading hours.

The check has a 20-second cancellation budget across resolution and quote retrieval, in addition to the adapter's existing shared rate gate, retries and deadlines. Quotes are requested only in an eligible session with verified units. The response retains available bid/ask sides, native units, retrieval time, provider-observed time and reported timeliness. Both-null quotes and quotes whose provider identity differs from the resolved listing are not displayed. A snapshot is never presented as a continuously live price.

The endpoint writes no instruments, listing confirmations, price observations, success audits or signals. It returns only the required listing/quote fields and stable diagnostic codes, with `Cache-Control: no-store`; provider payloads, request correlation and exception details stay off the browser. Existing bounded provider lookup caching is unchanged. The UI applies recognised normalised identifiers and fills missing unit fields from trusted information. Conflicting entered units require **Use verified unit and check again**; zone values are never converted. Source conflicts provide no trusted autofill unit. Known details remain useful when sessions are closed or a quote is unavailable. Applying these values preserves the verification result; manual edits invalidate pending checks and stale responses cannot overwrite the form. **Already added** links to the existing instrument and blocks registration even after a currency edit; changing listing identity clears that state. Verification does not change sampling, monitoring state or zone definitions.

Authenticated acceptance walkthrough (use synthetic provider fixtures locally, or keep any live evidence private):

1. Enter a known unregistered exact listing with lowercase/surrounding whitespace, leave currency blank where trusted unit metadata/configuration exists, and choose Verify with eToro using the keyboard. Confirm normalised fields and known units fill without losing entered zones or other settings. Confirm the recognised name, exact symbol and exchange, unit/readiness guidance and any available quote timestamps.
2. Change an identity field while a check is pending and after a successful check. Confirm the old result clears and cannot return later; repeat the check with the new inputs.
3. Check an unknown or ambiguous listing, then recover to a valid listing without losing zone values. Confirm unconfirmed units, session closures, delayed/one-sided quotes and temporary failures have distinct guidance.
4. Verify an already-registered listing, including with a different entered currency: confirm **Already added**, the existing-instrument link and disabled Register button. Edit the symbol and confirm the duplicate result clears. Confirm direct duplicate registration receives HTTP 409.
5. Exercise a currency conflict and its explicit correction action; confirm a fresh check follows and zone values are unchanged. Confirm no instrument or collection rows were created by verification. Register as Configured separately and confirm existing registration validation still applies.

The original verification widget (#105) required no migration. The duplicate-protection/autofill follow-up (#159) requires the listing-uniqueness migration before deploying the new flow; see the active listing uniqueness rollout in `azure-sql-operations-runbook.md`. No new deployment configuration is required.

## Verified provider contract

Sources (accessed 2026-11-04):

- eToro API reference, spec `v1.410.0` — `https://api-portal.etoro.com/api-reference/` (endpoint pages for `GET /api/v2/market-data/rates`, `GET /api/v1/market-data/search`, `GET /api/v1/market-data/exchanges`, rate-limit page).
- eToro "Find Instrument ID" guide — resolution via `internalSymbolFull`, exact-match verification, instrument-ID caching guidance.
- `etoro-builders/etoro-cursor-plugin` (official eToro GitHub material) — required headers, credential pair exclusivity, lowercase-`d` `instrumentId` in the search response.

### Requests

| Concern | Verified behaviour |
| --- | --- |
| Rates | `GET {base}/api/v2/market-data/rates?instrumentIds={csv}` — max 1000 IDs. 200 = all found, 206 = subset, 404 = none. |
| Resolution | `GET {base}/api/v1/market-data/search?internalSymbolFull={symbol}&fields={projection}` — `fields` is required; filters matching indexed instrument fields are applied. Response `{ page, pageSize, totalItems, items[] }`; a no-match search is 200 with empty `items`. |
| Headers | `x-request-id` (unique UUID, required; missing yields gateway 422 `RequestIdRequired`), plus exactly one auth method. |
| Auth | `x-api-key` + `x-user-key` pair **or** `Authorization: Bearer`; sending both is rejected. 401 uses gateway envelope `{ errorCode, errorMessage }`. |

### Response shapes used

- `rates`: `{ results: [{ instrumentId, bid, ask, date, quoteType }] }` in request order. `bid`/`ask` are nullable doubles; `date` is a nullable UTC `date-time`; `quoteType` is `realtime` or `delayed`.
- `search items[]`: `instrumentId` (lowercase `d` — the documented exception), `internalSymbolFull`, `internalExchangeId`, `internalExchangeName`, `exchangeID`.

### Read-only scope

The OpenAPI security requirement for the rates endpoint lists `etoro-public:market-data:read` (read scopes such as `etoro-public:real:read`/`demo:read` also work). The adapter sends only `GET` requests to market-data paths. Create the eToro API key with the market-data read permission only; scope enforcement is at key creation, not in code.

## Batch collection

The collector selects due instruments, applies session and native-unit checks, and requests up to the provider's `MaxBatchSize` at a time. The eToro adapter advertises the configured `EToro:MarketData:BatchSize` (default 1,000; validated range 1–1,000). The same limit drives collection chunking and the optional sampling-budget estimate. Stored sampling intervals are unchanged. Providers that only implement single-quote retrieval retain the default batch size of one and the sequential fallback.

Each batch uses the existing v2 rates endpoint. Results are associated by provider instrument ID, not response order. Missing IDs in a partial response are individual unavailable results; unexpected IDs are ignored and duplicate IDs are rejected for that instrument. Available quotes are persisted independently, retaining their native units, provider timestamps, timeliness, request correlation and scheduled-slot idempotency. Only missing or empty quotes enter the collector's bounded unavailable retry, still as a batch. Transport retries and shared 429 cooldowns remain in the adapter's existing HTTP path.

Operational failures from a rates request affect only the instruments included in that request. Earlier validation/discovery errors and completed quotes remain intact. Timeouts become individual `market_data.provider_timeout` results, mapped to the existing collection timeout code; transport, malformed-response and exhausted server errors become `market_data.provider_unavailable`. Caller cancellation still propagates, and rates authentication failures retain the exception contract.

Known IDs are quoted first in one batch. Instruments needing discovery are then resolved and priced individually, so searches cannot consume an entire fresh request window before any quote request. This deliberately trades cold-start request efficiency for incremental progress; subsequent collections use cached IDs and normal batching. A local request-window/deadline refusal becomes `market_data.provider_request_deferred`, recorded as a retryable failed attempt rather than slot-suppressed throttling. Later polls can resume within the same sampling slot, subject to the unchanged rate gate. Actual provider 429 responses retain cooldowns and slot suppression, including when local pacing blocks a retry after a 429. An empty memory cache with compatible persisted listings does not require discovery.

`ProviderRateGate` continues to count actual HTTP attempts, including discovery and retries. The optional provider-budget sampling policy now estimates quote requests as `ceil(monitoredCount / MaxBatchSize)` before calculating its minimum interval. This estimate assumes full batches; the rate gate remains authoritative for smaller batches, mixed cadences and discovery traffic.

A verified persisted listing can seed the ID cache after currency validation when its provider, exchange, symbol and provider exchange name match the configured allow-list. Missing or incompatible metadata retains the bounded search fallback. Persisted metadata is rechecked, so refreshed IDs replace cached IDs. Deployment-only listings still need initial discovery after a restart or cache expiry; numeric-only exchange mappings retain search validation because the persisted listing does not contain the numeric provider exchange ID.

Synthetic tests cover a 10,000-instrument collection in ten batches, the 1,000-ID HTTP boundary, partial responses, retries, shared rate limiting, mapping failures, cancellation and duplicate observations. Collector/adapter regression tests also cover mixed resolution/rates failures and 120 instruments with empty or expired caches: 60 are observed in the first full request window, a poll before quota recovery makes no HTTP calls, and the remaining 60 complete after the window resets within the same sampling slot. These are correctness tests, not a production capacity benchmark. Listing reads and observation/attempt writes remain per instrument. Database throughput, recommendation processing, retention and completion within the configured run deadline must be measured separately before increasing a deployment's watchlist substantially. A returned quote can be stale: batching preserves `ProviderObservedAt` and does not make a freshness guarantee.

### Run diagnostics

The provider exposes a snapshot of actual rates/search HTTP attempts, including retries, and rates batch-size frequencies after transport deduplication. Local pacing rejections are not HTTP attempts. The collector takes a per-run delta; default single-quote providers report no HTTP statistics unless they implement that optional capability. Request logs contain endpoint paths and counts, not symbol/ID query strings or quote payloads.

See [collection completion and verification](price-collection.md#batch-progress-and-diagnostics) for fairness, metrics and the disposable SQL comparison.

## Configuration

Section `EToro:MarketData` (`EToroMarketDataOptions`):

| Key | Default | Meaning |
| --- | --- | --- |
| `BaseUrl` | `https://public-api.etoro.com` | API host; the adapter appends relative paths. |
| `ApiKey` | none | eToro public API key. **Never commit.** |
| `UserKey` | none | eToro user key paired with the API key. **Never commit.** |
| `BatchSize` | 1000 | Maximum application identities per batch, validated from 1 to 1000 at startup. Provider IDs are deduplicated within each request. Environment key: `ETORO__MARKETDATA__BATCHSIZE`. |
| `RequestTimeoutSeconds` | 5 | Per-attempt request timeout. |
| `MaxExecutionTimeSeconds` | 15 | Whole-call deadline covering retries and pacing. |
| `MaxRetryAttempts` | 2 | Retries after the first attempt on transient failures. |
| `ResolutionCacheSeconds` | 86400 | TTL for the resolved exchange+symbol+currency to `instrumentId` mapping. |
| `MaxSearchPages` | 5 | Upper bound on instrument-search pages read per resolution. |
| `ExchangeMap` | `{}` | Per-exchange allow-lists used to disambiguate search results (below). |
| `QuoteCurrencyMap` | `{}` | Per-exchange+symbol map of the provider listing's native quote currency/unit (below). |
| `QuoteCurrencyMapJson` | none | Same exchange → symbol → native-currency map expressed as one JSON object value. Used where setting names cannot carry symbol keys verbatim (Linux App Service rewrites `.` to `_` in names); see *Quote-currency verification*. Merged with `QuoteCurrencyMap`; discrete dictionary keys win per symbol. |

Set credentials through user-secrets or environment variables:

```powershell
dotnet user-secrets set "EToro:MarketData:ApiKey" "<api-key>" --project src/TradingEngine.Api
dotnet user-secrets set "EToro:MarketData:UserKey" "<user-key>" --project src/TradingEngine.Api
```

Missing credentials throw `InvalidOperationException` on first use; registration itself is safe without them.

## Instrument mapping

Resolution is explicit and verified, never guessed:

1. `internalSymbolFull` exact-match (ordinal, case-insensitive) against our `Symbol`.
2. Exchange filtering through `ExchangeMap`: each configured value either matches `internalExchangeName` (case-insensitive) or, if it parses as an integer, `internalExchangeId` or `exchangeID`.

```json
"ExchangeMap": {
  "XNAS": ["<etoro internal exchange name for Nasdaq>"],
  "XLON": ["<etoro internal exchange name for LSE>", "5"],
  "ETORO": ["<etoro internal exchange name for crypto instruments>"]
}
```

- No `ExchangeMap` entry for the instrument's exchange → `market_data.exchange_mapping_unconfigured`.
- Zero surviving candidates → `market_data.instrument_mapping_unresolved`.
- More than one surviving candidate → `market_data.instrument_mapping_ambiguous` (candidate IDs are attached as an error extension).

Search results are paginated (`pageNumber` query parameter). The adapter keeps fetching pages — inside the same quota and execution budget — until the distinct `instrumentId` count reaches `totalItems`, bounded by `MaxSearchPages`. A page returning no items or no new instrument IDs while `totalItems` remains uncovered, or exhaustion of the page bound, is a non-progressing/incomplete result → `market_data.search_pagination_incomplete`. A unique match is declared and cached only after completeness is established.

Resolved IDs are cached in-memory for `ResolutionCacheSeconds` (eToro IDs are documented as immutable). Positive results only; failures are not cached.

### Quote-currency verification

Provider responses carry no quote-currency field, so the listing's native currency/unit is established through explicit configuration rather than inferred from symbol suffixes. Every quote and readiness check resolves the unit through `INativeQuoteUnitMap` — a composite that consults the persisted `ListingConfigurations` row for the `(Exchange, Symbol)` first and falls back to the deployment map below; a disagreement between the two fails closed with `market_data.quote_currency_source_conflict` (see [price collection — per-listing native quote-unit configuration](price-collection.md#per-listing-native-quote-unit-configuration)). Administrators confirm new listings through the portal (`PUT /api/watched-instruments/{id}/listing`) without touching deployment settings; the deployment map remains the source for listings configured before the persisted model existed.

```json
"QuoteCurrencyMap": {
  "XNAS": { "MSFT": "USD" },
  "XLON": { "LLOY": "GBX" },
  "ETORO": { "BTC": "USD" }
}
```

Two configuration shapes feed the same map:

- `QuoteCurrencyMap` binds from discrete keys (`EToro:MarketData:QuoteCurrencyMap:{exchange}:{symbol}` in JSON files, user-secrets or `__`-separated environment variables). This remains the local-development shape.
- `QuoteCurrencyMapJson` is a single string value holding the whole map as a JSON object (`{"XTEST":{"DEMO.X":"GBX","DEMO_X":"USD"}}`). It exists because **Linux App Service rewrites `.` to `_` inside app-setting *names*** when surfacing them as environment variables — a flattened `…__XTEST__DEMO.X` name arrives as `…__XTEST__DEMO_X` and binds the wrong symbol key, while a JSON *value* carries each symbol identity verbatim, including dots. Setting *values* are transported losslessly on every platform.

Both shapes merge at bind time into one case-insensitive lookup; a discrete `QuoteCurrencyMap` key wins over `QuoteCurrencyMapJson` for the same exchange+symbol. Malformed `QuoteCurrencyMapJson` fails options evaluation at startup. Symbol lookup stays an exact match on the instrument's `Symbol` — no punctuation aliasing — so `DEMO.X` can never borrow `DEMO_X`'s configured currency, and the original symbol is sent to provider search unchanged.

Every request — including ones served by the resolution cache — is checked before any provider call:

- No `QuoteCurrencyMap` entry for `exchange` + `symbol` (and no persisted `ListingConfigurations` row) → `market_data.quote_currency_unconfigured`.
- Persisted row and deployment map disagree → `market_data.quote_currency_source_conflict` (`persistedCurrency`/`deploymentCurrency` attached as error extensions).
- Resolved native currency differs from the requested `QuoteCurrency` → `market_data.quote_currency_conflict` (`requestedCurrency`/`providerCurrency` attached as error extensions).

Only when the configured native currency equals the requested one does the call proceed; the `MarketQuote` currency label then describes the provider's actual listing units. No FX conversion is ever performed — a conflicting request fails rather than relabel prices.

### Unresolved mapping assumptions

- **Quote currency is not provided by the API.** Neither the search nor the rates payload carries a quote-currency field, so correctness depends entirely on `QuoteCurrencyMap` being configured accurately — see **Quote-currency verification** above. eToro symbol suffixes encode listing variants (e.g. `MSFT.EUR`), so `internalSymbolFull` exact-matching plus the configured native currency are the effective currency disambiguator.
- **`internalExchangeName` values are undocumented.** Names must be observed (e.g. by calling `/market-data/search` or `/market-data/exchanges` with a real key) before configuring `ExchangeMap`. Numeric matching against `internalExchangeId`/`exchangeID` is supported as the more stable alternative.
- **`exchangeID` vs `internalExchangeId`** semantics are not documented; numeric map entries match either field.
- **Search pagination semantics are partially documented.** `pageNumber`/`pageSize` parameters and the `page`/`pageSize`/`totalItems` response fields are documented, but whether `totalItems` counts filtered or unfiltered results, and whether pages are stable across requests, is not. The adapter treats a page that adds no new `instrumentId`s while `totalItems` is uncovered as non-progressing and fails rather than guessing.

## Rate limits, retries and sampling

Endpoint-specific (verified): all market-data endpoints share one **120 requests / 60 seconds** rolling-window quota per user key, across the 11 endpoints listed in `EToroRateLimitPolicies.MarketDataSharedEndpoints` — the rates call and every search resolution draw from the same budget. The provider emits `RateLimit-Limit`, `RateLimit-Remaining`, `RateLimit-Reset` (seconds) and `RateLimit-Policy` (`120;w=60`); 429 carries `Retry-After` (seconds).

> The general rate-limits page also advertises a looser "60/minute for most GETs" rule; the endpoint-level spec is the authoritative, stricter-in-group policy enforced here.

Enforcement and bounding:

- `ProviderRateGate` keeps a sliding-window log per quota group and delays requests until the shared window permits; a slot that cannot open before the call deadline yields `market_data.provider_throttled` with `scope = local_pacing` in the single-quote path, or retryable `market_data.provider_request_deferred` in the batch path. Enforcement is per adapter instance in this process — multiple processes share the server-side user-key quota without coordination.
- On HTTP 429 the adapter waits `Retry-After`, else `RateLimit-Reset` seconds, else exponential backoff — **never earlier than the provider permits**. If the required wait would pass the execution deadline, the call stops and returns `provider_throttled` (`scope = provider_429`) instead of retrying.
- Transient statuses (429, 408, 5xx) and `HttpRequestException` retry up to `MaxRetryAttempts` with capped exponential backoff. Per-attempt timeout is `RequestTimeoutSeconds`; the whole call is bounded by `MaxExecutionTimeSeconds`. In the single-quote path, 5xx/network failures exhausted within the budget throw `EToroMarketDataException` and attempt timeouts surface as `TimeoutException`. The batch path translates these operational rates failures into per-instrument results. Caller cancellation propagates `OperationCanceledException`.
- 401/403 rejects the credential pair and throws `EToroMarketDataException` — a configuration problem, not a per-instrument outcome. Malformed rates JSON throws `InvalidDataException` in the single-quote path and becomes per-instrument `market_data.provider_unavailable` in the batch path.

### Reconciliation with `SamplingIntervalSeconds`

`WatchedInstrument.SamplingIntervalSeconds` (1–3600) stays the per-instrument demand. The optional `ProviderBudgetClampedSamplingPolicy` estimates `ceiling(instrumentCount / quotesPerRequest)` quote requests and calculates its minimum interval against the configured request budget. This assumes resolved IDs and full batches; cold discovery, pagination and retries add traffic and remain governed by the shared rate gate. There is no Domain or persistence schema change.

## Observability

Every attempt gets a fresh `x-request-id` GUID; the successful attempt's ID is carried on `MarketQuote.ProviderRequestId` and included in `market_data.*` error extensions where relevant. Logs record request IDs, URIs (symbol and instrument-ID only), statuses and `RateLimit-Remaining` — never credentials, auth headers or raw response bodies; gateway `errorCode` values are parsed for safe diagnostics.

## Testing

`TradingEngine.Infrastructure.Tests/MarketData` covers mapping precision, missing/malformed fields, unconfigured/unresolved/ambiguous mappings, 206/404, auth failure, 429 honouring of `Retry-After`, bounded retries, per-attempt timeout, caller cancellation, cache behaviour, gate windowing, sampling-policy arithmetic and real-DI resolution — all through a scripted `HttpMessageHandler`, `FakeClock` and a recording `TimeProvider` without network access, real sleeps or credentials.

## Local smoke test

`tools/TradingEngine.MarketDataSmoke` is a manually invoked console runner. It builds the production `AddEtoroMarketData` registration, resolves the real `IMarketDataProvider` (typed `HttpClient`, real `ProviderRateGate`/`EToroInstrumentIdCache`/system clock) and issues one quote request — search + rates `GET`s only. No database access, no order endpoints, nothing written to disk. It is part of the solution build but is **not** a test project: `dotnet test` and CI never execute it, and there is no way for it to run unattended.

Configuration comes from environment variables only — no secrets file, nothing committed:

```powershell
$env:EToro__MarketData__ApiKey = "<api-key>"
$env:EToro__MarketData__UserKey = "<user-key>"
$env:EToro__MarketData__ExchangeMap__XNAS__0 = "<observed internal exchange name>"
$env:EToro__MarketData__QuoteCurrencyMap__XNAS__MSFT = "USD"
dotnet run --project tools/TradingEngine.MarketDataSmoke -- XNAS MSFT USD
```

To exercise the deployed transport shape instead of discrete keys, set the whole map as one JSON value — `EToro__MarketData__QuoteCurrencyMapJson='{"XNAS":{"MSFT":"USD"}}'` — which binds identically and keeps dotted symbols intact on any OS.

```bash
EToro__MarketData__ApiKey=<api-key> \
EToro__MarketData__UserKey=<user-key> \
EToro__MarketData__ExchangeMap__XNAS__0="<observed internal exchange name>" \
EToro__MarketData__QuoteCurrencyMap__XNAS__MSFT=USD \
dotnet run --project tools/TradingEngine.MarketDataSmoke -- XNAS MSFT USD
```

Arguments are `exchange symbol quoteCurrency` in the repository's own identity terms. `exchange` must have an `ExchangeMap` entry or the run ends with `market_data.exchange_mapping_unconfigured`, and `exchange`+`symbol` must have a `QuoteCurrencyMap` entry matching the requested currency or it ends with `market_data.quote_currency_unconfigured`/`market_data.quote_currency_conflict` — both before any request is sent. Missing credentials exit before any request is sent.

Output prints `SUCCESS` with the requested identity, `Provider`, `ProviderInstrumentId`, `Bid`/`Ask`, `Timeliness`, `ProviderObservedAt` vs `RetrievedAt` and `ProviderRequestId`; or `FAILURE` with the `market_data.*` error code, description and error extensions (or the exception type for credential/transport failures). Exit codes: `0` quote retrieved, `1` provider error, `2` usage or configuration problem. Credential values are never printed; do not paste real output payloads into source control.

Before trusting a new `ExchangeMap` entry, verify the resolved listing manually:

- `ProviderInstrumentId` should identify the intended **listing** — `internalSymbolFull` suffixes encode listing/currency variants (e.g. `MSFT.EUR`), so cross-check the symbol on eToro's portal or a manual `search` call.
- `Bid`/`Ask` are provider-native doubles in the instrument's **quote currency**; the API does not state the currency, so confirm it against eToro's UI for the instrument.
- `Timeliness` of `delayed` means the credential's entitlement receives delayed quotes for that instrument — the value itself is still usable but stale.
- All caveats under **Unresolved mapping assumptions** apply — quote currency is never provider-verified, `internalExchangeName` values are undocumented, and `exchangeID` vs `internalExchangeId` semantics are unclear.

> **Live verification status.** A manual smoke run of an earlier revision of this branch (commit `fb59138`, before the review fixes) was performed locally by Jason with read-only credentials: the search and rates calls returned HTTP 200 and the runner printed `SUCCESS` for the queried instrument. That run validated the request/response plumbing and authentication shape against the real `public-api.etoro.com`, but it does **not** cover the subsequently added pagination, quote-currency verification or deadline-enforcement changes, and no Azure-hosted or deployment-context verification has been performed.

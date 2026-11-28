using TradingEngine.Contracts.WatchedInstruments;

namespace TradingEngine.Client.Components;

public sealed record InstrumentVerificationUpdate(
    VerifyInstrumentRequest Inputs,
    InstrumentVerificationResponse Result);

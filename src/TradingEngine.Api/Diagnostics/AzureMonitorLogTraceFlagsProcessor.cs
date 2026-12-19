using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace TradingEngine.Api.Diagnostics;

internal sealed class AzureMonitorLogTraceFlagsProcessor : BaseProcessor<LogRecord>
{
    public override void OnEnd(LogRecord logRecord)
    {
        logRecord.TraceFlags &= ActivityTraceFlags.Recorded;
    }
}

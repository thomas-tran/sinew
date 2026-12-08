using Sinew.Messaging;

namespace DocSamples.Telemetry;

public static class TelemetrySetup
{
    // #region trace-context-property
    public static void CarryTheTraceContextInTheServiceBusProperty(SinewMessagingBuilder messaging)
    {
        messaging.ConfigureTraceContext(options =>
        {
            // The Azure Service Bus client writes and reads its trace parent under this name.
            options.TraceParentProperty = "Diagnostic-Id";

            // This partner has no trace state property, so the trace state is not sent.
            options.TraceStateProperty = null;
        });
    }
    // #endregion trace-context-property
}

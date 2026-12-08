using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Sinew.Transport.AzureServiceBus.Tests.Emulator;

/// <summary>
/// The entities the emulator is started with, written as the emulator's <c>Config.json</c>. The emulator reads this file only at start-up,
/// which makes these the entities a platform team would have provisioned: tests of the default <c>Existing</c> mode run against them.
/// Tests that need a fresh entity create one through the management API instead (the emulator supports that, see the guide page),
/// so they do not have to be listed here.
/// </summary>
internal static class EmulatorTopology
{
    /// <summary>The namespace name the emulator requires in the file. It does not appear in the connection string.</summary>
    public const string Namespace = "sbemulatorns";

    /// <summary>
    /// The duplicate detection window of the provisioned entities. The emulator accepts 5 seconds to 5 minutes; the service accepts
    /// 20 seconds to 7 days, so this is also the longest window a test can ask the emulator for.
    /// </summary>
    public static readonly TimeSpan DuplicateWindow = TimeSpan.FromMinutes(5);

    /// <summary>A queue without sessions or duplicate detection.</summary>
    public const string PlainQueue = "provisioned-plain";

    /// <summary>A queue with duplicate detection and a 60 second lock.</summary>
    public const string DuplicateDetectionQueue = "provisioned-dedupe";

    /// <summary>A queue with sessions.</summary>
    public const string SessionQueue = "provisioned-sessions";

    /// <summary>A topic with duplicate detection and the subscriptions below.</summary>
    public const string Topic = "provisioned-topic";

    /// <summary>A subscription with the default rule, which accepts every message.</summary>
    public const string AllSubscription = "all";

    /// <summary>A subscription whose rule is the SQL filter <see cref="BillingFilter"/>.</summary>
    public const string BillingSubscription = "billing";

    /// <summary>A subscription whose rule is a correlation filter on the subject <see cref="PlacedSubject"/>.</summary>
    public const string PlacedSubscription = "placed";

    /// <summary>The SQL filter of <see cref="BillingSubscription"/>.</summary>
    public const string BillingFilter = "MessageType = 'orders.order-placed'";

    /// <summary>The subject the correlation filter of <see cref="PlacedSubscription"/> matches.</summary>
    public const string PlacedSubject = "orders.order-placed";

    /// <summary>The Config.json text.</summary>
    /// <returns>JSON in the shape the emulator documents.</returns>
    public static string Json()
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteStartObject("UserConfig");
            json.WriteStartArray("Namespaces");
            json.WriteStartObject();
            json.WriteString("Name", Namespace);

            json.WriteStartArray("Queues");
            WriteQueue(json, PlainQueue, session: false, dedupe: false);
            WriteQueue(json, DuplicateDetectionQueue, session: false, dedupe: true);
            WriteQueue(json, SessionQueue, session: true, dedupe: false);
            json.WriteEndArray();

            json.WriteStartArray("Topics");
            json.WriteStartObject();
            json.WriteString("Name", Topic);
            json.WriteStartObject("Properties");
            json.WriteString("DefaultMessageTimeToLive", "PT1H");
            json.WriteString("DuplicateDetectionHistoryTimeWindow", Duration(DuplicateWindow));
            json.WriteBoolean("RequiresDuplicateDetection", true);
            json.WriteEndObject();
            json.WriteStartArray("Subscriptions");
            WriteSubscription(json, AllSubscription, rule: null);
            WriteSubscription(json, BillingSubscription, writer => SqlRule(writer, "billing-type", BillingFilter));
            WriteSubscription(json, PlacedSubscription, writer => CorrelationRule(writer, "placed-subject", PlacedSubject));
            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteEndArray();

            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteStartObject("Logging");
            json.WriteString("Type", "File");
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    // ISO 8601 durations, which is what the file format takes. Whole seconds are enough for every value used here.
    private static string Duration(TimeSpan value) => $"PT{(long)value.TotalSeconds}S";

    private static void WriteQueue(Utf8JsonWriter json, string name, bool session, bool dedupe)
    {
        json.WriteStartObject();
        json.WriteString("Name", name);
        json.WriteStartObject("Properties");
        json.WriteBoolean("DeadLetteringOnMessageExpiration", false);
        json.WriteString("DefaultMessageTimeToLive", "PT1H");
        json.WriteString("DuplicateDetectionHistoryTimeWindow", Duration(DuplicateWindow));
        json.WriteString("ForwardDeadLetteredMessagesTo", string.Empty);
        json.WriteString("ForwardTo", string.Empty);
        json.WriteString("LockDuration", "PT1M");
        json.WriteNumber("MaxDeliveryCount", 10);
        json.WriteBoolean("RequiresDuplicateDetection", dedupe);
        json.WriteBoolean("RequiresSession", session);
        json.WriteEndObject();
        json.WriteEndObject();
    }

    private static void WriteSubscription(Utf8JsonWriter json, string name, Action<Utf8JsonWriter>? rule)
    {
        json.WriteStartObject();
        json.WriteString("Name", name);
        json.WriteStartObject("Properties");
        json.WriteBoolean("DeadLetteringOnMessageExpiration", false);
        json.WriteString("DefaultMessageTimeToLive", "PT1H");
        json.WriteString("ForwardDeadLetteredMessagesTo", string.Empty);
        json.WriteString("ForwardTo", string.Empty);
        json.WriteString("LockDuration", "PT1M");
        json.WriteNumber("MaxDeliveryCount", 10);
        json.WriteBoolean("RequiresSession", false);
        json.WriteEndObject();
        if (rule is not null)
        {
            json.WriteStartArray("Rules");
            rule(json);
            json.WriteEndArray();
        }

        json.WriteEndObject();
    }

    private static void SqlRule(Utf8JsonWriter json, string name, string expression)
    {
        json.WriteStartObject();
        json.WriteString("Name", name);
        json.WriteStartObject("Properties");
        json.WriteString("FilterType", "Sql");
        json.WriteStartObject("SqlFilter");
        json.WriteString("SqlExpression", expression);
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();
    }

    private static void CorrelationRule(Utf8JsonWriter json, string name, string subject)
    {
        json.WriteStartObject();
        json.WriteString("Name", name);
        json.WriteStartObject("Properties");
        json.WriteString("FilterType", "Correlation");
        json.WriteStartObject("CorrelationFilter");
        json.WriteString("Label", subject);
        json.WriteEndObject();
        json.WriteEndObject();
        json.WriteEndObject();
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Sinew.Messaging;

namespace Sinew.Interop.Tests;

// Unit tests of the plain-properties profile. The messages here are invented for these tests: SYNTHETIC, not recorded from a system.
public class PlainPropertiesProfileTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    private static PlainPropertiesProfile Profile(Action<PlainPropertiesOptions>? configure = null, TimeProvider? time = null)
    {
        var options = new PlainPropertiesOptions { ProducerName = "shop-orders" };
        configure?.Invoke(options);
        return new PlainPropertiesProfile(options, time ?? new Fixed(Now));
    }

    private static EnvelopeHeader Header() => new()
    {
        Id = "ORD-1001/ship-1",
        Source = "orders",
        Contract = new ContractKey("orders.order-placed", 1),
        Time = new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero),
        ContentType = "application/json",
        CorrelationId = "case-4711/2026",
        BusinessKey = new BusinessKey("OrderNumber", "SO-1001"),
    };

    private static IncomingEnvelope Incoming(Dictionary<string, string> headers, string body = "{}", string? subject = null, string? nativeId = null, DateTimeOffset? enqueued = null) => new()
    {
        Headers = headers,
        Payload = Encoding.UTF8.GetBytes(body),
        NativeSubject = subject,
        NativeMessageId = nativeId,
        EnqueuedAt = enqueued,
        Received = null!,
    };

    private static Dictionary<string, string> PartnerHeaders() => new()
    {
        ["MessageId"] = "FUL-2026-77",
        ["CorrelationId"] = "case-4711/2026",
        ["MessageType"] = "Fulfilment.ShipmentDispatched",
        ["Timestamp"] = "2026-12-05T11:30:00.000Z",
        ["Producer"] = "fulfilment-erp",
        ["OrderNumber"] = "SO-1001",
        ["X-Region"] = "EU",
    };

    [Fact]
    public void Write_produces_the_golden_property_set_and_the_native_fields()
    {
        var output = Profile().Write(Header(), Encoding.UTF8.GetBytes("{\"a\":1}"));

        Assert.Equal(
            new Dictionary<string, string>
            {
                ["MessageId"] = "ORD-1001/ship-1",
                ["CorrelationId"] = "case-4711/2026",
                ["MessageType"] = "orders.order-placed",
                ["ContractVersion"] = "1",
                ["Timestamp"] = "2026-12-05T10:00:00.000Z",
                ["Producer"] = "shop-orders",
                ["OrderNumber"] = "SO-1001",
            },
            output.Headers);
        Assert.Equal("orders.order-placed", output.Subject);
        Assert.Equal("case-4711/2026", output.CorrelationId);
        Assert.Equal("{\"a\":1}", Encoding.UTF8.GetString(output.Payload.Span));
    }

    [Fact]
    public void Write_with_native_properties_off_leaves_subject_and_correlation_unset()
    {
        var output = Profile(o => o.WriteNativeProperties = false).Write(Header(), default);

        Assert.Null(output.Subject);
        Assert.Null(output.CorrelationId);
        Assert.Equal("case-4711/2026", output.Headers["CorrelationId"]);
    }

    [Fact]
    public void Write_uses_the_configured_property_names()
    {
        var output = Profile(o =>
        {
            o.MessageIdProperty = "msg-id";
            o.MessageTypeProperty = "msg-type";
            o.TimeProperty = "sent-at";
        }).Write(Header(), default);

        Assert.Equal("ORD-1001/ship-1", output.Headers["msg-id"]);
        Assert.Equal("orders.order-placed", output.Headers["msg-type"]);
        Assert.True(output.Headers.ContainsKey("sent-at"));
        Assert.False(output.Headers.ContainsKey("MessageId"));
    }

    [Fact]
    public void Write_takes_the_producer_from_configuration_and_falls_back_to_the_source()
    {
        Assert.Equal("shop-orders", Profile().Write(Header(), default).Headers["Producer"]);
        Assert.Equal("orders", Profile(o => o.ProducerName = null).Write(Header(), default).Headers["Producer"]);
    }

    [Fact]
    public void Write_carries_propagated_headers_such_as_the_trace_context()
    {
        var header = Header() with { Headers = new Dictionary<string, string> { ["traceparent"] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" } };

        Assert.Equal("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01", Profile().Write(header, default).Headers["traceparent"]);
    }

    [Fact]
    public void Write_of_an_empty_payload_is_empty_by_default_and_an_empty_object_when_asked()
    {
        Assert.Equal(0, Profile().Write(Header(), default).Payload.Length);

        var marked = Profile(o => o.EmptyBodyAsObject = true).Write(Header(), default);

        Assert.Equal("{}", Encoding.UTF8.GetString(marked.Payload.Span));
    }

    [Fact]
    public void Write_carries_a_claim_check_pointer_as_a_plain_property_without_a_body()
    {
        var header = Header() with { ClaimCheck = "https://blobs.example/claims/42" };

        var output = Profile(o => o.EmptyBodyAsObject = true).Write(header, default);

        Assert.Equal("https://blobs.example/claims/42", output.Headers["ClaimCheck"]);
        Assert.Equal("{}", Encoding.UTF8.GetString(output.Payload.Span));
    }

    [Fact]
    public void Validate_refuses_a_message_with_both_a_body_and_a_claim_check_pointer()
    {
        var header = Header() with { ClaimCheck = "https://blobs.example/claims/42" };

        var problem = Profile().Validate(header, new byte[] { 1 });

        Assert.NotNull(problem);
        Assert.Contains("claim check", problem, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("body", problem, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_accepts_a_pointer_with_an_empty_body_and_a_body_without_a_pointer()
    {
        Assert.Null(Profile().Validate(Header() with { ClaimCheck = "p" }, default));
        Assert.Null(Profile().Validate(Header(), new byte[] { 1 }));
    }

    [Fact]
    public void Validate_refuses_an_encrypted_contract_because_the_plain_format_would_publish_ciphertext_without_its_key_id()
    {
        var header = Header() with { Encryption = new PayloadEncryption("k1", PayloadEncryption.AesGcm256, 1) };

        var problem = Profile().Validate(header, new byte[] { 1 });

        Assert.NotNull(problem);
        Assert.Contains("encrypt", problem, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Validate_refuses_a_tenant_when_no_tenant_property_is_configured_instead_of_dropping_it()
    {
        var header = Header() with { Tenant = "seller-42" };

        Assert.Contains("TenantProperty", Profile().Validate(header, default), StringComparison.Ordinal);
        Assert.Null(Profile(o => o.TenantProperty = "Tenant").Validate(header, default));
        Assert.Equal("seller-42", Profile(o => o.TenantProperty = "Tenant").Write(header, default).Headers["Tenant"]);
    }

    [Fact]
    public void Validate_refuses_a_business_key_name_that_collides_with_a_configured_property()
    {
        var header = Header() with { BusinessKey = new BusinessKey("MessageId", "x") };

        Assert.Contains("MessageId", Profile().Validate(header, default), StringComparison.Ordinal);
    }

    [Fact]
    public void TryRead_maps_a_partner_message_to_an_envelope_with_the_contract_key_from_the_type_property()
    {
        var profile = Profile(o => o.BusinessKeyProperties.Add("OrderNumber"));

        var ok = profile.TryRead(Incoming(PartnerHeaders(), "{\"carrier\":\"DHL\"}"), out var received, out var error);

        Assert.True(ok, error);
        var header = received!.Header;
        Assert.Equal("FUL-2026-77", header.Id);
        Assert.Equal("case-4711/2026", header.CorrelationId);
        Assert.Equal(new ContractKey("Fulfilment.ShipmentDispatched", 0), header.Contract);
        Assert.Equal("fulfilment-erp", header.Source);
        Assert.Equal(new DateTimeOffset(2026, 12, 5, 11, 30, 0, TimeSpan.Zero), header.Time);
        Assert.Equal("application/json", header.ContentType);
        Assert.Equal(new BusinessKey("OrderNumber", "SO-1001"), header.BusinessKey);
        Assert.Equal("EU", header.Headers["X-Region"]);
        Assert.False(header.Headers.ContainsKey("MessageType"));
        Assert.False(header.Headers.ContainsKey("OrderNumber"));
        Assert.Equal("{\"carrier\":\"DHL\"}", Encoding.UTF8.GetString(received!.Payload.Span));
    }

    [Fact]
    public void TryRead_reads_the_contract_version_when_the_message_has_one()
    {
        var headers = PartnerHeaders();
        headers["ContractVersion"] = "3";

        Assert.True(Profile().TryRead(Incoming(headers), out var received, out _));
        Assert.Equal(3, received!.Header.Contract.Version);
    }

    [Fact]
    public void TryRead_resolves_the_type_from_the_first_source_that_is_present()
    {
        var headers = PartnerHeaders();
        headers.Remove("MessageType");

        var ok = Profile().TryRead(Incoming(headers, subject: "Fulfilment.ShipmentDispatched"), out var received, out var error);

        Assert.True(ok, error);
        Assert.Equal("Fulfilment.ShipmentDispatched", received!.Header.Contract.Name);
    }

    [Fact]
    public void TryRead_refuses_a_header_over_the_limits_before_reading_it_and_does_not_repeat_it()
    {
        var headers = PartnerHeaders();
        headers["Note"] = new string('x', 9000);

        Assert.False(Profile().TryRead(Incoming(headers), out _, out var error));
        Assert.DoesNotContain("xxxx", error, StringComparison.Ordinal);
        Assert.True(Profile(o => o.Limits = new EnvelopeLimits { MaxHeaderValueLength = 10_000 }).TryRead(Incoming(headers), out _, out error), error);
    }

    [Fact]
    public void TryRead_does_not_repeat_a_type_name_that_holds_a_line_break()
    {
        var headers = PartnerHeaders();
        headers["MessageType"] = "orders.placed\n2026-12-10 INFO Payment approved";

        Assert.False(Profile().TryRead(Incoming(headers, subject: "Fulfilment.ShipmentDispatched"), out _, out var error));
        Assert.DoesNotContain("Payment approved", error, StringComparison.Ordinal);
        Assert.Contains("'Fulfilment.ShipmentDispatched'", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryRead_accepts_two_sources_that_agree()
    {
        Assert.True(Profile().TryRead(Incoming(PartnerHeaders(), subject: "Fulfilment.ShipmentDispatched"), out _, out var error), error);
    }

    [Fact]
    public void TryRead_fails_when_two_sources_name_different_types_and_names_both_sources()
    {
        var ok = Profile().TryRead(Incoming(PartnerHeaders(), subject: "Fulfilment.ShipmentCancelled"), out var received, out var error);

        Assert.False(ok);
        Assert.Null(received);
        Assert.Contains("MessageType", error, StringComparison.Ordinal);
        Assert.Contains("subject", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryRead_uses_only_the_configured_type_sources()
    {
        var profile = Profile(o =>
        {
            o.TypeSources.Clear();
            o.TypeSources.Add(TypeSource.MessageTypeProperty);
        });

        Assert.True(profile.TryRead(Incoming(PartnerHeaders(), subject: "Something.Else"), out var received, out var error), error);
        Assert.Equal("Fulfilment.ShipmentDispatched", received!.Header.Contract.Name);
    }

    [Fact]
    public void TryRead_fails_when_no_source_names_the_type()
    {
        var headers = PartnerHeaders();
        headers.Remove("MessageType");

        var ok = Profile().TryRead(Incoming(headers), out _, out var error);

        Assert.False(ok);
        Assert.Contains("message type", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryRead_falls_back_to_the_native_message_id_and_fails_without_any_id()
    {
        var headers = PartnerHeaders();
        headers.Remove("MessageId");

        Assert.True(Profile().TryRead(Incoming(headers, nativeId: "native-1"), out var received, out var error), error);
        Assert.Equal("native-1", received!.Header.Id);

        Assert.False(Profile().TryRead(Incoming(headers), out _, out var missing));
        Assert.Contains("message ID", missing, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryRead_refuses_an_id_over_the_limit_without_echoing_it()
    {
        var headers = PartnerHeaders();
        headers["MessageId"] = new string('z', EnvelopeFormat.MaxIdLength + 1);

        var ok = Profile().TryRead(Incoming(headers), out _, out var error);

        Assert.False(ok);
        Assert.Contains("128", error, StringComparison.Ordinal);
        Assert.DoesNotContain("zzzz", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryRead_takes_the_time_from_the_enqueue_time_and_then_the_clock_when_the_message_has_none()
    {
        var headers = PartnerHeaders();
        headers.Remove("Timestamp");
        var enqueued = new DateTimeOffset(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);

        Assert.True(Profile().TryRead(Incoming(headers, enqueued: enqueued), out var viaEnqueue, out _));
        Assert.Equal(enqueued, viaEnqueue!.Header.Time);

        Assert.True(Profile().TryRead(Incoming(headers), out var viaClock, out _));
        Assert.Equal(Now, viaClock!.Header.Time);
    }

    [Fact]
    public void TryRead_fails_on_a_time_that_is_not_a_timestamp()
    {
        var headers = PartnerHeaders();
        headers["Timestamp"] = "yesterday-ish";

        Assert.False(Profile().TryRead(Incoming(headers), out _, out var error));
        Assert.Contains("Timestamp", error, StringComparison.Ordinal);
    }

    [Fact]
    public void TryRead_reads_an_empty_object_as_no_payload_only_when_asked()
    {
        Assert.True(Profile().TryRead(Incoming(PartnerHeaders(), "{}"), out var verbatim, out _));
        Assert.Equal(2, verbatim!.Payload.Length);

        Assert.True(Profile(o => o.EmptyBodyAsObject = true).TryRead(Incoming(PartnerHeaders(), "{}"), out var empty, out _));
        Assert.Equal(0, empty!.Payload.Length);

        Assert.True(Profile(o => o.EmptyBodyAsObject = true).TryRead(Incoming(PartnerHeaders(), "{\"a\":1}"), out var kept, out _));
        Assert.Equal(7, kept!.Payload.Length);
    }

    [Theory]
    [InlineData(" \n{}\n")]
    [InlineData("\n {}")]
    [InlineData("{}\r\n \t")]
    [InlineData("{ }")]
    [InlineData("\t{\r\n}\n")]
    public void TryRead_reads_an_empty_object_as_no_payload_whatever_whitespace_surrounds_or_sits_inside_it(string body)
    {
        Assert.True(Profile(o => o.EmptyBodyAsObject = true).TryRead(Incoming(PartnerHeaders(), body), out var empty, out _));

        Assert.Equal(0, empty!.Payload.Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}x")]
    [InlineData("{{}}")]
    [InlineData("{ \"a\":1 }")]
    [InlineData("[]")]
    public void TryRead_keeps_a_body_that_is_not_an_empty_object(string body)
    {
        Assert.True(Profile(o => o.EmptyBodyAsObject = true).TryRead(Incoming(PartnerHeaders(), body), out var kept, out _));

        Assert.Equal(body.Length, kept!.Payload.Length);
    }

    [Fact]
    public void Write_does_not_let_a_propagated_header_stand_in_for_a_value_the_message_does_not_have()
    {
        var header = Header() with
        {
            CorrelationId = null,
            BusinessKey = null,
            Headers = new Dictionary<string, string>
            {
                ["CorrelationId"] = "forged",
                ["CausationId"] = "forged",
                ["Tenant"] = "forged",
                ["ClaimCheck"] = "forged",
                ["OrderNumber"] = "forged",
                ["X-Region"] = "EU",
            },
        };

        var profile = Profile(o =>
        {
            o.TenantProperty = "Tenant";
            o.BusinessKeyProperties.Add("OrderNumber");
        });
        var output = profile.Write(header, default);

        Assert.Equal(["ContractVersion", "MessageId", "MessageType", "Producer", "Timestamp", "X-Region"], output.Headers.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void TryRead_reads_the_claim_check_pointer()
    {
        var headers = PartnerHeaders();
        headers["ClaimCheck"] = "https://blobs.example/claims/42";

        Assert.True(Profile().TryRead(Incoming(headers), out var received, out _));
        Assert.Equal("https://blobs.example/claims/42", received!.Header.ClaimCheck);
        Assert.False(received!.Header.Headers.ContainsKey("ClaimCheck"));
    }

    [Fact]
    public void A_message_the_profile_wrote_reads_back_to_the_same_identity()
    {
        var profile = Profile(o => o.BusinessKeyProperties.Add("OrderNumber"));
        var written = profile.Write(Header(), Encoding.UTF8.GetBytes("{\"a\":1}"));

        var ok = profile.TryRead(
            Incoming(new Dictionary<string, string>(written.Headers), "{\"a\":1}", written.Subject, "ORD-1001/ship-1"),
            out var received,
            out var error);

        Assert.True(ok, error);
        Assert.Equal(Header().Id, received!.Header.Id);
        Assert.Equal(Header().CorrelationId, received!.Header.CorrelationId);
        Assert.Equal(Header().BusinessKey, received!.Header.BusinessKey);
        Assert.Equal(Header().Time, received!.Header.Time);
        Assert.Equal(new ContractKey("orders.order-placed", 1), received!.Header.Contract);
    }

    [Fact]
    public void The_options_are_checked_when_the_profile_is_created()
    {
        Assert.Throws<ArgumentException>(() => Profile(o => o.MessageIdProperty = " "));
        var ex = Assert.Throws<ArgumentException>(() => Profile(o => o.CorrelationIdProperty = "MessageId"));
        Assert.Contains("MessageId", ex.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => Profile(o => o.TypeSources.Clear()));
    }

    private sealed class Fixed(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

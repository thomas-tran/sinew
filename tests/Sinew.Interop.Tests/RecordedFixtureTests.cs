using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure.Messaging.ServiceBus;
using Sinew.Messaging;

namespace Sinew.Interop.Tests;

// ===========================================================================================================================
// FIXTURE FOLDERS. Fixtures/Synthetic holds messages INVENTED for these tests (every file is named SYNTHETIC-* and says so in its
// "origin"). Fixtures/Recorded is where an adopter drops messages recorded from a real system; it is empty in this repository, which is
// the honest state: no real recording has been tested. See Fixtures/Recorded/README.md and the guide page "Interop acceptance".
// ===========================================================================================================================

/// <summary>One fixture file: a message as a publisher wrote it, and what Sinew is required to read from it.</summary>
internal sealed class InteropFixture
{
    public const string Format = "sinew-interop-fixture/1";

    private InteropFixture(string path, JsonElement root, JsonElement folderProfile)
    {
        Path = path;
        Root = root;
        FolderProfile = folderProfile;
    }

    public string Path { get; }

    public JsonElement Root { get; }

    private JsonElement FolderProfile { get; }

    public string Origin => Root.GetProperty("origin").GetString()!;

    public string Description => Root.GetProperty("description").GetString()!;

    public JsonElement Expect => Root.GetProperty("expect");

    public static InteropFixture Load(string path, JsonElement folderProfile)
    {
        var root = JsonElement.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        return new InteropFixture(path, root, folderProfile);
    }

    /// <summary>The profile settings: the folder's <c>profile.json</c>, then the fixture's own <c>profile</c> object over it.</summary>
    public PlainPropertiesProfile BuildProfile(TimeProvider time)
    {
        var options = new PlainPropertiesOptions();
        Apply(options, FolderProfile);
        if (Root.TryGetProperty("profile", out var own))
        {
            Apply(options, own);
        }

        return new PlainPropertiesProfile(options, time);
    }

    private static void Apply(PlainPropertiesOptions o, JsonElement settings)
    {
        if (settings.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var setting in settings.EnumerateObject())
        {
            var text = setting.Value.ValueKind == JsonValueKind.Null ? null : setting.Value.ValueKind == JsonValueKind.String ? setting.Value.GetString() : null;
            switch (setting.Name)
            {
                case "messageIdProperty": o.MessageIdProperty = text!; break;
                case "messageTypeProperty": o.MessageTypeProperty = text!; break;
                case "correlationIdProperty": o.CorrelationIdProperty = text!; break;
                case "causationIdProperty": o.CausationIdProperty = text!; break;
                case "timeProperty": o.TimeProperty = text!; break;
                case "producerProperty": o.ProducerProperty = text!; break;
                case "contractVersionProperty": o.ContractVersionProperty = text; break;
                case "tenantProperty": o.TenantProperty = text; break;
                case "claimCheckProperty": o.ClaimCheckProperty = text!; break;
                case "unknownProducer": o.UnknownProducer = text!; break;
                case "emptyBodyAsObject": o.EmptyBodyAsObject = setting.Value.GetBoolean(); break;
                case "typeSources":
                    o.TypeSources.Clear();
                    foreach (var source in setting.Value.EnumerateArray())
                    {
                        o.TypeSources.Add(Enum.Parse<TypeSource>(source.GetString()!));
                    }

                    break;
                case "businessKeyProperties":
                    o.BusinessKeyProperties.Clear();
                    foreach (var name in setting.Value.EnumerateArray())
                    {
                        o.BusinessKeyProperties.Add(name.GetString()!);
                    }

                    break;
                case "_comment": break;
                default: throw new InvalidDataException($"Unknown profile setting '{setting.Name}'. Check the spelling against profile.example.json.");
            }
        }
    }

    /// <summary>The message as the publisher wrote it, typed as the SDK sender would write it.</summary>
    public ServiceBusMessage ToServiceBusMessage()
    {
        var m = Root.GetProperty("message");
        var body = m.TryGetProperty("bodyBase64", out var b64) ? BinaryData.FromBytes(Convert.FromBase64String(b64.GetString()!))
            : BinaryData.FromString(m.GetProperty("body").GetString()!);
        var message = new ServiceBusMessage(body)
        {
            MessageId = m.TryGetProperty("messageId", out var id) ? id.GetString() : null,
            CorrelationId = m.TryGetProperty("correlationId", out var corr) ? corr.GetString() : null,
            Subject = m.TryGetProperty("subject", out var subject) ? subject.GetString() : null,
            ContentType = m.TryGetProperty("contentType", out var type) ? type.GetString() : null,
        };
        if (m.TryGetProperty("properties", out var properties))
        {
            foreach (var property in properties.EnumerateObject())
            {
                message.ApplicationProperties[property.Name] = TypedValue(property.Value);
            }
        }

        return message;
    }

    private static object TypedValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when value.TryGetInt32(out var i) => i,
        JsonValueKind.Number when value.TryGetInt64(out var l) => l,
        JsonValueKind.Number => value.GetDouble(),
        JsonValueKind.Object when value.GetProperty("type").GetString() == "timestamp" =>
            DateTime.Parse(value.GetProperty("value").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
        JsonValueKind.Object when value.GetProperty("type").GetString() == "timestamp-offset" =>
            DateTimeOffset.Parse(value.GetProperty("value").GetString()!, CultureInfo.InvariantCulture),
        _ => throw new InvalidDataException("Unsupported property value: " + value.GetRawText()),
    };
}

/// <summary>Finds fixture files. The convention is in <c>Fixtures/Recorded/README.md</c>.</summary>
internal static class FixtureFolders
{
    public const string RecordedDirectoryVariable = "SINEW_INTEROP_RECORDED_DIR";

    private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip };

    public static string Synthetic => System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "Synthetic");

    public static string Recorded => System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "Recorded");

    /// <summary>The recorded folder shipped with the tests, then the folder named by <see cref="RecordedDirectoryVariable"/>, when set.</summary>
    public static IEnumerable<string> RecordedRoots()
    {
        yield return Recorded;
        if (Environment.GetEnvironmentVariable(RecordedDirectoryVariable) is { Length: > 0 } extra)
        {
            yield return extra;
        }
    }

    /// <summary>Every <c>*.json</c> fixture under a folder, subfolders included, except the <c>profile*.json</c> settings files.</summary>
    public static IReadOnlyList<InteropFixture> Discover(string root)
    {
        if (!Directory.Exists(root))
        {
            return [];
        }

        var fixtures = new List<InteropFixture>();
        foreach (var path in Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var name = System.IO.Path.GetFileName(path);
            if (name.StartsWith("profile", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            fixtures.Add(InteropFixture.Load(path, FolderProfile(path, root)));
        }

        return fixtures;
    }

    // The nearest profile.json at or above the fixture, up to the root.
    private static JsonElement FolderProfile(string fixturePath, string root)
    {
        for (var dir = System.IO.Path.GetDirectoryName(fixturePath); dir is not null; dir = System.IO.Path.GetDirectoryName(dir))
        {
            var candidate = System.IO.Path.Combine(dir, "profile.json");
            if (File.Exists(candidate))
            {
                return JsonElement.Parse(File.ReadAllText(candidate), Lenient);
            }

            if (string.Equals(System.IO.Path.GetFullPath(dir).TrimEnd('\\', '/'), System.IO.Path.GetFullPath(root).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
        }

        return JsonElement.Parse("{}");
    }

    public static IEnumerable<TheoryDataRow<string, string>> Rows(string label, Func<IEnumerable<string>> roots, bool placeholderWhenEmpty)
    {
        var any = false;
        foreach (var root in roots())
        {
            foreach (var fixture in Discover(root))
            {
                any = true;
                yield return new TheoryDataRow<string, string>(root, fixture.Path)
                {
                    TestDisplayName = $"{label} fixture {System.IO.Path.GetRelativePath(root, fixture.Path)}: {fixture.Description}",
                };
            }
        }

        if (!any && placeholderWhenEmpty)
        {
            // A theory with no rows fails in xUnit, so one placeholder row stands in and the test skips itself with the reason.
            yield return new TheoryDataRow<string, string>(string.Empty, string.Empty)
            {
                TestDisplayName = $"{label} fixtures: none present",
            };
        }
    }
}

/// <summary>Runs one fixture through the Service Bus transport (fake client) and the plain-properties profile, and checks the result against <c>expect</c>.</summary>
internal static class FixtureRunner
{
    public static async Task RunAsync(InteropFixture fixture, CancellationToken ct)
    {
        await using var world = new ServiceBusWorld();
        var capture = new CaptureSink();
        await world.ListenAsync(ServiceBusWorld.FulfilmentQueue, "fixture-reader", capture);

        await world.PartnerPublishesAsync(fixture.ToServiceBusMessage());
        var envelope = await capture.NextAsync();

        var profile = fixture.BuildProfile(world.Time);
        var accepted = profile.TryRead(envelope, out var received, out var failure);
        var expect = fixture.Expect;
        var outcome = expect.GetProperty("outcome").GetString();
        if (outcome == "rejected")
        {
            Assert.False(accepted, $"{fixture.Path}: the profile accepted a message the fixture says must be refused.");
            if (expect.TryGetProperty("failureContains", out var needle))
            {
                Assert.Contains(needle.GetString()!, failure, StringComparison.Ordinal);
            }

            return;
        }

        Assert.True(accepted, $"{fixture.Path}: the profile refused the message: {failure}");
        Check(expect, "contract", received!.Header.Contract.Name);
        Check(expect, "version", received.Header.Contract.Version);
        Check(expect, "messageId", received.Header.Id);
        Check(expect, "correlationId", received.Header.CorrelationId);
        Check(expect, "source", received.Header.Source);
        if (expect.TryGetProperty("time", out var time))
        {
            Assert.Equal(DateTimeOffset.Parse(time.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal), received.Header.Time);
        }

        if (expect.TryGetProperty("businessKey", out var key))
        {
            Assert.Equal(new BusinessKey(key.GetProperty("name").GetString()!, key.GetProperty("value").GetString()!), received.Header.BusinessKey);
        }

        if (expect.TryGetProperty("payload", out var payload))
        {
            Assert.Equal(payload.GetString(), Encoding.UTF8.GetString(received.Payload.Span));
        }

        if (expect.TryGetProperty("payloadEmpty", out var empty) && empty.GetBoolean())
        {
            Assert.True(received.Payload.IsEmpty, "The payload was expected to read as empty.");
        }
    }

    private static void Check(JsonElement expect, string name, object? actual)
    {
        if (!expect.TryGetProperty(name, out var wanted))
        {
            return;
        }

        object? expected = wanted.ValueKind == JsonValueKind.Number ? wanted.GetInt32() : wanted.GetString();
        Assert.Equal(expected, actual);
    }

    private sealed class CaptureSink : IMessageSink
    {
        private readonly System.Threading.Channels.Channel<IncomingEnvelope> _seen = System.Threading.Channels.Channel.CreateUnbounded<IncomingEnvelope>();

        public ValueTask<SettlementDecision> OnMessageAsync(IncomingEnvelope envelope, CancellationToken ct)
        {
            _seen.Writer.TryWrite(envelope);
            return new ValueTask<SettlementDecision>(SettlementDecision.Complete);
        }

        public async Task<IncomingEnvelope> NextAsync()
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            return await _seen.Reader.ReadAsync(guard.Token);
        }
    }
}

public sealed class SyntheticFixtureTests
{
    public static IEnumerable<TheoryDataRow<string, string>> Fixtures() =>
        FixtureFolders.Rows("SYNTHETIC", () => [FixtureFolders.Synthetic], placeholderWhenEmpty: false);

    [Theory]
    [MemberData(nameof(Fixtures))]
    public async Task Synthetic_fixture_reads_as_its_expectation_says(string root, string path)
    {
        Assert.NotEmpty(root);
        var fixture = FixtureFolders.Discover(root).Single(f => f.Path == path);

        await FixtureRunner.RunAsync(fixture, TestContext.Current.CancellationToken);
    }

    [Fact]
    public void Every_synthetic_fixture_is_named_and_marked_synthetic()
    {
        var fixtures = FixtureFolders.Discover(FixtureFolders.Synthetic);

        Assert.NotEmpty(fixtures);
        Assert.All(fixtures, f =>
        {
            Assert.StartsWith("SYNTHETIC-", System.IO.Path.GetFileName(f.Path), StringComparison.Ordinal);
            Assert.Equal("SYNTHETIC", f.Origin);
            Assert.Equal(InteropFixture.Format, f.Root.GetProperty("format").GetString());
        });
    }
}

/// <summary>
/// Reads whatever an adopter has dropped in <c>Fixtures/Recorded</c> (and in the folder named by <c>SINEW_INTEROP_RECORDED_DIR</c>).
/// In this repository the folder is empty, so the theory skips itself with that reason: nothing real has been tested.
/// </summary>
public sealed class RecordedFixtureTests
{
    public static IEnumerable<TheoryDataRow<string, string>> Fixtures() =>
        FixtureFolders.Rows("RECORDED", FixtureFolders.RecordedRoots, placeholderWhenEmpty: true);

    [Theory]
    [MemberData(nameof(Fixtures))]
    public async Task Recorded_fixture_reads_as_its_expectation_says(string root, string path)
    {
        if (root.Length == 0)
        {
            Assert.Skip(
                "No recorded fixture is present. No message recorded from a real existing system has been tested. "
                + "Drop recordings in tests/Sinew.Interop.Tests/Fixtures/Recorded (see its README.md).");
        }

        var fixture = FixtureFolders.Discover(root).Single(f => f.Path == path);
        Assert.NotEqual("SYNTHETIC", fixture.Origin);
        Assert.Equal("RECORDED", fixture.Origin);

        await FixtureRunner.RunAsync(fixture, TestContext.Current.CancellationToken);
    }
}

/// <summary>The loader convention itself, tested with files made on the spot, so it is known to find a fixture an adopter drops in.</summary>
public sealed class FixtureLoaderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sinew-interop-fixtures-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Sample(string origin = "RECORDED", string messageType = "Partner.Thing") => $$"""
        {
          "format": "sinew-interop-fixture/1",
          "origin": "{{origin}}",
          "description": "made by the loader test",
          "message": {
            "messageId": "id-1",
            "contentType": "application/json",
            "properties": { "MessageType": "{{messageType}}", "Timestamp": "2026-12-05T11:30:00.000Z" },
            "body": "{}"
          },
          "expect": { "outcome": "accepted", "contract": "{{messageType}}", "messageId": "id-1" }
        }
        """;

    [Fact]
    public async Task A_fixture_dropped_in_a_folder_or_a_subfolder_is_found_and_run()
    {
        Directory.CreateDirectory(System.IO.Path.Combine(_root, "partner-a"));
        File.WriteAllText(System.IO.Path.Combine(_root, "one.json"), Sample());
        File.WriteAllText(System.IO.Path.Combine(_root, "partner-a", "two.json"), Sample(messageType: "Partner.Other"));

        var fixtures = FixtureFolders.Discover(_root);

        Assert.Equal(["one.json", "two.json"], fixtures.Select(f => System.IO.Path.GetFileName(f.Path)).Order(StringComparer.Ordinal));
        foreach (var fixture in fixtures)
        {
            await FixtureRunner.RunAsync(fixture, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public void Profile_files_are_settings_not_fixtures()
    {
        File.WriteAllText(System.IO.Path.Combine(_root, "profile.json"), "{}");
        File.WriteAllText(System.IO.Path.Combine(_root, "profile.example.json"), "{}");

        Assert.Empty(FixtureFolders.Discover(_root));
    }

    [Fact]
    public async Task The_folder_profile_renames_the_properties_the_profile_reads()
    {
        File.WriteAllText(System.IO.Path.Combine(_root, "profile.json"), """{ "messageTypeProperty": "Operation", "timeProperty": "SentAt" }""");
        File.WriteAllText(System.IO.Path.Combine(_root, "renamed.json"), Sample().Replace("\"MessageType\"", "\"Operation\"", StringComparison.Ordinal).Replace("\"Timestamp\"", "\"SentAt\"", StringComparison.Ordinal));

        await FixtureRunner.RunAsync(Assert.Single(FixtureFolders.Discover(_root)), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_fixture_whose_expectation_the_profile_does_not_meet_fails_instead_of_passing_quietly()
    {
        File.WriteAllText(System.IO.Path.Combine(_root, "wrong.json"), Sample().Replace("\"messageId\": \"id-1\" }", "\"messageId\": \"other\" }", StringComparison.Ordinal));

        await Assert.ThrowsAsync<Xunit.Sdk.EqualException>(async () =>
            await FixtureRunner.RunAsync(Assert.Single(FixtureFolders.Discover(_root)), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void A_setting_the_loader_does_not_know_is_refused_so_a_typo_cannot_hide()
    {
        File.WriteAllText(System.IO.Path.Combine(_root, "profile.json"), """{ "messageTypeProp": "Operation" }""");
        File.WriteAllText(System.IO.Path.Combine(_root, "one.json"), Sample());

        var fixture = Assert.Single(FixtureFolders.Discover(_root));

        Assert.Throws<InvalidDataException>(() => fixture.BuildProfile(TimeProvider.System));
    }
}

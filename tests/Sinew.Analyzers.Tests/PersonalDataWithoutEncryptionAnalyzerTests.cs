using System;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Sinew.Analyzers.Tests.Support;

namespace Sinew.Analyzers.Tests;

public class PersonalDataWithoutEncryptionAnalyzerTests
{
    private const string Header = "using System;\nusing System.Collections.Generic;\nusing Sinew;\nnamespace Shop.Crm;\n";

    public static TheoryData<string, string> Reported => new()
    {
        {
            "a record with a wire name",
            "[Message(\"crm.registered\")] public sealed record Registered(Guid Id, [property: PersonalData] string Email);"
        },
        {
            "an integration event without a wire name yet",
            "public sealed record Registered(Guid Id, [property: PersonalData] string Email) : IIntegrationEvent;"
        },
        {
            "a class",
            "[Message(\"crm.registered\")] public sealed class Registered { [PersonalData] public string Email { get; init; } = \"\"; }"
        },
        {
            "a struct",
            "[Message(\"crm.registered\")] public readonly record struct Registered([property: PersonalData] string Email);"
        },
        {
            "a property of a base type",
            "public abstract record CustomerEvent([property: PersonalData] string Email); [Message(\"crm.registered\")] public sealed record Registered(Guid Id, string Email) : CustomerEvent(Email);"
        },
        {
            "a property of a type the message holds",
            "public sealed record Contact([property: PersonalData] string Email); [Message(\"crm.registered\")] public sealed record Registered(Guid Id, Contact Contact);"
        },
        {
            "a property of a list element",
            "public sealed record Contact([property: PersonalData] string Email); [Message(\"crm.registered\")] public sealed record Registered(Guid Id, IReadOnlyList<Contact> Contacts);"
        },
        {
            "a property of an array element",
            "public sealed record Contact([property: PersonalData] string Email); [Message(\"crm.registered\")] public sealed record Registered(Guid Id, Contact[] Contacts);"
        },
        {
            "a property of a nullable struct",
            "public readonly record struct Contact([property: PersonalData] string Email); [Message(\"crm.registered\")] public sealed record Registered(Guid Id, Contact? Contact);"
        },
        {
            "types that refer to each other",
            "public sealed record Contact(Contact? Partner, [property: PersonalData] string Email); [Message(\"crm.registered\")] public sealed record Registered(Contact Contact);"
        },
    };

    public static TheoryData<string, string> NotReported => new()
    {
        {
            "encrypted",
            "[Encrypted] [Message(\"crm.registered\")] public sealed record Registered([property: PersonalData] string Email);"
        },
        {
            "encrypted through its base type",
            "[Encrypted] public abstract record CustomerEvent([property: PersonalData] string Email); [Message(\"crm.registered\")] public sealed record Registered(string Email) : CustomerEvent(Email);"
        },
        {
            "no personal data",
            "[Message(\"crm.registered\")] public sealed record Registered(Guid Id);"
        },
        {
            "a command that stays in the process",
            "public sealed record Register([property: PersonalData] string Email) : ICommand;"
        },
        {
            "a local event",
            "public sealed record Registered([property: PersonalData] string Email) : IEvent;"
        },
        {
            "a type that is not a message",
            "public sealed record Contact([property: PersonalData] string Email);"
        },
        {
            "an abstract base, which is never sent itself",
            "public abstract record CustomerEvent([property: PersonalData] string Email) : IIntegrationEvent;"
        },
        {
            "types that refer to each other without personal data",
            "public sealed record Contact(Guid Id, Contact? Partner); [Message(\"crm.registered\")] public sealed record Registered(Contact Contact);"
        },
        {
            "an attribute with the same name from another library",
            "[AttributeUsage(AttributeTargets.Property)] public sealed class PersonalDataAttribute : Attribute { } [Message(\"crm.registered\")] public sealed record Registered([property: Shop.Crm.PersonalData] string Email);"
        },
    };

    [Theory]
    [MemberData(nameof(Reported))]
    public async Task A_message_that_leaves_the_process_with_personal_data_in_clear_text_is_reported(string scenario, string source)
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync<PersonalDataWithoutEncryptionAnalyzer>(Header + source);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("SNW0601", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.StartsWith("'Registered'", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.True(diagnostic.GetMessage().Contains("Email'", StringComparison.Ordinal), scenario + ": " + diagnostic.GetMessage());
    }

    [Theory]
    [MemberData(nameof(NotReported))]
    public async Task Anything_else_is_not_reported(string scenario, string source)
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync<PersonalDataWithoutEncryptionAnalyzer>(Header + source);

        Assert.True(diagnostics.IsEmpty, scenario + ": " + string.Join("; ", diagnostics));
    }

    [Fact]
    public async Task One_diagnostic_on_the_type_name_lists_every_property_with_the_type_that_declares_it()
    {
        var source = Header + """
            public sealed record Contact([property: PersonalData] string Phone);
            [Message("crm.registered")]
            public sealed record Registered([property: PersonalData] string Email, Contact Contact);
            """;

        var diagnostic = Assert.Single(await AnalyzerRun.DiagnosticsAsync<PersonalDataWithoutEncryptionAnalyzer>(source));

        Assert.Contains("'Registered.Email', 'Contact.Phone'", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Equal("Registered", source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length));
    }

    [Fact]
    public async Task A_partial_type_is_reported_once()
    {
        var diagnostics = await AnalyzerRun.DiagnosticsAsync<PersonalDataWithoutEncryptionAnalyzer>(Header + """
            [Message("crm.registered")]
            public sealed partial class Registered { [PersonalData] public string Email { get; init; } = ""; }
            public sealed partial class Registered { [PersonalData] public string Phone { get; init; } = ""; }
            """);

        Assert.Single(diagnostics);
    }
}

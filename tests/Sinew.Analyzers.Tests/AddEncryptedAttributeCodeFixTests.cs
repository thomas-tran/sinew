using System.Threading.Tasks;
using Sinew.Analyzers.CodeFixes;
using Sinew.Analyzers.Tests.Support;

namespace Sinew.Analyzers.Tests;

public class AddEncryptedAttributeCodeFixTests
{
    private static Task<string?> Fix(string source) =>
        CodeFixRun.FixAnalyzerDiagnosticAsync<PersonalDataWithoutEncryptionAnalyzer, AddEncryptedAttributeCodeFixProvider>(source.ReplaceLineEndings("\n"));

    [Fact]
    public async Task Encrypted_is_added_next_to_the_other_attributes_and_the_documentation_comment_stays()
    {
        var fixedSource = await Fix("""
            using System;
            using Sinew;

            namespace Shop.Crm;

            /// <summary>A customer registered.</summary>
            [Message("crm.registered", Version = 1)]
            public sealed record Registered(Guid Id, [property: PersonalData] string Email);
            """);

        Assert.Equal("""
            using System;
            using Sinew;

            namespace Shop.Crm;

            /// <summary>A customer registered.</summary>
            [Message("crm.registered", Version = 1)]
            [Encrypted]
            public sealed record Registered(Guid Id, [property: PersonalData] string Email);
            """.ReplaceLineEndings("\n"), fixedSource);
    }

    [Fact]
    public async Task Encrypted_is_added_to_a_type_that_has_no_attribute()
    {
        var fixedSource = await Fix("""
            using Sinew;

            namespace Shop.Crm
            {
                /// <summary>A customer registered.</summary>
                public sealed record Registered([property: PersonalData] string Email) : IIntegrationEvent;
            }
            """);

        Assert.Equal("""
            using Sinew;

            namespace Shop.Crm
            {
                /// <summary>A customer registered.</summary>
                [Encrypted]
                public sealed record Registered([property: PersonalData] string Email) : IIntegrationEvent;
            }
            """.ReplaceLineEndings("\n"), fixedSource);
    }

    [Fact]
    public async Task Encrypted_is_qualified_when_the_file_does_not_import_Sinew()
    {
        var fixedSource = await Fix("""
            namespace Shop.Crm;

            [Sinew.Message("crm.registered")]
            public sealed record Registered([property: Sinew.PersonalData] string Email);
            """);

        Assert.Equal("""
            namespace Shop.Crm;

            [Sinew.Message("crm.registered")]
            [Sinew.Encrypted]
            public sealed record Registered([property: Sinew.PersonalData] string Email);
            """.ReplaceLineEndings("\n"), fixedSource);
    }
}

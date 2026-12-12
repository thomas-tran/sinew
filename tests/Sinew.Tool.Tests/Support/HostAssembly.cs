using System;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Sinew.Tool.Tests.Support;

/// <summary>Writes a host assembly with no routes of its own that references other assemblies, as a thin host references its modules.</summary>
internal static class HostAssembly
{
    public static string Write(string folder, string name, params string[] references)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString(name + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString(name), new Version(1, 0, 0, 0), default, default, default, AssemblyHashAlgorithm.Sha1);
        foreach (var reference in references)
        {
            metadata.AddAssemblyReference(metadata.GetOrAddString(reference), new Version(1, 0, 0, 0), default, default, default, default);
        }

        metadata.AddTypeDefinition(
            default,
            default,
            metadata.GetOrAddString("<Module>"),
            default,
            MetadataTokens.FieldDefinitionHandle(1),
            MetadataTokens.MethodDefinitionHandle(1));

        var image = new BlobBuilder();
        new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), new BlobBuilder()).Serialize(image);

        var path = Path.Combine(folder, name + ".dll");
        using var file = File.Create(path);
        image.WriteContentTo(file);
        return path;
    }

    /// <summary>Writes an assembly whose <c>SinewRoute</c> attribute declares its second argument as a string where the tool expects the route kind.</summary>
    public static string WriteWithMalformedRouteAttribute(string folder, string name)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString(name + ".dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        var assembly = metadata.AddAssembly(metadata.GetOrAddString(name), new Version(1, 0, 0, 0), default, default, default, AssemblyHashAlgorithm.Sha1);
        var sinew = metadata.AddAssemblyReference(metadata.GetOrAddString("Sinew"), new Version(1, 0, 0, 0), default, default, default, default);
        var attributeType = metadata.AddTypeReference(sinew, metadata.GetOrAddString("Sinew.Infrastructure"), metadata.GetOrAddString("SinewRouteAttribute"));

        var signature = new BlobBuilder();
        new BlobEncoder(signature).MethodSignature(isInstanceMethod: true).Parameters(
            8,
            returnType => returnType.Void(),
            parameters =>
            {
                parameters.AddParameter().Type().String();
                parameters.AddParameter().Type().String();
                parameters.AddParameter().Type().Int32();
                parameters.AddParameter().Type().String();
                parameters.AddParameter().Type().Int32();
                parameters.AddParameter().Type().Boolean();
                parameters.AddParameter().Type().Boolean();
                parameters.AddParameter().Type().SZArray().String();
            });
        var constructor = metadata.AddMemberReference(attributeType, metadata.GetOrAddString(".ctor"), metadata.GetOrAddBlob(signature));

        var value = new BlobBuilder();
        value.WriteUInt16(1);
        value.WriteSerializedString("Shop.Orders.PlaceOrder");
        value.WriteSerializedString("Command");
        value.WriteInt32(0);
        value.WriteSerializedString(null);
        value.WriteInt32(0);
        value.WriteBoolean(false);
        value.WriteBoolean(false);
        value.WriteInt32(0);
        value.WriteUInt16(0);
        metadata.AddCustomAttribute(assembly, constructor, metadata.GetOrAddBlob(value));

        metadata.AddTypeDefinition(
            default,
            default,
            metadata.GetOrAddString("<Module>"),
            default,
            MetadataTokens.FieldDefinitionHandle(1),
            MetadataTokens.MethodDefinitionHandle(1));

        var image = new BlobBuilder();
        new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), new BlobBuilder()).Serialize(image);

        var path = Path.Combine(folder, name + ".dll");
        using var file = File.Create(path);
        image.WriteContentTo(file);
        return path;
    }
}

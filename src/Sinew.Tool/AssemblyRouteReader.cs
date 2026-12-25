using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Sinew.Infrastructure;

namespace Sinew.Tool;

/// <summary>
/// Reads the routes Sinew assemblies declare from their metadata, using <c>SinewRoute</c> assembly attributes the source generator
/// wrote. No assembly is loaded: no static constructor, module initializer or user code runs, and the result does not depend on
/// which version of Sinew the assembly was built against beyond the attribute shape.
/// </summary>
internal static class AssemblyRouteReader
{
    private const string AttributeNamespace = "Sinew.Infrastructure";
    private const string AttributeName = "SinewRouteAttribute";
    private const int ArgumentCount = 8;

    /// <summary>The routes of one target, as <see cref="ReadByAssembly"/> reads them.</summary>
    public static IReadOnlyList<RouteDescriptor> Read(string target) => [.. ReadByAssembly([target]).Values.SelectMany(routes => routes)];

    /// <summary>
    /// Reads the routes of each target and of every assembly it references, directly or through another reference, that sits in the
    /// target's folder. Each project's generator records only that project's routes, so a host's module projects are reached through
    /// its references, as the host reaches them when it calls their <c>Add{Name}Module()</c>. An assembly reached from several targets
    /// is read once if every copy is the same build. Two different builds with one name fail, naming both files, because a manifest keys
    /// routes by assembly name and would keep only one of them. Assemblies outside the folder, such as the shared framework, are not
    /// followed.
    /// </summary>
    /// <returns>The routes of each assembly that declares any, keyed by assembly name.</returns>
    public static IReadOnlyDictionary<string, IReadOnlyList<RouteDescriptor>> ReadByAssembly(IReadOnlyList<string> targets)
    {
        var routesByAssembly = new Dictionary<string, IReadOnlyList<RouteDescriptor>>(StringComparer.OrdinalIgnoreCase);
        var builds = new Dictionary<string, (Guid Build, string Path)>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
        {
            var reached = ReadReachable(target, routesByAssembly, builds);
            if (reached.All(name => routesByAssembly[name].Count == 0))
            {
                throw new ToolException(
                    $"'{target}' and the assemblies it references in its folder have no Sinew routes. Check that it is the project's own assembly and that it was built with the Sinew source generator (a reference to the Sinew package, version 1.0 or later, and at least one handler).");
            }
        }

        return routesByAssembly.Where(entry => entry.Value.Count > 0).ToDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static List<string> ReadReachable(
        string target, Dictionary<string, IReadOnlyList<RouteDescriptor>> routesByAssembly, Dictionary<string, (Guid Build, string Path)> builds)
    {
        if (!File.Exists(target))
        {
            throw new ToolException($"Assembly not found: {target}");
        }

        // A full path to a file always has a directory.
        var folder = Path.GetDirectoryName(Path.GetFullPath(target))!;
        var reached = new List<string>();
        var pending = new Stack<string>([target]);
        while (pending.TryPop(out var path))
        {
            var (name, build, routes, references) = ReadAssembly(path);
            if (reached.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var fullPath = Path.GetFullPath(path);
            if (builds.TryGetValue(name, out var first) && first.Build != build)
            {
                throw new ToolException(
                    $"Two different builds of assembly '{name}' were found: '{first.Path}' and '{fullPath}'. A manifest keys routes by assembly name, so it cannot hold both. Rebuild so the folders hold the same build, or give them different assembly names.");
            }

            builds.TryAdd(name, (build, fullPath));
            reached.Add(name);
            routesByAssembly.TryAdd(name, routes);
            foreach (var reference in references.Where(IsPlainName))
            {
                var candidate = Path.Combine(folder, reference + ".dll");
                if (!reached.Contains(reference, StringComparer.OrdinalIgnoreCase) && File.Exists(candidate))
                {
                    pending.Push(candidate);
                }
            }
        }

        return reached;
    }

    // A reference name is data from the file: one with a separator or a drive would make the tool open a file outside the folder, or on a server.
    private static bool IsPlainName(string reference) => reference.AsSpan().IndexOfAny('/', '\\', ':') < 0;

    private static (string Name, Guid Build, IReadOnlyList<RouteDescriptor> Routes, IReadOnlyList<string> References) ReadAssembly(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var pe = new PEReader(stream);
            if (!pe.HasMetadata)
            {
                throw new BadImageFormatException();
            }

            var reader = pe.GetMetadataReader();
            if (!reader.IsAssembly)
            {
                throw new BadImageFormatException();
            }

            var references = reader.AssemblyReferences.Select(handle => reader.GetString(reader.GetAssemblyReference(handle).Name)).ToList();
            var build = reader.GetGuid(reader.GetModuleDefinition().Mvid);
            return (reader.GetString(reader.GetAssemblyDefinition().Name), build, ReadRoutes(reader), references);
        }
        catch (BadImageFormatException)
        {
            throw new ToolException($"'{path}' is not a managed assembly. Pass the .dll that the project builds, or the project itself.");
        }
    }

    private static List<RouteDescriptor> ReadRoutes(MetadataReader reader)
    {
        var routes = new List<RouteDescriptor>();
        foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (IsSinewRoute(reader, attribute.Constructor))
            {
                routes.Add(ToDescriptor(attribute.DecodeValue(new AttributeTypes()).FixedArguments));
            }
        }

        return routes;
    }

    private static bool IsSinewRoute(MetadataReader reader, EntityHandle constructor)
    {
        var declaring = constructor.Kind switch
        {
            HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)constructor).Parent,
            HandleKind.MethodDefinition => (EntityHandle)reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
            _ => default,
        };

        return declaring.Kind switch
        {
            HandleKind.TypeReference => Matches(reader, reader.GetTypeReference((TypeReferenceHandle)declaring)),
            HandleKind.TypeDefinition => Matches(reader, reader.GetTypeDefinition((TypeDefinitionHandle)declaring)),
            _ => false,
        };
    }

    private static bool Matches(MetadataReader reader, TypeReference type) =>
        reader.StringComparer.Equals(type.Name, AttributeName) && reader.StringComparer.Equals(type.Namespace, AttributeNamespace);

    private static bool Matches(MetadataReader reader, TypeDefinition type) =>
        reader.StringComparer.Equals(type.Name, AttributeName) && reader.StringComparer.Equals(type.Namespace, AttributeNamespace);

    private static RouteDescriptor ToDescriptor(ImmutableArray<CustomAttributeTypedArgument<string>> arguments)
    {
        if (arguments.Length != ArgumentCount)
        {
            throw new ToolException(
                $"A SinewRoute attribute has {arguments.Length} arguments, expected {ArgumentCount}. The assembly was built with a different version of Sinew; rebuild it, or use the Sinew.Tool version that matches.");
        }

        var pipeline = Argument<ImmutableArray<CustomAttributeTypedArgument<string>>>(arguments, 7);
        return new RouteDescriptor(
            Argument<string>(arguments, 0),
            (RouteKind)Argument<int>(arguments, 1),
            (AccessLevel)Argument<int>(arguments, 2),
            (string?)arguments[3].Value,
            (CallerKinds)Argument<int>(arguments, 4),
            Argument<bool>(arguments, 5),
            Argument<bool>(arguments, 6),
            [.. pipeline.Select(stage => stage.Value as string ?? throw Malformed(7))]);
    }

    private static T Argument<T>(ImmutableArray<CustomAttributeTypedArgument<string>> arguments, int index) =>
        arguments[index].Value is T value ? value : throw Malformed(index);

    private static ToolException Malformed(int index) => new(
        $"A SinewRoute attribute has an argument at position {index} of an unexpected type. The assembly was built with a different version of Sinew; rebuild it, or use the Sinew.Tool version that matches.");

    /// <summary>Names types as strings; the decoder only needs to tell enums (all <c>int</c>) from primitives and arrays.</summary>
    private sealed class AttributeTypes : ICustomAttributeTypeProvider<string>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();

        public string GetSystemType() => "System.Type";

        public string GetSZArrayType(string elementType) => elementType + "[]";

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) =>
            reader.GetString(reader.GetTypeDefinition(handle).Name);

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) =>
            reader.GetString(reader.GetTypeReference(handle).Name);

        public string GetTypeFromSerializedName(string name) => name;

        public PrimitiveTypeCode GetUnderlyingEnumType(string type) => PrimitiveTypeCode.Int32;

        public bool IsSystemType(string type) => type == "System.Type";
    }
}

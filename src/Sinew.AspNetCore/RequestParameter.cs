using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;

namespace Sinew.AspNetCore;

/// <summary>
/// One value a mapped endpoint reads from the request, as the metadata ASP.NET Core's API explorer expects from a minimal API
/// handler. The explorer finds the source of a value in the attributes of a method parameter and these endpoints have no such
/// parameter, so each one borrows the attributes of a lambda that is never called.
/// </summary>
internal sealed class RequestParameter : IParameterBindingMetadata
{
    private static readonly ParameterInfo RouteSource = ParameterOf(static ([FromRoute] _) => { });
    private static readonly ParameterInfo QuerySource = ParameterOf(static ([FromQuery] _) => { });
    private static readonly ParameterInfo BodySource = ParameterOf(static ([FromBody] _) => { });

    private static readonly ParameterInfo IdempotencyKeySource = ParameterOf(static (
        [FromHeader(Name = IdempotencyKey.Header)]
        [StringLength(IdempotencyKey.MaxLength, MinimumLength = 1)]
        [Description("Makes a retry safe: a repeat with the same key and the same request gets the stored response. Printable ASCII without spaces.")]
        _) => { });

    private RequestParameter(string name, Type type, ParameterInfo source, bool required, JsonParameterInfo? constructorParameter = null)
    {
        Name = name;
        IsOptional = !required;
        ParameterInfo = new DescribedParameter(name, type, source, constructorParameter);
    }

    public string Name { get; }

    public bool HasTryParse => false;

    public bool HasBindAsync => false;

    public ParameterInfo ParameterInfo { get; }

    public bool IsOptional { get; }

    /// <param name="name">The name as the route pattern spells it.</param>
    /// <param name="property">The property it binds to, or <see langword="null"/> for a parameter of a group prefix that the message does not use.</param>
    public static RequestParameter FromRoute(string name, JsonPropertyInfo? property) =>
        new(name, property?.PropertyType ?? typeof(string), RouteSource, required: true);

    public static RequestParameter FromQuery(JsonPropertyInfo property) =>
        new(property.Name, property.PropertyType, QuerySource, property.IsRequired, property.AssociatedParameter);

    public static RequestParameter FromBody(Type messageType, bool required) => new(messageType.Name, messageType, BodySource, required);

    public static RequestParameter FromIdempotencyKey(bool required) => new(IdempotencyKey.Header, typeof(string), IdempotencyKeySource, required);

    private static ParameterInfo ParameterOf(Action<string> lambda) => lambda.Method.GetParameters()[0];

    private sealed class DescribedParameter(string name, Type type, ParameterInfo source, JsonParameterInfo? constructorParameter) : ParameterInfo
    {
        public override string Name => name;

        public override Type ParameterType => type;

        public override MemberInfo Member => source.Member;

        public override bool HasDefaultValue => constructorParameter?.HasDefaultValue ?? false;

        public override object? DefaultValue => HasDefaultValue ? constructorParameter!.DefaultValue : DBNull.Value;

        public override object[] GetCustomAttributes(bool inherit) => source.GetCustomAttributes(inherit);

        public override object[] GetCustomAttributes(Type attributeType, bool inherit) => source.GetCustomAttributes(attributeType, inherit);

        public override IList<CustomAttributeData> GetCustomAttributesData() => source.GetCustomAttributesData();

        public override bool IsDefined(Type attributeType, bool inherit) => source.IsDefined(attributeType, inherit);
    }
}

namespace Sinew.AspNetCore;

/// <summary>The JWT claim names the HTTP adapter reads to decide who is calling.</summary>
internal static class ClaimNames
{
    public const string Subject = "sub";
    public const string IdentityType = "idtyp";
    public const string ApplicationToken = "app";
}

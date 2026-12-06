using System;
using System.Linq;

namespace Sinew.Tool;

/// <summary>Text for people, written the same way in every command so reports read alike.</summary>
internal static class Display
{
    /// <summary>Caller kinds by name in ordinal order, the order the manifest writes them.</summary>
    public static string Callers(CallerKinds kinds) => string.Join(
        ", ",
        Enum.GetValues<CallerKinds>()
            .Where(kind => kind is not (CallerKinds.None or CallerKinds.All) && kinds.HasFlag(kind))
            .Select(kind => kind.ToString())
            .Order(StringComparer.Ordinal));
}

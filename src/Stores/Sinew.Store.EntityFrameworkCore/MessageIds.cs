using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Sinew.Store.EntityFrameworkCore;

/// <summary>
/// The text forms the tables store. A message ID is an opaque string of at most 128 characters on the wire, so message IDs go into the
/// text columns unchanged. Only the saga instance ID is still a <see cref="Guid"/> (it names an instance and never travels); it is written
/// in its lowercase 36-character form. This class is the one place that knows the forms.
/// </summary>
internal static class MessageIds
{
    public static string ToKey(Guid id) => id.ToString("D");

    public static Guid ToGuid(string key) => Guid.Parse(key);

    /// <summary>Packs IDs into one text value, for the saga's list of recently handled messages. JSON, so any ID text is safe.</summary>
    public static string Pack(IReadOnlyList<string> ids) => JsonSerializer.Serialize(ids is string[] array ? array : [.. ids]);

    public static string[] Unpack(string packed) => JsonSerializer.Deserialize<string[]>(packed) ?? [];
}

using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Sinew.Store.EntityFrameworkCore;

/// <summary>
/// Converts message IDs to and from the text the tables store. IDs are text columns, not uuid or uniqueidentifier, because a message
/// ID is an opaque string on the wire (broker IDs run to 128 characters); today's <see cref="Guid"/> is written in its lowercase
/// 36-character form, which sorts like UUIDv7 time order. This class is the one place that knows the form.
/// </summary>
internal static class MessageIds
{
    public static string ToKey(Guid id) => id.ToString("D");

    public static Guid ToGuid(string key) => Guid.Parse(key);

    /// <summary>Packs IDs into one text value, for the saga's list of recently handled messages. JSON, so any future ID text is safe.</summary>
    public static string Pack(IReadOnlyList<Guid> ids)
    {
        var keys = new string[ids.Count];
        for (var i = 0; i < keys.Length; i++)
        {
            keys[i] = ToKey(ids[i]);
        }

        return JsonSerializer.Serialize(keys);
    }

    public static Guid[] Unpack(string packed)
    {
        var keys = JsonSerializer.Deserialize<string[]>(packed) ?? [];
        var ids = new Guid[keys.Length];
        for (var i = 0; i < ids.Length; i++)
        {
            ids[i] = ToGuid(keys[i]);
        }

        return ids;
    }
}

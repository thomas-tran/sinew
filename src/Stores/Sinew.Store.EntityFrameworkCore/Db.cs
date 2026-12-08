using System;
using System.Data;
using System.Data.Common;
using System.Runtime.InteropServices;

namespace Sinew.Store.EntityFrameworkCore;

/// <summary>
/// Small helpers for the raw commands the store runs. The store sets each parameter's <see cref="DbType"/> itself, so a null is
/// typed and PostgreSQL never has to guess the type of a parameter, and so the same call works on both providers.
/// </summary>
internal static class Db
{
    public static DbCommand Command(DbConnection connection, DbTransaction? transaction, string text)
    {
        var command = connection.CreateCommand();
        command.CommandText = text;
        command.Transaction = transaction;
        return command;
    }

    public static DbCommand With(this DbCommand command, string name, DbType type, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
        return command;
    }

    // SqlClient accepts byte[] for a binary parameter but not ReadOnlyMemory<byte>, and one store code path serves both providers.
    // The array behind a whole-array view is passed as is; anything else is copied once.
    public static DbCommand With(this DbCommand command, string name, DbType type, ReadOnlyMemory<byte> value) =>
        command.With(name, type, (object)AsArray(value)); // the cast selects the object overload; without it byte[] converts to ReadOnlyMemory<byte> and this method calls itself

    public static byte[] AsArray(ReadOnlyMemory<byte> value) =>
        MemoryMarshal.TryGetArray(value, out var segment) && segment.Offset == 0 && segment.Count == segment.Array!.Length // TryGetArray returning true guarantees a non-null array
            ? segment.Array
            : value.ToArray();

    // Npgsql accepts only a zero offset for timestamptz, and both stores keep UTC.
    public static DbCommand WithTime(this DbCommand command, string name, DateTimeOffset? value) =>
        command.With(name, DbType.DateTimeOffset, value?.ToUniversalTime());
}

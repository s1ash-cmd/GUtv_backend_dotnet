using System.Data;
using System.Data.Common;
using GUtv_backend_dotnet.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace GUtv_backend_dotnet.Services;

internal static class PostgresBatchHelper
{
    // Compiled queries are bound to one EF Core IModel; only standard Npgsql AppDbContext shares that model.
    public static bool IsStandardNpgsql(AppDbContext db) =>
        db.GetType() == typeof(AppDbContext) && db.Database.IsNpgsql();

    public static async Task<T> ExecuteConnectionAsync<T>(
        AppDbContext db,
        Func<NpgsqlConnection, NpgsqlTransaction?, CancellationToken, Task<T>> action,
        CancellationToken ct = default)
    {
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        var shouldClose = connection.State != ConnectionState.Open;
        if (shouldClose)
            await db.Database.OpenConnectionAsync(ct);

        try
        {
            var transaction = db.Database.CurrentTransaction?.GetDbTransaction() as NpgsqlTransaction;
            return await action(connection, transaction, ct);
        }
        finally
        {
            if (shouldClose)
                await db.Database.CloseConnectionAsync();
        }
    }

    public static NpgsqlBatchCommand AddCommand(this NpgsqlBatch batch, string sql)
    {
        var command = new NpgsqlBatchCommand(sql);
        batch.BatchCommands.Add(command);
        return command;
    }

    public static NpgsqlBatchCommand WithParam<T>(
        this NpgsqlBatchCommand command,
        string name,
        T value)
    {
        command.Parameters.Add(new NpgsqlParameter<T>(name, value));
        return command;
    }

    public static NpgsqlBatchCommand WithNullableParam<T>(
        this NpgsqlBatchCommand command,
        string name,
        T? value,
        NpgsqlDbType dbType) where T : struct
    {
        var param = new NpgsqlParameter(name, dbType)
        {
            Value = value.HasValue ? value.Value : DBNull.Value
        };
        command.Parameters.Add(param);
        return command;
    }

    public static NpgsqlBatchCommand WithNullableStringParam(
        this NpgsqlBatchCommand command,
        string name,
        string? value)
    {
        var param = new NpgsqlParameter(name, NpgsqlDbType.Text)
        {
            Value = value is null ? DBNull.Value : value
        };
        command.Parameters.Add(param);
        return command;
    }

    public static NpgsqlCommand WithParam<T>(
        this NpgsqlCommand command,
        string name,
        T value)
    {
        command.Parameters.Add(new NpgsqlParameter<T>(name, value));
        return command;
    }

    public static NpgsqlCommand WithNullableParam<T>(
        this NpgsqlCommand command,
        string name,
        T? value,
        NpgsqlDbType dbType) where T : struct
    {
        var param = new NpgsqlParameter(name, dbType)
        {
            Value = value.HasValue ? value.Value : DBNull.Value
        };
        command.Parameters.Add(param);
        return command;
    }

    public static DateTime GetUtcDateTime(this DbDataReader reader, int ordinal) =>
        DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc);

    public static string? GetNullableString(this DbDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    public static DateTime ToUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc
            ? value
            : value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
                : value.ToUniversalTime();
}

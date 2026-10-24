using Microsoft.Data.Sqlite;

namespace Itarsh.Infrastructure.Sqlite;

internal static class SqliteValues
{
    public const string StatePresent = "present";
    public const string StateMissing = "missing";

    public static long ToTicks(DateTimeOffset value) => value.UtcDateTime.Ticks;

    public static DateTimeOffset FromTicks(long ticks) => new(ticks, TimeSpan.Zero);

    public static byte[] Blob(Guid value) => value.ToByteArray();

    public static Guid ParseGuid(byte[] value) => new(value);

    public static Guid GetGuid(this SqliteDataReader reader, int ordinal) =>
        new(reader.GetFieldValue<byte[]>(ordinal));

    public static SqliteParameter Add(this SqliteCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
        return parameter;
    }

    public static string? GetNullableString(this SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    public static DateTimeOffset? GetNullableDateTimeOffset(this SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : FromTicks(reader.GetInt64(ordinal));
}

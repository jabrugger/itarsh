using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Itarsh.Infrastructure.Sqlite;

internal static class SqliteValues
{
    public const string StatePresent = "present";
    public const string StateMissing = "missing";

    public static string Text(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public static DateTimeOffset ParseDateTimeOffset(string value) =>
        System.DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    public static string Text(Guid value) => value.ToString("D");

    public static Guid ParseGuid(string value) => System.Guid.Parse(value);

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
        reader.IsDBNull(ordinal) ? null : ParseDateTimeOffset(reader.GetString(ordinal));
}

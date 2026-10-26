using Microsoft.Data.Sqlite;

namespace Itarsh.Bench.Content;

internal static class SqliteExtensions
{
    public static SqliteParameter Add(this SqliteCommand command, string name, object? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value ?? DBNull.Value;
        command.Parameters.Add(parameter);
        return parameter;
    }
}

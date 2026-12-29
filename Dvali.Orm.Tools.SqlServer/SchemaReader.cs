using System.Data;
using DvlSql.Expressions;
using Microsoft.Data.SqlClient;

namespace Dvali.Orm.Tools.SqlServer;

/// <summary>
/// Reads the tables of a single schema. The provider's GetAllTablesAsync() reads every schema and
/// fails when two schemas contain a table with the same name, so filtering its result is not enough.
/// </summary>
internal static class SchemaReader
{
    private const string ColumnsQuery = """
        SELECT t.TABLE_NAME, c.COLUMN_NAME, c.DATA_TYPE, c.CHARACTER_MAXIMUM_LENGTH, c.IS_NULLABLE, c.COLUMN_DEFAULT
        FROM INFORMATION_SCHEMA.TABLES t
        JOIN INFORMATION_SCHEMA.COLUMNS c ON c.TABLE_SCHEMA = t.TABLE_SCHEMA AND c.TABLE_NAME = t.TABLE_NAME
        WHERE t.TABLE_TYPE = 'BASE TABLE' AND t.TABLE_SCHEMA = @schema
        ORDER BY t.TABLE_NAME, c.ORDINAL_POSITION
        """;

    private const string PrimaryKeysQuery = """
        SELECT t.name, c.name, i.name
        FROM sys.tables t
        JOIN sys.schemas s ON s.schema_id = t.schema_id
        JOIN sys.indexes i ON i.object_id = t.object_id AND i.is_primary_key = 1
        JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0
        JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        WHERE s.name = @schema
        """;

    // Only references within the schema: tables of other schemas are not generated.
    private const string ForeignKeysQuery = """
        SELECT t.name, c.name, fk.name, rt.name, rc.name
        FROM sys.foreign_keys fk
        JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
        JOIN sys.tables t ON t.object_id = fkc.parent_object_id
        JOIN sys.schemas s ON s.schema_id = t.schema_id
        JOIN sys.columns c ON c.object_id = fkc.parent_object_id AND c.column_id = fkc.parent_column_id
        JOIN sys.tables rt ON rt.object_id = fkc.referenced_object_id AND rt.schema_id = t.schema_id
        JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
        WHERE s.name = @schema
        ORDER BY fk.name
        """;

    public static async Task<List<DvlSqlCreateTableExpression>> GetTablesAsync(string connectionString, string schemaName)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        var tables = new List<DvlSqlCreateTableExpression>();
        var columns = new Dictionary<(string Table, string Column), DvlSqlCreateColumnExpression>();
        await ReadAsync(connection, ColumnsQuery, schemaName, reader =>
        {
            var tableName = reader.GetString(0);
            var columnName = reader.GetString(1);
            if (tables.Count == 0 || tables[^1].Name != tableName)
                tables.Add(new DvlSqlCreateTableExpression(tableName) { SchemaName = schemaName });

            var column = new DvlSqlCreateColumnExpression(columnName)
            {
                Type = GetSqlDbType(reader.GetString(2)),
                Size = reader.IsDBNull(3) ? null : reader.GetInt32(3),
                IsNull = reader.GetString(4) == "YES",
                DefaultExpression = reader.IsDBNull(5) ? null : new("___", reader.GetString(5), columnName)
            };
            tables[^1].ColumnExpressions.Add(column);
            columns.Add((tableName, columnName), column);
        });

        await ReadAsync(connection, PrimaryKeysQuery, schemaName, reader =>
        {
            if (columns.TryGetValue((reader.GetString(0), reader.GetString(1)), out var column))
                column.PrimaryKeyExpression = new(reader.GetString(2), column.Name);
        });

        await ReadAsync(connection, ForeignKeysQuery, schemaName, reader =>
        {
            if (columns.TryGetValue((reader.GetString(0), reader.GetString(1)), out var column))
                column.ForeignKeyExpression ??= new(reader.GetString(2), column.Name, reader.GetString(3), reader.GetString(4));
        });

        return tables;
    }

    private static async Task ReadAsync(SqlConnection connection, string query, string schemaName, Action<IDataRecord> readRow)
    {
        await using var command = new SqlCommand(query, connection);
        command.Parameters.AddWithValue("schema", schemaName);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            readRow(reader);
    }

    private static SqlDbType GetSqlDbType(string dataType) =>
        dataType.Trim().ToLowerInvariant() switch
        {
            "tinyint" => SqlDbType.TinyInt,
            "smallint" => SqlDbType.SmallInt,
            "int" => SqlDbType.Int,
            "bigint" => SqlDbType.BigInt,
            "decimal" or "numeric" => SqlDbType.Decimal,
            "real" => SqlDbType.Real,
            "float" => SqlDbType.Float,
            "money" => SqlDbType.Money,
            "smallmoney" => SqlDbType.SmallMoney,
            "bit" => SqlDbType.Bit,

            "char" => SqlDbType.Char,
            "varchar" => SqlDbType.VarChar,
            "text" => SqlDbType.Text,
            "nchar" => SqlDbType.NChar,
            "nvarchar" => SqlDbType.NVarChar,
            "ntext" => SqlDbType.NText,

            "date" => SqlDbType.Date,
            "time" => SqlDbType.Time,
            "smalldatetime" => SqlDbType.SmallDateTime,
            "datetime" => SqlDbType.DateTime,
            "datetime2" => SqlDbType.DateTime2,
            "datetimeoffset" => SqlDbType.DateTimeOffset,

            "binary" => SqlDbType.Binary,
            "varbinary" => SqlDbType.VarBinary,
            "image" => SqlDbType.Image,
            "timestamp" or "rowversion" => SqlDbType.Timestamp,

            "uniqueidentifier" => SqlDbType.UniqueIdentifier,
            "xml" => SqlDbType.Xml,
            "sql_variant" => SqlDbType.Variant,

            _ => SqlDbType.NVarChar
        };
}

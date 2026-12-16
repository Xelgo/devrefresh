using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace DevRefresh;

internal sealed class AnalysisCatalog
{
    internal readonly record struct TableSize(long Rows, decimal DataMB, decimal UsedMB, decimal ReservedMB);

    internal Dictionary<(string Schema, string Table), ColumnShape[]> Columns { get; } = new();
    internal Dictionary<(string Schema, string Table), string[]> Keys { get; } = new();
    internal Dictionary<(string Schema, string Table), TableSize> Sizes { get; } = new();

    public static async Task<AnalysisCatalog> Load(SqlConnection connection, CancellationToken token)
    {
        const string query = """
SELECT s.name AS SchemaName,t.name AS TableName,c.name AS ColumnName,ty.name AS SqlType,
 c.max_length AS Length,c.is_nullable AS Nullable,c.is_identity AS IsIdentity,c.is_computed AS Computed
FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id
JOIN sys.columns c ON c.object_id=t.object_id JOIN sys.types ty ON ty.user_type_id=c.user_type_id
WHERE t.is_ms_shipped=0 ORDER BY t.name,t.object_id,c.column_id;
SELECT s.name AS SchemaName,t.name AS TableName,i.index_id,i.is_primary_key,c.name AS ColumnName,ic.key_ordinal
FROM sys.indexes i JOIN sys.tables t ON t.object_id=i.object_id JOIN sys.schemas s ON s.schema_id=t.schema_id
JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
WHERE i.is_unique=1 AND i.has_filter=0 AND i.is_disabled=0 AND ic.key_ordinal>0
ORDER BY t.object_id,i.is_primary_key DESC,i.index_id,ic.key_ordinal;
SELECT s.name AS SchemaName,t.name AS TableName,
 SUM(CASE WHEN p.index_id IN(0,1) THEN p.row_count ELSE 0 END) AS Rows,
 CONVERT(decimal(18,3),SUM(CASE WHEN p.index_id IN(0,1) THEN p.in_row_data_page_count+p.lob_used_page_count+p.row_overflow_used_page_count ELSE 0 END)*8.0/1024) AS DataMB,
 CONVERT(decimal(18,3),SUM(p.used_page_count)*8.0/1024) AS UsedMB,
 CONVERT(decimal(18,3),SUM(p.reserved_page_count)*8.0/1024) AS ReservedMB
FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id
JOIN sys.dm_db_partition_stats p ON p.object_id=t.object_id
WHERE t.is_ms_shipped=0 GROUP BY s.name,t.name
""";
        await using var command = new SqlCommand(query, connection) { CommandTimeout = RestoreSql.LongCommandTimeoutSeconds };
        await using var reader = await command.ExecuteReaderAsync(token);
        return await Read(reader, token);
    }

    internal static async Task<AnalysisCatalog> Read(DbDataReader reader, CancellationToken token)
    {
        var catalog = new AnalysisCatalog();
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        var columns = new List<ColumnShape>();
        (string Schema, string Table) current = default;
        while (await reader.ReadAsync(token))
        {
            var table = (reader.GetString(0), reader.GetString(1));
            if (table != current)
            {
                if (columns.Count > 0) catalog.Columns.Add(current, columns.ToArray());
                columns.Clear();
                current = table;
            }
            var typeName = reader.GetString(3);
            if (!types.TryGetValue(typeName, out var type)) types.Add(typeName, type = typeName);
            columns.Add(new(reader.GetString(2), type, reader.GetInt16(4), reader.GetBoolean(5),
                reader.GetBoolean(6), reader.GetBoolean(7)));
        }
        if (columns.Count > 0) catalog.Columns.Add(current, columns.ToArray());

        if (!await reader.NextResultAsync(token)) throw new InvalidDataException("Не получены индексы SQL.");
        // Rows are ordered by table, primary key first, then index ID and key ordinal.
        var keys = new List<string>();
        current = default;
        var firstIndex = 0;
        while (await reader.ReadAsync(token))
        {
            var table = (reader.GetString(0), reader.GetString(1));
            var index = reader.GetInt32(2);
            if (table != current)
            {
                if (keys.Count > 0) catalog.Keys.Add(current, keys.ToArray());
                keys.Clear();
                current = table;
                firstIndex = index;
            }
            if (index == firstIndex) keys.Add(reader.GetString(4));
        }
        if (keys.Count > 0) catalog.Keys.Add(current, keys.ToArray());

        if (!await reader.NextResultAsync(token)) throw new InvalidDataException("Не получены размеры таблиц SQL.");
        while (await reader.ReadAsync(token))
            catalog.Sizes.Add((reader.GetString(0), reader.GetString(1)),
                new(reader.GetInt64(2), reader.GetDecimal(3), reader.GetDecimal(4), reader.GetDecimal(5)));
        return catalog;
    }
}

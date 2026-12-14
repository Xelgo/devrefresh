using Microsoft.Data.SqlClient;

namespace DevRefresh;

internal sealed record DeleteUsersBackup(string Schema,string Table,string Backup)
{
    public string QualifiedBackup=>RestoreSql.Q(Schema)+"."+RestoreSql.Q(Backup);
    public string QualifiedTable=>RestoreSql.Q(Schema)+"."+RestoreSql.Q(Table);
}

internal interface IDevDeletionUsers
{
    Task<DeleteUsersBackup> SaveAndClear(SqlSettings settings,string database,CancellationToken token);
    Task Restore(SqlSettings settings,string database,DeleteUsersBackup backup,CancellationToken token);
}

internal sealed class DevDeletionUsers(RestoreSql sql) : IDevDeletionUsers
{
    public async Task<DeleteUsersBackup> SaveAndClear(SqlSettings settings,string database,CancellationToken token)
    {
        await using var db=await sql.Open(settings,database,token);
        var tables=await RestoreSql.Query(db,"""
            SELECT s.name AS s,t.name AS n FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id=t.schema_id WHERE t.name IN ('v8users','_v8users')
            """,token);
        if(tables.Count!=1)throw new InputException("Не найдена однозначная таблица пользователей 1С. Удаление не запускалось.");
        var backup=new DeleteUsersBackup((string)tables[0]["s"]!,(string)tables[0]["n"]!,"DevRefreshDeleteUsers_"+Guid.NewGuid().ToString("N"));
        // RAC queries v8users while dropping the infobase: keep that table in place.
        // Copy and clear the rows atomically so a failed snapshot leaves users intact.
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(token);
        await RestoreSql.Execute(db,$"""
            SELECT * INTO {backup.QualifiedBackup} FROM {backup.QualifiedTable} WITH(TABLOCKX,HOLDLOCK);
            DELETE FROM {backup.QualifiedTable};
            """,token,tx);
        token.ThrowIfCancellationRequested();
        await tx.CommitAsync(CancellationToken.None);
        return backup;
        // The connection is closed before RAC attempts to drop the SQL database.
    }

    public async Task Restore(SqlSettings settings,string database,DeleteUsersBackup backup,CancellationToken token)
    {
        await using var db=await sql.Open(settings,database,token);
        var columns=await RestoreSql.Query(db,$"""
            SELECT name,is_identity FROM sys.columns
            WHERE object_id=OBJECT_ID({RestoreSql.L(backup.QualifiedTable)})
                AND is_computed=0 AND system_type_id<>189
            ORDER BY column_id
            """,token);
        var names=string.Join(",",columns.Select(column=>RestoreSql.Q((string)column["name"]!)));
        var identity=columns.Any(column=>Convert.ToBoolean(column["is_identity"]));
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(token);
        // Undo any user rows written by 1C during a failed attempt, retaining the table.
        // Keep the backup if any part of recovery fails.
        await RestoreSql.Execute(db,$"""
            DELETE FROM {backup.QualifiedTable} WITH(TABLOCKX);
            {(identity?$"SET IDENTITY_INSERT {backup.QualifiedTable} ON;":"")}
            INSERT {backup.QualifiedTable}({names}) SELECT {names} FROM {backup.QualifiedBackup};
            {(identity?$"SET IDENTITY_INSERT {backup.QualifiedTable} OFF;":"")}
            DROP TABLE {backup.QualifiedBackup};
            """,token,tx);
        token.ThrowIfCancellationRequested();
        await tx.CommitAsync(CancellationToken.None);
    }
}

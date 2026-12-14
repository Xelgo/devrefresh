using Microsoft.Data.SqlClient;

namespace DevRefresh;

internal sealed record DeleteUsersBackup(string Schema,string Table,string Backup)
{
    public string QualifiedBackup=>RestoreSql.Q(Schema)+"."+RestoreSql.Q(Backup);
    public string QualifiedTable=>RestoreSql.Q(Schema)+"."+RestoreSql.Q(Table);
}

internal interface IDevDeletionUsers
{
    Task<DeleteUsersBackup> SaveAndRemove(SqlSettings settings,string database,CancellationToken token);
    Task Restore(SqlSettings settings,string database,DeleteUsersBackup backup,CancellationToken token);
}

internal sealed class DevDeletionUsers(RestoreSql sql) : IDevDeletionUsers
{
    public async Task<DeleteUsersBackup> SaveAndRemove(SqlSettings settings,string database,CancellationToken token)
    {
        await using var db=await sql.Open(settings,database,token);
        var tables=await RestoreSql.Query(db,"""
            SELECT s.name AS s,t.name AS n FROM sys.tables t
            JOIN sys.schemas s ON s.schema_id=t.schema_id WHERE t.name IN ('v8users','_v8users')
            """,token);
        if(tables.Count!=1)throw new InputException("Не найдена однозначная таблица пользователей 1С. Удаление не запускалось.");
        var backup=new DeleteUsersBackup((string)tables[0]["s"]!,(string)tables[0]["n"]!,"DevRefreshDeleteUsers_"+Guid.NewGuid().ToString("N"));
        // Retain the original SQL object, including indexes, constraints and permissions.
        // Removing its original name makes the users table absent for 1C.
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(token);
        await RestoreSql.Execute(db,$"EXEC sys.sp_rename @objname={RestoreSql.L(backup.QualifiedTable)}, @newname={RestoreSql.L(backup.Backup)}, @objtype=N'OBJECT';",token,tx);
        token.ThrowIfCancellationRequested();
        await tx.CommitAsync(CancellationToken.None);
        return backup;
        // The connection is closed before RAC attempts to drop the SQL database.
    }

    public async Task Restore(SqlSettings settings,string database,DeleteUsersBackup backup,CancellationToken token)
    {
        await using var db=await sql.Open(settings,database,token);
        await using var tx=(SqlTransaction)await db.BeginTransactionAsync(token);
        // 1C can create an empty replacement during a failed deletion attempt.
        await RestoreSql.Execute(db,$"""
            DROP TABLE IF EXISTS {backup.QualifiedTable};
            EXEC sys.sp_rename @objname={RestoreSql.L(backup.QualifiedBackup)}, @newname={RestoreSql.L(backup.Table)}, @objtype=N'OBJECT';
            """,token,tx);
        token.ThrowIfCancellationRequested();
        await tx.CommitAsync(CancellationToken.None);
    }
}

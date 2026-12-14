using DevRefresh;
using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace DevRefresh.Tests;

public sealed class DevDeletionUsersSqlTests
{
    [LocalDbFact]
    public async Task ClearingUsersKeepsTableAvailableForRacAndRecoveryRestoresItsData()
    {
        var id=Guid.NewGuid().ToString("N");
        var database="DevRefreshStage_"+id;
        var settings=new SqlSettings(@"(localdb)\MSSQLLocalDB","windows","","","","",true);
        var sql=new RestoreSql(new SettingsService(null!,new EphemeralDataProtectionProvider()));
        var users=new DevDeletionUsers(sql);
        await using var master=await sql.Open(settings);
        await RestoreSql.Execute(master,$"CREATE DATABASE {RestoreSql.Q(database)}");
        try
        {
            await using var db=await sql.Open(settings,database);
            await RestoreSql.Execute(db,"""
                CREATE SCHEMA auth;
                """);
            await RestoreSql.Execute(db,"""
                CREATE TABLE auth._v8users(ID int IDENTITY PRIMARY KEY,Name nvarchar(100) NOT NULL,
                    Secret varbinary(max),Changed datetime2 DEFAULT sysdatetime(),Label AS (N'user: '+Name));
                CREATE INDEX IX_UserName ON auth._v8users(Name);
                CREATE USER SnapshotReader WITHOUT LOGIN;
                GRANT SELECT ON auth._v8users TO SnapshotReader;
                INSERT auth._v8users(Name,Secret) VALUES(N'Администратор',0x010203),(N'Разработчик',0xAABBCC);
                CREATE TABLE dbo.Params(FileName nvarchar(128),BinaryData varbinary(max));
                INSERT dbo.Params VALUES(N'users.usr',0xFF);
                INSERT dbo.Params VALUES(N'other.setting',0xAA);
                """);
            var objectId=await RestoreSql.Scalar<int>(db,"SELECT OBJECT_ID(N'auth._v8users')");
            var backup=await users.SaveAndClear(settings,database,default);
            Assert.Equal(objectId,await RestoreSql.Scalar<int>(db,"SELECT OBJECT_ID(N'auth._v8users')"));
            Assert.Equal(0,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM auth._v8users"));
            Assert.Equal(2,await RestoreSql.Scalar<int>(db,$"SELECT COUNT(*) FROM {backup.QualifiedBackup}"));
            Assert.Equal(0,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM dbo.Params WHERE FileName=N'users.usr'"));
            Assert.Equal(1,await RestoreSql.Scalar<int>(db,$"SELECT COUNT(*) FROM {backup.QualifiedParamsBackup} WHERE FileName=N'users.usr' AND BinaryData=0xFF"));
            Assert.Equal(1,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM dbo.Params WHERE FileName=N'other.setting' AND BinaryData=0xAA"));
            // A failed RAC operation can leave newly written users behind.
            await RestoreSql.Execute(db,"INSERT auth._v8users(Name,Secret) VALUES(N'Временный',0xFF);");
            // A failed restore must roll back the delete and retain the snapshot for recovery.
            await RestoreSql.Execute(db,"CREATE TRIGGER auth.RejectRestore ON auth._v8users AFTER INSERT AS THROW 50000,N'Synthetic restore failure',1;");
            await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(()=>users.Restore(settings,database,backup,default));
            Assert.Equal(1,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM auth._v8users WHERE Name=N'Временный'"));
            Assert.Equal(2,await RestoreSql.Scalar<int>(db,$"SELECT COUNT(*) FROM {backup.QualifiedBackup}"));
            Assert.Equal(1,await RestoreSql.Scalar<int>(db,$"SELECT COUNT(*) FROM {backup.QualifiedParamsBackup}"));
            await RestoreSql.Execute(db,"DROP TRIGGER auth.RejectRestore");
            await RestoreSql.Execute(db,"INSERT dbo.Params VALUES(N'users.usr',0xEE); UPDATE dbo.Params SET BinaryData=0xBB WHERE FileName=N'other.setting';");
            await users.Restore(settings,database,backup,default);
            Assert.Equal(objectId,await RestoreSql.Scalar<int>(db,"SELECT OBJECT_ID(N'auth._v8users')"));
            Assert.Equal(2,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM auth._v8users WHERE (ID=1 AND Name=N'Администратор' AND Secret=0x010203) OR (ID=2 AND Name=N'Разработчик' AND Secret=0xAABBCC)"));
            Assert.Equal(0,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM auth._v8users WHERE Name=N'Временный'"));
            Assert.Equal(2,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM auth._v8users WHERE Label=N'user: '+Name AND Changed IS NOT NULL"));
            Assert.Equal(2,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM sys.indexes WHERE object_id=OBJECT_ID(N'auth._v8users') AND index_id>0"));
            Assert.Equal(1,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM sys.database_permissions WHERE major_id=OBJECT_ID(N'auth._v8users') AND grantee_principal_id=USER_ID(N'SnapshotReader') AND permission_name='SELECT'"));
            Assert.Equal(1,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM dbo.Params WHERE FileName=N'users.usr' AND BinaryData=0xFF"));
            Assert.Equal(1,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM dbo.Params WHERE FileName=N'other.setting' AND BinaryData=0xBB"));
            Assert.Equal(0,await RestoreSql.Scalar<int>(db,$"SELECT COUNT(*) FROM sys.tables WHERE name={RestoreSql.L(backup.Backup)}"));
            Assert.Equal(0,await RestoreSql.Scalar<int>(db,$"SELECT COUNT(*) FROM sys.tables WHERE name={RestoreSql.L(backup.Backup+"_params")}"));
            await RestoreSql.Execute(db,"INSERT auth._v8users(Name,Secret) VALUES(N'После возврата',0xFF)");
            Assert.Equal(4,await RestoreSql.Scalar<int>(db,"SELECT ID FROM auth._v8users WHERE Name=N'После возврата' AND Changed IS NOT NULL"));
            // Snapshot and clear must fail together: no empty users table or stray copy.
            await RestoreSql.Execute(db,"CREATE TRIGGER auth.RejectClear ON auth._v8users AFTER DELETE AS THROW 50001,N'Synthetic clear failure',1;");
            await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(()=>users.SaveAndClear(settings,database,default));
            Assert.Equal(3,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM auth._v8users"));
            Assert.Equal(0,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM sys.tables WHERE name LIKE 'DevRefreshDeleteUsers[_]%'"));
        }
        finally { await sql.DropOwned(settings,database,id,default,registered:true); }
    }
}

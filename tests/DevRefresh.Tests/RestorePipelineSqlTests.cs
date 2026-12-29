using DevRefresh;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Data.SqlClient;
using Xunit;

namespace DevRefresh.Tests;

public sealed class DomainSqlFactAttribute:FactAttribute
{
    public DomainSqlFactAttribute(){if(Environment.GetEnvironmentVariable("DEVREFRESH_TEST_DOMAIN_SQL")!="1")Skip="Set DEVREFRESH_TEST_DOMAIN_SQL=1 to test isolated databases on local SQL Server.";}
}

public sealed class RestorePipelineSqlTests
{
    sealed class Fixture:IAsyncDisposable
    {
        public string Database {get;}="drptest_dev_"+Guid.NewGuid().ToString("N");
        static string ConnectionString(string database)=>new SqlConnectionStringBuilder
            {DataSource="localhost",InitialCatalog=database,IntegratedSecurity=true,TrustServerCertificate=true,Pooling=false,ConnectTimeout=5}.ConnectionString;
        public async Task<SqlConnection> Open(){var cn=new SqlConnection(ConnectionString(Database));await cn.OpenAsync();return cn;}
        public static async Task<Fixture> Create()
        {
            var fixture=new Fixture();
            await using var master=new SqlConnection(ConnectionString("master"));await master.OpenAsync();
            await RestoreSql.Execute(master,$"CREATE DATABASE {RestoreSql.Q(fixture.Database)}");
            try
            {
                await using var db=await fixture.Open();
                await RestoreSql.Execute(db,"""
                    CREATE TABLE dbo.v8users(ID binary(16) PRIMARY KEY,Name nvarchar(64),OSName nvarchar(128),
                        Changed datetime2,Data varbinary(max),RolesID int,EAuth binary(1));
                    CREATE TABLE dbo.Params(FileName nvarchar(128),BinaryData varbinary(max));
                    CREATE TABLE dbo.V8USERSMATKEYS(ID binary(16),KeyData varbinary(max));
                    INSERT dbo.V8USERSMATKEYS VALUES(0x01,0x010203);
                    INSERT dbo.Params VALUES(N'users.usr',0x010203040506);
                    INSERT dbo.v8users VALUES(0x01,N'first',N'\\OLD\first','4026-11-18',0x010203,7,0x01),
                        (0x02,N'second',N'\\OTHER\second','4026-11-18',0x040506,8,0x00),
                        (0x03,N'existing',N'\\CORP\existing','4026-11-18',0x070809,9,0x01),
                        (0x04,N'without-os',NULL,'4026-11-18',0x0A0B0C,10,0x01);
                    """);
                return fixture;
            }
            catch{await fixture.DisposeAsync();throw;}
        }
        public RestorePipeline Pipeline(params string[] domains)=>new("localhost","drptest","bak",
            domains.Select(x=>new RestoreOperation(RestorePipelineRules.WindowsDomain,x)).ToArray(),"now","test");
        public async ValueTask DisposeAsync()
        {
            // Never drop any database except this exact, newly generated test name.
            if(!Database.StartsWith("drptest_dev_",StringComparison.Ordinal) || !Guid.TryParseExact(Database[12..],"N",out _))
                throw new InvalidOperationException("Unexpected test database name.");
            await using var master=new SqlConnection(ConnectionString("master"));await master.OpenAsync();
            await RestoreSql.Execute(master,$"ALTER DATABASE {RestoreSql.Q(Database)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {RestoreSql.Q(Database)};");
        }
    }
    static async Task<string> Fingerprint(SqlConnection db) => await RestoreSql.Scalar<string>(db,"""
        SELECT CONVERT(varchar(64),HASHBYTES('SHA2_256',CONVERT(varbinary(max),
            (SELECT ID,Name,Changed,Data,RolesID,EAuth FROM dbo.v8users ORDER BY ID FOR JSON PATH))),2)
            + CONVERT(varchar(64),HASHBYTES('SHA2_256',(SELECT BinaryData FROM dbo.Params WHERE FileName='users.usr')),2)
        """);

    [DomainSqlFact]
    public async Task ManualUserButtonsSaveAndReturnTheSelectedSnapshotWithoutStartingOneC()
    {
        await using var fixture=await Fixture.Create();
        await using var db=await fixture.Open();
        var original=await Fingerprint(db);
        using var factory=new Factory();
        using var app=factory.WithWebHostBuilder(builder=>{
            builder.UseSetting("Workflows:Execute","true");
            builder.UseSetting("TestContour:AllowedTargets:0",fixture.Database);
            builder.ConfigureServices(services=>{
                services.RemoveAll<ISqlGateway>();
                services.AddSingleton<ISqlGateway,SqlGateway>();
            });
        });
        using var admin=app.CreateClient(new(){BaseAddress=new Uri("https://localhost")});
        async Task<HttpResponseMessage> Post(string url,object input)
        {
            using var request=new HttpRequestMessage(HttpMethod.Post,url){Content=JsonContent.Create(input)};
            var session=(await admin.GetFromJsonAsync<JsonObject>("/api/session"))!;
            request.Headers.Add("X-CSRF-TOKEN",session["csrfToken"]!.GetValue<string>());
            return await admin.SendAsync(request);
        }
        (await Post("/api/setup",new SetupInput("admin","Synthetic-test-password-123!",[]))).EnsureSuccessStatusCode();
        var store=app.Services.GetRequiredService<Store>();
        store.SaveSettings(new("localhost","windows","","","","",true,OneC:new("localhost",factory.DirectoryPath)),"admin");
        const string path="/api/admin/reduction/domain-changes/users/";
        var input=new UserCheckInput(fixture.Database,true);
        Assert.Equal(HttpStatusCode.BadRequest,(await Post(path+"pause",input with{Confirmed=false})).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,(await Post(path+"pause",input with{Database="master"})).StatusCode);
        var response=await Post(path+"pause",input);
        Assert.Equal(HttpStatusCode.Accepted,response.StatusCode);
        var id=(await response.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.GetValue<string>();
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(45));
        WorkflowJob job;
        while((job=store.GetJob(id)!).Status=="Queued" || job.Status=="Running" && job.Stage!=DomainChange.Waiting)
            await Task.Delay(100,deadline.Token);
        Assert.True(job.Stage==DomainChange.Waiting,job.Error);
        Assert.Equal(4,JsonNode.Parse(job.Result!)!["Count"]!.GetValue<int>());
        Assert.Equal(0,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM dbo.v8users"));
        Assert.Equal(0,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM dbo.Params WHERE FileName=N'users.usr'"));
        Assert.Equal(HttpStatusCode.BadRequest,(await Post(path+"pause",input)).StatusCode);
        Assert.Throws<InputException>(()=>store.BeginDeletion(fixture.Database));
        var restore=path+id+"/restore";
        Assert.Equal(HttpStatusCode.BadRequest,(await Post(restore,input with {Database="other_dev_base"})).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted,(await Post(restore,input)).StatusCode);
        while((job=store.GetJob(id)!).Status=="Running")await Task.Delay(100,deadline.Token);
        Assert.True(job.Status=="Succeeded",job.Error);
        Assert.Equal(original,await Fingerprint(db));
        Assert.Equal(HttpStatusCode.BadRequest,(await Post(restore,input)).StatusCode);
        Assert.Equal(0,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM sys.tables WHERE name LIKE 'DevRefreshAuth[_]%'"));
    }

    [DomainSqlFact]
    public async Task ManualCheckNeverOverwritesPendingSnapshotOrAnEmptyUserList()
    {
        await using var fixture=await Fixture.Create();
        await using var db=await fixture.Open();
        using var app=new Factory();
        var service=app.Services.GetRequiredService<OneCDomainService>();
        var settings=new SqlSettings("localhost","windows","","","","",true,OneC:new("localhost",app.DirectoryPath));
        var original=await Fingerprint(db);
        Task<int> Pause() => service.PauseUsers(settings,fixture.Database,Guid.NewGuid().ToString("N"),
            _=>throw new InvalidOperationException("Unexpected wait"),CancellationToken.None);
        var existing=Guid.NewGuid().ToString("N");
        await OneCUserSnapshot.SaveAndClear(db,existing,CancellationToken.None);
        await Assert.ThrowsAsync<InputException>(Pause);
        await OneCUserSnapshot.Restore(db,existing,CancellationToken.None);
        await OneCUserSnapshot.Remove(db,existing,CancellationToken.None);
        Assert.Equal(original,await Fingerprint(db));
        await Assert.ThrowsAsync<InvalidOperationException>(Pause);
        Assert.Equal(original,await Fingerprint(db));
        await RestoreSql.Execute(db,"DELETE FROM dbo.v8users");
        await Assert.ThrowsAsync<InputException>(Pause);
        Assert.Equal(1,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM dbo.Params WHERE FileName=N'users.usr'"));
        Assert.Equal(0,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM sys.tables WHERE name LIKE 'DevRefreshAuth[_]%'"));
    }

    [DomainSqlFact]
    public async Task StartupRestoresAnInterruptedManualCheck()
    {
        await using var fixture=await Fixture.Create();
        await using var db=await fixture.Open();
        var original=await Fingerprint(db);
        using var app=new Factory();
        var service=app.Services.GetRequiredService<OneCDomainService>();
        var folder=Path.Combine(app.DirectoryPath,"oneC-auth");
        Directory.CreateDirectory(folder);
        var key=app.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("DevRefresh.OneC.AuthRecovery.v1");
        var id=Guid.NewGuid().ToString("N");
        var request=new OneCWorkerRequest(id,fixture.Database,db.ConnectionString,new("localhost",folder),[],Path.Combine(folder,id+".log"));
        var journal=Path.Combine(folder,id+".protected");
        await File.WriteAllTextAsync(journal,key.Protect(JsonSerializer.Serialize(request)));
        await OneCUserSnapshot.SaveAndClear(db,id,CancellationToken.None,requireUsers:true);
        await service.RecoverPending();
        Assert.Equal(original,await Fingerprint(db));
        Assert.False(File.Exists(journal));
    }

    [DomainSqlFact]
    public async Task SnapshotReturnsAllUserFieldsAndUsersUsrAfterTemporaryClear()
    {
        await using var fixture=await Fixture.Create();await using var db=await fixture.Open();
        var before=await Fingerprint(db);var id=Guid.NewGuid().ToString("N");
        await OneCUserSnapshot.SaveAndClear(db,id,CancellationToken.None);
        Assert.Equal(0,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM dbo.v8users"));
        await OneCUserSnapshot.Restore(db,id,CancellationToken.None);
        Assert.Equal(before,await Fingerprint(db));
        Assert.Equal(@"\\OLD\first",await RestoreSql.Scalar<string>(db,"SELECT OSName FROM dbo.v8users WHERE Name='first'"));
        await OneCUserSnapshot.Remove(db,id,CancellationToken.None);
    }
    [DomainSqlFact]
    public async Task SnapshotRecoveryUndoesPartialUserWritesWithoutTouchingOtherParams()
    {
        await using var fixture=await Fixture.Create();await using var db=await fixture.Open();
        await RestoreSql.Execute(db,"INSERT dbo.Params VALUES(N'other.setting',0xAABB)");
        var before=await Fingerprint(db);var id=Guid.NewGuid().ToString("N");
        await OneCUserSnapshot.SaveAndClear(db,id,CancellationToken.None);
        await OneCUserSnapshot.Restore(db,id,CancellationToken.None);
        await RestoreSql.Execute(db,"UPDATE dbo.v8users SET OSName=N'\\CORP\first',Data=0xABCDEF WHERE Name='first'; UPDATE dbo.Params SET BinaryData=0xDEAD WHERE FileName='users.usr'; DELETE FROM dbo.V8USERSMATKEYS");
        await OneCUserSnapshot.Restore(db,id,CancellationToken.None);
        Assert.Equal(before,await Fingerprint(db));
        Assert.Equal(1,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM dbo.Params WHERE FileName='other.setting' AND BinaryData=0xAABB"));
        Assert.Equal(1,await RestoreSql.Scalar<int>(db,"SELECT COUNT(*) FROM dbo.V8USERSMATKEYS WHERE KeyData=0x010203"));
        await OneCUserSnapshot.Remove(db,id,CancellationToken.None);
    }
    [DomainSqlFact]
    public async Task RecoveryBeforeSnapshotCommitDoesNotChangeUsers()
    {
        await using var fixture=await Fixture.Create();await using var db=await fixture.Open();
        var before=await Fingerprint(db);
        await OneCUserSnapshot.Restore(db,Guid.NewGuid().ToString("N"),CancellationToken.None);
        Assert.Equal(before,await Fingerprint(db));
    }
}

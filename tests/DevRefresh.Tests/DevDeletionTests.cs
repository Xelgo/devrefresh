using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DevRefresh;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DevRefresh.Tests;

public sealed class DevDeletionTests
{
    private const string Name="bp_dev_alice";
    private const string Route="/api/admin/databases/delete/";
    private static readonly AppUser Admin=new(@"CORP\alice","domain",true,"alice");

    private sealed class Resources(DeleteTarget target,List<string> steps) : IDevRasDeletion
    {
        public Exception? Error;
        public int Drops,Lists;
        public Task<DevRasCluster[]> Clusters(SqlSettings settings,DevRasSettings ras,CancellationToken token)=>throw new NotSupportedException();
        public Task<DevRasBase[]> Databases(SqlSettings settings,DevRasSettings ras,CancellationToken token)
        {
            Lists++;
            return Task.FromResult<DevRasBase[]>([new(target.Infobase,Name,"")]);
        }
        public Task Drop(SqlSettings sql,DevRasSettings ras,Guid id,bool dropSql,CancellationToken token)
        {
            Assert.Equal(target.Infobase,id);
            Assert.True(dropSql);
            Drops++;
            steps.Add("drop");
            if(Error is not null)throw Error;
            return Task.CompletedTask;
        }
    }

    private sealed class Users(List<string> steps) : IDevDeletionUsers
    {
        public readonly DeleteUsersBackup Backup=new("dbo","v8users","DevRefreshDeleteUsers_test");
        public Exception? SaveError,RestoreError;
        public Task<DeleteUsersBackup> SaveAndClear(SqlSettings settings,string database,CancellationToken token)
        {
            Assert.Equal(Name,database);
            steps.Add("save-clear");
            if(SaveError is not null)throw SaveError;
            return Task.FromResult(Backup);
        }
        public Task Restore(SqlSettings settings,string database,DeleteUsersBackup backup,CancellationToken token)
        {
            Assert.Equal(Name,database);
            Assert.Equal(Backup,backup);
            Assert.False(token.IsCancellationRequested);
            steps.Add("restore");
            if(RestoreError is not null)throw RestoreError;
            return Task.CompletedTask;
        }
    }

    private sealed class Backend : IDevDeletionBackend
    {
        public DeleteTarget Target=new(Name,"dev-sql",Guid.NewGuid(),Guid.NewGuid());
        public int Attempts,Inspections;
        public Action? OnRemove;
        public Task<DeleteTarget> Inspect(SqlSettings settings,string name,CancellationToken token)
        {
            Inspections++;
            return Task.FromResult(Target);
        }
        public Task<IAsyncDisposable> Lock(SqlSettings settings,string name,CancellationToken token)=>
            Task.FromResult<IAsyncDisposable>(new MemoryStream());
        public Task Remove(SqlSettings settings,DeleteTarget target,CancellationToken token)
        {
            Assert.Equal(Target,target);
            Attempts++;
            OnRemove?.Invoke();
            return Task.CompletedTask;
        }
    }

    private static (DevDeletion Service,Backend Backend,Store Store) Setup(Factory app)
    {
        var services=app.Services;
        var store=services.GetRequiredService<Store>();
        var backend=new Backend();
        var settings=new SqlSettings("dev-sql","sql","test","protected",app.DirectoryPath,app.DirectoryPath,true);
        store.SaveSettings(settings,"admin");
        store.SaveRas(settings,new("localhost",1545,"","",backend.Target.Cluster,"","dev","dev-sql"),"admin");
        return (new(store,backend,services.GetRequiredService<IConfiguration>(),services.GetRequiredService<IDataProtectionProvider>()),backend,store);
    }

    [Fact]
    public async Task DeletionUsesOnlySummaryThenUserTableAndRacWithoutResourceChecks()
    {
        using var app=new Factory();
        var (_,backend,store)=Setup(app);
        var steps=new List<string>();
        var resources=new Resources(backend.Target,steps);
        var deletion=new DevDeletionBackend(resources,app.Services.GetRequiredService<RestoreSql>(),new Users(steps));
        var target=await deletion.Inspect(store.GetSettings()!,Name,default);
        Assert.Equal(backend.Target,target);
        await deletion.Remove(store.GetSettings()!,target,default);
        Assert.Equal(new[]{"save-clear","drop"},steps);
        Assert.Equal(1,resources.Lists);
        Assert.Equal(1,resources.Drops);
    }

    [Fact]
    public async Task RacFailureRestoresUsersAndPreservesOriginalError()
    {
        using var app=new Factory();
        var (_,backend,store)=Setup(app);
        var steps=new List<string>();
        var resources=new Resources(backend.Target,steps){Error=new InputException("1С отклонила авторизацию")};
        var deletion=new DevDeletionBackend(resources,app.Services.GetRequiredService<RestoreSql>(),new Users(steps));
        var denied=await Assert.ThrowsAsync<InputException>(()=>deletion.Remove(store.GetSettings()!,backend.Target,default));
        Assert.Contains("1С отклонила авторизацию",denied.Message);
        Assert.Contains("Данные пользователей восстановлены",denied.Message);
        Assert.Equal(new[]{"save-clear","drop","restore"},steps);
        Assert.Equal(1,resources.Drops);
        Assert.Equal(0,resources.Lists);
    }

    [Fact]
    public async Task CancelledRacStillRestoresUsers()
    {
        using var app=new Factory();
        var (_,backend,store)=Setup(app);
        var steps=new List<string>();
        using var cancellation=new CancellationTokenSource();
        cancellation.Cancel();
        var resources=new Resources(backend.Target,steps){Error=new OperationCanceledException(cancellation.Token)};
        var deletion=new DevDeletionBackend(resources,app.Services.GetRequiredService<RestoreSql>(),new Users(steps));
        var error=await Assert.ThrowsAsync<InputException>(()=>deletion.Remove(store.GetSettings()!,backend.Target,cancellation.Token));
        Assert.Contains("Данные пользователей восстановлены",error.Message);
        Assert.Equal(new[]{"save-clear","drop","restore"},steps);
    }

    [Fact]
    public async Task FailedSnapshotDoesNotCallRac()
    {
        using var app=new Factory();
        var (_,backend,store)=Setup(app);
        var steps=new List<string>();
        var resources=new Resources(backend.Target,steps);
        var deletion=new DevDeletionBackend(resources,app.Services.GetRequiredService<RestoreSql>(),
            new Users(steps){SaveError=new InputException("Нет доступа к таблице")});
        await Assert.ThrowsAsync<InputException>(()=>deletion.Remove(store.GetSettings()!,backend.Target,default));
        Assert.Equal(new[]{"save-clear"},steps);
        Assert.Equal(0,resources.Drops);
    }

    [Fact]
    public async Task FailedRecoveryReportsBothErrorsAndBackupLocation()
    {
        using var app=new Factory();
        var (_,backend,store)=Setup(app);
        var steps=new List<string>();
        var resources=new Resources(backend.Target,steps){Error=new InputException("Ошибка RAC")};
        var users=new Users(steps){RestoreError=new InvalidOperationException("SQL недоступен")};
        var deletion=new DevDeletionBackend(resources,app.Services.GetRequiredService<RestoreSql>(),users);
        var error=await Assert.ThrowsAsync<InputException>(()=>deletion.Remove(store.GetSettings()!,backend.Target,default));
        Assert.Contains("Ошибка RAC",error.Message);
        Assert.Contains("SQL недоступен",error.Message);
        Assert.Contains(users.Backup.QualifiedBackup,error.Message);
        Assert.Contains(Name,error.Message);
        Assert.DoesNotContain("Данные пользователей восстановлены",error.Message);
    }

    [Fact]
    public async Task BothRoutesRequireAdminAndAntiforgery()
    {
        using var app=new Factory();
        using var user=app.Client();
        using var admin=app.Client();
        user.DefaultRequestHeaders.Add("Test-Domain",Admin.Name);
        var session=await admin.GetFromJsonAsync<JsonObject>("/api/session");
        admin.DefaultRequestHeaders.Add("X-CSRF-TOKEN",session!["csrfToken"]!.GetValue<string>());
        var setup=await admin.PostAsJsonAsync("/api/setup",new SetupInput("admin","Synthetic-test-password-123!",[]));
        Assert.Equal(HttpStatusCode.OK,setup.StatusCode);
        admin.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        foreach(var action in new[]{"prepare","confirm"})
        {
            var body=new DeleteConfirmation(Name,Name,"bogus");
            Assert.Equal(HttpStatusCode.Forbidden,(await user.PostAsJsonAsync(Route+action,body)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest,(await admin.PostAsJsonAsync(Route+action,body)).StatusCode);
        }
        session=await admin.GetFromJsonAsync<JsonObject>("/api/session");
        admin.DefaultRequestHeaders.Add("X-CSRF-TOKEN",session!["csrfToken"]!.GetValue<string>());
        var response=await admin.PostAsJsonAsync(Route+"prepare",new DeletePreview(Name));
        Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
        Assert.Contains("Dev SQL Server",await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ExactNameAndSameAdminAreRequiredWithoutRepeatingInspection()
    {
        using var app=new Factory();
        var (service,backend,_)=Setup(app);
        var developer=Admin with {IsAdmin=false};
        await Assert.ThrowsAsync<InputException>(()=>service.Prepare(Name,developer,default));
        foreach(var invalid in new[]{"bp_tk","master","bp_prod_alice",""})
            await Assert.ThrowsAsync<InputException>(()=>service.Prepare(invalid,Admin,default));
        var preview=await service.Prepare(Name,Admin,default);
        var request=new DeleteConfirmation(Name,Name,preview.Ticket);
        foreach(var invalid in new[]{"",Name+" ",Name.ToUpperInvariant(),"bp_dev_bob"})
            await Assert.ThrowsAsync<InputException>(()=>service.Confirm(request with {Confirmation=invalid},Admin,default));
        await Assert.ThrowsAsync<InputException>(()=>service.Confirm(request,developer,default));
        await Assert.ThrowsAsync<InputException>(()=>service.Confirm(request,Admin with {Name=@"CORP\bob"},default));
        await Assert.ThrowsAsync<InputException>(()=>service.Confirm(request with {Ticket="forged"},Admin,default));
        Assert.Equal(0,backend.Attempts);
        await service.Confirm(request,Admin,default);
        Assert.Equal(1,backend.Inspections);
        Assert.Equal(1,backend.Attempts);
    }

    [Fact]
    public async Task FailedDeletionReleasesReservationAndOnlyConfirmedRemovalLogsSuccess()
    {
        using var app=new Factory();
        var (service,backend,store)=Setup(app);
        var ticket=(await service.Prepare(Name,Admin,default)).Ticket;
        var request=new DeleteConfirmation(Name,Name,ticket);
        backend.OnRemove=()=>throw new InputException("RAS отклонил запрос");
        await Assert.ThrowsAsync<InputException>(()=>service.Confirm(request,Admin,default));
        Assert.Contains(store.GetAudit(),entry=>entry.Action=="dev-delete.failed");
        Assert.DoesNotContain(store.GetAudit(),entry=>entry.Action=="dev-delete.completed");
        backend.OnRemove=()=>{
            Assert.Throws<InputException>(()=>store.BeginDeletion(Name));
            Assert.Throws<InputException>(()=>store.CreateJob("refresh",Admin.Name,"bp","bp_dev_bob",
                new(store.GetSettings()!,"",null,[],false,false,SourceDatabase:Name.ToUpperInvariant())));
        };
        await service.Confirm(request,Admin,default);
        Assert.Equal(2,backend.Attempts);
        Assert.Contains(store.GetAudit(),entry=>entry.Action=="dev-delete.completed" && entry.Actor==Admin.Name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ScheduledTargetAndQueuedCopySourceCannotBeDeleted(bool scheduled)
    {
        using var app=new Factory();
        var (service,backend,store)=Setup(app);
        var ticket=(await service.Prepare(Name,Admin,default)).Ticket;
        store.CreateJob("refresh",Admin.Name,"bp",scheduled ? Name : "bp_dev_bob",
            new(store.GetSettings()!,"",null,[],false,false,SourceDatabase:scheduled ? null : Name),
            scheduled ? DateTimeOffset.UtcNow.AddHours(1) : null);
        await Assert.ThrowsAsync<InputException>(()=>service.Confirm(new(Name,Name,ticket),Admin,default));
        Assert.Equal(0,backend.Attempts);
    }
}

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

    private sealed class Resources(DeleteTarget target) : IDevRasDeletion,ISqlGateway
    {
        public bool Registered=true,Exists=true,Accept=false;
        public int Drops;
        public Task<DevRasCluster[]> Clusters(SqlSettings settings,DevRasSettings ras,CancellationToken token)=>throw new NotSupportedException();
        public Task<ConnectionResult> Test(SqlSettings settings,CancellationToken token)=>throw new NotSupportedException();
        public Task<DevRasBase[]> Databases(SqlSettings settings,DevRasSettings ras,CancellationToken token)=>
            Task.FromResult<DevRasBase[]>(Registered ? [new(target.Infobase,Name,"")] : []);
        public Task<IReadOnlyList<SqlDatabaseInfo>> List(SqlSettings settings,CancellationToken token)=>
            Task.FromResult<IReadOnlyList<SqlDatabaseInfo>>(Exists ? [new(Name,"ONLINE")] : []);
        public Task<bool> PointsTo(SqlSettings sql,DevRasSettings ras,Guid id,string database,CancellationToken token,bool requireExactTarget)
        {
            Assert.True(requireExactTarget);
            return Task.FromResult(false);
        }
        public Task Drop(SqlSettings sql,DevRasSettings ras,Guid id,bool dropSql,CancellationToken token)
        {
            Assert.Equal(target.Infobase,id);
            Assert.True(dropSql);
            Drops++;
            if(!Accept)throw new InputException("1С отклонила авторизацию");
            return Task.CompletedTask;
        }
    }

    private sealed class Backend : IDevDeletionBackend
    {
        public DeleteTarget Target=new(Name,"dev-sql",Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid());
        public int Attempts;
        public Action? OnRemove;
        public Task<DeleteTarget> Inspect(SqlSettings settings,string name,CancellationToken token)=>Task.FromResult(Target);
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
    public async Task RacMustMatchTheTargetAndBothResourcesMustBeGone()
    {
        using var app=new Factory();
        var (_,backend,store)=Setup(app);
        var resources=new Resources(backend.Target);
        var deletion=new DevDeletionBackend(resources,app.Services.GetRequiredService<RestoreSql>(),resources);
        var settings=store.GetSettings()!;
        var mismatch=await Assert.ThrowsAsync<InputException>(()=>deletion.Inspect(settings,Name,default));
        Assert.Contains("не соответствует",mismatch.Message);
        Assert.Equal(0,resources.Drops);
        Task Remove()=>deletion.Remove(settings,backend.Target,default);
        var denied=await Assert.ThrowsAsync<InputException>(Remove);
        Assert.Contains("отклонила авторизацию",denied.Message);
        Assert.Equal(1,resources.Drops);
        resources.Accept=true;
        resources.Registered=false;
        Assert.Contains("база осталась",(await Assert.ThrowsAsync<InputException>(Remove)).Message);
        resources.Exists=false;
        resources.Registered=true;
        Assert.Contains("регистрация осталась",(await Assert.ThrowsAsync<InputException>(Remove)).Message);
        resources.Registered=false;
        await Remove();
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
    public async Task ExactNameSameAdminAndUnchangedIdentifiersAreRequired()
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
        var old=backend.Target;
        backend.Target=old with {Infobase=Guid.NewGuid()};
        await Assert.ThrowsAsync<InputException>(()=>service.Confirm(request,Admin,default));
        backend.Target=old with {SqlId=Guid.NewGuid()};
        await Assert.ThrowsAsync<InputException>(()=>service.Confirm(request,Admin,default));
        Assert.Equal(0,backend.Attempts);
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

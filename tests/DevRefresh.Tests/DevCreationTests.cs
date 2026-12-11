using System.Text.Json;
using DevRefresh;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DevRefresh.Tests;

public sealed class DevCreationTests
{
    private static readonly AppUser Owner=new(@"CORP\demo_owner","domain",false,"demo_owner");
    private const string Principal="test-grant";

    private sealed class Inventory : ISqlGateway, IDevRasInventory, IDevDirectory
    {
        public List<SqlDatabaseInfo> Sql {get;}=[];
        public List<DevRasBase> Registrations {get;}=[];
        public HashSet<string> Accounts {get;}=new(StringComparer.OrdinalIgnoreCase){Owner.Name};
        public bool Exists(string account)=>Accounts.Contains(account);
        public Task<ConnectionResult> Test(SqlSettings settings,CancellationToken token) =>
            Task.FromResult(new ConnectionResult(settings.Server,"test","test"));
        public Task<IReadOnlyList<SqlDatabaseInfo>> List(SqlSettings settings,CancellationToken token) =>
            Task.FromResult<IReadOnlyList<SqlDatabaseInfo>>(Sql);
        public Task<DevRasBase[]> Databases(SqlSettings sql,DevRasSettings ras,CancellationToken token) =>
            Task.FromResult(Registrations.ToArray());
        public Task<DevRasCluster[]> Clusters(SqlSettings sql,DevRasSettings ras,CancellationToken token) =>
            Task.FromResult<DevRasCluster[]>([new(ras.Cluster,"cluster",1541,"Dev")]);
    }

    private static (DevCreation Creation,Store Store,SqlSettings Settings) Setup(Factory app,Inventory inventory)
    {
        var services=app.Services;
        var store=services.GetRequiredService<Store>();
        var settings=new SqlSettings("test-sql","sql","sql-test","protected",app.DirectoryPath,app.DirectoryPath,true);
        store.SaveSettings(settings,"test");
        store.SaveRas(settings,new("localhost",1545,"tester","protected",Guid.NewGuid(),"","sandbox","test-sql"),"test");
        File.WriteAllText(Path.Combine(app.DirectoryPath,"bp_gm.bak"),"catalog fixture");
        return (new(store,inventory,inventory,inventory,services.GetRequiredService<RestorePipelineExecutor>(),
            services.GetRequiredService<IConfiguration>()),store,store.GetSettings()!);
    }

    private static async Task<string> Plan(DevCreation creation,string suffix)
    {
        var result=await creation.Prepare(new("bp_gm",suffix,"full",null,null),Owner,Principal,CancellationToken.None);
        return JsonSerializer.SerializeToElement(result).GetProperty("PlanId").GetString()!;
    }

    [Fact]
    public async Task ConcurrentStartsTakeOneSlotAndRetryReturnsTheOriginalJob()
    {
        using var app=new Factory();
        var inventory=new Inventory();
        inventory.Sql.AddRange([new("bp_gm_dev_demo_owner","OFFLINE"),new("bp_gm_sandbox_demo_owner_dev1","ONLINE")]);
        inventory.Registrations.Add(new(Guid.NewGuid(),"bp_gm_sandbox_demo_owner_dev1",""));
        var (creation,store,settings)=Setup(app,inventory);
        var first=new DevCreateStart(await Plan(creation,"upd"),true,Guid.NewGuid().ToString());
        var second=new DevCreateStart(await Plan(creation,"test"),true,Guid.NewGuid().ToString());
        async Task<(WorkflowJob? Job,string? Error)> Start(DevCreateStart input)
        {
            try{return(await creation.Start(input,Owner,Principal,CancellationToken.None),null);}
            catch(InputException error){return(null,error.Message);}
        }
        var results=await Task.WhenAll(Start(first),Start(second));
        var success=Assert.Single(results,x=>x.Job is not null).Job!;
        Assert.Contains("quota_exceeded",Assert.Single(results,x=>x.Error is not null).Error);
        Assert.Single(store.ActiveCreations());
        var matching=success.Request.Creation!.Id==first.PlanId?first:second;
        Assert.Equal(success.Id,(await creation.Start(matching,Owner,Principal,CancellationToken.None)).Id);
        Assert.Equal("bp_gm",Rules.ParseDatabase(success.Target!,settings)?.SourceKey);
        Assert.Equal("sandbox",Rules.ParseDatabase(success.Target!,settings)?.Pool);
    }

    [Fact]
    public async Task ManualDatabaseWithTwoPossibleOwnersRequiresAdminMapping()
    {
        using var app=new Factory();
        var inventory=new Inventory();
        inventory.Sql.Add(new("bp_gm_dev_demo_owner_test","ONLINE"));
        inventory.Accounts.Add(@"CORP\demo_owner_test");
        var (creation,_,_)=Setup(app,inventory);
        var error=await Assert.ThrowsAsync<InputException>(()=>Plan(creation,"dev"));
        Assert.Contains("owner_resolution_required",error.Message);
        var admin=new AppUser("admin","local",true,null);
        await creation.AssignOwner(new("bp_gm_dev_demo_owner_test",Owner.Name),admin,CancellationToken.None);
        Assert.NotEmpty(await Plan(creation,"dev"));
        var forged=await Assert.ThrowsAsync<InputException>(()=>creation.Options("bp_gm",@"CORP\demo_owner_test",Owner,CancellationToken.None));
        Assert.Contains("owner_not_allowed",forged.Message);
    }

    [Fact]
    public async Task PlanCannotBeMovedToAnotherGrantOrToADifferentPool()
    {
        using var app=new Factory();
        var (creation,store,settings)=Setup(app,new Inventory());
        var start=new DevCreateStart(await Plan(creation,""),true,Guid.NewGuid().ToString());
        await Assert.ThrowsAsync<InputException>(()=>creation.Start(start,Owner,"other-grant",CancellationToken.None));
        store.SaveRas(settings,settings.Ras! with{Pool="tools"},"test");
        var error=await Assert.ThrowsAsync<InputException>(()=>creation.Start(start,Owner,Principal,CancellationToken.None));
        Assert.Contains("plan_changed",error.Message);
        Assert.Empty(store.ActiveCreations());
        Assert.Equal("sandbox",Rules.ParseDatabase("bp_gm_sandbox_demo_owner",store.GetSettings())?.Pool);
    }
}

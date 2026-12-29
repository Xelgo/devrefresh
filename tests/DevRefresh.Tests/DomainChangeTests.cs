using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DevRefresh;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DevRefresh.Tests;

public sealed class DomainChangeTests
{
    private const string PathPrefix = "/api/admin/reduction/domain-changes";
    private const string Target = "bp_gm_dev_demo_owner";

    [Fact]
    public void CatalogOnlyAllowsOnlineDevDatabasesWithinConfiguredScope()
    {
        using var app = new Factory();
        var store = app.Services.GetRequiredService<Store>();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        {
            ["TestContour:AllowedTargets:0"] = Target,
            ["TestContour:AllowedTargets:1"] = "master",
            ["TestContour:AllowedTargets:2"] = "bp_tk",
            ["TestContour:AllowedTargets:3"] = "bp_dev_snapshot",
            ["TestContour:AllowedTargets:4"] = "bp_dev_closed"
        }).Build();
        var targets = DomainChange.Targets([new(Target,"ONLINE"),new("master","ONLINE"),new("bp_tk","ONLINE"),
            new("bp_dev_other","ONLINE"),new("bp_dev_snapshot","ONLINE",IsSnapshot:true),new("bp_dev_closed","OFFLINE")],
            new("server","windows","","","","",true),store,config);
        Assert.Equal([Target], targets);
    }

    [Fact]
    public async Task StandaloneChangeIsAdminOnlyConfirmedAndDoesNotRequireBackup()
    {
        using var app = new Factory();
        using var admin = app.Client();
        using var developer = app.Client();
        developer.DefaultRequestHeaders.Add("Test-Domain","CORP\\demo_owner");
        async Task<HttpResponseMessage> Post(string url,object body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,url){Content=JsonContent.Create(body)};
            var session = (await admin.GetFromJsonAsync<JsonObject>("/api/session"))!;
            request.Headers.Add("X-CSRF-TOKEN",session["csrfToken"]!.GetValue<string>());
            return await admin.SendAsync(request);
        }
        (await Post("/api/setup",new SetupInput("admin","Synthetic-domain-password!",[]))).EnsureSuccessStatusCode();
        var store = app.Services.GetRequiredService<Store>();
        var platform = System.IO.Path.Combine(app.DirectoryPath,"client");
        Directory.CreateDirectory(platform);
        File.WriteAllText(System.IO.Path.Combine(platform,"1cv8.exe"),"fixture only, workflows disabled");
        store.SaveSettings(new("server","windows","","protected-example","","",true,
            OneC:new("cluster:1541",platform)),"admin");
        Assert.Equal(HttpStatusCode.Forbidden,(await developer.GetAsync(PathPrefix)).StatusCode);
        foreach (var url in new[]{"/users/pause", $"/users/{Guid.NewGuid():N}/restore"})
            Assert.Equal(HttpStatusCode.Forbidden,(await developer.PostAsJsonAsync(PathPrefix+url,new UserCheckInput(Target,true))).StatusCode);
        var catalog = await admin.GetStringAsync(PathPrefix+"/databases");
        Assert.Contains(Target,catalog);
        Assert.DoesNotContain("prod",catalog);
        Assert.DoesNotContain("protected-example",catalog);
        var input = new DomainChangeInput(Target,"CORP",true);
        foreach (var invalid in new[] {input with{Confirmed=false},input with{TargetDomain="bad/name"},
            input with{Database="master"},input with{Database="bp_dev_missing"}})
            Assert.Equal(HttpStatusCode.BadRequest,(await Post(PathPrefix,invalid)).StatusCode);
        Assert.Empty(store.GetDomainChanges());
        if (!OperatingSystem.IsWindows()) return;
        var response = await Post(PathPrefix,input);
        Assert.Equal(HttpStatusCode.Accepted,response.StatusCode);
        var job = Assert.Single(store.GetDomainChanges());
        Assert.Equal("CORP",job.Request.TargetDomain);
        Assert.Equal("",job.Request.BackupName);
        Assert.False(job.Request.UseDt || job.Request.ConfirmDisconnect);
        Assert.Null(job.Request.Pipeline);
        Assert.Contains(job.Id, await admin.GetStringAsync(PathPrefix));
        Assert.DoesNotContain(job.Id, await developer.GetStringAsync("/api/jobs"));
        Assert.Equal(HttpStatusCode.BadRequest,(await Post(PathPrefix,input)).StatusCode);
        var logPath = $"{PathPrefix}/{job.Id}/log";
        Assert.Equal(HttpStatusCode.NotFound,(await admin.GetAsync(logPath)).StatusCode);
        Assert.True(store.TryStartJob(job.Id,DateTimeOffset.UtcNow));
        Assert.Equal(DomainChange.Check,store.GetJob(job.Id)!.Stage);
        var timing = new WorkflowRunTiming(domainChange:true);
        timing.LogDomain("Сохранено пользователей: 2");
        var failure = new InputException("Pwd=secret-xyz; native=10054 SQLSTATE=08S01 HRESULT=80004005");
        timing.LogDomain(DomainChange.Diagnostic(failure));
        store.UpdateJob(job.Id,"Failed","Запуск расширения 1С",error:failure.Message,executionReport:timing.Finish());
        Assert.Equal(HttpStatusCode.Forbidden,(await developer.GetAsync(logPath)).StatusCode);
        var log = await admin.GetAsync(logPath);
        Assert.Equal("attachment",log.Content.Headers.ContentDisposition!.DispositionType);
        var text = await log.Content.ReadAsStringAsync();
        foreach(var value in new[]{Target,job.Id,"CORP","10054","SQLSTATE=08S01","HRESULT=80004005","Сохранено пользователей: 2"})
            Assert.Contains(value,text);
        foreach(var value in new[]{"secret-xyz","protected-example","Открытие резервного файла",platform})
            Assert.DoesNotContain(value,text);
        var other = store.CreateJob("refresh","admin",job.SourceKey,Target,job.Request with{TargetDomain=null});
        store.UpdateJob(other.Id,"Succeeded","OK");
        Assert.Equal(HttpStatusCode.NotFound,(await admin.GetAsync($"{PathPrefix}/{other.Id}/log")).StatusCode);
    }
}

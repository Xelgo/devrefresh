using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;

namespace DevRefresh;

internal sealed record OneCWorkerProcess(int Id,DateTime StartedAtUtc);
public sealed class OneCRecoveryException(string message):Exception(message);

public sealed class OneCDomainService(SettingsService settingsService,IDataProtectionProvider protection,
    IWebHostEnvironment environment,IConfiguration configuration,ILogger<OneCDomainService> logger)
{
    private readonly string folder=Path.Combine(Path.GetFullPath(configuration["DataDirectory"]??"App_Data",environment.ContentRootPath),"oneC-auth");
    private IDataProtector Protector=>protection.CreateProtector("DevRefresh.OneC.AuthRecovery.v1");

    internal async Task<RestoreOperationResult[]> Apply(SqlSettings sql,string[] domains,string target,string id,Action<string> progress,CancellationToken token,
        string? accessCode=null,Action<string>? log=null)
    {
        var settings=OneCConfiguration.Require(sql);
        var request=new OneCWorkerRequest(id,target,settingsService.ConnectionString(sql),settings,domains,Path.Combine(folder,id+".log"),
            accessCode,sql.PreviousDevPools?.Append(sql.Ras?.Pool??"dev").ToArray()??[sql.Ras?.Pool??"dev"]);
        Validate(request);
        foreach (var domain in domains) RestorePipelineRules.ValidateDomain(domain);
        await SaveJournal(request,token);
        try
        {
            progress("Операции после восстановления · Запуск расширения 1С");
            var written = await OneCDomainWorker.Execute(request, progress, token,log);
            DeleteJournal(request);
            log?.Invoke("Временные копии пользователей и журнал восстановления удалены.");
            return domains.Select((domain,index)=>new RestoreOperationResult(RestorePipelineRules.WindowsDomain,written[index],0,domain)).ToArray();
        }
        catch
        {
            log?.Invoke("Проверка и восстановление исходного списка пользователей после сбоя.");
            try { await Recover(request); }
            catch { log?.Invoke("Аварийное восстановление не завершено. Проверьте журнал службы."); throw; }
            log?.Invoke("Аварийная обработка завершена. При наличии снимка исходный список возвращён.");
            throw;
        }
    }

    private async Task SaveJournal(OneCWorkerRequest request,CancellationToken token)
    {
        Directory.CreateDirectory(folder);
        var journal=Path.Combine(folder,request.JobId+".protected");
        if(File.Exists(journal))throw new InputException("Для задания 1С уже существует незавершённое восстановление пользователей.");
        var input=JsonSerializer.Serialize(request);
        await File.WriteAllTextAsync(journal + ".tmp", Protector.Protect(input), token);
        File.Move(journal + ".tmp", journal);
    }

    internal async Task<int> PauseUsers(SqlSettings sql,string target,string id,Func<int,Task> wait,CancellationToken token)
    {
        var request=new OneCWorkerRequest(id,target,settingsService.ConnectionString(sql),
            sql.OneC ?? throw new InputException("Настройте кластер 1С."),[],Path.Combine(folder,id+".log"),
            DevPools:sql.PreviousDevPools?.Append(sql.Ras?.Pool??"dev").ToArray()??[sql.Ras?.Pool??"dev"]);
        Validate(request);
        var builder=new SqlConnectionStringBuilder(request.ConnectionString){InitialCatalog=target,Pooling=false};
        await using var db=new SqlConnection(builder.ConnectionString);
        await db.OpenAsync(token);
        if(await RestoreSql.Scalar<int>(db,
            "SELECT COUNT(*) FROM sys.tables WHERE name LIKE N'DevRefreshAuth[_]%'",token)!=0)
            throw new InputException("Найдена незавершённая копия пользователей. Повторная очистка запрещена.");
        await SaveJournal(request,token);
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var count=await OneCUserSnapshot.SaveAndClear(db,id,timeout.Token,requireUsers:true);
            await db.CloseAsync();
            await wait(count);
            return count;
        }
        finally
        {
            // Recovery has its own timeout, including on host shutdown and on the next startup.
            await Recover(request);
        }
    }

    public async Task RecoverPending()
    {
        if(!Directory.Exists(folder))return;
        foreach(var path in Directory.EnumerateFiles(folder,"*.protected"))
        {
            var id=Path.GetFileNameWithoutExtension(path);
            if(!Guid.TryParseExact(id,"N",out _))continue;
            var request=JsonSerializer.Deserialize<OneCWorkerRequest>(Protector.Unprotect(await File.ReadAllTextAsync(path)))
                ??throw new InputException("Не удалось прочитать журнал восстановления пользователей 1С.");
            Validate(request);
            if(request.JobId!=id)throw new InputException("Журнал восстановления 1С относится к другому заданию.");
            await Recover(request);
        }
    }

    private async Task Recover(OneCWorkerRequest request)
    {
        Validate(request);
        var builder=new SqlConnectionStringBuilder(request.ConnectionString){InitialCatalog="master",Pooling=false};
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            StopWorker(request);
            await using var master=new SqlConnection(builder.ConnectionString);await master.OpenAsync(timeout.Token);
            if(await RestoreSql.Scalar<int>(master,"SELECT COUNT(*) FROM sys.databases WHERE name="+RestoreSql.L(request.Database)+" AND state=6",timeout.Token)==1)
                await RestoreSql.Execute(master,$"ALTER DATABASE {RestoreSql.Q(request.Database)} SET ONLINE",timeout.Token);
            builder.InitialCatalog=request.Database;
            await using var db=new SqlConnection(builder.ConnectionString);await db.OpenAsync(timeout.Token);
            await OneCUserSnapshot.Restore(db,request.JobId,timeout.Token);
            await OneCUserSnapshot.Remove(db,request.JobId,timeout.Token);
            DeleteJournal(request);
        }
        catch(Exception error)
        {
            logger.LogError("Не удалось восстановить список пользователей 1С для задания {JobId}; журнал сохранён",request.JobId);
            try
            {
                using var offlineTimeout=new CancellationTokenSource(TimeSpan.FromSeconds(15));
                builder.InitialCatalog="master";
                await using var master=new SqlConnection(builder.ConnectionString);await master.OpenAsync(offlineTimeout.Token);
                await RestoreSql.Execute(master,$"ALTER DATABASE {RestoreSql.Q(request.Database)} SET OFFLINE WITH ROLLBACK IMMEDIATE",offlineTimeout.Token);
            }
            catch(Exception offlineError){logger.LogError("Не удалось закрыть SQL-базу после ошибки восстановления пользователей: {ErrorType}",offlineError.GetType().Name);}
            throw new OneCRecoveryException("Не удалось вернуть список пользователей 1С. База оставлена закрытой; журнал восстановления сохранён. Причина: "+error.GetType().Name);
        }
    }

    private void Validate(OneCWorkerRequest request)
    {
        if(!Guid.TryParseExact(request.JobId,"N",out _) || !request.HasValidDatabase()
            || (Path.GetFullPath(request.LogPath)!=Path.Combine(folder,request.JobId+".log")
                && Path.GetFullPath(request.LogPath)!=Path.Combine(folder,request.JobId+".epf")))
            throw new InputException("Некорректный журнал операции 1С.");
    }
    private void DeleteJournal(OneCWorkerRequest request)
    {
        foreach(var extension in new[]{"log","epf","pid","pid.tmp","protected"})
            try{File.Delete(Path.Combine(folder,request.JobId+"."+extension));}
            catch(Exception error)when(error is IOException or UnauthorizedAccessException)
            {logger.LogWarning("Не удалось удалить временный файл операции 1С {JobId}.{Extension}",request.JobId,extension);}
    }
    private void StopWorker(OneCWorkerRequest request)
    {
        var path=Path.ChangeExtension(request.LogPath,"pid");
        if(!File.Exists(path))return;
        var saved=JsonSerializer.Deserialize<OneCWorkerProcess>(File.ReadAllText(path));
        if(saved is null || saved.Id==Environment.ProcessId)return;
        try
        {
            using var process=Process.GetProcessById(saved.Id);
            if (process.StartTime.ToUniversalTime() != saved.StartedAtUtc) return;
            var executable = process.MainModule?.FileName;
            // An interrupted job from an earlier version may still have a DevRefresh worker.
            if (!string.Equals(executable, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(executable, Path.Combine(request.Settings.PlatformDirectory, "1cv8.exe"), StringComparison.OrdinalIgnoreCase))
                throw new InputException("Не удалось подтвердить путь процесса операции 1С.");
            process.Kill(entireProcessTree: true);
            if (!process.WaitForExit(10000)) throw new InputException("Не удалось остановить клиент 1С.");
        }
        catch(ArgumentException){}
        catch(InvalidOperationException){}
    }
}

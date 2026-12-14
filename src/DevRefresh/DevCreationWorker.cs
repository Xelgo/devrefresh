using Microsoft.Data.SqlClient;
using static DevRefresh.RestoreSql;

namespace DevRefresh;

public sealed class DevCreationWorker(Store store,DevCreation creation,DevRas ras,RestoreSql sql,IbcmdRestore ibcmd,
    RestorePipelineExecutor pipelines,IWebHostEnvironment environment,IConfiguration configuration,ILogger<DevCreationWorker> logger)
{
    private readonly string dataPath=Path.GetFullPath(configuration["DataDirectory"]??"App_Data",environment.ContentRootPath);
    private sealed record CleanupResult(string Status,string? Error,string[] Attempts)
    {
        public bool Clear => Status is "removed" or "absent" or "not_created";
    }

    internal async Task Run(WorkflowJob job,WorkflowRunTiming timing,CancellationToken token)
    {
        var plan=job.Request.Creation!;
        var settings=job.Request.Settings;
        var endpoint=DevRas.Require(settings);
        var stage=DevCreation.StageName(job.Id);
        var marker=DevCreation.RegistrationMarker(job.Id);
        var state=new DevCreationResource();
        SqlConnection? master=null;
        var step="Проверка условий создания";
        void Progress(string value)
        {
            step=value;
            timing.ChangeStage(value);
            store.UpdateJob(job.Id,"Running",value);
        }
        void Record(DevCreationResource next)
        {
            store.SaveCreationResource(job.Id,next);
            state=next;
        }
        try
        {
            Progress(step);
            var cluster=await creation.ValidateExecution(job,token);
            master=await sql.Open(settings,token:token);
            if(!await DatabaseCopy.TryRefreshLock(master,plan.Database,"Exclusive",token))
                throw new InputException("Другое задание уже работает с этим именем базы.");
            if(await Identity(master,plan.Database,token) is not null || await Identity(master,stage,token) is not null)
                throw new InputException("[database_already_exists] Имя SQL-базы занято.");

            Progress("Подготовка новой SQL-базы");
            await Populate(job,stage,()=>Record(state with{StageAttempted=true}),Progress,token);
            var id=await Identity(master,stage,token)
                ??throw new InputException("После создания не найдена новая SQL-база.");
            Record(state with{SqlId=id});
            await Execute(master,$"ALTER DATABASE {Q(stage)} SET RECOVERY SIMPLE;",token);
            await Execute(master,$"ALTER DATABASE {Q(stage)} SET RESTRICTED_USER WITH NO_WAIT;",token);
            RestoreOperationResult[] operations=[];
            if(plan.Pipeline is {Operations.Length:>0} pipeline)
            {
                Progress("Подключение служебной ИБ для обработки");
                var code=Guid.NewGuid().ToString("N");
                Record(state with{PrivateRegistrationAttempted=true});
                await ras.Register(settings,endpoint,stage,stage,marker,token);
                var temporary=await FindRegistration(settings,endpoint,stage,marker,token)
                    ??throw new InputException("Служебная ИБ не зарегистрирована.");
                await ras.LockSessions(settings,endpoint,temporary.Id,code,token);
                operations=await pipelines.Apply(settings,pipeline,stage,job.Id,Progress,token,code);
                Progress("Снятие служебной регистрации");
                await ras.Drop(settings,endpoint,temporary.Id,false,token);
                if(await FindRegistration(settings,endpoint,stage,marker,token) is not null)
                    throw new InputException("Служебная регистрация осталась в кластере 1С.");
            }
            await using(var restored=await sql.Open(settings,stage,token))
            {
                Progress("Проверка новой SQL-базы");
                if(plan.Mode is "full" or "shrink" or "developer_copy")
                    await Execute(restored,"EXEC sys.sp_dropextendedproperty @name=N'DevRefresh.Resource';",token);
                await WorkflowService.CheckDeveloperCopy(restored,stage,settings,Progress,token);
            }

            Progress("Публикация новой базы");
            await creation.ValidateExecution(job,token);
            if(await Identity(master,plan.Database,token) is not null ||
                (await ras.Databases(settings,endpoint,token)).Any(x=>Equal(x.Name,plan.Database)))
                throw new InputException("[database_already_exists] Имя занято перед публикацией.");
            await Execute(master,$"ALTER DATABASE {Q(stage)} MODIFY NAME={Q(plan.Database)};",token);
            await Execute(master,$"ALTER DATABASE {Q(plan.Database)} SET MULTI_USER WITH NO_WAIT;",token);
            Record(state with{PublicRegistrationAttempted=true});
            await ras.Register(settings,endpoint,plan.Database,plan.Database,marker,token);
            var registration=await FindRegistration(settings,endpoint,plan.Database,marker,token)
                ??throw new InputException("Не удалось подтвердить регистрацию ИБ.");
            var result=new { plan.Database,plan.Owner,plan.Pool,plan.Mode,plan.Source,plan.SourceDatabase,
                Cluster=cluster.Address,InfobaseId=registration.Id,ScheduledJobsDenied=true,PostRestoreOperations=operations,
                ConnectionString=$"Srvr=\"{cluster.Address}\";Ref=\"{plan.Database}\";" };
            store.UpdateJob(job.Id,"Succeeded","База создана",result,executionReport:timing.Finish());
            Record(state with{Completed=true});
            store.Audit(job.Actor,DevCreationPlan.Kind+".completed",$"База {plan.Database}, владелец {plan.Owner}, задание {job.Id}.");
        }
        catch(Exception error)
        {
            if(store.GetJob(job.Id)?.Status=="Succeeded")
            {
                logger.LogWarning("База создана, но не удалось завершить запись журнала задания {JobId}.",job.Id);
                return;
            }
            var failed=state with{FailureStage=step,CreationError=Message(error)};
            if(failed.StageAttempted)Record(failed);
            if(master is not null){await master.DisposeAsync();master=null;}
            await Fail(job,failed,timing);
        }
        finally
        {
            if(master is not null)await master.DisposeAsync();
        }
    }

    internal async Task Recover()
    {
        foreach(var job in store.ActiveCreations().Where(x=>x.Status=="Running"))
        {
            var state=store.ReadCreationResource(job.Id)??new();
            await Fail(job,state with{FailureStage=state.FailureStage??job.Stage,
                CreationError=state.CreationError??"Служба перезапустилась во время создания базы."},null);
        }
    }

    private async Task Populate(WorkflowJob job,string stage,Action markAttempt,Action<string> progress,CancellationToken token)
    {
        var plan=job.Request.Creation!;
        var settings=job.Request.Settings;
        if(plan.Mode is "empty" or "dt")
        {
            var dt=plan.Mode=="empty" ? DtRestoreConfiguration.Empty with
                { IbcmdDirectory=DevRas.Bin(settings,DevRas.Require(settings)),TimeoutMinutes=10 } :
                settings.DtRestore! with{SqlUsername="",ProtectedSqlPassword=""};
            var root=string.IsNullOrEmpty(dt.WorkingDirectory)?Path.Combine(dataPath,"ibcmd"):dt.WorkingDirectory;
            var work=Path.Combine(root,"dt-"+job.Id);
            if(Directory.Exists(work))throw new InputException("Рабочий каталог IBCMD уже существует.");
            string? archive=plan.Mode=="dt"?Path.Combine(dt.BackupDirectory,plan.Source!.Name):null;
            await using var source=archive is null?null:OpenDt(archive,plan.Source!);
            var createSettings=settings with{DtRestore=dt};
            var version=await ibcmd.Probe(createSettings,token);
            var launch=ibcmd.Prepare(createSettings,stage,archive,work,version,job.Id);
            await ibcmd.CheckCreatePermission(createSettings,launch,token);
            Directory.CreateDirectory(work);
            try
            {
                progress(archive is null?"Создание пустой ИБ через IBCMD":"Загрузка .dt через IBCMD");
                markAttempt();
                await ibcmd.Execute(launch,token);
            }
            finally { IbcmdWorkspaceCleanup.TryDelete(root,job.Id,logger); }
            return;
        }
        const string restoreStage="Восстановление новой базы под служебным именем";
        if(plan.Mode=="developer_copy")
        {
            var paths=DatabaseCopy.BackupDirectories(settings)??throw new InputException("Не настроен каталог временных копий.");
            var filename=DatabaseCopy.BackupName(job.Id);
            var appPath=Path.Combine(paths.AppDirectory,filename);
            if(File.Exists(appPath))throw new InputException("Временная копия задания уже существует.");
            var copyJob=job with{ResourceName=filename};
            var copySettings=settings with{BackupDirectory=paths.AppDirectory,SqlBackupDirectory=paths.SqlDirectory};
            await using var owner=await sql.Open(settings,token:token);
            if(!await DatabaseCopy.TryRefreshLock(owner,plan.SourceDatabase!,"Shared",token))
                throw new InputException("База-источник сейчас обновляется.");
            store.RegisterCopyBackup(job.Id,filename,settings,"Копирование базы-источника");
            try
            {
                progress("Копирование базы-источника");
                await DatabaseCopy.CreateBackup(owner,copyJob,plan.SourceDatabase!,Path.Combine(paths.SqlDirectory,filename),progress,logger,token);
                using var backup=sql.OpenBackupSource(copySettings,filename,token);
                await sql.Restore(settings,stage,backup.SqlPath,job.Id,false,token,
                    progress:progress,replacing:markAttempt,restoreStage:restoreStage);
            }
            finally
            {
                try{DatabaseCopy.DeleteBackup(copyJob);store.ClearResource(job.Id);}
                catch(Exception error) when(error is IOException or UnauthorizedAccessException)
                { logger.LogWarning("Не удалось удалить временный .bak задания {JobId}: {Error}",job.Id,error.Message); }
            }
            return;
        }
        var backupSettings=plan.Mode=="shrink" ? settings with
        { BackupDirectory=settings.ShrinkBackupDirectory,SqlBackupDirectory=settings.SqlShrinkBackupDirectory } : settings;
        using var archiveBak=sql.OpenBackupSource(backupSettings,plan.Source!.Name,token);
        CheckFile(Path.Combine(backupSettings.BackupDirectory,plan.Source.Name),plan.Source);
        await sql.Restore(settings,stage,archiveBak.SqlPath,job.Id,false,token,
            progress:progress,replacing:markAttempt,restoreStage:restoreStage);
    }

    private async Task Fail(WorkflowJob job,DevCreationResource state,WorkflowRunTiming? timing)
    {
        var reason=state.CreationError??"Создание базы прервано.";
        var failedAt=state.FailureStage??job.Stage;
        store.UpdateJob(job.Id,"Running","Очистка после ошибки создания",error:reason);
        var (cluster,database)=await Cleanup(job,state);
        var result=new { CreationError=new{Stage=failedAt,Message=reason},Cleanup=new{Cluster=cluster,Sql=database},
            Code=cluster.Clear && database.Clear?"creation_failed":"cleanup_incomplete" };
        store.UpdateJob(job.Id,"Failed",cluster.Clear && database.Clear?"Создание не выполнено":"Создание не выполнено · очистка не завершена",
            result,error:reason,executionReport:timing?.Finish());
        if(cluster.Clear && database.Clear)store.SaveCreationResource(job.Id,null);
        store.Audit(job.Actor,DevCreationPlan.Kind+".failed",$"Задание {job.Id}: {reason}. Кластер: {cluster.Status} {cluster.Error}. SQL: {database.Status} {database.Error}.");
    }

    private async Task<(CleanupResult Cluster,CleanupResult Database)> Cleanup(WorkflowJob job,DevCreationResource state)
    {
        var skipped=new CleanupResult("not_created",null,[]);
        if(!state.StageAttempted)return (skipped,skipped);
        var settings=job.Request.Settings;
        var endpoint=DevRas.Require(settings);
        var stage=DevCreation.StageName(job.Id);
        var target=job.Target!;
        var marker=DevCreation.RegistrationMarker(job.Id);
        var clusterAttempts=new List<string>();
        var sqlAttempts=new List<string>();
        var tryCluster=state.PrivateRegistrationAttempted||state.PublicRegistrationAttempted;
        var sawRegistration=false;
        var sawDatabase=false;
        async Task<DevRasBase[]> Find(CancellationToken token) => (await ras.Databases(settings,endpoint,token))
            .Where(x=>x.Description==marker && (Equal(x.Name,stage)||Equal(x.Name,target))).ToArray();

        if(tryCluster)
        {
            using var clusterDeadline=new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var token=clusterDeadline.Token;
            try
            {
                foreach(var found in await Find(token))
                {
                    sawRegistration=true;
                    var linked=Equal(found.Name,stage)?stage:target;
                    try
                    {
                        await using var master=await sql.Open(settings,token:token);
                        if(!await DatabaseCopy.TryRefreshLock(master,target,"Exclusive",token) ||
                            !Owned(await Identity(master,linked,token),linked,stage,state) ||
                            !await ras.PointsTo(settings,endpoint,found.Id,linked,token))continue;
                        sawDatabase=true;
                        await ras.Drop(settings,endpoint,found.Id,true,token);
                        clusterAttempts.Add("Вызвана общая команда удаления ИБ и SQL-базы.");
                    }
                    catch(Exception error){clusterAttempts.Add("Общая команда: "+Message(error));}
                }
                foreach(var found in await Find(token))
                {
                    sawRegistration=true;
                    try { await ras.Drop(settings,endpoint,found.Id,false,token);clusterAttempts.Add("Удалена регистрация ИБ."); }
                    catch(Exception error){clusterAttempts.Add("Снятие регистрации: "+Message(error));}
                }
            }
            catch(Exception error){clusterAttempts.Add(Message(error));}
        }

        CleanupResult sqlResult;
        try
        {
            using var sqlDeadline=new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var token=sqlDeadline.Token;
            await using var master=await sql.Open(settings,token:token);
            if(!await DatabaseCopy.TryRefreshLock(master,target,"Exclusive",token))
                throw new InputException("Не удалось получить блокировку SQL-базы для очистки.");
            var uncertain=false;
            foreach(var name in new[]{stage,target})
            {
                var identity=await Identity(master,name,token);
                if(identity is null)continue;
                if(!Owned(identity,name,stage,state))
                {
                    if(Equal(name,stage) || state.PublicRegistrationAttempted)
                    {
                        uncertain=true;
                        sqlAttempts.Add($"Принадлежность SQL-базы {name} заданию не подтверждена.");
                    }
                    continue;
                }
                sawDatabase=true;
                try
                {
                    await Execute(master,$"""
                        IF EXISTS (SELECT 1 FROM sys.databases WHERE name={L(name)} AND state=0)
                            ALTER DATABASE {Q(name)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                        DROP DATABASE {Q(name)};
                        """,token);
                    sqlAttempts.Add($"Удалена SQL-база {name}.");
                }
                catch(Exception error)
                {
                    sqlAttempts.Add(Message(error));
                    if(Owned(await Identity(master,name,token),name,stage,state))
                    {
                        try { await Execute(master,$"ALTER DATABASE {Q(name)} SET OFFLINE WITH ROLLBACK IMMEDIATE;",token); }
                        catch(Exception closeError){sqlAttempts.Add("Закрытие доступа: "+Message(closeError));}
                    }
                }
            }
            var stageLeft=await Identity(master,stage,token);
            var targetLeft=await Identity(master,target,token);
            sqlResult=uncertain || stageLeft is not null || Owned(targetLeft,target,stage,state) ?
                new("error",sqlAttempts.LastOrDefault()??"SQL-база осталась на сервере.",[..sqlAttempts]) :
                new(sawDatabase?"removed":"absent",null,[..sqlAttempts]);
        }
        catch(Exception error){sqlResult=new("unverified",Message(error),[..sqlAttempts]);}

        var clusterResult=skipped;
        if(tryCluster)
        {
            using var verifyDeadline=new CancellationTokenSource(TimeSpan.FromSeconds(45));
            try
            {
                clusterResult=(await Find(verifyDeadline.Token)).Length>0 ? new("error",clusterAttempts.LastOrDefault()??"Регистрация осталась в кластере.",[..clusterAttempts]) :
                    new(sawRegistration?"removed":"absent",null,[..clusterAttempts]);
            }
            catch(Exception error){clusterResult=new("unverified",Message(error),[..clusterAttempts]);}
        }
        return (clusterResult,sqlResult);
    }

    private async Task<DevRasBase?> FindRegistration(SqlSettings settings,DevRasSettings endpoint,string name,string marker,CancellationToken token)
        => (await ras.Databases(settings,endpoint,token)).SingleOrDefault(x=>Equal(x.Name,name) && x.Description==marker);

    private static Task<string?> Identity(SqlConnection connection,string name,CancellationToken token) =>
        Scalar<string?>(connection,$"""
            SELECT CONCAT(d.database_id,N'|',f.physical_name) FROM sys.databases d
            JOIN sys.master_files f ON f.database_id=d.database_id AND f.file_id=1
            WHERE d.name={L(name)} AND d.database_id>4 AND d.source_database_id IS NULL
            """,token);

    private static bool Owned(string? identity,string name,string stage,DevCreationResource state)
    {
        if(identity is null)return false;
        if(state.SqlId is not null)return Equal(identity,state.SqlId);
        if(!Equal(name,stage))return false;
        var path=identity[(identity.IndexOf('|')+1)..].Replace('\\','/');
        var file=path[(path.LastIndexOf('/')+1)..];
        return file.StartsWith(stage+".",StringComparison.OrdinalIgnoreCase) ||
            file.StartsWith(stage+"_",StringComparison.OrdinalIgnoreCase);
    }

    private static bool Equal(string? first,string? second)=>string.Equals(first,second,StringComparison.OrdinalIgnoreCase);
    private static string Message(Exception error)
    {
        var message=error switch
        {
            OperationCanceledException=>"Операция прервана или истёк таймаут.",
            InputException input=>input.UserMessage,
            _=>error.Message
        };
        return message[..Math.Min(message.Length,1500)];
    }
    private static FileStream OpenDt(string path,BackupFile source)
    {
        CheckFile(path,source);
        return File.Open(path,FileMode.Open,FileAccess.Read,FileShare.Read);
    }
    private static void CheckFile(string path,BackupFile source)
    {
        var info=new FileInfo(path);
        if(!info.Exists || info.Length!=source.Size || info.LastWriteTimeUtc!=source.ModifiedAt.UtcDateTime ||
            (info.Attributes&FileAttributes.ReparsePoint)!=0)
            throw new InputException("[plan_changed] Архив изменился или исчез.");
    }
}

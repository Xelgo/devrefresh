namespace DevRefresh;

public sealed partial class WorkflowService
{
    private async Task<RunResult> RunDt(WorkflowJob job,WorkflowRunTiming timing,Action<string> progress,CancellationToken token)
    {
        if(job.Kind!="refresh" || job.Target is not {} target || Rules.ParseDatabase(target,job.Request.Settings)?.SourceKey!=job.SourceKey ||
            job.Request.Shrink || job.Request.SourceDatabase is not null || !Guid.TryParseExact(job.Id,"N",out _))
            throw new InputException("Некорректное задание загрузки .dt.");
        var settings=store.GetSettings()??throw new InputException("Не настроено подключение.");
        if(!string.Equals(settings.Server,job.Request.Settings.Server,StringComparison.OrdinalIgnoreCase))
            throw new InputException("SQL Server изменился после постановки задания. Запустите актуализацию заново.");
        progress("Подбор архива .dt");
        var type=store.GetBackupAliases().GetValueOrDefault(job.SourceKey,job.SourceKey);
        var backup=job.Request.Selection is null?DtRestoreConfiguration.RequireLatest(settings,type):
            DtRestoreConfiguration.Scan(settings).Files.SingleOrDefault(x=>x.Name==job.Request.BackupName&&x.SourceKey==type)
                ??throw new InputException("Выбранный .dt-архив больше недоступен.");
        if(job.Request.Selection is null)job=job with{Request=job.Request with{Pipeline=store.GetRestorePipeline(settings.Server,backup.SourceKey,"dt")}};
        pipelineExecutor.Validate(settings,job.Request.Pipeline);
        var dt=settings.DtRestore!;var archive=Path.Combine(dt.BackupDirectory,backup.Name);
        var info=new FileInfo(archive);
        if(!info.Exists || info.Length==0 || (info.Attributes&FileAttributes.ReparsePoint)!=0)
            throw new InputException("Архив .dt недоступен, пуст или является ссылкой.");
        using var source=File.Open(archive,FileMode.Open,FileAccess.Read,FileShare.Read);
        progress("Проверка IBCMD и прав создания SQL-базы");
        var version=await ibcmd.Probe(settings,token);
        var root=dt.WorkingDirectory.Length>0?dt.WorkingDirectory:Path.Combine(dataPath,"ibcmd");
        var work=Path.Combine(root,"dt-"+job.Id);
        if(Directory.Exists(work))throw new InputException("Рабочий каталог этого задания IBCMD уже существует. Создайте новое задание.");
        var stage=DevCreation.StageName(job.Id);
        var launch=ibcmd.Prepare(settings,job.Id,archive,work);
        await ibcmd.CheckCreatePermission(settings,launch,token);
        Directory.CreateDirectory(work);
        progress("Проверка базы назначения и соединений");
        await using var owner=await sql.Open(settings,token:token);
        if(!await DatabaseCopy.TryRefreshLock(owner,target,"Exclusive",token))
            throw new InputException("База уже обновляется или используется как источник копирования.");
        if(await RestoreSql.Scalar<int>(owner,$"SELECT COUNT(*) FROM sys.databases WHERE name={RestoreSql.L(stage)}",token)!=0)
            throw new InputException("Служебное имя SQL-базы занято. Целевая база не удалена.");
        if(await RestoreSql.Scalar<int>(owner,$"SELECT COUNT(*) FROM sys.databases WHERE name={RestoreSql.L(target)} AND database_id>4 AND source_database_id IS NULL AND state=0",token)!=1)
            throw new InputException("База назначения не существует, недоступна или является снимком.");
        if(!job.Request.ConfirmDisconnect && await sql.Sessions(settings,target,token)>0)
            throw new InputException("В базе есть соединения. Подтвердите их завершение.");
        var reopen=false;var dropped=false;var holdClosed=false;
        try
        {
            progress("Удаление целевой SQL-базы перед созданием из .dt");
            if(job.Request.Selection is {} selection)McpPlans.ValidateSelection(store,configuration,target,selection);
            reopen=true;
            await RestoreSql.Execute(owner,$"ALTER DATABASE {RestoreSql.Q(target)} SET SINGLE_USER"+
                (job.Request.ConfirmDisconnect?" WITH ROLLBACK IMMEDIATE":" WITH NO_WAIT")+
                $"; DROP DATABASE {RestoreSql.Q(target)};",token);
            dropped=true;
            reopen=false;
            const string loading="Загрузка .dt через IBCMD под служебным именем";
            progress(loading);
            store.RegisterJobResource(job.Id,stage,settings,loading);
            try
            {
                await ibcmd.Execute(launch,token);
                progress("Переименование загруженной SQL-базы");
                // MODIFY NAME fails if another database has claimed the target. Never drop it.
                await RestoreSql.Execute(owner,$"ALTER DATABASE {RestoreSql.Q(stage)} MODIFY NAME={RestoreSql.Q(target)};",token);
                reopen=true;
            }
            catch
            {
                // Cleanup uses its own deadline even when the caller cancelled the restore.
                try { await CleanupStage(job with {ResourceName=stage,Request=job.Request with {Settings=settings}}); }
                catch(Exception cleanupError)
                {
                    logger.LogWarning(cleanupError,"Отложена очистка SQL-базы {Stage} задания {JobId}",stage,job.Id);
                }
                throw;
            }
            store.ClearResource(job.Id);
            await OpenDeveloperAccess(owner,target,job.Request.ConfirmDisconnect,token);
            RestoreOperationResult[] operations;
            await using(var restored=await sql.Open(settings,target,token))
            {
                await CaptureDeveloperSize(restored,target,"После создания из .dt",timing,progress,token);
            }
            operations=await pipelineExecutor.Apply(settings,job.Request.Pipeline,target,job.Id,progress,token);
            await using(var restored=await sql.Open(settings,target,token))await CheckDeveloperCopy(restored,target,settings,progress,token);
            progress("Удаление временных файлов IBCMD");
            var workingDirectoryCleaned=IbcmdWorkspaceCleanup.TryDelete(root,job.Id,logger);
            var result=new {Database=target,Backup=backup.Name,RestoreMode="dt",DtDataDate=backup.BackupDate,
                IbcmdVersion=version.ToString(),Shrink=false,PersonalDataProcessed=false,
                SqlCheck=settings.RunDbccCheckDb?"passed":"skipped",TotalRows=0,PostRestoreOperations=operations,
                IbcmdWorkingDirectoryCleaned=workingDirectoryCleaned};
            store.MarkDatabaseReady(job.Id,result);return new(result);
        }
        catch(OneCRecoveryException){holdClosed=true;throw;}
        catch(InputException error) when(dropped)
        {
            throw new InputException("Прежняя SQL-база удалена. Создание или обработка новой базы не завершены: "+error.Message);
        }
        finally
        {
            if(reopen && !holdClosed)
            {
                using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try
                {
                    if(await RestoreSql.Scalar<int>(owner,$"SELECT COUNT(*) FROM sys.databases WHERE name={RestoreSql.L(target)} AND state=0",timeout.Token)==1)
                        await OpenDeveloperAccess(owner,target,job.Request.ConfirmDisconnect,timeout.Token);
                }
                catch(Exception error){logger.LogWarning(error,"Cannot reopen target after DT create job {JobId}",job.Id);}
            }
        }
    }
}

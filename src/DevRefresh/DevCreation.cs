using System.Security.Principal;

namespace DevRefresh;

public sealed record DevCreateInput(string DatabaseType,string? Suffix,string? Mode,string? SourceDatabase,string? Owner);
public sealed record DevCreateStart(string PlanId,bool ConfirmCreate,string RequestId);
public sealed record DevOwnerInput(string Database,string Owner);
public sealed record DevCreationPlan(string Id,string Type,string Owner,string Login,string Pool,string Database,string Mode,
    BackupFile? Source,string? SourceDatabase,RestorePipeline? Pipeline,string ConfigurationHash,DateTimeOffset ExpiresAt)
{
    public const string Kind="create-dev-database";
    public object Public(SqlSettings settings,DevRasCluster cluster,string[] occupied) => new
    {
        Status="ready",PlanId=Id,Type,Owner,Login,Pool,Database,Mode,Source,SourceDatabase,ExpiresAt,
        SqlServer=settings.Server,Cluster=cluster.Address,Operations=Pipeline?.Operations??[],
        Quota=new{ Used=occupied.Length,Limit=3,Databases=occupied },ScheduledJobsDenied=true,
        DiskSpaceCheck="not_implemented"
    };
}
internal sealed record DevCreationResource(string? SqlId=null,bool StageAttempted=false,
    bool PrivateRegistrationAttempted=false,bool PublicRegistrationAttempted=false,bool Completed=false,
    string? CreationError=null,string? FailureStage=null);

public interface IDevDirectory
{
    bool Exists(string account);
}
public sealed class WindowsDevDirectory : IDevDirectory
{
    public bool Exists(string account)
    {
        if(!OperatingSystem.IsWindows())return false;
        try
        {
            var sid=(SecurityIdentifier)new NTAccount(account).Translate(typeof(SecurityIdentifier));
            return sid.IsAccountSid();
        }
        catch(IdentityNotMappedException){return false;}
    }
}

public sealed class DevCreation(Store store,ISqlGateway gateway,IDevRasInventory ras,IDevDirectory directory,
    RestorePipelineExecutor pipelines,IConfiguration configuration)
{
    private readonly SemaphoreSlim submitGate=new(1,1);
    private static readonly StringComparer Names=StringComparer.OrdinalIgnoreCase;
    private sealed record Context(SqlSettings Settings,DevRasSettings Ras,DevRasCluster Cluster,
        IReadOnlyList<SqlDatabaseInfo> Sql,DevRasBase[] Registrations,string[] Types,BackupFile[] Full,BackupFile[] Dt);
    private sealed record Quota(string[] Databases,string[] Ambiguous);

    internal static string StageName(string id) => "DevRefreshStage_"+id;
    internal static string RegistrationMarker(string id) => "DevRefresh:"+id;

    public async Task<object> Types(CancellationToken token)
    {
        var context=await Load(token);
        return new { context.Types,Pool=context.Ras.Pool };
    }

    public async Task<object> Options(string type,string? owner,AppUser user,CancellationToken token)
    {
        var context=await Load(token);
        type=RequireType(context,type);
        owner=ResolveOwner(user,owner);
        var quota=ReadQuota(context,type,owner);
        var modes=new[] {"empty","shrink","full","dt","developer_copy"}.Select(mode=>
        {
            if(mode=="empty")
            {
                var available=File.Exists(Path.Combine(DevRas.Bin(context.Settings,context.Ras),"ibcmd.exe"));
                return new { Mode=mode,Available=available,Backup=(BackupFile?)null,Reason=available?null:"В папке платформы нет ibcmd.exe." };
            }
            if(mode=="developer_copy")
            {
                var available=CopySources(context,type).Length>0;
                return new { Mode=mode,Available=available,Backup=(BackupFile?)null,Reason=available?null:"Подходящие Dev-базы или каталог временных копий недоступны." };
            }
            var backup=Backup(context,type,mode);
            return new { Mode=mode,Available=backup is not null,Backup=backup,Reason=backup is null?"Для выбранного типа нет доступного архива.":null };
        }).ToArray();
        return new { Type=type,Owner=owner,Login=Rules.OwnerFromIdentity(owner),Pool=context.Ras.Pool,Modes=modes,
            Sources=CopySources(context,type).Select(x=>new{x.Name,x.SizeBytes}),
            Quota=new{Used=quota.Databases.Length,Limit=3,quota.Databases,quota.Ambiguous} };
    }

    public async Task<object> Prepare(DevCreateInput input,AppUser user,string principal,CancellationToken token)
    {
        var context=await Load(token);
        if(string.IsNullOrWhiteSpace(input.DatabaseType))return new { Status="type_required",context.Types };
        var type=RequireType(context,input.DatabaseType);
        var owner=ResolveOwner(user,input.Owner);
        var login=Rules.OwnerFromIdentity(owner)!;
        var name=BuildName(type,context.Ras.Pool,login,input.Suffix);
        ValidateName(context.Settings,name,type,context.Ras.Pool);
        CheckNameAvailable(context,name);
        var quota=CheckQuota(context,type,owner);
        if(string.IsNullOrEmpty(input.Mode))return new { Status="mode_required",Database=name,Modes=await Options(type,input.Owner,user,token) };
        var mode=input.Mode;
        if(mode is not ("empty" or "full" or "shrink" or "dt" or "developer_copy"))
            throw new InputException("Выберите пустую базу или существующий источник восстановления.");
        string? sourceDatabase=null;
        BackupFile? source=null;
        if(mode=="developer_copy")
        {
            var sources=CopySources(context,type);
            if(string.IsNullOrWhiteSpace(input.SourceDatabase))
                return new { Status="source_required",Database=name,Sources=sources.Select(x=>new{x.Name,x.SizeBytes}) };
            sourceDatabase=sources.FirstOrDefault(x=>Names.Equals(x.Name,input.SourceDatabase))?.Name
                ??throw new InputException("[source_unavailable] Выбранная Dev-база недоступна.");
        }
        else if(mode=="empty")
        {
            if(!File.Exists(Path.Combine(DevRas.Bin(context.Settings,context.Ras),"ibcmd.exe")))
                throw new InputException("[source_unavailable] В папке платформы не найден ibcmd.exe.");
        }
        else source=Backup(context,type,mode)??throw new InputException("[source_unavailable] Выбранный архив недоступен.");
        var pipeline=Pipeline(context.Settings,type,mode);
        if(pipeline is { Operations.Length:>0 } &&
            !Names.Equals(context.Settings.OneC?.ClusterAddress?.Replace(":1541","",StringComparison.Ordinal),context.Cluster.Address))
            throw new InputException("Адрес кластера в настройках операций 1С должен совпадать с выбранным через RAS кластером.");
        pipelines.Validate(context.Settings,pipeline);
        var plan=new DevCreationPlan(Guid.NewGuid().ToString("N"),type,owner,login,context.Ras.Pool,name,mode,source,sourceDatabase,
            pipeline,ConfigurationHash(context.Settings,type,pipeline),DateTimeOffset.UtcNow.AddMinutes(5));
        store.SaveCreationPlan(plan,principal);
        return plan.Public(context.Settings,context.Cluster,quota.Databases);
    }

    public async Task<WorkflowJob> Start(DevCreateStart input,AppUser user,string principal,CancellationToken token)
    {
        await submitGate.WaitAsync(token);
        try
        {
            var (plan,existing)=store.ReadCreationPlan(input.PlanId,principal);
            var owner=ResolveOwner(user,Names.Equals(plan.Owner,user.Name)?null:plan.Owner);
            if(!Names.Equals(owner,plan.Owner))throw new InputException("[owner_not_allowed] Владелец плана изменился.");
            if(existing is not null)return store.GetJob(existing)!;
            if(!input.ConfirmCreate)throw new InputException("Подтвердите создание указанной базы.");
            if(!Guid.TryParse(input.RequestId,out var request))throw new InputException("Для запуска требуется UUID запроса.");
            if(plan.ExpiresAt<=DateTimeOffset.UtcNow)throw new InputException("[plan_expired] Подготовьте новый план создания.");
            var context=await Load(token);
            Validate(context,plan);
            CheckNameAvailable(context,plan.Database);
            CheckQuota(context,plan.Type,plan.Owner);
            return store.QueueCreation(user,context.Settings,plan,principal,request.ToString("D"));
        }
        finally { submitGate.Release(); }
    }

    internal async Task<DevRasCluster> ValidateExecution(WorkflowJob job,CancellationToken token)
    {
        var plan=job.Request.Creation!;
        var localAdmin=store.GetAdmin();
        var actor=localAdmin?.Username==job.Actor ? new AppUser(job.Actor,"local",true,null) :
            new AppUser(job.Actor,"domain",store.GetWindowsAdmins().Contains(job.Actor,Names),Rules.OwnerFromIdentity(job.Actor));
        if(actor.Kind=="domain" && !store.GetWindowsAccess(configuration).Enabled)
            throw new InputException("[owner_not_allowed] Доменный доступ отключён.");
        ResolveOwner(actor,Names.Equals(actor.Name,plan.Owner)?null:plan.Owner);
        var context=await Load(token);
        Validate(context,plan);
        CheckNameAvailable(context,plan.Database,job.Id);
        CheckQuota(context,plan.Type,plan.Owner,job.Id);
        return context.Cluster;
    }

    public async Task AssignOwner(DevOwnerInput input,AppUser actor,CancellationToken token)
    {
        if(!actor.IsAdmin)throw new InputException("[owner_not_allowed] Требуются права администратора.");
        var context=await Load(token);
        var owner=ResolveOwner(actor,input.Owner);
        if(Rules.ParseDatabase(input.Database,context.Settings) is not {IsTestContour:false} ||
            !(context.Sql.Any(x=>!x.IsSnapshot && Names.Equals(x.Name,input.Database)) ||
              context.Registrations.Any(x=>Names.Equals(x.Name,input.Database))))
            throw new InputException("Dev-база не найдена.");
        if(store.CreationHistory().Any(x=>x.Status=="Succeeded" && Names.Equals(x.Target,input.Database) &&
            context.Registrations.Any(ib=>Names.Equals(ib.Name,input.Database) && ib.Description==RegistrationMarker(x.Id))))
            throw new InputException("Владелец созданной DevRefresh базы уже известен.");
        store.SaveCreationOwner(context.Settings.Server,input.Database,owner,actor.Name);
    }

    internal static string BuildName(string type,string pool,string login,string? suffix)
    {
        suffix=(suffix??"").Trim().ToLowerInvariant();
        if(suffix.Length>0 && !Rules.IsNameKey(suffix))
            throw new InputException("[invalid_database_name] Введите суффикс без начального разделителя, латиницей, цифрами и подчёркиваниями.");
        var name=$"{type}_{pool}_{login}"+(suffix.Length==0?"":$"_{suffix}");
        if(name.Length>128 || !Rules.IsNameKey(name))
            throw new InputException("[invalid_database_name] Полное имя базы не должно превышать 128 символов.");
        return name;
    }

    private async Task<Context> Load(CancellationToken token)
    {
        var settings=store.GetSettings()??throw new InputException("[ras_not_configured] Настройте Dev SQL Server и RAS.");
        var endpoint=DevRas.Require(settings);
        var sql=await gateway.List(settings,token);
        var clusters=await ras.Clusters(settings,endpoint,token);
        var cluster=clusters.SingleOrDefault(x=>x.Id==endpoint.Cluster)
            ??throw new InputException("[ras_not_configured] Выбранный кластер не найден через RAS.");
        var bases=await ras.Databases(settings,endpoint,token);
        var full=BackupCatalog.Scan(settings.BackupDirectory).Files;
        var dt=DtRestoreConfiguration.Scan(settings).Files;
        var aliases=store.GetBackupAliases();
        var devTypes=sql.Where(x=>!x.IsSnapshot).Select(x=>x.Name).Concat(bases.Select(x=>x.Name))
            .Select(x=>Rules.ParseDatabase(x,settings)).Where(x=>x is {IsTestContour:false}).Select(x=>x!.SourceKey);
        var types=devTypes.Concat(aliases.Keys).Concat(store.GetProfiles().Select(x=>x.SourceKey))
            .Concat(store.GetShrinkSchedules().Select(x=>x.SourceKey))
            .Concat(full.Concat(dt).Select(x=>x.SourceKey).Where(x=>!aliases.Values.Contains(x)||aliases.ContainsKey(x)))
            .Distinct().Order(StringComparer.Ordinal).ToArray();
        return new(settings,endpoint,cluster,sql,bases,types,full,dt);
    }

    private static string RequireType(Context context,string input)
    {
        var type=WorkflowRules.Source(input);
        return context.Types.Contains(type)?type:throw new InputException("Выберите существующий тип базы.");
    }

    private string ResolveOwner(AppUser user,string? requested)
    {
        if(!string.IsNullOrWhiteSpace(requested) && !user.IsAdmin)
            throw new InputException("[owner_not_allowed] Создавать для других сотрудников может только администратор.");
        var owner=string.IsNullOrWhiteSpace(requested)?user.Name:requested.Trim();
        if(Rules.OwnerFromIdentity(owner) is null)
            throw new InputException("[owner_not_allowed] Требуется корпоративная учётка в формате DOMAIN\\логин.");
        if(!Names.Equals(owner,user.Name) && !directory.Exists(owner))
            throw new InputException("[owner_not_allowed] Корпоративная учётка не найдена.");
        return owner;
    }

    private Quota CheckQuota(Context context,string type,string owner,string? jobId=null)
    {
        var quota=ReadQuota(context,type,owner,jobId);
        if(quota.Ambiguous.Length>0)throw new InputException("[owner_resolution_required] Администратору нужно сопоставить владельца: "+string.Join(", ",quota.Ambiguous));
        if(quota.Databases.Length>=3)
            throw new InputException($"[quota_exceeded] Для логина {Rules.OwnerFromIdentity(owner)} уже есть 3 базы типа {type}: {string.Join(", ",quota.Databases)}.");
        return quota;
    }

    private Quota ReadQuota(Context context,string type,string owner,string? jobId=null)
    {
        var login=Rules.OwnerFromIdentity(owner)!;
        var domain=owner[..(owner.IndexOf('\\')+1)];
        var set=new HashSet<string>(Names);
        var ambiguous=new HashSet<string>(Names);
        var mappings=store.CreationOwners(context.Settings.Server);
        var names=context.Sql.Where(x=>!x.IsSnapshot).Select(x=>x.Name)
            .Concat(context.Registrations.Select(x=>x.Name)).ToHashSet(Names);
        foreach(var job in store.CreationHistory().Concat(store.ActiveCreations()).DistinctBy(x=>x.Id))
        {
            if(job.Id==jobId || job.Target is null || job.Request.Creation is not { } plan ||
                !Names.Equals(job.Request.Settings.Server,context.Settings.Server))continue;
            var stage=StageName(job.Id);
            var ownRegistration=context.Registrations.Any(x=>x.Description==RegistrationMarker(job.Id));
            if(job.Status is "Queued" or "Running" || ownRegistration || names.Contains(stage) || names.Contains(job.Target))
            {
                names.Remove(job.Target);
                if(type==plan.Type && Names.Equals(login,plan.Login))set.Add(job.Target);
            }
        }
        var checkedLogins=new Dictionary<string,bool>(Names){[login]=true};
        bool Known(string value)
        {
            if(!checkedLogins.TryGetValue(value,out var exists))
                checkedLogins[value]=exists=directory.Exists(domain+value);
            return exists;
        }
        foreach(var name in names)
        {
            if(Rules.ParseDatabase(name,context.Settings) is not {IsTestContour:false} entry || entry.SourceKey!=type)continue;
            if(mappings.TryGetValue(name,out var mapped))
            {
                if(Names.Equals(Rules.OwnerFromIdentity(mapped),login))set.Add(name);
                continue;
            }
            var payload=entry.OwnerKey;
            if(!("_"+payload+"_").Contains("_"+login+"_",StringComparison.OrdinalIgnoreCase))continue;
            var parts=payload.Split('_');
            var candidates=Enumerable.Range(0,parts.Length)
                .SelectMany(start=>Enumerable.Range(1,parts.Length-start).Select(length=>string.Join('_',parts,start,length)))
                .Where(x=>x.Length<=20).Distinct(Names);
            if(candidates.Any(x=>!Names.Equals(x,login) && Known(x)))ambiguous.Add(name);
            else set.Add(name);
        }
        return new(set.Order(Names).ToArray(),ambiguous.Order(Names).ToArray());
    }

    private void CheckNameAvailable(Context context,string name,string? jobId=null)
    {
        var allowed=configuration.GetSection("TestContour:AllowedTargets").Get<string[]>();
        if(allowed is {Length:>0} && !allowed.Contains(name,Names))
            throw new InputException("В тестовом контуре эта база не разрешена как назначение.");
        if(context.Sql.Any(x=>Names.Equals(x.Name,name)) || context.Registrations.Any(x=>Names.Equals(x.Name,name)) ||
            store.ActiveCreations().Any(x=>x.Id!=jobId && Names.Equals(x.Target,name) && Names.Equals(x.Request.Settings.Server,context.Settings.Server)))
            throw new InputException("[database_already_exists] Имя уже занято в SQL, кластере 1С или очереди.");
    }

    private static void ValidateName(SqlSettings settings,string name,string type,string pool)
    {
        if(Rules.ParseDatabase(name,settings) is not {IsTestContour:false} parsed || parsed.SourceKey!=type || parsed.Pool!=pool)
            throw new InputException("[invalid_database_name] Тип и пул неоднозначны в итоговом имени.");
    }

    private void Validate(Context context,DevCreationPlan plan)
    {
        ValidateName(context.Settings,plan.Database,plan.Type,plan.Pool);
        if(ConfigurationHash(context.Settings,plan.Type,Pipeline(context.Settings,plan.Type,plan.Mode))!=plan.ConfigurationHash)
            throw new InputException("[plan_changed] Настройки создания изменились. Подготовьте новый план.");
        if(plan.Source is not null && Backup(context,plan.Type,plan.Mode)!=plan.Source)
            throw new InputException("[plan_changed] Выбранный архив изменился или исчез. Подготовьте новый план.");
        if(plan.Mode=="developer_copy" && !CopySources(context,plan.Type).Any(x=>Names.Equals(x.Name,plan.SourceDatabase)))
            throw new InputException("[source_unavailable] База-источник больше не доступна.");
    }

    private BackupFile? Backup(Context context,string type,string mode)
    {
        var alias=WorkflowEndpoints.ResolveBackupType(store,type);
        if(mode=="full")return context.Full.FirstOrDefault(x=>x.SourceKey==alias);
        if(mode=="dt")return context.Dt.FirstOrDefault(x=>x.SourceKey==alias);
        if(mode!="shrink" || ShrinkBackups.Available(store,context.Settings,type) is not { } shrink)return null;
        var file=new FileInfo(Path.Combine(context.Settings.ShrinkBackupDirectory,shrink.Name));
        return file.Exists && (file.Attributes&FileAttributes.ReparsePoint)==0 ?
            new(file.Name,file.Length,file.LastWriteTimeUtc,alias,shrink.DataDate):null;
    }

    private SqlDatabaseInfo[] CopySources(Context context,string type)
    {
        if(DatabaseCopy.BackupDirectories(context.Settings) is not { } paths || !Directory.Exists(paths.AppDirectory))return [];
        var managed=store.CreationTargets(context.Settings);
        return context.Sql.Where(x=>x.State=="ONLINE" && !x.IsSnapshot &&
                (!managed.TryGetValue(x.Name,out var job) || job.Status=="Succeeded") &&
                Rules.ParseDatabase(x.Name,context.Settings) is {IsTestContour:false} parsed && parsed.SourceKey==type).ToArray();
    }

    private RestorePipeline? Pipeline(SqlSettings settings,string type,string mode) => mode=="empty" ? null :
        store.GetRestorePipeline(settings.Server,WorkflowEndpoints.ResolveBackupType(store,type),mode=="dt"?"dt":"bak");

    private string ConfigurationHash(SqlSettings settings,string type,RestorePipeline? pipeline)
        => McpPlans.Hash(settings,WorkflowEndpoints.ResolveBackupType(store,type),pipeline);
}

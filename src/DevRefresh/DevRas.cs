using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;

namespace DevRefresh;

public sealed record DevRasSettings(string Host,int Port,string Username,string ProtectedPassword,Guid Cluster,
    string PlatformDirectory,string Pool,string SqlServer);
public sealed record DevRasInput(string Host,int Port,string? Username,string? Password,Guid? Cluster,
    string? PlatformDirectory,string? Pool);
public sealed record DevRasCluster(Guid Id,string Host,int Port,string Name)
{
    public string Address => Port==1541 ? Host : $"{Host}:{Port}";
}
public sealed record DevRasBase(Guid Id,string Name,string Description);

public interface IDevRasInventory
{
    Task<DevRasCluster[]> Clusters(SqlSettings sql,DevRasSettings ras,CancellationToken token);
    Task<DevRasBase[]> Databases(SqlSettings sql,DevRasSettings ras,CancellationToken token);
}

internal interface IDevRasDeletion : IDevRasInventory
{
    Task Drop(SqlSettings sql,DevRasSettings ras,Guid id,bool dropSql,CancellationToken token);
}

public sealed class DevRas(SettingsService settingsService,IDataProtectionProvider protection,IbcmdProcessRunner processes) : IDevRasDeletion
{
    internal static readonly Encoding ConsoleFallback=CodePagesEncodingProvider.Instance.GetEncoding(866)!;
    private IDataProtector Protector => protection.CreateProtector("DevRefresh.RasPassword.v1");
    public static object Public(DevRasSettings? ras) => new
    {
        Host=ras?.Host??"",Port=ras?.Port??1545,Username=ras?.Username??"",
        Cluster=ras?.Cluster,PlatformDirectory=ras?.PlatformDirectory??"",Pool=ras?.Pool??"dev",
        PasswordConfigured=!string.IsNullOrEmpty(ras?.ProtectedPassword)
    };

    public DevRasSettings Prepare(SqlSettings sql,DevRasInput input,bool requireCluster)
    {
        var host=input.Host?.Trim().Trim('[',']')??"";
        if(Uri.CheckHostName(host)==UriHostNameType.Unknown || host.Any(char.IsWhiteSpace) || input.Port is <1 or >65535)
            throw new InputException("Укажите адрес и порт RAS.");
        var user=input.Username?.Trim()??"";
        if(user.Length>256 || user.Any(char.IsControl))throw new InputException("Недопустимый логин администратора кластера.");
        var pool=(input.Pool??"dev").Trim().TrimEnd('_').ToLowerInvariant();
        if(pool.Length is 0 or >32 || !Rules.IsNameKey(pool))throw new InputException("Пул должен содержать латинские буквы, цифры и одиночные подчёркивания.");
        var directory=input.PlatformDirectory?.Trim()??"";
        if(directory.Length>0 && (!Path.IsPathFullyQualified(directory) || directory.Any(char.IsControl)))
            throw new InputException("Укажите абсолютный путь к папке bin платформы 1С.");
        var cluster=input.Cluster??Guid.Empty;
        if(requireCluster && cluster==Guid.Empty)throw new InputException("Выберите кластер 1С.");
        if(input.Password is { } password && (password.Length>1024 || password.Any(char.IsControl)))
            throw new InputException("Недопустимый пароль администратора кластера.");
        if(user.Length==0 && input.Password is {Length:>0})
            throw new InputException("Укажите логин для подключения с паролем.");

        var previous=sql.Ras;
        var saved="";
        if(input.Password is {Length:>0} newPassword)
            saved=Protector.Protect(newPassword);
        else if(input.Password is null && user.Length>0 && previous is not null &&
            previous.Host.Equals(host,StringComparison.OrdinalIgnoreCase) && previous.Port==input.Port &&
            previous.Username==user && previous.Cluster==cluster)
            saved=previous.ProtectedPassword;
        return new(host,input.Port,user,saved,cluster,directory,pool,sql.Server);
    }

    public static DevRasSettings Require(SqlSettings sql)
    {
        if(sql.Ras is not { } ras || ras.Cluster==Guid.Empty || !ras.SqlServer.Equals(sql.Server,StringComparison.OrdinalIgnoreCase))
            throw new InputException("[ras_not_configured] Настройте RAS для текущего Dev SQL Server.");
        if(sql.Authentication!="sql" || string.IsNullOrEmpty(sql.Username) || string.IsNullOrEmpty(sql.ProtectedPassword))
            throw new InputException("[ras_not_configured] Для создания настройте вход в Dev SQL Server по SQL-логину.");
        return ras;
    }

    internal static string Bin(SqlSettings sql,DevRasSettings ras)
        => new[] {ras.PlatformDirectory,sql.OneC?.PlatformDirectory,sql.DtRestore?.IbcmdDirectory}
            .FirstOrDefault(x=>!string.IsNullOrWhiteSpace(x)) ?? throw new InputException("Укажите папку bin платформы 1С.");

    public async Task<DevRasCluster[]> Clusters(SqlSettings sql,DevRasSettings ras,CancellationToken token) =>
        Parse(await Invoke(sql,ras,["cluster","list"],token,authenticate:false), "cluster")
            .Select(x=>new DevRasCluster(Guid.Parse(x["cluster"]),x["host"],int.Parse(x["port"]),x.GetValueOrDefault("name",""))).ToArray();

    public async Task<DevRasBase[]> Databases(SqlSettings sql,DevRasSettings ras,CancellationToken token) =>
        Parse(await Info(sql,ras,["summary","list"],token),"infobase")
            .Select(x=>new DevRasBase(Guid.Parse(x["infobase"]),x["name"],x.GetValueOrDefault("descr",""))).ToArray();

    public async Task Register(SqlSettings sql,DevRasSettings ras,string name,string database,string marker,CancellationToken token)
    {
        var connection=new SqlConnectionStringBuilder(settingsService.ConnectionString(sql));
        await Info(sql,ras,RegistrationArguments(sql.Server,name,database,marker,connection),token,connection.Password);
    }

    internal static string[] RegistrationArguments(string server,string name,string database,string marker,
        SqlConnectionStringBuilder connection) =>
        ["create",$"--name={name}","--dbms=MSSQLServer",$"--db-server={server}",
            $"--db-name={database}",$"--db-user={connection.UserID}",$"--db-pwd={connection.Password}",
            "--locale=ru_RU",$"--descr={marker}","--scheduled-jobs-deny=on","--license-distribution=allow"];

    public async Task LockSessions(SqlSettings sql,DevRasSettings ras,Guid id,string code,CancellationToken token) =>
        _ = await Info(sql,ras,["update",$"--infobase={id}","--sessions-deny=on",$"--permission-code={code}",
            "--scheduled-jobs-deny=on"],token,code);

    public async Task Drop(SqlSettings sql,DevRasSettings ras,Guid id,bool dropSql,CancellationToken token)
    {
        string[] command=dropSql ? ["drop",$"--infobase={id}","--drop-database"] : ["drop",$"--infobase={id}"];
        await Info(sql,ras,command,token);
    }

    public async Task<bool> PointsTo(SqlSettings sql,DevRasSettings ras,Guid id,string database,CancellationToken token,bool requireExactTarget=false)
    {
        var record=Parse(await Info(sql,ras,["info",$"--infobase={id}"],token),"infobase").SingleOrDefault();
        return record is not null && string.Equals(record.GetValueOrDefault("db-server"),sql.Server,StringComparison.OrdinalIgnoreCase)
            && string.Equals(record.GetValueOrDefault("db-name"),database,requireExactTarget ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase)
            && (!requireExactTarget || (Guid.Parse(record["infobase"])==id && record.GetValueOrDefault("name")==database
                && string.Equals(record.GetValueOrDefault("dbms"),"MSSQLServer",StringComparison.OrdinalIgnoreCase)));
    }

    private Task<string> Info(SqlSettings sql,DevRasSettings ras,string[] command,CancellationToken token,string? secret=null)
        => Invoke(sql,ras,["infobase",..command],token,secret:secret);

    private async Task<string> Invoke(SqlSettings sql,DevRasSettings ras,string[] command,CancellationToken token,
        bool authenticate=true,string? secret=null)
    {
        var directory=Bin(sql,ras);
        var exe=Path.Combine(directory,"rac.exe");
        if(!File.Exists(exe))throw new InputException("[ras_not_configured] В папке платформы не найден rac.exe.");
        string password;
        try { password=authenticate && ras.Username.Length>0 && ras.ProtectedPassword.Length>0 ? Protector.Unprotect(ras.ProtectedPassword) : ""; }
        catch(CryptographicException){throw new InputException("Введите пароль RAS заново. Сохранённое значение недоступно.");}
        var start=new ProcessStartInfo(exe){WorkingDirectory=directory};
        foreach(var argument in command)start.ArgumentList.Add(argument);
        if(authenticate)
        {
            start.ArgumentList.Add($"--cluster={ras.Cluster}");
            if(ras.Username.Length>0)start.ArgumentList.Add($"--cluster-user={ras.Username}");
            if(password.Length>0)start.ArgumentList.Add($"--cluster-pwd={password}");
        }
        var host=ras.Host.Contains(':')?$"[{ras.Host}]":ras.Host;
        start.ArgumentList.Add($"{host}:{ras.Port}");
        var result=await processes.Run(start,null,TimeSpan.FromSeconds(45),[password,secret??""],token,"RAS (RAC)",
            maxOutputChars:4*1024*1024,requireCompleteOutput:true,outputFallback:ConsoleFallback);
        if(result.ExitCode!=0)
        {
            var details=result.Output[..Math.Min(result.Output.Length,1200)];
            var code=ErrorCode(command[0],details,authenticate);
            throw new InputException($"[{code}] RAS отклонил операцию {command[0]} {command[1]}. {details}");
        }
        return result.Output;
    }

    internal static string ErrorCode(string command,string details,bool authenticate)
    {
        if(command=="infobase" && (details.Contains("Недостаточно прав пользователя на информационную базу",StringComparison.OrdinalIgnoreCase)
            || details.Contains("insufficient user rights for infobase",StringComparison.OrdinalIgnoreCase)))
            return "infobase_access_denied";
        return authenticate && (details.Contains("аутентификац",StringComparison.OrdinalIgnoreCase) ||
            details.Contains("authentication",StringComparison.OrdinalIgnoreCase)) ? "cluster_auth_failed" : "ras_unavailable";
    }

    internal static IReadOnlyList<Dictionary<string,string>> Parse(string output,string key)
    {
        var records=new List<Dictionary<string,string>>();
        Dictionary<string,string>? current=null;
        foreach(var line in output.Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries))
        {
            var colon=line.IndexOf(':');
            if(colon<1)throw new InputException("Не удалось разобрать список RAC.");
            var field=line[..colon].Trim();
            var value=line[(colon+1)..].Trim();
            if(value.StartsWith('"') && value.EndsWith('"') && value.Length>=2)
                value=value[1..^1].Replace("\"\"","\"");
            if(field==key)
            {
                if(!Guid.TryParse(value,out _))throw new InputException("Не удалось прочитать идентификатор ресурса RAC.");
                current=new(StringComparer.OrdinalIgnoreCase);
                records.Add(current);
            }
            if(current is null || !current.TryAdd(field,value))throw new InputException("Не удалось разобрать список RAC.");
        }
        return records;
    }
}

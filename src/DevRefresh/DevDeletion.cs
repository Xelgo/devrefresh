using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace DevRefresh;

internal sealed record DeletePreview(string Database);
internal sealed record DeletePreviewResult(string Database,string Server,string Ticket);
internal sealed record DeleteConfirmation(string Database,string Confirmation,string Ticket);
internal sealed record DeleteTarget(string Database,string Server,Guid Cluster,Guid Infobase);
internal sealed record DeleteTicket(string Actor,string Kind,DeleteTarget Target);

internal static class DevDeletionEndpoints
{
    public static void MapDevDeletion(this WebApplication app)
    {
        var routes=app.MapGroup("/api/admin/databases/delete");
        routes.MapPost("/prepare",(DeletePreview input,DevDeletion deletion,SessionService sessions,HttpContext http,CancellationToken token)=>
            deletion.Prepare(input.Database,sessions.Current(http)!,token));
        routes.MapPost("/confirm",async (DeleteConfirmation input,DevDeletion deletion,SessionService sessions,HttpContext http,CancellationToken token)=>
        {
            await deletion.Confirm(input,sessions.Current(http)!,token);
            return Results.NoContent();
        });
    }
}

internal sealed class DevDeletion(Store store,IDevDeletionBackend backend,IConfiguration configuration,IDataProtectionProvider keys)
{
    private readonly ITimeLimitedDataProtector tickets=keys.CreateProtector("DevRefresh.Delete.v1").ToTimeLimitedDataProtector();

    private SqlSettings Authorize(string database,AppUser actor)
    {
        if(!actor.IsAdmin)throw new InputException("Удалять базы может только администратор.");
        if(string.IsNullOrWhiteSpace(database) || database.Length>128)throw new InputException("Укажите имя Dev-базы.");
        var settings=store.GetSettings()??throw new InputException("Сначала настройте Dev SQL Server.");
        if(WorkflowEndpoints.Authorize(database,actor,configuration,settings,store).IsTestContour)
            throw new InputException("Удаление баз тестового контура запрещено.");
        DevRas.Require(settings);
        return settings;
    }

    public async Task<DeletePreviewResult> Prepare(string database,AppUser actor,CancellationToken token)
    {
        var settings=Authorize(database,actor);
        var target=await backend.Inspect(settings,database,token);
        var ticket=tickets.Protect(JsonSerializer.Serialize(new DeleteTicket(actor.Name,actor.Kind,target)),TimeSpan.FromMinutes(5));
        return new(target.Database,target.Server,ticket);
    }

    public async Task Confirm(DeleteConfirmation input,AppUser actor,CancellationToken token)
    {
        var name=input.Database;
        var settings=Authorize(name,actor);
        if(input.Confirmation!=name)throw new InputException("Введите точное имя ИБ с учётом регистра.");
        const string expired="Подтверждение недействительно или устарело. Откройте удаление заново.";
        if(string.IsNullOrEmpty(input.Ticket) || input.Ticket.Length>8192)throw new InputException(expired);
        DeleteTicket? ticket;
        try { ticket=JsonSerializer.Deserialize<DeleteTicket>(tickets.Unprotect(input.Ticket)); }
        catch(CryptographicException) { throw new InputException(expired); }
        if(ticket is null || ticket.Actor!=actor.Name || ticket.Kind!=actor.Kind || ticket.Target.Database!=name ||
            ticket.Target.Server!=settings.Server || ticket.Target.Cluster!=settings.Ras!.Cluster)throw new InputException(expired);

        store.BeginDeletion(name);
        try
        {
            await using var guard=await backend.Lock(settings,name,token);
            var current=ticket.Target;
            token.ThrowIfCancellationRequested();
            store.Audit(actor.Name,"dev-delete.started",$"{current.Server} / {name}, ИБ {current.Infobase}.");
            // Complete deletion or user-table recovery even if the browser disconnects.
            using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await backend.Remove(settings,current,timeout.Token);
            store.Audit(actor.Name,"dev-delete.completed",$"{current.Server} / {name}. RAC выполнил удаление ИБ и SQL-базы.");
        }
        catch(Exception error)
        {
            store.Audit(actor.Name,"dev-delete.failed",$"{settings.Server} / {name}. {(error as InputException)?.UserMessage ?? error.Message}");
            if(error is OperationCanceledException && !token.IsCancellationRequested)
                throw new InputException("Время ожидания истекло. Проверьте регистрацию ИБ и SQL-базу.");
            throw;
        }
        finally { store.EndDeletion(name); }
    }
}

public sealed partial class Store
{
    private readonly ConcurrentDictionary<string,byte> deletingDatabases=new(StringComparer.OrdinalIgnoreCase);

    internal void BeginDeletion(string database)
    {
        // Serialize the check and reservation with CreateJobCore, without holding SQLite open during RAC.
        using var db=Open();
        using var tx=db.BeginTransaction(deferred:false);
        using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="""
            SELECT EXISTS(SELECT 1 FROM workflow_jobs WHERE status IN ('Scheduled','Queued','Running')
                AND (target=$name COLLATE NOCASE OR json_extract(request,'$.SourceDatabase')=$name COLLATE NOCASE))
            """;
        cmd.Parameters.AddWithValue("$name",database);
        if(Convert.ToInt32(cmd.ExecuteScalar())!=0)
            throw new InputException("База участвует в активном или запланированном задании.");
        if(!deletingDatabases.TryAdd(database,0))throw new InputException("Удаление этой базы уже выполняется.");
    }

    internal void EndDeletion(string database)=>deletingDatabases.TryRemove(database,out _);
}

internal interface IDevDeletionBackend
{
    Task<DeleteTarget> Inspect(SqlSettings settings,string name,CancellationToken token);
    Task<IAsyncDisposable> Lock(SqlSettings settings,string name,CancellationToken token);
    Task Remove(SqlSettings settings,DeleteTarget target,CancellationToken token);
}

internal sealed class DevDeletionBackend(IDevRasDeletion ras,RestoreSql sql,IDevDeletionUsers users) : IDevDeletionBackend
{
    public async Task<IAsyncDisposable> Lock(SqlSettings settings,string name,CancellationToken token)
    {
        var connection=await sql.Open(settings,token:token);
        try
        {
            if(!await DatabaseCopy.TryRefreshLock(connection,name,"Exclusive",token))
                throw new InputException("База занята другой операцией DevRefresh.");
            return connection;
        }
        catch { await connection.DisposeAsync();throw; }
    }

    public async Task<DeleteTarget> Inspect(SqlSettings settings,string name,CancellationToken token)
    {
        var endpoint=DevRas.Require(settings);
        var registrations=(await ras.Databases(settings,endpoint,token))
            .Where(x=>string.Equals(x.Name,name,StringComparison.OrdinalIgnoreCase)).ToArray();
        if(registrations.Length!=1 || registrations[0].Name!=name || registrations[0].Id==Guid.Empty)
            throw new InputException("В выбранном кластере не найдена единственная ИБ с точным именем базы.");
        // summary list supplies the identifier without authenticating against the infobase.
        return new(name,settings.Server,endpoint.Cluster,registrations[0].Id);
    }

    public async Task Remove(SqlSettings settings,DeleteTarget target,CancellationToken token)
    {
        var endpoint=DevRas.Require(settings);
        var backup=await users.SaveAndClear(settings,target.Database,token);
        try { await ras.Drop(settings,endpoint,target.Infobase,true,token); }
        catch(Exception error)
        {
            // Recovery gets its own deadline: the RAC token may already be cancelled.
            using var recovery=new CancellationTokenSource(TimeSpan.FromMinutes(1));
            try { await users.Restore(settings,target.Database,backup,recovery.Token); }
            catch(Exception restoreError)
            {
                throw new InputException($"Удаление через кластер завершилось ошибкой: {Details(error)}. Не удалось восстановить данные пользователей: {Details(restoreError)}. Копии данных: {backup.QualifiedBackup} и {backup.QualifiedParamsBackup} в SQL-базе «{target.Database}» (если база сохранилась).");
            }
            throw new InputException($"Удаление через кластер завершилось ошибкой: {Details(error)}. Данные пользователей восстановлены.");
        }
    }

    private static string Details(Exception error)=>error is InputException input ? input.UserMessage :
        error is OperationCanceledException ? "Время ожидания истекло или операция отменена" : error.Message;
}

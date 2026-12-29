using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

namespace DevRefresh;

internal sealed record DomainChangeInput(string? Database, string? TargetDomain, bool Confirmed);
internal sealed record UserCheckInput(string? Database, bool Confirmed);

internal static class DomainChange
{
    internal const string Kind = "domain-change";
    internal const string UserCheck = "user-check";
    internal const string Waiting = "Пользователи временно убраны";
    internal const string Check = "Проверка доступности базы";

    internal static string[] Targets(IEnumerable<SqlDatabaseInfo> databases, SqlSettings settings, Store store,
        IConfiguration configuration)
    {
        var allowed = configuration.GetSection("TestContour:AllowedTargets").Get<string[]>();
        var managed = store.CreationTargets(settings);
        return databases.Where(db => db.State == "ONLINE" && !db.IsSnapshot &&
            Rules.ParseDatabase(db.Name, settings) is { IsTestContour: false } &&
            (allowed is not { Length: > 0 } || allowed.Contains(db.Name, StringComparer.OrdinalIgnoreCase)) &&
            managed.GetValueOrDefault(db.Name) is null or { Status: "Succeeded" })
            .Select(db => db.Name).Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/admin/reduction/domain-changes");
        group.MapGet("/databases", async (Store store, ISqlGateway sql, IConfiguration config, CancellationToken token) =>
        {
            var settings = RequireSettings(store);
            var databases = Targets(await sql.List(settings, token), settings, store, config);
            return Results.Ok(new { Databases = databases, Cluster = settings.OneC?.ClusterAddress });
        });
        group.MapGet("", (Store store) => store.GetDomainChanges().Select(j => j.Public()));
        group.MapPost("/users/pause", async (UserCheckInput input, Store store, ISqlGateway sql, IConfiguration config,
            HttpContext context, SessionService sessions, WorkflowService jobs, CancellationToken token) =>
        {
            if (!input.Confirmed) throw new InputException("Подтвердите временную очистку пользователей.");
            var settings = RequireSettings(store);
            var actor = sessions.Current(context)!;
            var target = input.Database?.Trim() ?? "";
            var parsed = WorkflowEndpoints.Authorize(target, actor, config, settings, store);
            if (!Targets(await sql.List(settings, token), settings, store, config).Contains(target))
                throw new InputException("Выберите доступную Dev-базу из списка.");
            if (settings.OneC is null) throw new InputException("Настройте кластер 1С.");
            var job = store.CreateJob(UserCheck, actor.Name, parsed.SourceKey, target,
                new(settings, "", null, [], false, false));
            jobs.Enqueue(job);
            return Results.Accepted("/api/jobs/" + job.Id, job.Public());
        });
        group.MapPost("/users/{id:guid}/restore", (Guid id, UserCheckInput input, Store store,
            HttpContext context, SessionService sessions, WorkflowService jobs) =>
        {
            var job = store.GetJob(id.ToString("N"));
            if (!input.Confirmed || job is not { Kind: UserCheck, Status: "Running", Stage: Waiting } ||
                job.Target != input.Database || !jobs.ReturnUsers(job.Id, sessions.Current(context)!.Name))
                throw new InputException("Нет ожидающего возврата для этой базы. Обновите список запусков.");
            return Results.Accepted("/api/jobs/" + job.Id, new { job.Id });
        });
        group.MapPost("", async (DomainChangeInput input, Store store, ISqlGateway sql, IConfiguration config,
            HttpContext context, SessionService sessions, WorkflowService jobs, CancellationToken token) =>
        {
            if (!input.Confirmed) throw new InputException("Подтвердите замену домена.");
            var domain = input.TargetDomain?.Trim() ?? "";
            RestorePipelineRules.ValidateDomain(domain);
            var settings = RequireSettings(store);
            var actor = sessions.Current(context)!;
            var target = input.Database?.Trim() ?? "";
            var parsed = WorkflowEndpoints.Authorize(target, actor, config, settings, store);
            if (!Targets(await sql.List(settings, token), settings, store, config).Contains(target))
                throw new InputException("Выберите доступную Dev-базу из списка.");
            _ = OneCConfiguration.Require(settings);
            var job = store.CreateJob(Kind, actor.Name, parsed.SourceKey, target,
                new(settings, "", null, [], false, false, TargetDomain: domain));
            jobs.Enqueue(job);
            return Results.Accepted("/api/jobs/" + job.Id, job.Public());
        });
        group.MapGet("/{id:guid}/log", (Guid id, Store store, HttpContext context) =>
        {
            var job = store.GetJob(id.ToString("N"));
            if (job is not { Kind: Kind or UserCheck } || job.Status is "Running" or "Queued") return Results.NotFound();
            context.Response.Headers.CacheControl = "no-store";
            var text = Report(job, store.GetExecutionReport(job.Id));
            return Results.File(Encoding.UTF8.GetBytes("\uFEFF" + text), "text/plain; charset=utf-8",
                $"DevRefresh-domain-{job.Id}.txt");
        });
    }

    internal static SqlSettings RequireSettings(Store store) =>
        store.GetSettings() ?? throw new InputException("Настройте подключение к SQL Server.");

    // The downloadable log must not include raw 1C output, connection strings or user records.
    internal static string Diagnostic(Exception ex)
    {
        var text = ex.Message;
        var codes = Regex.Matches(text, @"\b(?:SQLSTATE\s*=\s*[0-9A-Z]{5}|(?:native|HRESULT|Severity|state)\s*=\s*(?:0x)?[0-9A-F]+)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Select(m => m.Value).Distinct().Take(8);
        var reason = ex switch
        {
            SqlException sql => $"Ошибка SQL {sql.Number}, состояние {sql.State}, класс {sql.Class}",
            OperationCanceledException => "Выполнение прервано",
            OneCRecoveryException => "Ошибка восстановления пользователей",
            _ when text.Contains("10054") => "Разрыв TCP-соединения с SQL Server (10054)",
            _ when text.StartsWith("Список пользователей 1С уже пуст") => "Исходный список пользователей пуст",
            _ when text.StartsWith("Найдена незавершённая копия") => "Есть незавершённая копия пользователей",
            _ when text.StartsWith("Время ожидания запуска истекло") => "Истекло время ожидания ручной проверки",
            _ when text.StartsWith("База используется другим заданием") => "База занята другим заданием",
            _ when text.StartsWith("Настройки SQL или 1С изменились") => "Настройки изменились после постановки в очередь",
            _ when text.StartsWith("База недоступна для изменения") => "Проверка доступности SQL-базы не пройдена",
            _ when text.StartsWith("Не удалось запустить 1cv8.exe") => "Ошибка запуска 1cv8.exe",
            _ when text.Contains("сеанс работы завершен", StringComparison.OrdinalIgnoreCase) => "Сеанс 1С принудительно завершён",
            _ when text.Contains("аутентификац", StringComparison.OrdinalIgnoreCase) => "Ошибка аутентификации",
            _ when text.Contains("не подтвердило подмену") => "Нет подтверждения DevRefresh:OK",
            _ when text.Contains("число пользователей", StringComparison.OrdinalIgnoreCase) => "Ошибка сверки количества пользователей",
            _ when text.Contains("лицензи", StringComparison.OrdinalIgnoreCase) => "Ошибка лицензирования 1С",
            _ when text.Contains("таймаут", StringComparison.OrdinalIgnoreCase) => "Таймаут 1С",
            _ when text.Contains("версии клиента", StringComparison.OrdinalIgnoreCase) => "Разные версии клиента и сервера 1С",
            _ when text.Contains("до возврата пользователей") => "Клиент 1С завершился до возврата пользователей",
            _ when text.StartsWith("Ошибка расширения 1С") => "Получен DevRefresh:ERROR",
            _ => ex.GetType().Name
        };
        return string.Join(" · ", codes.Prepend(reason));
    }

    internal static string Report(WorkflowJob job, WorkflowExecutionReport? report)
    {
        var log = new StringBuilder()
            .AppendLine($"DevRefresh {typeof(DomainChange).Assembly.GetName().Version} | {(job.Kind==UserCheck?"Проверка пользователей 1С":"Замена домена")} | {job.Id}")
            .AppendLine($"База: {job.Target}" + (job.Kind==UserCheck?"":$" | Домен: {job.Request.TargetDomain}"))
            .AppendLine($"Постановка в очередь: {job.CreatedAt} | Завершение: {job.UpdatedAt}")
            .AppendLine($"Статус: {job.Status} | Этап: {job.Stage}");
        foreach (var line in report?.DomainLog ?? []) log.AppendLine(line);
        foreach (var stage in report?.Stages ?? []) log.AppendLine($"{stage.DurationMs} мс  {stage.Name}");
        return log.ToString();
    }
}

public sealed partial class WorkflowService
{
    private readonly DateTimeOffset serviceStarted = DateTimeOffset.UtcNow;
    private readonly ConcurrentDictionary<string,TaskCompletionSource<string>> userChecks = new();

    internal bool ReturnUsers(string id, string actor) =>
        userChecks.TryGetValue(id, out var pending) && pending.TrySetResult(actor);

    private async Task<RunResult> CheckUsers(WorkflowJob job, SqlSettings settings, string target,
        Action<string> stage, Action<string> log, CancellationToken token)
    {
        // Do not start an interactive check from a previous process or after a long queue wait.
        var created = DateTimeOffset.Parse(job.CreatedAt);
        if (created < serviceStarted || DateTimeOffset.UtcNow - created > TimeSpan.FromSeconds(30))
            throw new InputException("Время ожидания запуска истекло. Повторите ручную проверку.");

        stage("Сохранение пользователей 1С");
        var manual = false;
        async Task WaitForReturn(int count)
        {
            var signal = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!userChecks.TryAdd(job.Id,signal)) throw new InputException("Проверка уже запущена.");
            try
            {
                var duration = TimeSpan.FromMinutes(5);
                var deadline = DateTimeOffset.UtcNow + duration;
                log($"Сохранено пользователей: {count}. Автовозврат: {deadline:O}.");
                store.UpdateJob(job.Id,"Running","Подготовка ручной проверки",new {Count=count,ReturnAt=deadline});
                stage(DomainChange.Waiting);
                try
                {
                    var actor = await signal.Task.WaitAsync(duration, token);
                    manual = true;
                    store.Audit(actor,"user-check.return",$"Запрошен возврат пользователей для {target}, задание {job.Id}.");
                }
                catch (TimeoutException) { log("Завершены 5 минут ручной проверки."); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { log("Служба останавливается."); }
            }
            finally
            {
                userChecks.TryRemove(job.Id,out _);
                stage(manual ? "Возврат пользователей 1С" : "Автоматический возврат пользователей 1С");
            }
        }
        var count = await pipelineExecutor.PauseUsers(settings,target,job.Id,WaitForReturn,token);
        log($"Пользователи возвращены: {count}.");
        return new(new {Count=count,Automatic=!manual}, CompletionStage:manual
            ? "Пользователи возвращены" : "Пользователи возвращены автоматически");
    }

    private async Task<RunResult> RunDomainChange(WorkflowJob job, WorkflowRunTiming timing,
        Action<string> progress, CancellationToken token)
    {
        void Log(string line) => timing.LogDomain(line);
        void Stage(string line)
        {
            var stage = line.Replace("Операции после восстановления · ", "", StringComparison.Ordinal);
            Log(stage);
            progress(stage);
        }
        try
        {
            Stage(DomainChange.Check);
            var settings = DomainChange.RequireSettings(store);
            if (settings.Server != job.Request.Settings.Server || settings.OneC != job.Request.Settings.OneC)
                throw new InputException("Настройки SQL или 1С изменились. Создайте новое задание.");
            if (job.Target is not { } target ||
                Rules.ParseDatabase(target, settings) is not { IsTestContour: false } parsed ||
                parsed.SourceKey != job.SourceKey)
                throw new InputException("Некорректные параметры замены домена.");
            await using var owner = await sql.Open(settings, token: token);
            if (!await DatabaseCopy.TryRefreshLock(owner, target, "Exclusive", token))
                throw new InputException("База используется другим заданием DevRefresh.");
            var available = await RestoreSql.Scalar<int>(owner, $"""
                SELECT COUNT(*) FROM sys.databases WHERE name={RestoreSql.L(target)} AND database_id>4
                    AND source_database_id IS NULL AND state=0 AND is_read_only=0 AND user_access=0
                """, token);
            if (available != 1 || !DomainChange.Targets([new(target,"ONLINE")],settings,store,configuration).Contains(target))
                throw new InputException("База недоступна для изменения. Проверьте состояние и режим доступа SQL.");
            if (job.Kind == DomainChange.UserCheck)
                return await CheckUsers(job,settings,target,Stage,Log,token);
            var domain = job.Request.TargetDomain ?? "";
            RestorePipelineRules.ValidateDomain(domain);
            var client = OneCConfiguration.Require(settings);
            var version = FileVersionInfo.GetVersionInfo(Path.Combine(client.PlatformDirectory, "1cv8.exe")).FileVersion;
            Log($"1cv8.exe {version} | Таймаут {client.TimeoutSeconds} с | Ожидание {OneCDomainWorker.DelaySeconds} с");
            var operations = await pipelineExecutor.ChangeDomain(settings, target, domain, job.Id, Stage, Log, token);
            return new(operations.Single(), CompletionStage: "Замена домена завершена");
        }
        catch (Exception ex)
        {
            Log("Ошибка · " + DomainChange.Diagnostic(ex));
            throw;
        }
    }
}

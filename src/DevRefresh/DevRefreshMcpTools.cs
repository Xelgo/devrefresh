using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using OpenIddict.Abstractions;

namespace DevRefresh;

[McpServerToolType]
public sealed class DevRefreshMcpTools(IHttpContextAccessor accessor, Store store, IConfiguration configuration,
    RefreshOperations refresh, McpPlans plans, ISqlGateway gateway,DevCreation creation,WorkflowService jobs)
{
    private System.Security.Claims.ClaimsPrincipal Principal => accessor.HttpContext?.User ?? throw new McpException("Требуется OAuth-вход.");
    private AppUser User(bool restore = false)
    {
        var principal = Principal;
        if (!principal.HasScope(restore ? McpConfiguration.RestoreScope : McpConfiguration.ReadScope)) throw new McpException("Подключению не предоставлены права восстановления.");
        return McpOAuth.DomainUser(principal, store, configuration) ?? throw new McpException("Доменный доступ отключён.");
    }
    private string Owner => Principal.GetClaim(OpenIddictConstants.Claims.Subject) + "|" + Principal.GetAuthorizationId();
    private static async Task<object> Safe(Func<Task<object>> action)
    {
        try { return await action(); } catch (InputException error) { throw new McpException(error.Message); }
    }

    [McpServerTool(Name = "get_identity", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Показать подтверждённую доменную учётку и текущие права devRefresh. Учётка определяется OAuth-токеном и не задаётся аргументом.")]
    public object Identity()
    {
        var user = User(); return new { user.Name, user.IsAdmin, user.CanRefreshTestContour,
            CanRestore = Principal.HasScope(McpConfiguration.RestoreScope),CanCreate=Principal.HasScope(McpConfiguration.CreateScope) };
    }

    [McpServerTool(Name = "list_databases", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Список доступных пользователю баз назначения. Для восстановления пользователь должен назвать полное имя базы.")]
    public Task<object> Databases(CancellationToken cancellationToken) => Safe(() => refresh.Databases(User(), cancellationToken));

    [McpServerTool(Name = "get_restore_options", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Доступные архивы Full, Shrink, dt, даты, размеры, активные соединения и базы-источники для указанной базы назначения.")]
    public Task<object> Options([Description("Полное имя базы назначения.")] string database, CancellationToken cancellationToken)
        => Safe(() => refresh.Options(database, User(), cancellationToken));

    [McpServerTool(Name = "list_copy_sources", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Показать доступные базы других разработчиков того же типа. Если пользователь не назвал источник, обязательно спросить, какую именно базу копировать, даже если кандидат один.")]
    public Task<object> Sources(string database, CancellationToken cancellationToken) => Safe(async () =>
    {
        var parsed = refresh.Authorize(database, User());
        var settings = store.GetSettings() ?? throw new InputException("Подключение не настроено.");
        return new { Sources = WorkflowEndpoints.CopySources(await gateway.List(settings, cancellationToken), database, parsed.SourceKey,settings,store).Select(x => new { x.Name, x.SizeBytes }) };
    });

    [McpServerTool(Name = "prepare_restore", ReadOnly = false, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Подготовить план восстановления на 5 минут без изменения SQL-базы. mode: shrink, full, dt, developer_copy. При отсутствии Full пробует dt, при отсутствии dt — Full; ошибки чтения не считаются отсутствием. Для developer_copy source_database выбирает пользователь. Сообщить пользователю фактический источник, дату, замену формата и удаление базы для dt. Проверка места пока не реализована.")]
    public Task<object> Prepare(string database, string mode, CancellationToken cancellationToken, string? source_database = null) => Safe(() =>
        plans.Prepare(database, mode, source_database, User(true), Principal.GetClaim(OpenIddictConstants.Claims.Subject)!, Owner, cancellationToken));

    [McpServerTool(Name = "start_restore", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Запустить подготовленный план, заменив содержимое целевой базы. confirm_replace=true допустим только при явном запросе пользователя на замену. confirm_disconnect=true требует разрешения завершить соединения. request_id — UUID; повторный вызов с тем же планом возвращает то же задание. После начала ошибки не вызывают автоматическую попытку другого формата. Возвращает job id для get_job.")]
    public Task<object> Start(string plan_id, bool confirm_replace, bool confirm_disconnect, string request_id, CancellationToken cancellationToken)
        => Safe(() => plans.Start(plan_id, confirm_replace, confirm_disconnect, request_id, User(true), Owner, cancellationToken));

    private AppUser CanCreate()
    {
        if(!Principal.HasScope(McpConfiguration.CreateScope))
            throw new McpException("Запросите разрешение devrefresh.create при подключении MCP.");
        return User();
    }

    [McpServerTool(Name="list_database_types",ReadOnly=true,Destructive=false,OpenWorld=false,UseStructuredContent=true)]
    [Description("Показать существующие типы Dev-баз и настроенный пул для создания.")]
    public Task<object> Types(CancellationToken cancellationToken) => Safe(()=>
    {
        User();
        return creation.Types(cancellationToken);
    });

    [McpServerTool(Name="get_create_database_options",ReadOnly=true,Destructive=false,OpenWorld=false,UseStructuredContent=true)]
    [Description("Показать имя пула, квоту владельца, доступные архивы и базы-источники для выбранного типа. Указывать owner может только администратор.")]
    public Task<object> CreateOptions(string database_type,CancellationToken cancellationToken,string? owner=null)
        => Safe(()=>creation.Options(database_type,owner,User(),cancellationToken));

    [McpServerTool(Name="prepare_create_database",ReadOnly=false,Destructive=false,OpenWorld=false,UseStructuredContent=true)]
    [Description("Подготовить план создания новой Dev-базы на пять минут. Спросить тип и способ заполнения, если пользователь их не назвал. mode: empty, full, shrink, dt, developer_copy. Для копирования пользователь указывает конкретную базу-источник.")]
    public Task<object> PrepareCreation(CancellationToken cancellationToken,string? database_type=null,string? suffix=null,
        string? mode=null,string? source_database=null,string? owner=null)
        => Safe(()=>creation.Prepare(new(database_type??"",suffix,mode,source_database,owner),CanCreate(),Owner,cancellationToken));

    [McpServerTool(Name="start_create_database",ReadOnly=false,Destructive=false,Idempotent=true,OpenWorld=false,UseStructuredContent=true)]
    [Description("Создать базу по ранее подготовленному плану. confirm_create означает явное поручение пользователя создать эту базу. request_id — UUID. Созданное задание доступно через get_job.")]
    public Task<object> StartCreation(string plan_id,bool confirm_create,string request_id,CancellationToken cancellationToken)
        => Safe(async ()=>
        {
            var job=await creation.Start(new(plan_id,confirm_create,request_id),CanCreate(),Owner,cancellationToken);
            jobs.Enqueue(job);
            return job.Public();
        });

    [McpServerTool(Name = "get_job", ReadOnly = true, Destructive = false, OpenWorld = false, UseStructuredContent = true)]
    [Description("Получить состояние задания, текущий этап и итог. Проверяются те же права просмотра, что в интерфейсе. Запущенное задание продолжает работу при закрытии чата или истечении токена.")]
    public object Job(string job_id)
    {
        var user = User(); var job = store.GetJob(job_id);
        if (job is null || !WorkflowRules.CanRead(job, user)) throw new McpException("Задание не найдено или недоступно.");
        return job.Public(job.Status is "Succeeded" or "Failed" or "Interrupted" ? store.GetExecutionReport(job_id) : null);
    }
}

using System.Security.Claims;

namespace DevRefresh;

internal static class DevCreationEndpoints
{
    public static void MapDevCreation(this WebApplication app)
    {
        var rasRoutes=app.MapGroup("/api/admin/dev-ras");
        rasRoutes.MapPost("/test",async (DevRasInput input,Store store,DevRas ras,SessionService sessions,HttpContext http,CancellationToken token)=>
        {
            var settings=Settings(store);
            try
            {
                var value=ras.Prepare(settings,input,false);
                var clusters=await ras.Clusters(settings,value,token);
                var selected=value.Cluster==Guid.Empty ? clusters.Length==1?clusters[0]:null :
                    clusters.SingleOrDefault(x=>x.Id==value.Cluster)??throw new InputException("Выбранный кластер не найден.");
                if(selected is not null)await ras.Databases(settings,value with{Cluster=selected.Id},token);
                store.Audit(sessions.Current(http)!.Name,"dev-ras.test","Проверено подключение к RAS.");
                return Results.Ok(new{Clusters=clusters,Selected=selected?.Id,Authenticated=selected is not null});
            }
            catch(InputException)
            {
                store.Audit(sessions.Current(http)!.Name,"dev-ras.test-failed","Проверка подключения RAS завершилась ошибкой.");
                throw;
            }
        });
        rasRoutes.MapPut("",async (DevRasInput input,Store store,DevRas ras,SessionService sessions,HttpContext http,CancellationToken token)=>
        {
            var settings=Settings(store);
            var value=ras.Prepare(settings,input,true);
            if(!(await ras.Clusters(settings,value,token)).Any(x=>x.Id==value.Cluster))
                throw new InputException("Выбранный кластер не найден через RAS.");
            await ras.Databases(settings,value,token);
            store.SaveRas(settings,value,sessions.Current(http)!.Name);
            return Results.Ok(DevRas.Public(value));
        });
        rasRoutes.MapPut("/owner",async (DevOwnerInput input,DevCreation service,SessionService sessions,HttpContext http,CancellationToken token)=>
        {
            await service.AssignOwner(input,sessions.Current(http)!,token);
            return Results.NoContent();
        });

        var routes=app.MapGroup("/api/refresh/create");
        routes.MapGet("/types",(DevCreation service,CancellationToken token)=>service.Types(token));
        routes.MapGet("/options",(string type,string? owner,DevCreation service,SessionService sessions,HttpContext http,CancellationToken token)=>
            service.Options(type,owner,sessions.Current(http)!,token));
        routes.MapPost("/prepare",(DevCreateInput input,DevCreation service,SessionService sessions,HttpContext http,CancellationToken token)=>
        {
            var user=sessions.Current(http)!;
            return service.Prepare(input,user,Principal(http,user),token);
        });
        routes.MapPost("/start",async (DevCreateStart input,DevCreation service,WorkflowService jobs,SessionService sessions,HttpContext http,CancellationToken token)=>
        {
            var user=sessions.Current(http)!;
            var job=await service.Start(input,user,Principal(http,user),token);
            jobs.Enqueue(job);
            return Results.Accepted("/api/jobs/"+job.Id,job.Public());
        });
    }

    private static SqlSettings Settings(Store store) => store.GetSettings()??throw new InputException("Сначала настройте Dev SQL Server.");
    private static string Principal(HttpContext context,AppUser user) =>
        $"web|{user.Kind}|{user.Name}|{context.User.FindFirstValue(ClaimTypes.PrimarySid)??context.User.FindFirstValue("version")}";
}

using System.Text.Json;

namespace DevRefresh;

public sealed partial class Store
{
    internal void SaveRas(SqlSettings expected,DevRasSettings ras,string actor)
    {
        using var db=Open();
        using var tx=db.BeginTransaction(deferred:false);
        using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="SELECT value FROM settings WHERE id=1";
        if(cmd.ExecuteScalar() is not string json ||
            JsonSerializer.Serialize(JsonSerializer.Deserialize<SqlSettings>(json))!=JsonSerializer.Serialize(expected))
            throw new InputException("Настройки SQL или RAS изменились. Откройте форму заново.");
        string[] pools=(expected.PreviousDevPools??[]).Append(expected.Ras?.Pool??"dev").Distinct().ToArray();
        cmd.CommandText="UPDATE settings SET value=$value WHERE id=1";
        cmd.Parameters.AddWithValue("$value",JsonSerializer.Serialize(expected with {Ras=ras,PreviousDevPools=pools}));
        cmd.ExecuteNonQuery();
        WriteAudit(db,tx,actor,"dev-ras.saved",$"RAS: {ras.Host}:{ras.Port}, кластер {ras.Cluster}, пул {ras.Pool}.");
        tx.Commit();
    }

    internal void SaveCreationPlan(DevCreationPlan plan,string principal)
    {
        using var db=Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            DELETE FROM dev_create_plans WHERE expires_at<$old AND job_id IS NULL;
            INSERT INTO dev_create_plans(id,owner,expires_at,value) VALUES($id,$owner,$expires,$value);
            """;
        cmd.Parameters.AddWithValue("$old",DateTimeOffset.UtcNow.AddDays(-1).ToString("O"));
        cmd.Parameters.AddWithValue("$id",plan.Id);
        cmd.Parameters.AddWithValue("$owner",principal);
        cmd.Parameters.AddWithValue("$expires",plan.ExpiresAt.ToString("O"));
        cmd.Parameters.AddWithValue("$value",JsonSerializer.Serialize(plan));
        cmd.ExecuteNonQuery();
    }

    internal (DevCreationPlan Plan,string? JobId) ReadCreationPlan(string id,string principal)
    {
        using var db=Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT value,job_id FROM dev_create_plans WHERE id=$id AND owner=$owner";
        cmd.Parameters.AddWithValue("$id",id);
        cmd.Parameters.AddWithValue("$owner",principal);
        using var row=cmd.ExecuteReader();
        if(!row.Read())throw new InputException("План не найден или принадлежит другому подключению.");
        return (JsonSerializer.Deserialize<DevCreationPlan>(row.GetString(0))!,row.IsDBNull(1)?null:row.GetString(1));
    }

    internal WorkflowJob QueueCreation(AppUser actor,SqlSettings settings,DevCreationPlan plan,string principal,string requestId)
        => CreateJobCore(DevCreationPlan.Kind,actor.Name,plan.Type,plan.Database,
            new(settings,plan.Source?.Name??"",null,[],plan.Mode=="shrink",false,
                SourceDatabase:plan.SourceDatabase,UseDt:plan.Mode=="dt",Creation:plan),
            null,null,new(plan.Id,principal,requestId))!;

    internal WorkflowJob[] ActiveCreations() => GetJobsInternal(
        "WHERE kind='create-dev-database' AND status IN ('Queued','Running')",null);

    internal WorkflowJob[] CreationHistory() => GetJobsInternal(
        "WHERE kind='create-dev-database' AND status IN ('Succeeded','Failed','Interrupted') AND id IN (SELECT job_id FROM dev_create_resources) ORDER BY created_at DESC",null);

    internal Dictionary<string,WorkflowJob> CreationTargets(SqlSettings settings)
    {
        if(settings.Ras is null)return new(StringComparer.OrdinalIgnoreCase);
        return ActiveCreations().Concat(CreationHistory())
            .Where(x=>x.Target is not null && string.Equals(x.Request.Settings.Server,settings.Server,StringComparison.OrdinalIgnoreCase))
            .GroupBy(x=>x.Target!,StringComparer.OrdinalIgnoreCase).ToDictionary(x=>x.Key,x=>x.First(),StringComparer.OrdinalIgnoreCase);
    }

    internal Dictionary<string,string> CreationOwners(string server)
    {
        using var db=Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT name,owner FROM dev_create_owners WHERE server=$server";
        cmd.Parameters.AddWithValue("$server",server);
        using var rows=cmd.ExecuteReader();
        var results=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        while(rows.Read())results.Add(rows.GetString(0),rows.GetString(1));
        return results;
    }

    internal void SaveCreationOwner(string server,string database,string owner,string actor)
    {
        using var db=Open();
        using var tx=db.BeginTransaction();
        using var cmd=db.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="""
            INSERT INTO dev_create_owners(server,name,owner) VALUES($server,$name,$owner)
            ON CONFLICT(server,name) DO UPDATE SET owner=excluded.owner
            """;
        cmd.Parameters.AddWithValue("$server",server);
        cmd.Parameters.AddWithValue("$name",database);
        cmd.Parameters.AddWithValue("$owner",owner);
        cmd.ExecuteNonQuery();
        WriteAudit(db,tx,actor,"dev-create.owner",$"{database}: {owner}");
        tx.Commit();
    }

    internal DevCreationResource? ReadCreationResource(string id)
    {
        using var db=Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT value FROM dev_create_resources WHERE job_id=$id";
        cmd.Parameters.AddWithValue("$id",id);
        return cmd.ExecuteScalar() is string json ? JsonSerializer.Deserialize<DevCreationResource>(json) : null;
    }

    internal void SaveCreationResource(string id,DevCreationResource? value)
    {
        using var db=Open();
        using var cmd=db.CreateCommand();
        cmd.CommandText=value is null ? "DELETE FROM dev_create_resources WHERE job_id=$id" :
            "INSERT INTO dev_create_resources(job_id,value) VALUES($id,$value) ON CONFLICT(job_id) DO UPDATE SET value=excluded.value";
        cmd.Parameters.AddWithValue("$id",id);
        if(value is not null)cmd.Parameters.AddWithValue("$value",JsonSerializer.Serialize(value));
        cmd.ExecuteNonQuery();
    }
}

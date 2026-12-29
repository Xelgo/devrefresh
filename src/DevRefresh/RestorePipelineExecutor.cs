namespace DevRefresh;

public sealed class RestorePipelineExecutor(OneCDomainService oneC)
{
    public void Validate(SqlSettings settings,RestorePipeline? pipeline)
    {
        if(pipeline is null || pipeline.Operations.Length==0)return;
        foreach(var operation in pipeline.Operations)
        {
            RestorePipelineRules.Validate(pipeline.SourceType,pipeline.ArchiveFormat,operation.TargetDomain);
            if(operation.Kind!=RestorePipelineRules.WindowsDomain)throw new InputException("Неизвестная операция после восстановления.");
        }
        _=OneCConfiguration.Require(settings);
    }
    public Task<RestoreOperationResult[]> Apply(SqlSettings settings,RestorePipeline? pipeline,string target,string id,Action<string> progress,CancellationToken token,
        string? accessCode=null)
    {
        Validate(settings,pipeline);
        return pipeline is null || pipeline.Operations.Length==0 ? Task.FromResult(Array.Empty<RestoreOperationResult>())
            : oneC.Apply(settings,pipeline.Operations.Select(x=>x.TargetDomain).ToArray(),target,id,progress,token,accessCode);
    }
    internal Task<RestoreOperationResult[]> ChangeDomain(SqlSettings settings,string target,string domain,string id,
        Action<string> progress,Action<string> log,CancellationToken token) =>
        oneC.Apply(settings,[domain],target,id,progress,token,log:log);
    public Task RecoverPending()=>oneC.RecoverPending();
    internal Task<int> PauseUsers(SqlSettings settings,string target,string id,Func<int,Task> wait,CancellationToken token) =>
        oneC.PauseUsers(settings,target,id,wait,token);
}

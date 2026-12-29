using DevRefresh;
using Xunit;

namespace DevRefresh.Tests;

public sealed class OneCDomainWorkerTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("a87d817825ad4506901b693bc86f05db")]
    public void PassesExtensionCommandAndOnlyUsesPermissionCodeForLockedBase(string? permission)
    {
        string folder = Path.Combine(Path.GetTempPath(), "platform folder");
        var request = new OneCWorkerRequest(Guid.NewGuid().ToString("N"), "bp_dev_test", "private",
            new("cluster:2541", folder), ["CORP"], Path.Combine(folder, "job.log"), permission);
        var start = OneCDomainWorker.ClientStart(request);
        var args = start.ArgumentList;
        Assert.Equal(Path.Combine(folder, "1cv8.exe"), start.FileName);
        Assert.Equal("ENTERPRISE", args[0]);
        Assert.Equal(@"cluster:2541\bp_dev_test", args[args.IndexOf("/S") + 1]);
        Assert.Equal("DevRefresh.ChangeDomain=CORP", args[args.IndexOf("/C") + 1]);
        Assert.Equal(request.LogPath, args[args.IndexOf("/Out") + 1]);
        Assert.DoesNotContain("private", args);
        Assert.DoesNotContain("/Execute", args);
        if (permission is null) Assert.DoesNotContain("/UC", args);
        else Assert.Equal(permission, args[args.IndexOf("/UC") + 1]);
    }

    [Fact]
    public void ConfirmsCountsAndIgnoresUnrelatedStartupMessages()
    {
        var result = OneCDomainWorker.ParseResult(["startup", "DevRefresh:READY", "DevRefresh:OK=3|2|2"], 2, 3);
        Assert.Equal(new[] { 2, 2 }, result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("DevRefresh:READY")]
    [InlineData("DevRefresh:OK=2|1")]
    [InlineData("DevRefresh:OK=2|1\nDevRefresh:READY")]
    [InlineData("DevRefresh:READY\nDevRefresh:OK=0|0")]
    [InlineData("DevRefresh:READY\nDevRefresh:OK=2|3")]
    [InlineData("DevRefresh:READY\nDevRefresh:ERROR=failed\nDevRefresh:OK=2|1")]
    [InlineData("DevRefresh:READY\nDevRefresh:OK=2|1\nDevRefresh:OK=2|1")]
    public void RejectsIncompleteOrInconsistentResult(string output)
    {
        Assert.Throws<InputException>(() => OneCDomainWorker.ParseResult(output.Split('\n'), 1, 2));
    }
}

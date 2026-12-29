using Microsoft.Data.SqlClient;
using Xunit;

namespace DevRefresh.Tests;

public sealed class DevRasRegistrationTests
{
    [Theory]
    [InlineData("DevRefreshStage_0123456789abcdef0123456789abcdef")]
    [InlineData("demo_dev_owner")]
    public void RegistrationAllowsServerLicensesAndKeepsScheduledJobsDisabled(string name)
    {
        var args=DevRas.RegistrationArguments("localhost",name,name,"DevRefresh:test",new SqlConnectionStringBuilder());

        Assert.Equal("create",args[0]);
        Assert.Contains($"--name={name}",args);
        Assert.Contains($"--db-name={name}",args);
        Assert.Equal("--license-distribution=allow",Assert.Single(args,x=>x.StartsWith("--license-distribution=")));
        Assert.Contains("--scheduled-jobs-deny=on",args);
    }
}

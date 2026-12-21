using Microsoft.Data.SqlClient;
using TheLibrary.Server.Data;
using Xunit;

namespace TheLibrary.Server.Tests;

public class RecompileHintInterceptorTests
{
    [Fact]
    public void Tagged_Query_Gets_Option_Recompile_Once()
    {
        using var cmd = new SqlCommand($"-- {QueryHints.Recompile}\n\nSELECT 1 FROM [Books] AS [b]\n");
        RecompileHintInterceptor.Apply(cmd);
        RecompileHintInterceptor.Apply(cmd); // retries re-run interceptors: must not double up
        Assert.EndsWith("OPTION (RECOMPILE)", cmd.CommandText);
        Assert.Equal(1, cmd.CommandText.Split("OPTION (RECOMPILE)").Length - 1);
    }

    [Fact]
    public void Untagged_Query_Is_Left_Alone()
    {
        using var cmd = new SqlCommand("-- some other tag\n\nSELECT 1");
        RecompileHintInterceptor.Apply(cmd);
        Assert.Equal("-- some other tag\n\nSELECT 1", cmd.CommandText);
    }
}

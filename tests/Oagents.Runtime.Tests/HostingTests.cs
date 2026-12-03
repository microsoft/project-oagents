using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Oagents.Hosting;
using Orleans.Durable.Journaling.Json;

namespace Oagents.Runtime.Tests;

public sealed class HostingTests
{
    // Without this metadata no agent activates, unless a Durable Jobs store happens to bring it (spike S5, upstream issue 1).
    [Fact]
    public void TheJsonJournalCanWriteTheStateManagersOwnTypes()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.UseOrleans(silo => silo.UseLocalhostClustering().AddOagents());
        using var host = builder.Build();

        var options = host.Services.GetRequiredService<IOptions<JsonJournalOptions>>().Value.SerializerOptions;
        Assert.All([typeof(string), typeof(uint), typeof(DateTime)], type => Assert.NotNull(options.TypeInfoResolver?.GetTypeInfo(type, options)));
    }
}

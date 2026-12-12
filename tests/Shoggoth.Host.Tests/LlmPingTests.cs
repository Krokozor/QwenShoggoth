using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Shoggoth.Core.Slots;
using Shoggoth.Infrastructure.Llm;

namespace Shoggoth.Host.Tests;

public class LlmPingTests
{
    [Fact]
    public async Task PingAsync_UsesOnlyTheCurrentEndpointsKey()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var server = builder.Build();
        server.MapPost("/private/v1/chat/completions", (HttpRequest request) =>
            request.Headers.Authorization == "Bearer test-key"
                ? Results.Ok(new { model = "private" })
                : Results.Unauthorized());
        server.MapPost("/public/v1/chat/completions", (HttpRequest request) =>
            request.Headers.ContainsKey("Authorization")
                ? Results.BadRequest()
                : Results.Ok(new { model = "public" }));
        await server.StartAsync();

        var root = server.Urls.Single();
        var secured = new ServerEndpoint { Id = "a", BaseUrl = root + "/private/v1", ApiKey = "test-key" };
        var anonymous = new ServerEndpoint { Id = "b", BaseUrl = root + "/public/v1" };

        var first = await LlmPing.PingAsync(secured);
        Assert.True(first.Success, first.Error);
        Assert.Equal("private", first.Model);

        var second = await LlmPing.PingAsync(anonymous);
        Assert.True(second.Success, second.Error);
        Assert.Equal("public", second.Model);

        secured.ApiKey = "wrong-key";
        var denied = await LlmPing.PingAsync(secured);
        Assert.False(denied.Success);
        Assert.Contains("401", denied.Error);
    }
}

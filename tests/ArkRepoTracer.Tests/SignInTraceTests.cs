using System.Text;
using System.Text.Json.Nodes;
using Ark.oAuth;
using ArkRepoTracer.Services;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Tests;

public class SignInTraceTests
{
    private static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Jwt(string payload) => $"{B64("{\"alg\":\"RS256\",\"typ\":\"at+jwt\"}")}.{B64(payload)}.c2lnbmF0dXJl";

    [Fact]
    public void Keeps_only_the_claims_that_explain_access()
    {
        var token = Jwt("{\"iss\":\"https://idp/t\",\"aud\":\"api\",\"sub\":\"admin\",\"client_id\":\"ark_repo_tracer\"," +
                        "\"scope\":\"openid profile\",\"ark_claims\":[\"ark_repo_tracer.admin\",\"email\"],\"jti\":\"j1\",\"sid\":\"s1\",\"exp\":2}");

        var read = SignInTrace.ReadAccessToken(token);

        Assert.Equal("at+jwt", read["typ"]!.ToString());
        Assert.Equal("admin", read["sub"]!.ToString());
        Assert.Equal(new[] { "ark_repo_tracer.admin", "email" }, read["ark_claims"]!.AsArray().Select(n => n!.ToString()));
        Assert.True(read["ark_claims_present"]!.GetValue<bool>());
        Assert.False(read.ContainsKey("jti"));
        Assert.False(read.ContainsKey("sid"));
        Assert.DoesNotContain("c2lnbmF0dXJl", read.ToJsonString());
        Assert.DoesNotContain(token, read.ToJsonString());
    }

    [Fact]
    public void Says_outright_when_the_token_has_no_ark_claims()
    {
        var read = SignInTrace.ReadAccessToken(Jwt("{\"sub\":\"admin\",\"client_id\":\"ark_repo_tracer\"}"));

        Assert.False(read["ark_claims_present"]!.GetValue<bool>());
        Assert.Null(read["ark_claims"]);
    }

    [Theory]
    [InlineData(null, "{\"present\":false}")]
    [InlineData("", "{\"present\":false}")]
    [InlineData("opaque-reference-token", "{\"present\":true,\"format\":\"opaque (not a JWT)\"}")]
    [InlineData("!!!.@@@.###", "{\"present\":true,\"format\":\"unreadable\"}")]
    public void Survives_tokens_it_cannot_read(string? token, string expected)
        => Assert.Equal(expected, SignInTrace.ReadAccessToken(token).ToJsonString());

    [Fact]
    public void Hooks_on_after_the_ark_client_without_replacing_its_sign_in_gate()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ark_oauth_client:Authority"] = "https://idp.example/tenant",
            ["ark_oauth_client:ClientId"] = "ark_repo_tracer",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IWebHostEnvironment>(new Env());
        services.Configure<TracerOptions>(o => o.DataPath = Path.Combine(Path.GetTempPath(), "ark-rt-trace-test"));
        services.AddArkOidcClient(config, ArkAccess.Configure);

        var plain = services.BuildServiceProvider().GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
            .Get(ArkOidcClient.OidcScheme).Events.OnTicketReceived;
        services.AddSignInTrace();
        var traced = services.BuildServiceProvider().GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
            .Get(ArkOidcClient.OidcScheme).Events.OnTicketReceived;

        Assert.NotNull(plain);
        Assert.NotNull(traced);
        Assert.NotEqual(plain!.Method, traced!.Method);   // wrapped, so the gate runs first and then the trace
    }

    private sealed class Env : IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ApplicationName { get; set; } = "ArkRepoTracer";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public string EnvironmentName { get; set; } = Environments.Development;
    }
}

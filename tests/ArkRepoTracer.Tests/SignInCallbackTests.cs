using Ark.oAuth;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ArkRepoTracer.Tests;

/// <summary>
/// How the identity server's answer reaches /signin-oidc. As a query string it carries
/// iss=https://…, which the host's firewall refuses with a 403 before the application runs.
/// </summary>
public class SignInCallbackTests
{
    private static OpenIdConnectOptions Options(string? responseMode)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ark_oauth_client:Authority"] = "https://idp.example/tenant",
            ["ark_oauth_client:ClientId"] = "ark_repo_tracer",
        };
        if (responseMode != null) settings["ark_oauth_client:ResponseMode"] = responseMode;
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddArkOidcClient(config, ArkAccess.Configure);
        services.AddArkResponseMode(config);
        return services.BuildServiceProvider().GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
            .Get(ArkOidcClient.OidcScheme);
    }

    [Theory]
    [InlineData("form_post")]
    [InlineData(" Form_Post ")]
    public void The_answer_comes_in_a_post_body_when_asked(string setting)
        => Assert.Equal("form_post", Options(setting).ResponseMode);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("query")]
    public void Otherwise_the_ark_client_decides(string? setting)
        => Assert.Equal("query", Options(setting).ResponseMode);

    [Fact]
    public void The_cookies_the_callback_needs_survive_a_post_from_another_site()
    {
        // The identity server's page posts to /signin-oidc from its own site. A browser sends only
        // SameSite=None cookies with such a request, and the handler cannot match the answer to the
        // sign-in it started without these two.
        var o = Options("form_post");
        Assert.Equal(SameSiteMode.None, o.CorrelationCookie.SameSite);
        Assert.Equal(SameSiteMode.None, o.NonceCookie.SameSite);
        Assert.Equal(CookieSecurePolicy.Always, o.CorrelationCookie.SecurePolicy);
        Assert.Equal(CookieSecurePolicy.Always, o.NonceCookie.SecurePolicy);
    }

    [Fact]
    public void The_shipped_settings_ask_for_a_form_post()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        if (!File.Exists(path)) return;   // the application's settings are not copied beside every test run
        var config = new ConfigurationBuilder().AddJsonFile(path).Build();
        Assert.Equal("form_post", config["ark_oauth_client:ResponseMode"]);
    }
}

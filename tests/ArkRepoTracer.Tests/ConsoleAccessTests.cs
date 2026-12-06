using System.Reflection;
using System.Security.Claims;
using Ark.oAuth;
using ArkRepoTracer.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ArkRepoTracer.Tests;

public class ConsoleAccessTests
{
    // The name is a contract with the Access mapping on the Ark identity server: renaming it here
    // locks every admin out until the mapping is renamed too.
    [Fact]
    public void Admin_claim_is_the_one_mapped_on_the_identity_server()
        => Assert.Equal("ark_repo_tracer.admin", ArkAccess.Admin);

    [Fact]
    public void Sign_in_is_refused_without_the_admin_claim_whatever_the_settings_say()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ark_oauth_client:Authority"] = "https://idp.example/tenant",
            ["ark_oauth_client:ClientId"] = "ark_repo_tracer",
            ["ark_oauth_client:AccountSwitch:RequireArkClaims"] = "false",
            ["ark_oauth_client:AccountSwitch:RequiredClaims:0"] = "anything",
        }).Build();
        var services = new ServiceCollection();
        services.AddArkOidcClient(config, ArkAccess.Configure);

        var bound = services.BuildServiceProvider().GetRequiredService<ArkAuthConfig>();

        Assert.True(bound.AccountSwitch.RequireArkClaims);
        Assert.Equal(new[] { ArkAccess.Admin }, bound.AccountSwitch.RequiredClaims!);
    }

    [Fact]
    public void Console_page_requires_the_admin_role()
    {
        var index = typeof(ConsoleController).GetMethod(nameof(ConsoleController.Index))!;
        Assert.Contains(index.GetCustomAttributes<AuthorizeAttribute>(), a => a.Roles == ArkAccess.Admin);
    }

    [Fact]
    public void Console_lists_the_ark_claims_the_client_projected_as_roles()
    {
        // The Ark client projects ark_claims onto "role", not onto ClaimTypes.Role.
        var identity = new ClaimsIdentity(
            [new Claim("name", "Ada"), new Claim("sub", "u-1"), new Claim("role", ArkAccess.Admin), new Claim("role", "a.other")],
            "ark", nameType: "name", roleType: "role");
        var controller = new ConsoleController
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } },
        };

        var model = Assert.IsType<ConsoleViewModel>(Assert.IsType<ViewResult>(controller.Index()).Model);

        Assert.Equal(new[] { "a.other", ArkAccess.Admin }, model.Claims);
        Assert.Equal("Ada", model.Name);
    }
}

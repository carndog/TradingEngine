using System.Net;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using TradingEngine.Client.Components;

namespace TradingEngine.Client.Tests.Components;

[TestFixture]
public sealed class DeploymentEnvironmentBadgeTests
{
    [TestCase("Production", "Production")]
    [TestCase("Development", "Development")]
    [TestCase("unexpected-private-value", "Unknown")]
    public void Render_WithDeploymentLabel_ShowsOnlyRecognisedEnvironment(string value, string expected)
    {
        StubHttpMessageHandler handler = new();
        handler.Enqueue(StubHttpMessageHandler.Json(HttpStatusCode.OK,
            $$"""{"application":"Test","version":"1","commit":"test","deploymentEnvironment":"{{value}}"}"""));
        using BunitContext context = new();
        context.Services.AddSingleton(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });

        IRenderedComponent<DeploymentEnvironmentBadge> component = context.Render<DeploymentEnvironmentBadge>();

        component.WaitForAssertion(() => Assert.That(component.Find("[role=status]").TextContent,
            Is.EqualTo($"Environment: {expected}")));
    }

    [Test]
    public void Render_WhenVersionFails_DoesNotClaimAnEnvironment()
    {
        StubHttpMessageHandler handler = new();
        handler.Enqueue(StubHttpMessageHandler.Json(HttpStatusCode.ServiceUnavailable, "{}"));
        using BunitContext context = new();
        context.Services.AddSingleton(new HttpClient(handler) { BaseAddress = new Uri("http://localhost/") });

        IRenderedComponent<DeploymentEnvironmentBadge> component = context.Render<DeploymentEnvironmentBadge>();

        component.WaitForAssertion(() => Assert.That(component.Markup, Does.Contain("Environment: Unavailable")));
    }
}

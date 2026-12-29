using System;
using System.Reflection;
using Jellyfin.Plugin.Federation.Api;
using Jellyfin.Plugin.Federation.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Xunit;

namespace Jellyfin.Plugin.Federation.Tests;

public class DashboardResponsePolicyTests
{
    [Theory]
    [InlineData(typeof(FederationHealthController), nameof(FederationHealthController.Snapshot), true)]
    [InlineData(typeof(PlexMetadataSetupController), nameof(PlexMetadataSetupController.Status), true)]
    [InlineData(typeof(PlexController), nameof(PlexController.GetCompanionConnectCode), true)]
    [InlineData(typeof(PlexController), nameof(PlexController.ReceivePlexOffer), false)]
    [InlineData(typeof(FederationController), nameof(FederationController.GetClientCatalog), false)]
    [InlineData(typeof(UnrelatedController), nameof(UnrelatedController.Settings), false)]
    public void OnlyElevatedPluginActionsReceiveDashboardHeaders(Type type, string name, bool elevated)
    {
        var application = new ApplicationModel();
        var controller = new ControllerModel(type.GetTypeInfo(), type.GetCustomAttributes(true));
        var method = type.GetMethod(name)!;
        var action = new ActionModel(method, method.GetCustomAttributes(true));
        application.Controllers.Add(controller);
        controller.Actions.Add(action);
        var policy = new DashboardResponsePolicy();
        policy.Apply(application);
        if (!elevated)
        {
            Assert.Empty(action.Filters);
            return;
        }

        Assert.Same(policy, Assert.Single(action.Filters));
        var http = new DefaultHttpContext();
        var mvc = new ActionContext(http, new RouteData(), new ActionDescriptor());
        policy.OnResultExecuting(new ResultExecutingContext(mvc, action.Filters, new OkResult(), this));
        Assert.Equal("private, no-store", http.Response.Headers.CacheControl.ToString());
        Assert.Equal("no-referrer", http.Response.Headers["Referrer-Policy"].ToString());
        Assert.Equal("nosniff", http.Response.Headers["X-Content-Type-Options"].ToString());
    }

    [Authorize(Policy = "RequiresElevation")]
    private sealed class UnrelatedController
    {
        public void Settings() { }
    }
}

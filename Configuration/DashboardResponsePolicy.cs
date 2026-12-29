using System;
using System.Linq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Federation.Configuration;

// Apply only to this plugin's elevated actions during MVC discovery. Viewer
// ETags, media ranges, and unrelated Jellyfin controllers keep their policies.
internal sealed class DashboardResponsePolicy : IApplicationModelConvention, IAlwaysRunResultFilter
{
    public void Apply(ApplicationModel application)
    {
        foreach (var controller in application.Controllers)
        {
            if (controller.ControllerType.Assembly != typeof(DashboardResponsePolicy).Assembly) continue;
            foreach (var action in controller.Actions)
            {
                if (controller.Attributes.Concat(action.Attributes).OfType<IAuthorizeData>()
                    .Any(auth => string.Equals(auth.Policy, "RequiresElevation", StringComparison.Ordinal)))
                    action.Filters.Add(this);
            }
        }
    }

    public void OnResultExecuting(ResultExecutingContext context)
    {
        var headers = context.HttpContext.Response.Headers;
        headers.CacheControl = "private, no-store";
        headers["Referrer-Policy"] = "no-referrer";
        headers["X-Content-Type-Options"] = "nosniff";
    }

    public void OnResultExecuted(ResultExecutedContext context) { }
}

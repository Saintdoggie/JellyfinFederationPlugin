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
            // The optional Plex endpoints live in their own assembly even
            // when the add-in is installed via the standalone plugin.
            var assembly = controller.ControllerType.Assembly;
            if (assembly != typeof(DashboardResponsePolicy).Assembly
                && assembly.GetName().Name != "Jellyfin.Plugin.Federation.Plex") continue;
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

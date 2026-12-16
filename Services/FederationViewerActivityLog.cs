using System;
using System.Threading.Tasks;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Events.Session;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Federation.Services
{
    /// <summary>Keep remote playback sessions visible live without recording them as local device connections.</summary>
    internal static class FederationViewerActivityLog
    {
        private const string StockLoggerNamespace = "Jellyfin.Server.Implementations.Events.Consumers.Session.";

        internal static void Register(IServiceCollection services)
        {
            // These stock consumers log any session with a display name, even a
            // userless synthetic session. Leave all other consumers registered so
            // Jellyfin and other plugins still receive the normal lifecycle events.
            Decorate<SessionStartedEventArgs>(services, "SessionStartedLogger", e => e.Argument);
            Decorate<SessionEndedEventArgs>(services, "SessionEndedLogger", e => e.Argument);
        }

        private static void Decorate<T>(IServiceCollection services, string logger, Func<T, SessionInfo> sessionOf)
            where T : EventArgs
        {
            var consumer = typeof(IEventConsumer<T>);
            for (var i = 0; i < services.Count; i++)
            {
                var original = services[i];
                var implementation = original.ImplementationType;
                if (original.ServiceType == consumer && implementation?.FullName == StockLoggerNamespace + logger)
                {
                    services[i] = ServiceDescriptor.Describe(consumer, provider => new LocalSessionLogger<T>(
                        (IEventConsumer<T>)ActivatorUtilities.CreateInstance(provider, implementation), sessionOf), original.Lifetime);
                }
            }
        }

        private sealed class LocalSessionLogger<T>(IEventConsumer<T> inner, Func<T, SessionInfo> sessionOf) : IEventConsumer<T>
            where T : EventArgs
        {
            public Task OnEvent(T eventArgs)
            {
                var session = sessionOf(eventArgs);
                return session.UserId == Guid.Empty && session.DeviceId?.StartsWith(FederationRemoteViewerService.DeviceIdPrefix, StringComparison.Ordinal) == true
                    ? Task.CompletedTask
                    : inner.OnEvent(eventArgs);
            }
        }
    }
}
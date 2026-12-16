using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Schuly.Plugin.Abstractions;
using Schuly.Plugin.Abstractions.Linking;
using Schuly.Plugin.Moodle.Data;
using Schuly.Plugin.Moodle.Infrastructure;
using Schuly.Plugin.Moodle.Services;

namespace Schuly.Plugin.Moodle
{
    public class MoodlePlugin : ISchulyPlugin
    {
        public const string PluginName = "Moodle";

        public static readonly string PluginVersion = typeof(MoodlePlugin).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

        public string Name => PluginName;
        public string Version => PluginVersion;

        public void ConfigureServices(IServiceCollection services, PluginServiceContext context)
        {
            services.AddDbContext<MoodleDbContext>(options => options.UseNpgsql(context.ConnectionString));

            services.AddSingleton<MoodleInstances>();
            services.AddSingleton<MoodleApiClient>();
            services.AddScoped<MicrosoftMoodleClient>();
            services.AddScoped<MoodleTokenStore>();
            services.AddScoped<MoodleSession>();

            services.AddSingleton<MoodleSyncTask>();
            services.AddSingleton<IPluginBackgroundTask>(sp => sp.GetRequiredService<MoodleSyncTask>());
            services.AddSingleton<MoodleSyncLauncher>();

            services.AddScoped<MoodleLinkProvider>();
            services.AddScoped<ILinkProvider>(sp => sp.GetRequiredService<MoodleLinkProvider>());
            services.AddScoped<IPluginEventHandler<PluginUserPurgeEvent>, MoodleUserPurgeHandler>();
        }

        public void ConfigureEndpoints(IEndpointRouteBuilder endpoints) { }

        public async Task MigrateAsync(IServiceProvider serviceProvider, CancellationToken cancellationToken = default)
        {
            using var scope = serviceProvider.CreateScope();
            await scope.ServiceProvider.GetRequiredService<MoodleDbContext>().Database.MigrateAsync(cancellationToken);
        }
    }
}

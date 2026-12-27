using Microsoft.Extensions.DependencyInjection;
using Nexo.Core.Accounts;
using Nexo.Core.Configuration;
using Nexo.Core.Content;
using Nexo.Core.Contracts.Accounts;
using Nexo.Core.Contracts.Content;
using Nexo.Core.Contracts.Downloads;
using Nexo.Core.Contracts.Instances;
using Nexo.Core.Contracts.Java;
using Nexo.Core.Contracts.News;
using Nexo.Core.Contracts.Settings;
using Nexo.Core.Contracts.Launcher;
using Nexo.Core.Diagnostics;
using Nexo.Core.Download;
using Nexo.Core.Java;
using Nexo.Core.Minecraft;
using Nexo.Core.News;
using Nexo.Core.Storage;

namespace Nexo.Core.DependencyInjection;

public static class NexoServiceCollectionExtensions
{
    public static IServiceCollection AddNexoCore(this IServiceCollection services)
    {
        services.AddSingleton(_ => new HttpClient(new ServiceHttpHandler()) { Timeout = TimeSpan.FromMinutes(10) });
        services.AddKeyedSingleton<HttpClient>("resources", (provider, _) => new HttpClient(
            new SettingsAwareHttpMessageHandler(provider.GetRequiredService<IGlobalSettingsService>(),
                diagnostics: provider.GetRequiredService<IDiagnosticsService>()),
            disposeHandler: true)
        { Timeout = TimeSpan.FromMinutes(10) });
        services.AddSingleton<IDiagnosticsService, DiagnosticsService>();
        services.AddSingleton<IGlobalSettingsService, GlobalSettingsService>();
        services.AddSingleton<IJavaManagerService, JavaManagerService>();
        services.AddSingleton<IGameAuthenticationService, GameAuthenticationService>();
        services.AddSingleton<IVersionSetupService, VersionSetupService>();
        services.AddSingleton<MinecraftLauncherFactory>();
        services.AddSingleton<GlobalBandwidthLimiter>();
        services.AddSingleton<IInstanceService, InstanceService>();
        services.AddSingleton<IInstanceContentService, InstanceContentService>();
        services.AddSingleton<IGameCoreInstallService, GameCoreInstallService>();
        services.AddSingleton<IDownloadCenterService, DownloadCenterService>();
        services.AddSingleton<ILauncherNewsService, LauncherNewsService>();
        services.AddSingleton<IGameFolderMigrationService, GameFolderMigrationService>();
        return services;
    }
}

using GameCore.Abstractions;
using GameCore.Kernel;

namespace GameCore.Platforms
{
    /// <summary>
    /// Registers <see cref="IPlatformService"/>.
    /// <code>container.Install(new PlatformModuleInstaller(settings)); ... Core.Get&lt;IPlatformService&gt;().UnlockAchievement("FIRST_WIN");</code>
    /// </summary>
    public sealed class PlatformModuleInstaller : IModuleInstaller
    {
        private readonly PlatformSettings _settings;

        public PlatformModuleInstaller(PlatformSettings settings) => _settings = settings;

        public void Install(ServiceContainer container)
        {
            container.RegisterSingleton<IPlatformService>(scope =>
            {
                scope.TryResolve<IStorageService>(out var storage);
                scope.TryResolve<IEventBus>(out var events);
                scope.TryResolve<ILogService>(out var log);
                return new PlatformService(_settings, storage, events, log);
            });
        }
    }
}

using GameCore.Kernel;
using UnityEngine;

namespace GameCore.Platforms
{
    /// <summary>Scene installer: add next to your AppBootstrapper / GameCoreRoot and assign the settings asset.</summary>
    [AddComponentMenu("GameCore/Platform Installer")]
    public sealed class PlatformInstallerBehaviour : MonoModuleInstaller
    {
        [SerializeField] private PlatformSettings _settings;

        public override void Install(ServiceContainer container) => container.Install(new PlatformModuleInstaller(_settings));
    }
}

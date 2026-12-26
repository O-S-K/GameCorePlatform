using System;
using UnityEngine;

namespace GameCore.Platforms
{
    [CreateAssetMenu(menuName = "GameCore/Platform Settings", fileName = "PlatformSettings")]
    [GameCoreSettings("Packages/Platform")]
    public sealed class PlatformSettings : ScriptableObject
    {
        [Tooltip("Your Steam App ID. 0 turns Steam off. Needs the Steamworks.NET package.")]
        public uint SteamAppId;

        [Tooltip("Sign in to Game Center on iOS. The Xcode project needs the Game Center capability.")]
        public bool UseGameCenter;

        [Tooltip("Achievements and leaderboards whose id in the Play Console differs from the one the game uses.")]
        public StoreId[] GooglePlayIds = Array.Empty<StoreId>();

        [Serializable]
        public struct StoreId
        {
            [Tooltip("The id in game code, for example FIRST_WIN.")] public string Id;
            [Tooltip("The id from the Play Console, for example CgkI...")] public string InStore;
        }
    }
}

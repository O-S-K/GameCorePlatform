using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using UnityEditor;
using UnityEditor.Build;

[assembly: InternalsVisibleTo("GameCore.Platform.Tests")]

namespace GameCore.Platforms.Editor
{
    /// <summary>Which stores can run in this project, and what is missing.</summary>
    internal static class PlatformSetup
    {
        public const string SteamworksUrl = "https://github.com/rlabrecque/Steamworks.NET.git?path=/com.rlabrecque.steamworks.net#2025.165.0";
        public const string GoogleDefine = "GAMECORE_GOOGLE_PLAY";
        public const string SteamAppIdFile = "steam_appid.txt"; // in the project folder, read by Steam when the game runs in the Editor

        public static bool SteamInstalled => IsLoaded("GameCore.Platform.Steam");
        public static bool GooglePluginInstalled => IsLoaded("Google.Play.Games");
        public static bool GoogleAdapterCompiled => IsLoaded("GameCore.Platform.GooglePlay");

        private static bool IsLoaded(string assembly) => AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == assembly);

        public static bool HasGoogleDefine
        {
            get => Defines().Contains(GoogleDefine);
            set
            {
                List<string> defines = Defines();
                if (value == defines.Contains(GoogleDefine)) return;
                if (value) defines.Add(GoogleDefine);
                else defines.Remove(GoogleDefine);
                PlayerSettings.SetScriptingDefineSymbols(NamedBuildTarget.Android, string.Join(";", defines));
            }
        }

        private static List<string> Defines() =>
            PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Android).Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();

        public static bool SteamAppIdFileMatches(uint appId) =>
            File.Exists(SteamAppIdFile) && File.ReadAllText(SteamAppIdFile).Trim() == appId.ToString();

        /// <summary>Mistakes in the Google id table that would silently send nothing, or to the wrong place.</summary>
        public static List<string> IdProblems(PlatformSettings.StoreId[] ids)
        {
            var problems = new List<string>();
            var seen = new HashSet<string>();
            for (int i = 0; i < ids.Length; i++)
            {
                string id = ids[i].Id, inStore = ids[i].InStore?.Trim();
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(inStore))
                {
                    problems.Add($"Google Play Ids, row {i}: {(string.IsNullOrEmpty(id) ? "the id used in game code" : $"the Play Console id of '{id}'")} is empty.");
                    continue;
                }
                if (id != id.Trim()) problems.Add($"Google Play Ids, row {i}: '{id}' starts or ends with a space.");
                if (!seen.Add(id)) problems.Add($"Google Play Ids: '{id}' is listed twice; the last one is used.");
                if (!inStore.StartsWith("Cgk", StringComparison.Ordinal)) problems.Add($"Google Play Ids: '{inStore}' does not look like a Play Console id (CgkI...).");
            }
            return problems;
        }
    }
}

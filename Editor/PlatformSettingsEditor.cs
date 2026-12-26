using System;
using System.IO;
using System.Linq;
using Cysharp.Threading.Tasks;
using GameCore.Editor.Dashboard;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEngine;

namespace GameCore.Platforms.Editor
{
    /// <summary>The settings, what each store still needs, and in Play Mode buttons to try achievements and scores.</summary>
    [CustomEditor(typeof(PlatformSettings))]
    internal sealed class PlatformSettingsEditor : UnityEditor.Editor
    {
        private const uint ValveTestApp = 480;

        private string _achievement = "";
        private string _leaderboard = "";
        private int _score = 100;
        private string _result = "";

        public override bool RequiresConstantRepaint() => Application.isPlaying;

        public override void OnInspectorGUI()
        {
            DrawDefaultInspector();
            var settings = (PlatformSettings)target;
            DrawSteam(settings.SteamAppId);
            DrawGoogle(settings);
            if (Application.isPlaying) DrawTry();
        }

        private static void DrawSteam(uint appId)
        {
            Header("Steam");
            bool installed = PlatformSetup.SteamInstalled;
            if (appId == 0)
            {
                Note(MessageType.None, installed ? "Off. Enter your Steam App ID to turn it on (480 is Valve's test app)." : "Off.");
                return;
            }
            if (!installed)
            {
                Note(MessageType.Error, "Steamworks.NET 2025.165.0 is not installed, so Steam does not run.");
                Fix("Install it", () => Client.Add(PlatformSetup.SteamworksUrl));
                return;
            }
            if (appId == ValveTestApp) Note(MessageType.Warning, "480 is Valve's test app. Enter your own App ID before you release.");
            if (PlatformSetup.SteamAppIdFileMatches(appId))
            {
                Note(MessageType.Info, "Ready. Keep the Steam client open to use it in the Editor.");
                return;
            }
            Note(MessageType.Warning, $"{PlatformSetup.SteamAppIdFile} in the project folder does not contain {appId}, so Steam does not start in the Editor. Builds are not affected.");
            Fix("Write the file", () => File.WriteAllText(PlatformSetup.SteamAppIdFile, appId.ToString()));
        }

        private static void DrawGoogle(PlatformSettings settings)
        {
            Header("Google Play Games (Android)");
            if (PlatformSetup.GooglePluginInstalled && !PlatformSetup.GoogleAdapterCompiled && !PlatformSetup.HasGoogleDefine)
            {
                Note(MessageType.Warning, $"Google's plugin is installed, but {PlatformSetup.GoogleDefine} is not set for Android, so it is not used.");
                Fix("Add the define", () => PlatformSetup.HasGoogleDefine = true);
            }
            else if (!PlatformSetup.GooglePluginInstalled && PlatformSetup.HasGoogleDefine)
            {
                Note(MessageType.Error, $"{PlatformSetup.GoogleDefine} is set for Android, but Google's plugin is not installed. Import it, or remove the define.");
                Fix("Remove the define", () => PlatformSetup.HasGoogleDefine = false);
            }
            else if (!PlatformSetup.GooglePluginInstalled)
            {
                Note(MessageType.None, "Off. Import Google's plugin 2.x (.unitypackage) to turn it on.");
            }
            else
            {
                Note(MessageType.Info, "Ready. It only runs on a device: the Editor stays local.");
            }

            foreach (string problem in PlatformSetup.IdProblems(settings.GooglePlayIds)) Note(MessageType.Warning, problem);
        }

        private void DrawTry()
        {
            Header("Try it");
            if (!Core.IsReady || !Core.TryGet<IPlatformService>(out var platform))
            {
                Note(MessageType.Warning, "The service is not running. Add \"GameCore/Platform Installer\" next to your GameCoreRoot, or install PlatformModuleInstaller in code.");
                return;
            }

            EditorGUILayout.LabelField("Running on", platform.Name);
            EditorGUILayout.LabelField("Player", platform.PlayerName);
            if (platform.IsSignedIn) Note(MessageType.Warning, $"These buttons change the real {platform.Name} account.");

            _achievement = EditorGUILayout.TextField("Achievement", _achievement);
            using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(_achievement)))
                if (GUILayout.Button("Unlock", GUILayout.Width(110f)))
                {
                    platform.UnlockAchievement(_achievement);
                    _result = platform.IsAchievementUnlocked(_achievement) ? $"'{_achievement}' is unlocked." : $"'{_achievement}' was not unlocked. Does {platform.Name} know this id?";
                }

            _leaderboard = EditorGUILayout.TextField("Leaderboard", _leaderboard);
            _score = EditorGUILayout.IntField("Score", _score);
            using (new EditorGUI.DisabledScope(string.IsNullOrWhiteSpace(_leaderboard)))
                if (GUILayout.Button("Send score", GUILayout.Width(110f))) SendAsync(platform, _leaderboard, _score).Forget();

            if (_result.Length > 0) Note(MessageType.None, _result);
            if (Event.current.type == EventType.Repaint) GameCoreEditorUI.Repaint(); // the Hub does not ask RequiresConstantRepaint
        }

        private async UniTaskVoid SendAsync(IPlatformService platform, string leaderboard, int score)
        {
            _result = "Sending...";
            if (!await platform.SubmitScoreAsync(leaderboard, score))
            {
                _result = $"The score was not sent to '{leaderboard}'. See the Console.";
                return;
            }
            var top = await platform.GetScoresAsync(leaderboard);
            _result = $"Sent. Top of '{leaderboard}':\n" + string.Join("\n", top.Select(s => $"#{s.Rank}  {s.PlayerName}  {s.Score}"));
        }

        private static void Header(string title)
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField(title, EditorStyles.boldLabel);
        }

        private static void Note(MessageType type, string message) => EditorGUILayout.HelpBox(message, type);

        // After the layout is finished: fixes recompile or start an install.
        private static void Fix(string button, Action fix)
        {
            if (GUILayout.Button(button, GUILayout.Width(130f))) EditorApplication.delayCall += () => fix();
        }
    }
}

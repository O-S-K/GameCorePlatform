// In the Editor with a mobile build target, Steamworks.NET compiles to nothing.
#if UNITY_STANDALONE_WIN || UNITY_STANDALONE_LINUX || UNITY_STANDALONE_OSX
using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using GameCore.Kernel;
using Steamworks;
using UnityEngine;

[assembly: UnityEngine.Scripting.AlwaysLinkAssembly] // nothing references this assembly, it registers itself

namespace GameCore.Platforms.Steam
{
    /// <summary>Steam through Steamworks.NET. Starts when the settings have an App ID and the Steam client is running.</summary>
    internal sealed class SteamPlatform : IPlatformProvider
    {
        private static readonly TimeSpan s_Timeout = TimeSpan.FromSeconds(15);

        private readonly AppId_t _appId;
        private readonly Dictionary<string, SteamLeaderboard_t> _leaderboards = new();
        private readonly HashSet<object> _pendingCalls = new(); // Steamworks.NET drops results that nothing references
        private Callback<GameOverlayActivated_t> _overlay;
        private bool _running;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Register() =>
            PlatformService.Providers.Add(settings => settings.SteamAppId == 0 ? null : new SteamPlatform(settings.SteamAppId));

        private SteamPlatform(uint appId) => _appId = new AppId_t(appId);

        public string Name => "Steam";
        public string PlayerId => SteamUser.GetSteamID().m_SteamID.ToString();
        public string PlayerName => SteamFriends.GetPersonaName();
        public bool IsHandheld => SteamUtils.GetSteamHardwareDefaultConfig() == ESteamHardwareDefaultConfig.k_ESteamHardwareDefaultConfigSteamDeck;
        public event Action<bool> OverlayChanged;

        public SystemLanguage Language
        {
            get
            {
                string name = SteamApps.GetCurrentGameLanguage();
                return name switch
                {
                    "schinese" => SystemLanguage.ChineseSimplified,
                    "tchinese" => SystemLanguage.ChineseTraditional,
                    "koreana" => SystemLanguage.Korean,
                    "brazilian" => SystemLanguage.Portuguese,
                    "latam" => SystemLanguage.Spanish,
                    _ => Enum.TryParse(name, true, out SystemLanguage language) ? language : SystemLanguage.English
                };
            }
        }

        public UniTask<bool> StartAsync(bool interactive, ILogService log, CancellationToken ct) => UniTask.FromResult(Start(log));

        private bool Start(ILogService log)
        {
            try
            {
                // Started from the .exe instead of the library: Steam starts it again, with the overlay and the right account.
                if (!Application.isEditor && SteamAPI.RestartAppIfNecessary(_appId))
                {
                    Application.Quit();
                    return false;
                }
                var result = SteamAPI.InitEx(out string error);
                _running = result == ESteamAPIInitResult.k_ESteamAPIInitResult_OK;
                if (!_running) log?.Warn($"Steam is off: {error}", "Platform");
            }
            catch (DllNotFoundException ex)
            {
                log?.Error($"The Steam library is missing from the build: {ex.Message}", "Platform");
            }
            if (_running) _overlay = Callback<GameOverlayActivated_t>.Create(e => OverlayChanged?.Invoke(e.m_bActive != 0));
            return _running;
        }

        public void Tick() => SteamAPI.RunCallbacks();

        public void Dispose()
        {
            if (!_running) return;
            _running = false;
            _overlay.Dispose();
            SteamAPI.Shutdown();
        }

        public bool IsAchievementUnlocked(string id) => SteamUserStats.GetAchievement(id, out bool unlocked) && unlocked;

        public void UnlockAchievement(string id)
        {
            if (IsAchievementUnlocked(id)) return;
            if (SteamUserStats.SetAchievement(id)) SteamUserStats.StoreStats();
            else Debug.LogWarning($"[GameCore.Platform] Steam does not know the achievement '{id}'. Add and publish it in Steamworks.");
        }

        public async UniTask<bool> SubmitScoreAsync(string leaderboard, int score, CancellationToken ct)
        {
            var board = await FindAsync(leaderboard, ct);
            var result = await CallAsync<LeaderboardScoreUploaded_t>(SteamUserStats.UploadLeaderboardScore(board,
                ELeaderboardUploadScoreMethod.k_ELeaderboardUploadScoreMethodKeepBest, score, null, 0), ct);
            return result.m_bSuccess != 0;
        }

        public async UniTask<IReadOnlyList<PlatformScore>> GetScoresAsync(string leaderboard, PlatformScoreRange range, int count, CancellationToken ct)
        {
            var board = await FindAsync(leaderboard, ct);
            var (request, start, end) = range switch
            {
                PlatformScoreRange.AroundPlayer => (ELeaderboardDataRequest.k_ELeaderboardDataRequestGlobalAroundUser, -(count / 2), count - count / 2 - 1),
                PlatformScoreRange.Friends => (ELeaderboardDataRequest.k_ELeaderboardDataRequestFriends, 1, count), // Steam ignores the range here
                _ => (ELeaderboardDataRequest.k_ELeaderboardDataRequestGlobal, 1, count)
            };
            var found = await CallAsync<LeaderboardScoresDownloaded_t>(SteamUserStats.DownloadLeaderboardEntries(board, request, start, end), ct);

            var me = SteamUser.GetSteamID();
            var scores = new List<PlatformScore>(count);
            for (int i = 0; i < found.m_cEntryCount && scores.Count < count; i++)
            {
                if (!SteamUserStats.GetDownloadedLeaderboardEntry(found.m_hSteamLeaderboardEntries, i, out var entry, null, 0)) continue;
                scores.Add(new PlatformScore(entry.m_nGlobalRank, SteamFriends.GetFriendPersonaName(entry.m_steamIDUser), entry.m_nScore, entry.m_steamIDUser == me));
            }
            return scores;
        }

        private async UniTask<SteamLeaderboard_t> FindAsync(string name, CancellationToken ct)
        {
            if (_leaderboards.TryGetValue(name, out var board)) return board;
            var found = await CallAsync<LeaderboardFindResult_t>(SteamUserStats.FindLeaderboard(name), ct);
            if (found.m_bLeaderboardFound == 0) throw new InvalidOperationException($"Steam has no leaderboard '{name}'.");
            return _leaderboards[name] = found.m_hSteamLeaderboard;
        }

        private async UniTask<T> CallAsync<T>(SteamAPICall_t handle, CancellationToken ct) where T : struct
        {
            if (handle == SteamAPICall_t.Invalid) throw new InvalidOperationException("Steam refused the request.");
            var done = new UniTaskCompletionSource<T>();
            var call = CallResult<T>.Create((result, failed) =>
            {
                if (failed) done.TrySetException(new InvalidOperationException("Steam did not answer."));
                else done.TrySetResult(result);
            });
            _pendingCalls.Add(call);
            try
            {
                call.Set(handle);
                return await done.Task.AttachExternalCancellation(ct).Timeout(s_Timeout, DelayType.Realtime);
            }
            finally
            {
                _pendingCalls.Remove(call);
                call.Dispose();
            }
        }

        public bool OpenOverlay(PlatformOverlayPage page)
        {
            if (!SteamUtils.IsOverlayEnabled()) return false;
            if (page == PlatformOverlayPage.Store) SteamFriends.ActivateGameOverlayToStore(_appId, EOverlayToStoreFlag.k_EOverlayToStoreFlag_None);
            else SteamFriends.ActivateGameOverlay(page == PlatformOverlayPage.Friends ? "friends" : "achievements");
            return true;
        }

        public bool CloudAvailable => SteamRemoteStorage.IsCloudEnabledForAccount() && SteamRemoteStorage.IsCloudEnabledForApp();

        // Steam copies these files itself before and after the game runs, so both only touch the disk.
        public UniTask<CloudRead> ReadCloudAsync(string name, CancellationToken ct) => UniTask.FromResult(ReadCloud(name));

        private static CloudRead ReadCloud(string name)
        {
            if (!SteamRemoteStorage.FileExists(name)) return new CloudRead(CloudReadStatus.Missing);
            int size = SteamRemoteStorage.GetFileSize(name);
            var data = new byte[size];
            if (size > 0 && SteamRemoteStorage.FileRead(name, data, size) != size) return new CloudRead(CloudReadStatus.Error);
            return new CloudRead(CloudReadStatus.Found, data, DateTimeOffset.FromUnixTimeSeconds(SteamRemoteStorage.GetFileTimestamp(name)).UtcDateTime);
        }

        public UniTask<bool> WriteCloudAsync(string name, byte[] data, CancellationToken ct) =>
            UniTask.FromResult(SteamRemoteStorage.FileWrite(name, data, data.Length));
    }
}
#endif

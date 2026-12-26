// The plugin compiles to nothing for other build targets.
#if UNITY_ANDROID
#pragma warning disable CS0618 // Google's plugin uses Unity's deprecated social types
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using GameCore.Kernel;
using GooglePlayGames;
using GooglePlayGames.BasicApi;
using GooglePlayGames.BasicApi.SavedGame;
using UnityEngine;

[assembly: UnityEngine.Scripting.AlwaysLinkAssembly] // nothing references this assembly, it registers itself
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("GameCore.Platform.GooglePlay.Tests")]

namespace GameCore.Platforms.GooglePlay
{
    /// <summary>Google Play Games through Google's plugin, version 2. Starts when the player is signed in.</summary>
    internal sealed class GooglePlayPlatform : IPlatformProvider
    {
        private const int MaxScores = 25; // shortcut: one page, the most Google returns at once; use LoadMoreScores for longer lists

        private static readonly TimeSpan s_Timeout = TimeSpan.FromSeconds(15);

        private readonly Dictionary<string, string> _ids = new();
        private readonly HashSet<string> _unlocked = new();
        private readonly HashSet<string> _lostUploads = new();
        private HashSet<string> _known; // every achievement of the game, null when the list could not be loaded
        private PlayGamesPlatform _games;
        private bool _overlayOpen;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void Register() =>
            PlatformService.Providers.Add(settings => Application.isEditor ? null : new GooglePlayPlatform(settings));

        internal GooglePlayPlatform(PlatformSettings settings)
        {
            foreach (var pair in settings.GooglePlayIds)
                if (!string.IsNullOrEmpty(pair.Id) && !string.IsNullOrEmpty(pair.InStore)) _ids[pair.Id] = pair.InStore.Trim();
        }

        public string Name => "Google Play Games";
        public string PlayerId => _games.GetUserId();
        public string PlayerName => _games.GetUserDisplayName();
        public SystemLanguage Language => Application.systemLanguage;
        public bool IsHandheld => false;
        public event Action<bool> OverlayChanged;

        public async UniTask<bool> StartAsync(bool interactive, ILogService log, CancellationToken ct)
        {
            _games = PlayGamesPlatform.Instance;
            var status = await CallAsync<SignInStatus>(done =>
            {
                if (interactive) _games.ManuallyAuthenticate(done);
                else _games.Authenticate(done);
            }, ct, waitsForPlayer: interactive);
            if (status != SignInStatus.Success)
            {
                log?.Info($"Google Play Games: not signed in ({status}).", "Platform");
                return false;
            }

            try
            {
                await CallAsync<bool>(done => _games.LoadAchievements(list =>
                {
                    if (list != null && list.Length > 0)
                    {
                        _known = new HashSet<string>(list.Select(a => a.id));
                        _unlocked.UnionWith(list.Where(a => a.completed).Select(a => a.id));
                    }
                    done(true);
                }), ct);
            }
            catch (TimeoutException) { } // signed in all the same
            return true;
        }

        public void Tick() { }
        public void Dispose() => OverlayChanged = null;

        private string InStore(string id) => _ids.TryGetValue(id, out string found) ? found : id;

        public bool IsAchievementUnlocked(string id) => _unlocked.Contains(InStore(id));

        // Play services keep the unlock and send it later when the device is offline.
        public void UnlockAchievement(string id)
        {
            string inStore = InStore(id);
            if (_unlocked.Contains(inStore)) return;
            if (_known != null && !_known.Contains(inStore))
            {
                Debug.LogWarning($"[GameCore.Platform] Google Play does not know the achievement '{inStore}'. Add it in the Play Console, " +
                                 "and its id to the platform settings.");
                return;
            }
            _unlocked.Add(inStore);
            // ReportProgress also completes achievements with steps, but needs the list.
            if (_known == null) _games.UnlockAchievement(inStore);
            else _games.ReportProgress(inStore, 100, done => { if (!done) _games.UnlockAchievement(inStore); });
        }

        public UniTask<bool> SubmitScoreAsync(string leaderboard, int score, CancellationToken ct) =>
            CallAsync<bool>(done => _games.ReportScore(score, InStore(leaderboard), done), ct);

        public async UniTask<IReadOnlyList<PlatformScore>> GetScoresAsync(string leaderboard, PlatformScoreRange range, int count, CancellationToken ct)
        {
            UniTask<LeaderboardScoreData> Load() => CallAsync<LeaderboardScoreData>(done => _games.LoadScores(InStore(leaderboard),
                range == PlatformScoreRange.AroundPlayer ? LeaderboardStart.PlayerCentered : LeaderboardStart.TopScores,
                Mathf.Min(count, MaxScores),
                range == PlatformScoreRange.Friends ? LeaderboardCollection.Social : LeaderboardCollection.Public,
                LeaderboardTimeSpan.AllTime, done), ct);

            var page = await Load();
            // The player has to allow the game to see their friends first.
            if (!page.Valid && range == PlatformScoreRange.Friends
                && await CallAsync<UIStatus>(_games.AskForLoadFriendsResolution, ct, waitsForPlayer: true) == UIStatus.Valid)
                page = await Load();
            if (!page.Valid) throw new InvalidOperationException($"Google Play answered {page.Status}.");

            var rows = page.Scores;
            string me = PlayerId;
            var names = new Dictionary<string, string> { [me] = PlayerName };
            string[] others = rows.Select(r => r.userID).Where(id => id != me).Distinct().ToArray();
            if (others.Length > 0)
            {
                try
                {
                    // Players that could not be loaded are null.
                    foreach (var user in await CallAsync<UnityEngine.SocialPlatforms.IUserProfile[]>(done => _games.LoadUsers(others, done), ct))
                        if (user != null) names[user.id] = user.userName;
                }
                catch (TimeoutException) { } // the scores are still worth showing
            }
            return rows.Select(r => new PlatformScore(r.rank, names.TryGetValue(r.userID, out string name) ? name : "",
                (int)Math.Clamp(r.value, int.MinValue, int.MaxValue), r.userID == me)).ToArray();
        }

        public bool OpenOverlay(PlatformOverlayPage page)
        {
            if (page == PlatformOverlayPage.Store) Application.OpenURL("market://details?id=" + Application.identifier);
            if (page != PlatformOverlayPage.Achievements) return page == PlatformOverlayPage.Store;
            if (_overlayOpen) return true;
            _overlayOpen = true;
            OverlayChanged?.Invoke(true);
            _games.ShowAchievementsUI(_ =>
            {
                _overlayOpen = false;
                OverlayChanged?.Invoke(false);
            });
            return true;
        }

        // ---- Cloud saves (called Saved Games by Google) --------------------------------------------------------------

        public bool CloudAvailable => true;

        public async UniTask<CloudRead> ReadCloudAsync(string name, CancellationToken ct)
        {
            string file = FileName(name);
            // Two devices uploaded, at least one of them offline. Google's copy stays; the one of this device is still in the local save.
            var (status, save) = await OpenAsync(file, (resolver, inCloud) =>
            {
                _lostUploads.Add(file);
                resolver.ChooseMetadata(inCloud);
            }, ct);
            if (status != SavedGameRequestStatus.Success) return Failed("opened", file, status);

            var (read, data) = await CallAsync<(SavedGameRequestStatus, byte[])>(
                done => _games.SavedGame.ReadBinaryData(save, (s, bytes) => done((s, bytes))), ct);
            if (read != SavedGameRequestStatus.Success) return Failed("read", file, read);
            // Opening creates the file.
            if (data.Length == 0) return new CloudRead(CloudReadStatus.Missing);
            return new CloudRead(CloudReadStatus.Found, data, save.LastModifiedTimestamp, _lostUploads.Remove(file));
        }

        private static CloudRead Failed(string what, string file, SavedGameRequestStatus status)
        {
            Debug.LogWarning($"[GameCore.Platform] Google Play save '{file}' could not be {what}: {status}. Are Saved Games turned on in the Play Console?");
            return new CloudRead(CloudReadStatus.Error);
        }

        public async UniTask<bool> WriteCloudAsync(string name, byte[] data, CancellationToken ct)
        {
            // Another device was faster since the read: fail, and the next sync asks the player.
            var (status, save) = await OpenAsync(FileName(name), null, ct);
            if (status != SavedGameRequestStatus.Success) return false;
            return await CallAsync<SavedGameRequestStatus>(done => _games.SavedGame.CommitUpdate(save,
                new SavedGameMetadataUpdate.Builder().Build(), data, (s, _) => done(s)), ct) == SavedGameRequestStatus.Success;
        }

        private UniTask<(SavedGameRequestStatus, ISavedGameMetadata)> OpenAsync(string file, Action<IConflictResolver, ISavedGameMetadata> onConflict,
            CancellationToken ct) =>
            CallAsync<(SavedGameRequestStatus, ISavedGameMetadata)>(done => _games.SavedGame.OpenWithManualConflictResolution(file,
                DataSource.ReadNetworkOnly, true,
                (resolver, inCloud, _, _, _) =>
                {
                    if (onConflict != null) onConflict(resolver, inCloud);
                    else done((SavedGameRequestStatus.InternalError, null));
                },
                (s, save) => done((s, save))), ct);

        /// <summary>Google allows letters, digits and -._~ only. Everything else becomes ~ and its hex code, so names stay different.</summary>
        internal static string FileName(string name)
        {
            var file = new StringBuilder(name.Length);
            foreach (byte b in Encoding.UTF8.GetBytes(name))
            {
                char c = (char)b;
                if (c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '.' or '_') file.Append(c);
                else file.Append('~').Append(b.ToString("X2"));
            }
            return file.ToString();
        }

        /// <summary>The plugin answers through callbacks, on the main thread. It may never answer, or twice.</summary>
        private static async UniTask<T> CallAsync<T>(Action<Action<T>> call, CancellationToken ct, bool waitsForPlayer = false)
        {
            var done = new UniTaskCompletionSource<T>();
            call(result => done.TrySetResult(result));
            var answer = done.Task.AttachExternalCancellation(ct);
            return await (waitsForPlayer ? answer : answer.Timeout(s_Timeout, DelayType.Realtime));
        }
    }
}
#endif

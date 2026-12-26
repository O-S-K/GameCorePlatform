using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Cysharp.Threading.Tasks;
using GameCore.Kernel;
using UnityEngine;
using static GameCore.Platforms.ProviderTools;

[assembly: UnityEngine.Scripting.AlwaysLinkAssembly] // nothing references this assembly, it registers itself
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("GameCore.Platform.GameCenter.Tests")]

namespace GameCore.Platforms.GameCenter
{
    /// <summary>One call to GameKit. The answer is a <see cref="GameKitReply"/> as JSON, and an error or null.</summary>
    internal delegate void GameKitCall(string method, string text, int a, int b, byte[] data, Action<string, string> done);

    /// <summary>The player and iCloud are in every answer, because both can change while the game runs.</summary>
    [Serializable]
    internal sealed class GameKitReply
    {
        public string player;
        public string playerName;
        public bool cloud;
        public Item[] items;

        [Serializable]
        internal sealed class Item
        {
            public string id;
            public bool done;
            public string name;
            public int rank;
            public long score;
            public bool me;
            public string data; // base64
            public double time; // Unix seconds
        }
    }

    /// <summary>Apple Game Center, with cloud saves in the player's iCloud. iOS 14 or newer.</summary>
    internal sealed class GameCenterPlatform : IPlatformProvider
    {
        private readonly GameKitCall _gameKit;
        private readonly HashSet<string> _unlocked = new();
        private readonly HashSet<string> _lostUploads = new();
        private HashSet<string> _known; // every achievement of the game, null when the list could not be loaded
        private bool _overlayOpen;

        internal GameCenterPlatform(GameKitCall gameKit) => _gameKit = gameKit;

        public string Name => "Game Center";
        public string PlayerId { get; private set; } = "";
        public string PlayerName { get; private set; } = "";
        public SystemLanguage Language => Application.systemLanguage;
        public bool IsHandheld => false;
        public bool CloudAvailable { get; private set; }
        public event Action<bool> OverlayChanged;

        public async UniTask<bool> StartAsync(bool interactive, ILogService log, CancellationToken ct)
        {
            var (_, error) = await AskAsync("start", ct, a: interactive ? 1 : 0, waitsForPlayer: interactive);
            if (error != null || string.IsNullOrEmpty(PlayerId))
            {
                log?.Info($"Game Center: not signed in ({error}).", "Platform");
                return false;
            }
            try
            {
                var (list, listError) = await AskAsync("achievements", ct);
                if (listError == null && list.Length > 0)
                {
                    _known = new HashSet<string>(list.Select(a => a.id));
                    _unlocked.UnionWith(list.Where(a => a.done).Select(a => a.id));
                }
            }
            catch (TimeoutException) { } // signed in all the same
            return true;
        }

        public void Tick() { }
        public void Dispose() => OverlayChanged = null;

        public bool IsAchievementUnlocked(string id) => _unlocked.Contains(id);

        // GameKit keeps the unlock and sends it later when the device is offline.
        public void UnlockAchievement(string id)
        {
            if (_unlocked.Contains(id)) return;
            if (_known != null && !_known.Contains(id))
            {
                Debug.LogWarning($"[GameCore.Platform] Game Center does not know the achievement '{id}'. Add it in App Store Connect.");
                return;
            }
            _unlocked.Add(id);
            _gameKit("unlock", id, 0, 0, null, (_, error) =>
            {
                if (string.IsNullOrEmpty(error)) return;
                _unlocked.Remove(id); // the game may try again
                Debug.LogWarning($"[GameCore.Platform] Game Center did not take the achievement '{id}': {error}");
            });
        }

        public async UniTask<bool> SubmitScoreAsync(string leaderboard, int score, CancellationToken ct)
        {
            await GetAsync("submit", leaderboard, ct, score);
            return true;
        }

        public async UniTask<IReadOnlyList<PlatformScore>> GetScoresAsync(string leaderboard, PlatformScoreRange range, int count, CancellationToken ct) =>
            (await GetAsync("scores", leaderboard, ct, count, (int)range)).Select(s =>
                new PlatformScore(s.rank, s.name, (int)Math.Clamp(s.score, int.MinValue, int.MaxValue), s.me)).ToArray();

        public bool OpenOverlay(PlatformOverlayPage page)
        {
            if (page != PlatformOverlayPage.Achievements) return false;
            if (_overlayOpen) return true;
            _overlayOpen = true;
            OverlayChanged?.Invoke(true);
            _gameKit("overlay", null, 0, 0, null, (_, _) =>
            {
                _overlayOpen = false;
                OverlayChanged?.Invoke(false);
            });
            return true;
        }

        // ---- Cloud saves ---------------------------------------------------------------------------------------------

        // iCloud keeps one version of a save per device when two of them saved while offline.
        public async UniTask<CloudRead> ReadCloudAsync(string name, CancellationToken ct)
        {
            string file = FileName(name);
            var versions = await GetAsync("read", file, ct);
            if (versions.Length == 0) return new CloudRead(CloudReadStatus.Missing);

            string uploaded = PlayerPrefs.GetString(UploadKey(file));
            int newest = -1, mine = -1;
            for (int i = 0; i < versions.Length; i++)
            {
                if (versions.Length > 1 && Hash(Data(versions[i])) == uploaded) mine = i;
                else if (newest < 0 || versions[i].time > versions[newest].time) newest = i;
            }
            if (newest < 0) newest = mine; // the same save twice
            // The other version stays, as this device still has its own save. Versions of two other devices are for them to settle.
            if (mine >= 0)
            {
                if (mine != newest) _lostUploads.Add(file); // first: it may be settled although the answer is late
                await GetAsync("resolve", file, ct, mine, newest);
            }
            var data = Data(versions[newest]);
            var time = DateTimeOffset.FromUnixTimeMilliseconds((long)(versions[newest].time * 1000)).UtcDateTime;
            return new CloudRead(data.Length > 0 ? CloudReadStatus.Found : CloudReadStatus.Missing, data, time, _lostUploads.Remove(file));
        }

        public async UniTask<bool> WriteCloudAsync(string name, byte[] data, CancellationToken ct)
        {
            string file = FileName(name);
            // Noted first: an upload that finishes after the game was closed is still recognized as ours.
            PlayerPrefs.SetString(UploadKey(file), Hash(data));
            PlayerPrefs.Save();
            await GetAsync("write", file, ct, data: data);
            return true;
        }

        private string UploadKey(string file) => $"gamecore.gamecenter.{PlayerId}.{file}";
        private static byte[] Data(GameKitReply.Item version) => Convert.FromBase64String(version.data ?? "");

        // ---- Calls ---------------------------------------------------------------------------------------------------

        private async UniTask<GameKitReply.Item[]> GetAsync(string method, string text, CancellationToken ct, int a = 0, int b = 0, byte[] data = null)
        {
            var (items, error) = await AskAsync(method, ct, text, a, b, data);
            return error == null ? items : throw new InvalidOperationException(error);
        }

        private async UniTask<(GameKitReply.Item[], string Error)> AskAsync(string method, CancellationToken ct, string text = null, int a = 0,
            int b = 0, byte[] data = null, bool waitsForPlayer = false)
        {
            var (json, error) = await CallAsync<(string, string)>(
                done => _gameKit(method, text, a, b, data, (j, e) => done((j, e))), ct, waitsForPlayer);
            var reply = JsonUtility.FromJson<GameKitReply>(json);
            PlayerId = reply.player ?? "";
            PlayerName = reply.playerName ?? "";
            CloudAvailable = reply.cloud;
            return (reply.items ?? Array.Empty<GameKitReply.Item>(), string.IsNullOrEmpty(error) ? null : error);
        }
    }
}

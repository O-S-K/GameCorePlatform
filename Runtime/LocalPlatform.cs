using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using GameCore.Abstractions;
using GameCore.Kernel;
using UnityEngine;

namespace GameCore.Platforms
{
    /// <summary>
    /// Used when no store is running (Editor, mobile, DRM-free builds). Achievements and best scores are kept on this device;
    /// achievements are handed to the store the next time it runs.
    /// </summary>
    internal sealed class LocalPlatform : IPlatformProvider
    {
        public const string StorageKey = "gamecore.platform.local";

        [Serializable]
        internal sealed class Data
        {
            public List<string> Achievements = new();
            public Dictionary<string, int> Scores = new();
        }

        private readonly IStorageService _storage;
        private readonly Data _data;
        public Data Saved => _data;

        public LocalPlatform(IStorageService storage)
        {
            _storage = storage;
            _data = Load(storage);
        }

        private static Data Load(IStorageService storage)
        {
            Data data = null;
            storage?.TryLoad(StorageKey, out data);
            data ??= new Data();
            data.Achievements ??= new List<string>();
            data.Scores ??= new Dictionary<string, int>();
            return data;
        }

        public string Name => "Local";
        public string PlayerId => "local";
        public string PlayerName => "Player";
        public SystemLanguage Language => Application.systemLanguage;
        public bool IsHandheld => false;
        public bool CloudAvailable => false;
        public event Action<bool> OverlayChanged { add { } remove { } }

        public UniTask<bool> StartAsync(bool interactive, ILogService log, CancellationToken ct) => UniTask.FromResult(true);
        public void Tick() { }
        public void Dispose() { }

        public void Save() => _storage?.Save(StorageKey, _data);

        public bool IsAchievementUnlocked(string id) => _data.Achievements.Contains(id);

        public void UnlockAchievement(string id)
        {
            if (_data.Achievements.Contains(id)) return;
            _data.Achievements.Add(id);
            Save();
        }

        public UniTask<bool> SubmitScoreAsync(string leaderboard, int score, CancellationToken ct)
        {
            if (!_data.Scores.TryGetValue(leaderboard, out int best) || score > best)
            {
                _data.Scores[leaderboard] = score;
                Save();
            }
            return UniTask.FromResult(true);
        }

        public UniTask<IReadOnlyList<PlatformScore>> GetScoresAsync(string leaderboard, PlatformScoreRange range, int count, CancellationToken ct)
        {
            IReadOnlyList<PlatformScore> scores = _data.Scores.TryGetValue(leaderboard, out int best)
                ? new[] { new PlatformScore(1, PlayerName, best, true) }
                : Array.Empty<PlatformScore>();
            return UniTask.FromResult(scores);
        }

        public bool OpenOverlay(PlatformOverlayPage page) => false;

        public UniTask<CloudRead> ReadCloudAsync(string name, CancellationToken ct) => UniTask.FromResult(new CloudRead(CloudReadStatus.Error));
        public UniTask<bool> WriteCloudAsync(string name, byte[] data, CancellationToken ct) => UniTask.FromResult(false);
    }
}

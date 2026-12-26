using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using GameCore.Abstractions;
using GameCore.Kernel;
using UnityEngine;

namespace GameCore.Platforms
{
    public enum PlatformScoreRange : byte { Top = 0, AroundPlayer = 1, Friends = 2 }

    public enum PlatformOverlayPage : byte { Achievements = 0, Friends = 1, Store = 2 }

    public readonly struct PlatformScore
    {
        public readonly int Rank;
        public readonly string PlayerName;
        public readonly int Score;
        public readonly bool IsPlayer;
        public PlatformScore(int rank, string playerName, int score, bool isPlayer) { Rank = rank; PlayerName = playerName; Score = score; IsPlayer = isPlayer; }
    }

    public enum CloudSyncStatus : byte
    {
        /// <summary>Both sides are the same (or neither has a save).</summary>
        UpToDate = 0,
        Uploaded = 1,
        /// <summary>The local save was replaced: load it again.</summary>
        Downloaded = 2,
        /// <summary>Both sides changed since the last sync and nobody chose. Nothing was changed.</summary>
        Conflict = 3,
        /// <summary>Reading or writing failed. Nothing was replaced; try again later.</summary>
        Failed = 4,
        /// <summary>No cloud here, or the player turned it off.</summary>
        Unavailable = 5
    }

    public enum CloudChoice : byte { Later = 0, KeepLocal = 1, KeepCloud = 2 }

    /// <summary>Both saves changed since they were last equal. The bytes are as stored (maybe encrypted and compressed).</summary>
    public readonly struct CloudConflict
    {
        public readonly string Key;
        public readonly byte[] Local;
        public readonly byte[] Cloud;
        public readonly DateTime CloudTimeUtc;
        public CloudConflict(string key, byte[] local, byte[] cloud, DateTime cloudTimeUtc) { Key = key; Local = local; Cloud = cloud; CloudTimeUtc = cloudTimeUtc; }
    }

    /// <summary>The store overlay opened or closed. Pause a running game while it is open.</summary>
    public readonly struct PlatformOverlayEvent : IEvent
    {
        public readonly bool IsOpen;
        public PlatformOverlayEvent(bool isOpen) => IsOpen = isOpen;
    }

    /// <summary>The store is running and the player is signed in. On mobile this can be some time after the game started.</summary>
    public readonly struct PlatformSignedInEvent : IEvent
    {
        public readonly string Name;
        public PlatformSignedInEvent(string name) => Name = name;
    }

    public interface IPlatformService
    {
        /// <summary>"Steam" or "Google Play Games", or "Local" when no store is running.</summary>
        string Name { get; }
        /// <summary>False while everything stays on this device. On mobile, show a sign-in button then.</summary>
        bool IsSignedIn { get; }
        /// <summary>For the sign-in button: may open the store's sign-in screen. Returns <see cref="IsSignedIn"/>.</summary>
        UniTask<bool> SignInAsync();
        string PlayerId { get; }
        string PlayerName { get; }
        /// <summary>Language chosen in the store client, otherwise the system language.</summary>
        SystemLanguage Language { get; }
        /// <summary>True on a Steam Deck or a similar handheld: use larger text and lighter graphics.</summary>
        bool IsHandheld { get; }

        /// <summary>Safe to call again for an unlocked achievement. Ids are the ones entered in the store's dashboard.</summary>
        void UnlockAchievement(string id);
        bool IsAchievementUnlocked(string id);

        /// <summary>Keeps the player's best score. Returns false when it could not be sent.</summary>
        UniTask<bool> SubmitScoreAsync(string leaderboard, int score, CancellationToken ct = default);
        /// <summary>Empty when the leaderboard cannot be reached.</summary>
        UniTask<IReadOnlyList<PlatformScore>> GetScoresAsync(string leaderboard, PlatformScoreRange range = PlatformScoreRange.Top,
            int count = 10, CancellationToken ct = default);

        /// <summary>
        /// Brings one save and its cloud copy together. Call it before loading the save, and again after saving.
        /// <paramref name="resolve"/> is asked only when both sides changed; without it the result is Conflict.
        /// </summary>
        UniTask<CloudSyncStatus> SyncSaveAsync(string key, Func<CloudConflict, UniTask<CloudChoice>> resolve = null,
            StorageOptions? options = null, CancellationToken ct = default);

        /// <summary>Returns false when there is no overlay.</summary>
        bool OpenOverlay(PlatformOverlayPage page);
    }

    public enum CloudReadStatus : byte { Found = 0, Missing = 1, Error = 2 }

    public readonly struct CloudRead
    {
        public readonly CloudReadStatus Status;
        public readonly byte[] Data;
        public readonly DateTime TimeUtc;
        /// <summary>The store dropped an upload of this device because another device was faster, so the player has to be asked.</summary>
        public readonly bool LostUpload;
        public CloudRead(CloudReadStatus status, byte[] data = null, DateTime timeUtc = default, bool lostUpload = false)
        { Status = status; Data = data; TimeUtc = timeUtc; LostUpload = lostUpload; }
    }

    /// <summary>One store. Add yours to <see cref="PlatformService.Providers"/>; calls come only after StartAsync returned true.</summary>
    public interface IPlatformProvider : IDisposable
    {
        string Name { get; }
        string PlayerId { get; }
        string PlayerName { get; }
        SystemLanguage Language { get; }
        bool IsHandheld { get; }
        event Action<bool> OverlayChanged;

        /// <summary>Signs the player in. Show a sign-in screen only when <paramref name="interactive"/>.</summary>
        UniTask<bool> StartAsync(bool interactive, ILogService log, CancellationToken ct);
        /// <summary>Every frame, also while the game is paused.</summary>
        void Tick();

        void UnlockAchievement(string id);
        bool IsAchievementUnlocked(string id);
        UniTask<bool> SubmitScoreAsync(string leaderboard, int score, CancellationToken ct);
        UniTask<IReadOnlyList<PlatformScore>> GetScoresAsync(string leaderboard, PlatformScoreRange range, int count, CancellationToken ct);
        bool OpenOverlay(PlatformOverlayPage page);

        bool CloudAvailable { get; }
        /// <summary>Must report Error, not Missing, when a file exists but cannot be read: Missing leads to an upload over it.</summary>
        UniTask<CloudRead> ReadCloudAsync(string name, CancellationToken ct);
        UniTask<bool> WriteCloudAsync(string name, byte[] data, CancellationToken ct);
    }
}

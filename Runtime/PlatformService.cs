using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;
using Cysharp.Threading.Tasks;
using GameCore.Abstractions;
using GameCore.Kernel;
using UnityEngine;

namespace GameCore.Platforms
{
    /// <summary>Runs on the first provider that starts, or on <see cref="LocalPlatform"/>.</summary>
    public sealed class PlatformService : IPlatformService, IInitializable, IUnscaledTickable, IDisposable
    {
        /// <summary>
        /// Adapters add themselves here from [RuntimeInitializeOnLoadMethod(BeforeSceneLoad)], so scenes shared with mobile hold no
        /// reference to a desktop-only assembly. A factory returns null when it is not configured.
        /// </summary>
        public static readonly List<Func<PlatformSettings, IPlatformProvider>> Providers = new();

        private const string SyncKey = "gamecore.platform.sync";

        /// <summary>Hash of each save when local and cloud were last equal. This is what tells an old copy from a conflict.</summary>
        [Serializable]
        private sealed class SyncState { public Dictionary<string, string> Hashes = new(); }

        private readonly PlatformSettings _settings;
        private readonly IStorageService _storage;
        private readonly IEventBus _events;
        private readonly ILogService _log;
        private readonly HashSet<string> _syncing = new();
        private readonly CancellationTokenSource _stop = new();
        private IPlatformProvider _provider; // local until a store has started
        private UniTaskCompletionSource _starting;
        private bool _startingInteractive;

        public PlatformService(PlatformSettings settings, IStorageService storage, IEventBus events, ILogService log = null)
        {
            _settings = settings != null ? settings : ScriptableObject.CreateInstance<PlatformSettings>();
            _storage = storage;
            _events = events;
            _log = log;
        }

        // Started on first use too: other services may ask for the language while they initialize.
        private IPlatformProvider Provider
        {
            get
            {
                if (_provider == null) Initialize();
                return _provider;
            }
        }

        public string Name => Provider.Name;
        public bool IsSignedIn => Provider is not LocalPlatform;
        public string PlayerId => Provider.PlayerId;
        public string PlayerName => Provider.PlayerName;
        public SystemLanguage Language => Provider.Language;
        public bool IsHandheld => Provider.IsHandheld;

        public void Initialize()
        {
            if (_provider != null) return;
            _provider = new LocalPlatform(_storage);
            StartStoreAsync(false).Forget();
        }

        public async UniTask<bool> SignInAsync()
        {
            if (IsSignedIn) return true;
            bool alreadyAsked = _startingInteractive;
            await _starting.Task;
            if (IsSignedIn || alreadyAsked) return IsSignedIn;
            if (_starting.Task.Status == UniTaskStatus.Pending) await _starting.Task; // a second tap
            else await StartStoreAsync(true);
            return IsSignedIn;
        }

        // Finishes before it returns when the store starts at once, as Steam does.
        private async UniTask StartStoreAsync(bool interactive)
        {
            var starting = _starting = new UniTaskCompletionSource();
            _startingInteractive = interactive;
            try
            {
                for (int i = 0; i < Providers.Count; i++)
                {
                    IPlatformProvider candidate = null;
                    try
                    {
                        candidate = Providers[i](_settings);
                        if (candidate == null) continue;
                        if (await candidate.StartAsync(interactive, _log, _stop.Token) && !_stop.IsCancellationRequested)
                        {
                            Use(candidate);
                            return;
                        }
                        candidate.Dispose();
                    }
                    catch (Exception ex)
                    {
                        if (!_stop.IsCancellationRequested) _log?.Error($"{candidate?.Name ?? "Platform"} did not start: {ex.Message}", "Platform");
                    }
                }
            }
            finally
            {
                _startingInteractive = false;
                starting.TrySetResult();
            }
        }

        private void Use(IPlatformProvider store)
        {
            var local = (LocalPlatform)_provider;
            _provider = store;
            store.OverlayChanged += OnOverlayChanged;
            HandOverAchievements(local);
            _events?.Publish(new PlatformSignedInEvent(store.Name));
        }

        /// <summary>The store the calls go to, once the automatic sign-in has finished.</summary>
        private async UniTask<IPlatformProvider> ReadyAsync(CancellationToken ct)
        {
            var provider = Provider;
            if (_starting.Task.Status != UniTaskStatus.Pending) return provider;
            await _starting.Task.AttachExternalCancellation(ct);
            return _provider ?? throw new OperationCanceledException(); // the game is closing
        }

        private void HandOverAchievements(LocalPlatform local)
        {
            int handedOver = local.Saved.Achievements.RemoveAll(id =>
            {
                try
                {
                    _provider.UnlockAchievement(id);
                    return _provider.IsAchievementUnlocked(id); // what the store did not take is tried again at the next start
                }
                catch (Exception ex)
                {
                    _log?.Warn($"Achievement '{id}' was not handed to {_provider.Name}: {ex.Message}", "Platform");
                    return false;
                }
            });
            if (handedOver > 0) local.Save();
        }

        public void UnscaledTick(float unscaledDeltaTime) => _provider?.Tick();

        private void OnOverlayChanged(bool open) => _events?.Publish(new PlatformOverlayEvent(open));

        public void UnlockAchievement(string id)
        {
            if (!string.IsNullOrEmpty(id)) Provider.UnlockAchievement(id);
        }

        public bool IsAchievementUnlocked(string id) => !string.IsNullOrEmpty(id) && Provider.IsAchievementUnlocked(id);
        public bool OpenOverlay(PlatformOverlayPage page) => Provider.OpenOverlay(page);

        public async UniTask<bool> SubmitScoreAsync(string leaderboard, int score, CancellationToken ct = default)
        {
            try { return await (await ReadyAsync(ct)).SubmitScoreAsync(leaderboard, score, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log?.Warn($"Score was not sent to '{leaderboard}': {ex.Message}", "Platform");
                return false;
            }
        }

        public async UniTask<IReadOnlyList<PlatformScore>> GetScoresAsync(string leaderboard, PlatformScoreRange range = PlatformScoreRange.Top,
            int count = 10, CancellationToken ct = default)
        {
            try { return await (await ReadyAsync(ct)).GetScoresAsync(leaderboard, range, Mathf.Clamp(count, 1, 100), ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log?.Warn($"'{leaderboard}' could not be read: {ex.Message}", "Platform");
                return Array.Empty<PlatformScore>();
            }
        }

        public async UniTask<CloudSyncStatus> SyncSaveAsync(string key, Func<CloudConflict, UniTask<CloudChoice>> resolve = null,
            StorageOptions? options = null, CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(key)) throw new ArgumentException("A save key is required.", nameof(key));
            if (_storage == null) return CloudSyncStatus.Unavailable;
            var store = await ReadyAsync(ct);
            if (!store.CloudAvailable) return CloudSyncStatus.Unavailable;

            string folder = (options ?? _storage.DefaultOptions).SubFolder;
            string name = string.IsNullOrEmpty(folder) ? key : $"{folder}/{key}";
            if (!_syncing.Add(name)) return CloudSyncStatus.Failed; // the conflict popup of an earlier call is still open
            try { return await SyncAsync(store, key, name, resolve, options, ct); }
            finally { _syncing.Remove(name); }
        }

        private async UniTask<CloudSyncStatus> SyncAsync(IPlatformProvider store, string key, string name,
            Func<CloudConflict, UniTask<CloudChoice>> resolve, StorageOptions? options, CancellationToken ct)
        {
            CloudRead read;
            try { read = await store.ReadCloudAsync(name, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log?.Warn($"'{name}' could not be read from {store.Name}: {ex.Message}", "Platform");
                return CloudSyncStatus.Failed;
            }
            string stateKey = StateKey(store, name);
            // Forgotten at once: if the player answers "later", the next sync has to ask again.
            if (read.LostUpload) Remember(stateKey, null);
            if (read.Status == CloudReadStatus.Error) return CloudSyncStatus.Failed;

            // Read after the cloud answered: the game may have saved while it was waiting.
            byte[] local = _storage.Exists(key, options) ? _storage.ExportRawBytes(key, options) : Array.Empty<byte>();
            if (local == null) return CloudSyncStatus.Failed;
            byte[] cloud = read.Data;
            bool hasLocal = local.Length > 0;
            bool hasCloud = read.Status == CloudReadStatus.Found && cloud != null && cloud.Length > 0;
            if (!hasLocal && !hasCloud) return CloudSyncStatus.UpToDate;
            if (!hasCloud) return await UploadAsync(store, name, local, ct);
            if (!hasLocal) return Download(key, stateKey, cloud, options);

            string localHash = Hash(local), cloudHash = Hash(cloud);
            string lastHash = LoadState().Hashes.TryGetValue(stateKey, out var saved) ? saved : null;
            if (localHash == cloudHash)
            {
                if (lastHash != localHash) Remember(stateKey, localHash);
                return CloudSyncStatus.UpToDate;
            }
            if (lastHash == cloudHash) return await UploadAsync(store, name, local, ct);
            if (lastHash == localHash) return Download(key, stateKey, cloud, options);

            if (resolve == null) return CloudSyncStatus.Conflict;
            var choice = await resolve(new CloudConflict(key, local, cloud, read.TimeUtc));
            ct.ThrowIfCancellationRequested();
            if (choice == CloudChoice.Later) return CloudSyncStatus.Conflict;
            if (choice == CloudChoice.KeepCloud) return Download(key, stateKey, cloud, options);
            // The game may have saved while the player was choosing.
            return await UploadAsync(store, name, _storage.ExportRawBytes(key, options) ?? local, ct);
        }

        private async UniTask<CloudSyncStatus> UploadAsync(IPlatformProvider store, string name, byte[] data, CancellationToken ct)
        {
            try
            {
                if (!await store.WriteCloudAsync(name, data, ct)) return CloudSyncStatus.Failed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log?.Warn($"'{name}' was not uploaded to {store.Name}: {ex.Message}", "Platform");
                return CloudSyncStatus.Failed;
            }
            Remember(StateKey(store, name), Hash(data));
            return CloudSyncStatus.Uploaded;
        }

        private CloudSyncStatus Download(string key, string stateKey, byte[] data, StorageOptions? options)
        {
            if (!_storage.ImportRawBytes(key, data, options)) return CloudSyncStatus.Failed;
            Remember(stateKey, Hash(data));
            return CloudSyncStatus.Downloaded;
        }

        // Per player, or a second account on the same PC would look like it had already synced.
        private static string StateKey(IPlatformProvider store, string name) => $"{store.PlayerId}:{name}";

        private SyncState LoadState() =>
            _storage.TryLoad(SyncKey, out SyncState state) && state?.Hashes != null ? state : new SyncState();

        private void Remember(string stateKey, string hash)
        {
            var state = LoadState();
            if (hash == null) state.Hashes.Remove(stateKey);
            else state.Hashes[stateKey] = hash;
            _storage.Save(SyncKey, state);
        }

        private static string Hash(byte[] data)
        {
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(data));
        }

        public void Dispose()
        {
            _stop.Cancel();
            if (_provider == null) return;
            _provider.OverlayChanged -= OnOverlayChanged;
            _provider.Dispose();
            _provider = null;
        }

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStatics() => Providers.Clear();
    }
}

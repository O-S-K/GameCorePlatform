using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Cysharp.Threading.Tasks;
using GameCore.Abstractions;
using GameCore.Kernel;
using GameCore.Storage;
using NUnit.Framework;
using UnityEngine;

namespace GameCore.Platforms.Tests
{
    public sealed class PlatformServiceTests
    {
        [Serializable] private sealed class Save { public int Level; }

        private sealed class FakeStore : IPlatformProvider
        {
            public readonly Dictionary<string, byte[]> Cloud = new();
            public readonly HashSet<string> Unlocked = new();
            public bool Starts = true, Disposed, CloudOn = true, ReadFails, WriteFails;
            public string Player = "alice";
            public event Action<bool> OverlayChanged;
            public void RaiseOverlay(bool open) => OverlayChanged?.Invoke(open);
            public string Name => "Fake";
            public string PlayerId => Player;
            public string PlayerName => Player;
            public SystemLanguage Language => SystemLanguage.Vietnamese;
            public bool IsHandheld => false;
            /// <summary>Set: the start waits for it, as a sign-in does.</summary>
            public UniTaskCompletionSource<bool> SignIn;
            public readonly List<bool> Asked = new();
            public UniTask<bool> StartAsync(bool interactive, ILogService log, CancellationToken ct)
            {
                Asked.Add(interactive);
                return SignIn?.Task ?? UniTask.FromResult(Starts);
            }
            public void Tick() { }
            public void Dispose() => Disposed = true;
            public string Unknown;
            public bool UnlockThrows;
            public void UnlockAchievement(string id)
            {
                if (UnlockThrows) throw new InvalidOperationException("store error");
                if (id != Unknown) Unlocked.Add(id);
            }
            public bool IsAchievementUnlocked(string id) => Unlocked.Contains(id);
            public UniTask<bool> SubmitScoreAsync(string b, int s, CancellationToken ct) => throw new TimeoutException();
            public UniTask<IReadOnlyList<PlatformScore>> GetScoresAsync(string b, PlatformScoreRange r, int c, CancellationToken ct) => throw new TimeoutException();
            public bool OpenOverlay(PlatformOverlayPage page) => true;
            public bool CloudAvailable => CloudOn;
            public bool LostUpload;
            public Action DuringRead;
            public UniTask<CloudRead> ReadCloudAsync(string name, CancellationToken ct)
            {
                DuringRead?.Invoke();
                if (ReadFails) throw new TimeoutException();
                bool lost = LostUpload;
                LostUpload = false;
                return UniTask.FromResult(Cloud.TryGetValue(name, out var data)
                    ? new CloudRead(CloudReadStatus.Found, data, DateTime.UtcNow, lost) : new CloudRead(CloudReadStatus.Missing));
            }
            public UniTask<bool> WriteCloudAsync(string name, byte[] data, CancellationToken ct)
            {
                if (WriteFails) throw new TimeoutException();
                Cloud[name] = data;
                return UniTask.FromResult(true);
            }
        }

        private readonly List<IDisposable> _open = new();
        private readonly List<string> _folders = new();
        private FakeStore _store;

        [SetUp]
        public void SetUp()
        {
            PlatformService.Providers.Clear();
            _store = new FakeStore();
            PlatformService.Providers.Add(_ => _store);
        }

        [TearDown]
        public void TearDown()
        {
            PlatformService.Providers.Clear();
            foreach (var d in _open) d.Dispose();
            _open.Clear();
            foreach (string f in _folders) if (Directory.Exists(f)) Directory.Delete(f, true);
            _folders.Clear();
        }

        /// <summary>One computer: its own disk, the shared cloud.</summary>
        private (IStorageService Disk, PlatformService Platform) Computer(IStorageService disk = null)
        {
            if (disk == null)
            {
                string folder = Path.Combine(Path.GetTempPath(), "gamecore-platform-" + Guid.NewGuid().ToString("N"));
                _folders.Add(folder);
                var c = new ServiceContainer();
                c.Install(new StorageModuleInstaller("", StorageOptions.Custom(folder)));
                _open.Add(c);
                disk = c.Resolve<IStorageService>();
            }
            return (disk, new PlatformService(null, disk, new EventBus()));
        }

        private static CloudSyncStatus Sync(PlatformService p, CloudChoice? choice = null) =>
            p.SyncSaveAsync("save", choice == null ? null : _ => UniTask.FromResult(choice.Value)).GetAwaiter().GetResult();

        private static int Level(IStorageService disk) => disk.Load("save", new Save { Level = -1 }).Level;

        [Test]
        public void Save_follows_the_player_between_two_computers()
        {
            var (diskA, a) = Computer();
            var (diskB, b) = Computer();
            Assert.AreEqual(CloudSyncStatus.UpToDate, Sync(a), "Nothing anywhere.");
            diskA.Save("save", new Save { Level = 5 });
            Assert.AreEqual(CloudSyncStatus.Uploaded, Sync(a));
            Assert.AreEqual(CloudSyncStatus.UpToDate, Sync(a));
            Assert.AreEqual(CloudSyncStatus.Downloaded, Sync(b));
            Assert.AreEqual(5, Level(diskB));
            diskB.Save("save", new Save { Level = 9 });
            Assert.AreEqual(CloudSyncStatus.Uploaded, Sync(b));
            Assert.AreEqual(CloudSyncStatus.Downloaded, Sync(a));
            Assert.AreEqual(9, Level(diskA));
        }

        [TestCase(null, CloudSyncStatus.Conflict, 7, 8)]
        [TestCase(CloudChoice.Later, CloudSyncStatus.Conflict, 7, 8)]
        [TestCase(CloudChoice.KeepLocal, CloudSyncStatus.Uploaded, 7, 7)]
        [TestCase(CloudChoice.KeepCloud, CloudSyncStatus.Downloaded, 8, 8)]
        public void Both_sides_changed_asks_the_player(CloudChoice? choice, CloudSyncStatus expected, int local, int cloud)
        {
            var (diskA, a) = Computer();
            var (diskB, b) = Computer();
            diskA.Save("save", new Save { Level = 5 });
            Sync(a);
            Sync(b);
            diskA.Save("save", new Save { Level = 7 });
            diskB.Save("save", new Save { Level = 8 });
            Sync(b);

            Assert.AreEqual(expected, Sync(a, choice));
            Assert.AreEqual(local, Level(diskA));
            var (diskC, c) = Computer();
            Sync(c);
            Assert.AreEqual(cloud, Level(diskC));
        }

        [Test]
        public void Fresh_install_with_progress_never_overwrites_the_cloud_silently()
        {
            var (diskA, a) = Computer();
            diskA.Save("save", new Save { Level = 50 });
            Sync(a);
            var (diskB, b) = Computer();
            diskB.Save("save", new Save { Level = 1 });
            Assert.AreEqual(CloudSyncStatus.Conflict, Sync(b));
            Assert.AreEqual(1, Level(diskB));
            Assert.AreEqual(CloudSyncStatus.UpToDate, Sync(a));
        }

        [Test]
        public void Cloud_errors_change_nothing()
        {
            var (disk, p) = Computer();
            disk.Save("save", new Save { Level = 3 });
            _store.WriteFails = true;
            Assert.AreEqual(CloudSyncStatus.Failed, Sync(p));
            _store.WriteFails = false;
            Assert.AreEqual(CloudSyncStatus.Uploaded, Sync(p), "A failed upload is tried again.");
            _store.ReadFails = true;
            disk.Save("save", new Save { Level = 4 });
            Assert.AreEqual(CloudSyncStatus.Failed, Sync(p));
            Assert.AreEqual(4, Level(disk));
            _store.CloudOn = false;
            Assert.AreEqual(CloudSyncStatus.Unavailable, Sync(p));
        }

        [Test]
        public void Second_account_on_the_same_computer_is_asked()
        {
            var (disk, alice) = Computer();
            disk.Save("save", new Save { Level = 5 });
            Sync(alice);
            _store = new FakeStore { Player = "bob" };
            _store.Cloud["bobs"] = null;
            var bobElsewhere = Computer();
            bobElsewhere.Disk.Save("save", new Save { Level = 2 });
            Sync(bobElsewhere.Platform);
            var (_, bob) = Computer(disk);
            Assert.AreEqual(CloudSyncStatus.Conflict, Sync(bob));
        }

        [Test]
        public void Without_a_store_everything_is_local_and_achievements_are_handed_over_later()
        {
            _store.Starts = false;
            var (disk, p) = Computer();
            Assert.AreEqual("Local", p.Name);
            Assert.IsTrue(_store.Disposed);
            p.UnlockAchievement("FIRST_WIN");
            Assert.IsTrue(p.IsAchievementUnlocked("FIRST_WIN"));
            Assert.AreEqual(CloudSyncStatus.Unavailable, Sync(p));
            p.SubmitScoreAsync("board", 10).GetAwaiter().GetResult();
            p.SubmitScoreAsync("board", 4).GetAwaiter().GetResult();
            Assert.AreEqual(10, p.GetScoresAsync("board").GetAwaiter().GetResult()[0].Score);
            p.Dispose();

            _store.Starts = true;
            var (_, later) = Computer(disk);
            Assert.AreEqual("Fake", later.Name);
            Assert.IsTrue(_store.Unlocked.Contains("FIRST_WIN"));
        }

        [Test]
        public void Achievements_the_store_did_not_take_are_kept_for_the_next_start()
        {
            _store.Starts = false;
            var (disk, offline) = Computer();
            offline.UnlockAchievement("KNOWN");
            offline.UnlockAchievement("NOT_PUBLISHED_YET");
            offline.Dispose();

            _store = new FakeStore { UnlockThrows = true };
            Assert.AreEqual("Fake", Computer(disk).Platform.Name, "The game still starts.");
            _store = new FakeStore { Unknown = "NOT_PUBLISHED_YET" };
            Assert.AreEqual("Fake", Computer(disk).Platform.Name);
            CollectionAssert.AreEquivalent(new[] { "KNOWN" }, _store.Unlocked);
            _store = new FakeStore();
            Assert.AreEqual("Fake", Computer(disk).Platform.Name);
            CollectionAssert.AreEquivalent(new[] { "NOT_PUBLISHED_YET" }, _store.Unlocked);
        }

        [Test]
        public void Store_errors_do_not_reach_the_game()
        {
            var (_, p) = Computer();
            Assert.IsFalse(p.SubmitScoreAsync("board", 1).GetAwaiter().GetResult());
            Assert.AreEqual(0, p.GetScoresAsync("board").GetAwaiter().GetResult().Count);

            PlatformService.Providers.Insert(0, _ => throw new DllNotFoundException("no steam"));
            Assert.AreEqual("Fake", Computer().Platform.Name);
        }

        [Test]
        public void Slow_sign_in_starts_local_and_calls_wait_for_it()
        {
            _store.SignIn = new UniTaskCompletionSource<bool>();
            var (disk, p) = Computer();
            var signedIn = new List<string>();
            var bus = new EventBus();
            bus.Subscribe<PlatformSignedInEvent>(e => signedIn.Add(e.Name));
            p = new PlatformService(null, disk, bus);
            p.Initialize();
            Assert.AreEqual("Local", p.Name);
            Assert.IsFalse(p.IsSignedIn);
            p.UnlockAchievement("EARLY");
            disk.Save("save", new Save { Level = 3 });
            var sync = p.SyncSaveAsync("save").Preserve();
            Assert.AreEqual(UniTaskStatus.Pending, sync.Status);

            _store.SignIn.TrySetResult(true);
            Assert.AreEqual(CloudSyncStatus.Uploaded, sync.GetAwaiter().GetResult());
            Assert.IsTrue(p.IsSignedIn);
            Assert.IsTrue(_store.Unlocked.Contains("EARLY"));
            Assert.AreEqual(new[] { "Fake" }, signedIn);
            Assert.IsFalse(_store.Disposed);
        }

        [Test]
        public void Sign_in_button_asks_once_and_works_after_a_refusal()
        {
            _store.Starts = false;
            var (_, p) = Computer();
            p.Initialize();
            Assert.IsFalse(p.SignInAsync().GetAwaiter().GetResult());

            _store.SignIn = new UniTaskCompletionSource<bool>();
            var first = p.SignInAsync().Preserve();
            var second = p.SignInAsync().Preserve();
            _store.SignIn.TrySetResult(true);
            Assert.IsTrue(first.GetAwaiter().GetResult());
            Assert.IsTrue(second.GetAwaiter().GetResult());
            Assert.IsTrue(p.SignInAsync().GetAwaiter().GetResult());
            Assert.AreEqual(new[] { false, true, true }, _store.Asked);
        }

        [Test]
        public void Double_tap_during_the_automatic_sign_in_shows_one_screen()
        {
            var automatic = _store.SignIn = new UniTaskCompletionSource<bool>();
            var (_, p) = Computer();
            p.Initialize();
            var first = p.SignInAsync().Preserve();
            var second = p.SignInAsync().Preserve();
            _store.SignIn = new UniTaskCompletionSource<bool>();
            automatic.TrySetResult(false);
            _store.SignIn.TrySetResult(false);
            Assert.IsFalse(first.GetAwaiter().GetResult());
            Assert.IsFalse(second.GetAwaiter().GetResult());
            Assert.AreEqual(new[] { false, true }, _store.Asked);
        }

        [Test]
        public void Closing_the_game_during_the_sign_in_stops_the_store()
        {
            _store.SignIn = new UniTaskCompletionSource<bool>();
            var (_, p) = Computer();
            p.Initialize();
            var sync = p.SyncSaveAsync("save").Preserve();
            p.Dispose();
            _store.SignIn.TrySetResult(true);
            Assert.IsTrue(_store.Disposed);
            Assert.Throws<OperationCanceledException>(() => sync.GetAwaiter().GetResult());
        }

        [Test]
        public void Lost_upload_asks_until_the_player_answers()
        {
            var (disk, p) = Computer();
            disk.Save("save", new Save { Level = 5 });
            Sync(p);
            var other = Computer();
            Sync(other.Platform);
            other.Disk.Save("save", new Save { Level = 2 });
            Sync(other.Platform);

            _store.LostUpload = true; // without it, this device looks unchanged and would be overwritten
            Assert.AreEqual(CloudSyncStatus.Conflict, Sync(p, CloudChoice.Later));
            Assert.AreEqual(CloudSyncStatus.Conflict, Sync(p));
            Assert.AreEqual(5, Level(disk));
            Assert.AreEqual(CloudSyncStatus.Uploaded, Sync(p, CloudChoice.KeepLocal));
        }

        [Test]
        public void Save_made_while_the_cloud_answers_is_not_lost()
        {
            var (disk, p) = Computer();
            disk.Save("save", new Save { Level = 5 });
            Sync(p);
            var other = Computer();
            Sync(other.Platform);
            other.Disk.Save("save", new Save { Level = 2 });
            Sync(other.Platform);
            _store.DuringRead = () => disk.Save("save", new Save { Level = 6 });
            Assert.AreEqual(CloudSyncStatus.Conflict, Sync(p));
            Assert.AreEqual(6, Level(disk));
        }

        [Test]
        public void Overlay_is_published()
        {
            var bus = new EventBus();
            var seen = new List<bool>();
            bus.Subscribe<PlatformOverlayEvent>(e => seen.Add(e.IsOpen));
            var p = new PlatformService(null, null, bus);
            p.Initialize();
            _store.RaiseOverlay(true);
            _store.RaiseOverlay(false);
            Assert.AreEqual(new[] { true, false }, seen);
        }
    }
}

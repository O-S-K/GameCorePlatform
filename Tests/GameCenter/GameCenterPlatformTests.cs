using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Cysharp.Threading.Tasks;
using GameCore.Abstractions;
using GameCore.Kernel;
using GameCore.Storage;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace GameCore.Platforms.GameCenter.Tests
{
    /// <summary>The adapter with GameKit replaced; the native file itself needs a device.</summary>
    public sealed class GameCenterPlatformTests
    {
        [Serializable] private sealed class Save { public int Level; }

        private sealed class FakeGameKit
        {
            public string Player = "me", Error, FailMethod;
            public bool SignsIn = true;
            public GameKitReply.Item[] Items = Array.Empty<GameKitReply.Item>();
            public readonly List<(byte[] Data, double Time)> Versions = new();
            public readonly List<string> Calls = new();
            public Action CloseOverlay;

            public void Call(string method, string text, int a, int b, byte[] data, Action<string, string> done)
            {
                Calls.Add($"{method} {text} {a} {b}");
                var items = Array.Empty<GameKitReply.Item>();
                string error = method == FailMethod ? Error ?? "failed" : null;
                if (method == "start" && !SignsIn) { Player = ""; error = "cancelled"; }
                if (error == null)
                    switch (method)
                    {
                        case "achievements": case "scores": items = Items; break;
                        case "overlay": CloseOverlay = () => done("{}", null); return;
                        case "read": items = Versions.Select(v => new GameKitReply.Item { data = Convert.ToBase64String(v.Data), time = v.Time }).ToArray(); break;
                        case "write":
                            Versions.Clear();
                            Versions.Add((data, 1000));
                            break;
                        case "resolve":
                            var chosen = Versions[b];
                            var mine = Versions[a];
                            Versions.Remove(mine);
                            Versions.Remove(chosen);
                            Versions.Add(chosen);
                            break;
                    }
                done(JsonUtility.ToJson(new GameKitReply { player = Player, playerName = "Name", cloud = true, items = items }), error);
            }
        }

        private FakeGameKit _kit;
        private string _folder;
        private ServiceContainer _container;

        [SetUp]
        public void SetUp()
        {
            _kit = new FakeGameKit();
            PlatformService.Providers.Clear();
            PlatformService.Providers.Add(_ => new GameCenterPlatform(_kit.Call));
            _folder = Path.Combine(Path.GetTempPath(), "gamecore-gamecenter-" + Guid.NewGuid().ToString("N"));
            _container = new ServiceContainer();
            _container.Install(new StorageModuleInstaller("", StorageOptions.Custom(_folder)));
        }

        [TearDown]
        public void TearDown()
        {
            PlatformService.Providers.Clear();
            _container.Dispose();
            if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
            PlayerPrefs.DeleteKey("gamecore.gamecenter.me.save");
        }

        private static T Get<T>(UniTask<T> task) => task.GetAwaiter().GetResult();

        private GameCenterPlatform Start(bool interactive = false)
        {
            var p = new GameCenterPlatform(_kit.Call);
            Assert.IsTrue(Get(p.StartAsync(interactive, null, default)));
            return p;
        }

        [Test]
        public void Sign_in_passes_on_who_asked_and_stays_local_when_refused()
        {
            Assert.AreEqual("me", Start(interactive: true).PlayerId);
            Assert.AreEqual("start  1 0", _kit.Calls[0]);
            _kit.SignsIn = false;
            Assert.IsFalse(Get(new GameCenterPlatform(_kit.Call).StartAsync(false, null, default)));
        }

        [Test]
        public void Achievements_are_checked_and_can_be_tried_again()
        {
            _kit.Items = new[] { new GameKitReply.Item { id = "A" }, new GameKitReply.Item { id = "B", done = true } };
            var p = Start();
            Assert.IsTrue(p.IsAchievementUnlocked("B"));
            p.UnlockAchievement("B");
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("does not know the achievement 'Typo'"));
            p.UnlockAchievement("Typo");
            Assert.IsFalse(p.IsAchievementUnlocked("Typo"));

            _kit.FailMethod = "unlock";
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("did not take the achievement 'A'"));
            p.UnlockAchievement("A");
            Assert.IsFalse(p.IsAchievementUnlocked("A"));
            _kit.FailMethod = null;
            p.UnlockAchievement("A");
            p.UnlockAchievement("A");
            Assert.IsTrue(p.IsAchievementUnlocked("A"));
            Assert.AreEqual(2, _kit.Calls.Count(c => c.StartsWith("unlock")));
        }

        [Test]
        public void Scores()
        {
            var p = Start();
            Assert.IsTrue(Get(p.SubmitScoreAsync("Endless", 7, default)));
            _kit.Items = new[] { new GameKitReply.Item { rank = 4, name = "Ann", score = long.MaxValue }, new GameKitReply.Item { rank = 5, name = "Me", score = 7, me = true } };
            var scores = Get(p.GetScoresAsync("Endless", PlatformScoreRange.AroundPlayer, 10, default));
            Assert.AreEqual((4, "Ann", int.MaxValue, false), (scores[0].Rank, scores[0].PlayerName, scores[0].Score, scores[0].IsPlayer));
            Assert.IsTrue(scores[1].IsPlayer);
            CollectionAssert.IsSubsetOf(new[] { "submit Endless 7 0", "scores Endless 10 1" }, _kit.Calls);
            _kit.FailMethod = "submit";
            Assert.Throws<InvalidOperationException>(() => Get(p.SubmitScoreAsync("Endless", 7, default)));
        }

        [Test]
        public void Overlay_opens_once_and_reports_closing()
        {
            var p = Start();
            var seen = new List<bool>();
            p.OverlayChanged += seen.Add;
            p.OpenOverlay(PlatformOverlayPage.Achievements);
            p.OpenOverlay(PlatformOverlayPage.Achievements);
            _kit.CloseOverlay();
            Assert.AreEqual(new[] { true, false }, seen);
            Assert.IsFalse(p.OpenOverlay(PlatformOverlayPage.Store));
        }

        // ---- Cloud, through the service ------------------------------------------------------------------------------

        private static byte[] Encoded(IStorageService disk, int level)
        {
            disk.Save("other", new Save { Level = level });
            return disk.ExportRawBytes("other");
        }

        private (IStorageService, PlatformService) Synced(int level)
        {
            var disk = _container.Resolve<IStorageService>();
            var p = new PlatformService(null, disk, null);
            Assert.AreEqual("Game Center", p.Name);
            Assert.AreEqual(CloudSyncStatus.UpToDate, Get(p.SyncSaveAsync("save")));
            disk.Save("save", new Save { Level = level });
            Assert.AreEqual(CloudSyncStatus.Uploaded, Get(p.SyncSaveAsync("save")));
            Assert.AreEqual(CloudSyncStatus.UpToDate, Get(p.SyncSaveAsync("save")));
            return (disk, p);
        }

        private static int Level(IStorageService disk) => disk.Load("save", new Save()).Level;

        [TestCase(500, CloudChoice.KeepLocal, CloudSyncStatus.Uploaded, 5)]
        [TestCase(2000, CloudChoice.KeepLocal, CloudSyncStatus.Uploaded, 5)]
        [TestCase(500, CloudChoice.KeepCloud, CloudSyncStatus.Downloaded, 8)]
        [TestCase(2000, CloudChoice.KeepCloud, CloudSyncStatus.Downloaded, 8)]
        public void Version_of_another_device_is_never_lost_silently(double itsTime, CloudChoice choice, CloudSyncStatus expected, int level)
        {
            var (disk, p) = Synced(5);
            _kit.Versions.Add((Encoded(disk, 8), itsTime));

            _kit.FailMethod = "resolve";
            Assert.AreEqual(CloudSyncStatus.Failed, Get(p.SyncSaveAsync("save")));
            _kit.FailMethod = null;
            Assert.AreEqual(CloudSyncStatus.Conflict, Get(p.SyncSaveAsync("save")));
            Assert.AreEqual(5, Level(disk));
            Assert.AreEqual(expected, Get(p.SyncSaveAsync("save", _ => UniTask.FromResult(choice))));
            Assert.AreEqual(level, Level(disk));
            Assert.AreEqual(1, _kit.Versions.Count);
            Assert.AreEqual(CloudSyncStatus.UpToDate, Get(p.SyncSaveAsync("save")));
        }

        [Test]
        public void Late_answer_to_resolving_still_asks()
        {
            var (disk, p) = Synced(5);
            _kit.Versions.Add((Encoded(disk, 8), 2000));
            _kit.FailMethod = "resolve";
            Get(p.SyncSaveAsync("save"));
            _kit.FailMethod = null;
            _kit.Versions.RemoveAt(0); // it was settled after all
            Assert.AreEqual(CloudSyncStatus.Conflict, Get(p.SyncSaveAsync("save")));
            Assert.AreEqual(5, Level(disk));
        }

        [Test]
        public void Conflict_between_two_other_devices_is_left_to_them()
        {
            var p = Start();
            _kit.Versions.Add((new byte[] { 1 }, 10));
            _kit.Versions.Add((new byte[] { 2 }, 20));
            var read = Get(p.ReadCloudAsync("save", default));
            Assert.AreEqual(new byte[] { 2 }, read.Data);
            Assert.IsFalse(read.LostUpload);
            Assert.AreEqual(2, _kit.Versions.Count);
        }

        [Test]
        public void Same_save_twice_is_not_a_conflict()
        {
            var (_, p) = Synced(5);
            _kit.Versions.Add((_kit.Versions[0].Data, 2000));
            Assert.AreEqual(CloudSyncStatus.UpToDate, Get(p.SyncSaveAsync("save")));
        }

        [Test]
        public void Other_player_signing_in_is_noticed()
        {
            var (disk, p) = Synced(5);
            _kit.Player = "sister";
            _kit.Versions.Clear();
            _kit.Versions.Add((Encoded(disk, 8), 2000));
            Assert.AreEqual(CloudSyncStatus.Conflict, Get(p.SyncSaveAsync("save")));
            Assert.AreEqual("sister", p.PlayerId);
        }
    }
}

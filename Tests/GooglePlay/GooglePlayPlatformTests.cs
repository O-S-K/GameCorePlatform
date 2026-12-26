#if UNITY_ANDROID
#pragma warning disable CS0618 // Google's plugin uses Unity's deprecated social types
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using Cysharp.Threading.Tasks;
using GooglePlayGames;
using GooglePlayGames.BasicApi;
using GooglePlayGames.BasicApi.SavedGame;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SocialPlatforms;
using UnityEngine.TestTools;

namespace GameCore.Platforms.GooglePlay.Tests
{
    /// <summary>The adapter on Google's real plugin classes, with only the Android client replaced.</summary>
    public sealed class GooglePlayPlatformTests
    {
        private const BindingFlags Any = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static;

        private sealed class Profile : IUserProfile
        {
            public string userName => "Name of " + id;
            public string id { get; set; }
            public bool isFriend => false;
            public UserState state => UserState.Online;
            public Texture2D image => null;
        }

        private sealed class FakeClient : DummyClient, IPlayGamesClient
        {
            public SignInStatus Status = SignInStatus.Success;
            public bool Manual, FriendsAllowed;
            public Achievement[] Achievements = Array.Empty<Achievement>();
            public readonly List<string> Calls = new();
            public readonly FakeSaves Saves = new();
            public Action<UIStatus> CloseOverlay;

            void IPlayGamesClient.Authenticate(Action<SignInStatus> callback) => callback(Status);
            void IPlayGamesClient.ManuallyAuthenticate(Action<SignInStatus> callback) { Manual = true; callback(Status); }
            bool IPlayGamesClient.IsAuthenticated() => Status == SignInStatus.Success;
            string IPlayGamesClient.GetUserId() => "me";
            string IPlayGamesClient.GetUserDisplayName() => "Me";
            void IPlayGamesClient.LoadAchievements(Action<Achievement[]> callback) => callback(Achievements);
            void IPlayGamesClient.UnlockAchievement(string id, Action<bool> callback) { Calls.Add("unlock " + id); callback?.Invoke(true); }
            void IPlayGamesClient.SetStepsAtLeast(string id, int steps, Action<bool> callback) { Calls.Add($"steps {id} {steps}"); callback?.Invoke(true); }
            void IPlayGamesClient.SubmitScore(string board, long score, Action<bool> callback) { Calls.Add($"score {board} {score}"); callback(true); }
            void IPlayGamesClient.ShowAchievementsUI(Action<UIStatus> callback) { Calls.Add("overlay"); CloseOverlay = callback; }
            void IPlayGamesClient.AskForLoadFriendsResolution(Action<UIStatus> callback) { FriendsAllowed = true; callback(UIStatus.Valid); }
            ISavedGameClient IPlayGamesClient.GetSavedGameClient() => Saves;
            void IPlayGamesClient.LoadUsers(string[] ids, Action<IUserProfile[]> callback) =>
                callback(ids.Select(id => id == "ghost" ? null : (IUserProfile)new Profile { id = id }).ToArray());

            void IPlayGamesClient.LoadScores(string board, LeaderboardStart start, int rows, LeaderboardCollection collection, LeaderboardTimeSpan span,
                Action<LeaderboardScoreData> callback)
            {
                Calls.Add($"load {board} {start} {rows} {collection}");
                bool ok = collection == LeaderboardCollection.Public || FriendsAllowed;
                var data = New<LeaderboardScoreData>(board, ok ? ResponseStatus.Success : ResponseStatus.ResolutionRequired);
                int rank = 1;
                foreach (string id in new[] { "ann", "me", "ghost" })
                    typeof(LeaderboardScoreData).GetMethod("AddScore", Any).Invoke(data, new object[]
                        { New<PlayGamesScore>(DateTime.Now, board, (ulong)rank, id, rank == 1 ? (ulong)long.MaxValue : 100UL - (ulong)rank++, "") });
                callback(data);
                if (!ok) callback(New<LeaderboardScoreData>(board, ResponseStatus.InternalError)); // the plugin really does this
            }
        }

        private sealed class FakeSaves : ISavedGameClient, IConflictResolver
        {
            private sealed class File : ISavedGameMetadata
            {
                public bool IsOpen => true;
                public string Filename { get; set; }
                public string Description => "";
                public string CoverImageURL => "";
                public TimeSpan TotalTimePlayed => default;
                public DateTime LastModifiedTimestamp => new(2026, 1, 2);
            }

            public readonly Dictionary<string, byte[]> Cloud = new();
            public byte[] Conflicting;
            public SavedGameRequestStatus OpenStatus = SavedGameRequestStatus.Success, ReadStatus = SavedGameRequestStatus.Success;
            private Action _retry;

            public void OpenWithManualConflictResolution(string name, DataSource source, bool prefetch, ConflictCallback onConflict,
                Action<SavedGameRequestStatus, ISavedGameMetadata> done)
            {
                Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[a-zA-Z0-9-._~]{1,100}\Z"), name);
                var file = new File { Filename = name };
                if (OpenStatus != SavedGameRequestStatus.Success) { done(OpenStatus, null); return; }
                if (!Cloud.ContainsKey(name)) Cloud[name] = Array.Empty<byte>();
                if (Conflicting == null) { done(OpenStatus, file); return; }
                _retry = () => OpenWithManualConflictResolution(name, source, prefetch, onConflict, done);
                onConflict(this, file, Cloud[name], new File { Filename = "local" }, Conflicting);
            }

            public void ChooseMetadata(ISavedGameMetadata chosen)
            {
                Assert.AreNotEqual("local", chosen.Filename);
                Conflicting = null;
                _retry();
            }

            public void ReadBinaryData(ISavedGameMetadata file, Action<SavedGameRequestStatus, byte[]> done) =>
                done(ReadStatus, ReadStatus == SavedGameRequestStatus.Success ? Cloud[file.Filename] : null);
            public void CommitUpdate(ISavedGameMetadata file, SavedGameMetadataUpdate update, byte[] data, Action<SavedGameRequestStatus, ISavedGameMetadata> done)
            { Cloud[file.Filename] = data; done(SavedGameRequestStatus.Success, file); }

            public void ResolveConflict(ISavedGameMetadata a, SavedGameMetadataUpdate b, byte[] c) => throw new NotSupportedException();
            public void OpenWithAutomaticConflictResolution(string a, DataSource b, ConflictResolutionStrategy c, Action<SavedGameRequestStatus, ISavedGameMetadata> d) => throw new NotSupportedException();
            public void ShowSelectSavedGameUI(string a, uint b, bool c, bool d, Action<SelectUIStatus, ISavedGameMetadata> e) => throw new NotSupportedException();
            public void FetchAllSavedGames(DataSource a, Action<SavedGameRequestStatus, List<ISavedGameMetadata>> b) => throw new NotSupportedException();
            public void Delete(ISavedGameMetadata a) => throw new NotSupportedException();
        }

        private static T New<T>(params object[] args) => (T)Activator.CreateInstance(typeof(T), Any, null, args, null);

        private FakeClient _google;
        private PlatformSettings _settings;

        [SetUp]
        public void SetUp()
        {
            _google = new FakeClient();
            Instance.SetValue(null, New<PlayGamesPlatform>(_google));
            _settings = ScriptableObject.CreateInstance<PlatformSettings>();
            _settings.GooglePlayIds = new[] { new PlatformSettings.StoreId { Id = "FIRST_WIN", InStore = "Cgk1 " }, new PlatformSettings.StoreId { Id = "Endless", InStore = "CgkBoard" } };
        }

        [TearDown]
        public void TearDown()
        {
            Instance.SetValue(null, null);
            UnityEngine.Object.DestroyImmediate(_settings);
        }

        private static FieldInfo Instance => typeof(PlayGamesPlatform).GetField("sInstance", Any);

        private GooglePlayPlatform Start(bool interactive = false)
        {
            var p = new GooglePlayPlatform(_settings);
            Assert.IsTrue(Get(p.StartAsync(interactive, null, default)));
            return p;
        }

        private static T Get<T>(UniTask<T> task) => task.GetAwaiter().GetResult();

        [Test]
        public void Sign_in_shows_a_screen_only_when_asked()
        {
            _google.Status = SignInStatus.Canceled;
            Assert.IsFalse(Get(new GooglePlayPlatform(_settings).StartAsync(false, null, default)));
            Assert.IsFalse(_google.Manual);
            _google.Status = SignInStatus.Success;
            var p = Start(interactive: true);
            Assert.IsTrue(_google.Manual);
            Assert.AreEqual("me", p.PlayerId);
            Assert.AreEqual("Me", p.PlayerName);
        }

        [Test]
        public void Achievements_use_the_store_id_and_complete_all_steps()
        {
            _google.Achievements = new[]
            {
                new Achievement { Id = "Cgk1" }, new Achievement { Id = "Steps", IsIncremental = true, TotalSteps = 20 },
                new Achievement { Id = "Done", IsUnlocked = true }
            };
            var p = Start();
            p.UnlockAchievement("FIRST_WIN");
            p.UnlockAchievement("FIRST_WIN");
            p.UnlockAchievement("Steps");
            p.UnlockAchievement("Done");
            Assert.AreEqual(new[] { "unlock Cgk1", "steps Steps 20" }, _google.Calls);
            Assert.IsTrue(p.IsAchievementUnlocked("FIRST_WIN"));
            Assert.IsTrue(p.IsAchievementUnlocked("Done"));

            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("does not know the achievement 'Typo'"));
            p.UnlockAchievement("Typo");
            Assert.IsFalse(p.IsAchievementUnlocked("Typo"));
        }

        [Test]
        public void Achievement_is_sent_when_the_list_could_not_be_loaded()
        {
            Start().UnlockAchievement("FIRST_WIN");
            Assert.AreEqual(new[] { "unlock Cgk1" }, _google.Calls);
        }

        [Test]
        public void Scores_have_names_and_friends_are_asked_for()
        {
            var p = Start();
            Assert.IsTrue(Get(p.SubmitScoreAsync("Endless", 7, default)));
            var top = Get(p.GetScoresAsync("Endless", PlatformScoreRange.Top, 100, default));
            Assert.AreEqual(new[] { "Name of ann", "Me", "" }, top.Select(s => s.PlayerName));
            Assert.AreEqual(new[] { false, true, false }, top.Select(s => s.IsPlayer));
            Assert.AreEqual(int.MaxValue, top[0].Score);
            Assert.AreEqual(3, Get(p.GetScoresAsync("Endless", PlatformScoreRange.Friends, 10, default)).Count);
            Get(p.GetScoresAsync("Endless", PlatformScoreRange.AroundPlayer, 10, default));
            Assert.AreEqual(new[]
            {
                "score CgkBoard 7", "load CgkBoard TopScores 25 Public", "load CgkBoard TopScores 10 Social",
                "load CgkBoard TopScores 10 Social", "load CgkBoard PlayerCentered 10 Public"
            }, _google.Calls);
        }

        [Test]
        public void Overlay_opens_once_and_reports_closing()
        {
            var p = Start();
            var seen = new List<bool>();
            p.OverlayChanged += seen.Add;
            Assert.IsTrue(p.OpenOverlay(PlatformOverlayPage.Achievements));
            Assert.IsTrue(p.OpenOverlay(PlatformOverlayPage.Achievements));
            _google.CloseOverlay(UIStatus.UserClosedUI);
            Assert.AreEqual(new[] { true, false }, seen);
            Assert.AreEqual(1, _google.Calls.Count);
            Assert.IsFalse(p.OpenOverlay(PlatformOverlayPage.Friends));
        }

        [Test]
        public void Cloud_save_round_trip()
        {
            var p = Start();
            Assert.AreEqual(CloudReadStatus.Missing, Get(p.ReadCloudAsync("slot 1/player", default)).Status, "Google creates an empty file.");
            Assert.IsTrue(Get(p.WriteCloudAsync("slot 1/player", new byte[] { 1, 2 }, default)));
            var read = Get(p.ReadCloudAsync("slot 1/player", default));
            Assert.AreEqual(CloudReadStatus.Found, read.Status);
            Assert.AreEqual(new byte[] { 1, 2 }, read.Data);
            Assert.IsFalse(read.LostUpload);
            Assert.AreEqual(CloudReadStatus.Missing, Get(p.ReadCloudAsync("slot_1.player", default)).Status, "Another save.");
            Assert.AreNotEqual(GooglePlayPlatform.FileName("a/b"), GooglePlayPlatform.FileName("a~2Fb"));
        }

        [Test]
        public void Conflict_keeps_the_cloud_copy_and_is_reported_even_after_a_failed_read()
        {
            var p = Start();
            _google.Saves.Cloud["save"] = new byte[] { 9 };
            _google.Saves.Conflicting = new byte[] { 5 };
            Assert.IsFalse(Get(p.WriteCloudAsync("save", new byte[] { 6 }, default)), "Never overwrites the other device.");
            Assert.AreEqual(new byte[] { 9 }, _google.Saves.Cloud["save"]);

            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("could not be read"));
            _google.Saves.ReadStatus = SavedGameRequestStatus.InternalError;
            Assert.AreEqual(CloudReadStatus.Error, Get(p.ReadCloudAsync("save", default)).Status);
            _google.Saves.ReadStatus = SavedGameRequestStatus.Success;
            var read = Get(p.ReadCloudAsync("save", default));
            Assert.IsTrue(read.LostUpload);
            Assert.AreEqual(new byte[] { 9 }, read.Data);
            Assert.IsFalse(Get(p.ReadCloudAsync("save", default)).LostUpload);
        }

        [Test]
        public void Offline_cloud_is_an_error_not_a_missing_save()
        {
            LogAssert.Expect(LogType.Warning, new System.Text.RegularExpressions.Regex("could not be opened"));
            _google.Saves.OpenStatus = SavedGameRequestStatus.TimeoutError;
            Assert.AreEqual(CloudReadStatus.Error, Get(Start().ReadCloudAsync("save", default)).Status);
        }
    }
}
#endif

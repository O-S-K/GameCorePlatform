using GameCore.Platforms.Editor;
using NUnit.Framework;

namespace GameCore.Platforms.Tests
{
    public sealed class PlatformSetupTests
    {
        private static PlatformSettings.StoreId Row(string id, string inStore) => new() { Id = id, InStore = inStore };

        [Test]
        public void Correct_google_ids_have_no_problems() =>
            Assert.IsEmpty(PlatformSetup.IdProblems(new[] { Row("FIRST_WIN", "CgkIabc"), Row("Endless", " CgkIdef ") }));

        [Test]
        public void Mistakes_in_google_ids_are_found()
        {
            Assert.AreEqual(1, PlatformSetup.IdProblems(new[] { Row("", "CgkIabc") }).Count);
            Assert.AreEqual(1, PlatformSetup.IdProblems(new[] { Row("FIRST_WIN", null) }).Count);
            Assert.AreEqual(1, PlatformSetup.IdProblems(new[] { Row("FIRST_WIN ", "CgkIabc") }).Count);
            Assert.AreEqual(1, PlatformSetup.IdProblems(new[] { Row("FIRST_WIN", "FIRST_WIN") }).Count);
            Assert.AreEqual(1, PlatformSetup.IdProblems(new[] { Row("FIRST_WIN", "CgkIabc"), Row("FIRST_WIN", "CgkIdef") }).Count);
        }
    }
}

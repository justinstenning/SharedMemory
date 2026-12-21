using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SharedMemoryTests
{
    /// <summary>
    /// <see cref="TimeBound"/> checks its bounds everywhere but under GitHub Actions, where it checks nothing.
    /// </summary>
    [TestClass]
    public class TimeBoundTests
    {
        [TestMethod]
        public void Checked_IsFalseOnlyUnderGitHubActions()
        {
            bool underActions = string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase);
            Assert.AreEqual(!underActions, TimeBound.Checked);
        }

        [TestMethod]
        public void BoundsThatHold_Pass()
        {
            TimeBound.Below(1, 2, "1 is below 2");
            TimeBound.AtMost(2, 2, "2 is at most 2");
        }

        [TestMethod]
        public void BoundsThatDoNotHold_FailWhereChecked()
        {
            if (TimeBound.Checked)
            {
                Assert.ThrowsExactly<AssertFailedException>(() => TimeBound.Below(2, 2, "2 is not below 2"));
                Assert.ThrowsExactly<AssertFailedException>(() => TimeBound.AtMost(3, 2, "3 is not at most 2"));
            }
            else
            {
                TimeBound.Below(2, 2, "not checked here");
                TimeBound.AtMost(3, 2, "not checked here");
            }
        }
    }
}

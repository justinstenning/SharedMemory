using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SharedMemoryTests
{
    /// <summary>
    /// Upper bounds on how long something took. A GitHub-hosted runner can pause a test for a few hundred milliseconds, so a
    /// tight upper bound fails there now and then with nothing wrong in the library. These checks are made everywhere else,
    /// and skipped on such a runner (where GITHUB_ACTIONS is "true"). Lower bounds stay as plain asserts: a pause never
    /// makes a wait shorter.
    /// </summary>
    static class TimeBound
    {
        /// <summary>
        /// Whether the upper bounds are checked in this run: everywhere but under GitHub Actions.
        /// </summary>
        public static readonly bool Checked =
            !string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Fails unless <paramref name="value"/> is less than <paramref name="limit"/>.
        /// </summary>
        public static void Below(double value, double limit, string message)
        {
            if (Checked)
                Assert.IsTrue(value < limit, message);
        }

        /// <summary>
        /// Fails unless <paramref name="value"/> is <paramref name="limit"/> or less.
        /// </summary>
        public static void AtMost(double value, double limit, string message)
        {
            if (Checked)
                Assert.IsTrue(value <= limit, message);
        }
    }
}

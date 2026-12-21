using System;
using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// What today's <see cref="BufferWithLocks.AcquireReadLock"/> and <see cref="BufferWithLocks.AcquireWriteLock"/> do with each
    /// timeout, what a lock does to the other kind's gate, and how both behave after <see cref="SharedBuffer.Close"/> and after
    /// Dispose. A read lock waits at the read gate and then closes the write gate; a write lock waits at the write gate and then
    /// closes the read gate. The gates are named events that every instance of the buffer shares, so one instance holds a lock
    /// and another, the opener, tries for one.
    /// </summary>
    [TestClass]
    public class LockCharacterisationTests
    {
        const int Size = 1024;
        const string Read = "read";
        const string Write = "write";

        // How soon a call with timeout 0, or one that throws for its timeout, returns: at once, with the rest for a slow machine's
        // scheduling, as CircularBufferWaitTests allows a prompt return
        const int PromptLimit = 250;
        // A 100 ms call's limits: Windows can end a wait up to one timer tick (15.6 ms) early, and the upper one allows a tick and
        // 60 ms for a slow machine's scheduling
        const int TimedCallMinimum = 100 - 16;
        const int TimedCallLimit = 100 + 16 + 60;

        static bool Acquire(BufferWithLocks buffer, string kind, int timeout)
        {
            return kind == Read ? buffer.AcquireReadLock(timeout) : buffer.AcquireWriteLock(timeout);
        }

        static void Release(BufferWithLocks buffer, string kind)
        {
            if (kind == Read)
                buffer.ReleaseReadLock();
            else
                buffer.ReleaseWriteLock();
        }

        static string Other(string kind)
        {
            return kind == Read ? Write : Read;
        }

        /// <summary>
        /// A timeout of 0 at a closed gate returns false at once, 100 ms returns false after about 100 ms, and -2 throws
        /// <see cref="ArgumentOutOfRangeException"/> whether the gate is open or closed; at an open gate it throws without closing
        /// the other gate. Once the other kind's lock is released, a timeout of 0 gets the lock.
        /// </summary>
        [TestMethod]
        [DataRow(Read)]
        [DataRow(Write)]
        public void Acquire_Timeouts(string kind)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var opener = new BufferReadWrite(name))
            {
                Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Acquire(opener, kind, -2), kind + " lock, -2, gate open");
                Assert.IsTrue(Acquire(owner, Other(kind), 0), "The other gate should still be open after -2: the " + Other(kind) + " lock");

                // The owner now holds the other kind's lock, which closed the gate this kind waits at
                var timer = Stopwatch.StartNew();
                Assert.IsFalse(Acquire(opener, kind, 0), kind + " lock, timeout 0, gate closed");
                long zero = timer.ElapsedMilliseconds;

                timer.Restart();
                Assert.IsFalse(Acquire(opener, kind, 100), kind + " lock, timeout 100, gate closed");
                long hundred = timer.ElapsedMilliseconds;

                timer.Restart();
                Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Acquire(opener, kind, -2), kind + " lock, -2, gate closed");
                long minusTwo = timer.ElapsedMilliseconds;

                Console.WriteLine("{0} lock at a closed gate: timeout 0 returned after {1} ms, 100 after {2} ms, -2 threw after {3} ms", kind, zero, hundred, minusTwo);
                TimeBound.Below(zero, PromptLimit, String.Format("Timeout 0 returned after {0} ms", zero));
                Assert.IsTrue(hundred >= TimedCallMinimum, String.Format("Timeout 100 returned after {0} ms", hundred));
                TimeBound.Below(hundred, TimedCallLimit, String.Format("Timeout 100 returned after {0} ms", hundred));
                TimeBound.Below(minusTwo, PromptLimit, String.Format("-2 threw after {0} ms", minusTwo));

                Release(owner, Other(kind));
                Assert.IsTrue(Acquire(opener, kind, 0), kind + " lock, timeout 0, once the " + Other(kind) + " lock is released");
                Release(opener, kind);
            }
        }

        /// <summary>
        /// A lock closes the other kind's gate until it is released, but not its own: a second lock of the same kind gets in, and
        /// the first release of that kind opens the other gate while the second still holds its lock, since locks are not counted.
        /// </summary>
        [TestMethod]
        [DataRow(Read)]
        [DataRow(Write)]
        public void Acquire_ClosesTheOtherGateUntilReleased(string kind)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var opener = new BufferReadWrite(name))
            {
                Assert.IsTrue(Acquire(owner, kind, 0), "The owner's " + kind + " lock");
                Assert.IsFalse(Acquire(opener, Other(kind), 0), "The opener's " + Other(kind) + " lock while the owner holds a " + kind + " lock");
                Assert.IsTrue(Acquire(opener, kind, 0), "The opener's " + kind + " lock while the owner holds one");
                Assert.IsFalse(Acquire(owner, Other(kind), 0), "The owner's " + Other(kind) + " lock while both hold a " + kind + " lock");

                Release(owner, kind);
                Assert.IsTrue(Acquire(owner, Other(kind), 0), "The owner's " + Other(kind) + " lock after one release, with the opener's " + kind + " lock still held");
                Assert.IsFalse(Acquire(opener, kind, 0), "The opener's " + kind + " lock while the owner holds a " + Other(kind) + " lock");

                Release(owner, Other(kind));
                Release(opener, kind);
                Assert.IsTrue(Acquire(opener, Other(kind), 0), "The opener's " + Other(kind) + " lock once both are released");
                Release(opener, Other(kind));
                Assert.IsTrue(Acquire(opener, kind, 0), "The opener's " + kind + " lock once both are released");
                Release(opener, kind);
            }
        }

        /// <summary>
        /// Close leaves a buffer's two events open until Dispose, so after Close both lock calls still work and still close the
        /// shared gates; after Dispose both throw <see cref="ObjectDisposedException"/>, with timeouts 0 and 100. The instance
        /// closed is the owner in one row and the opener in the other; the other instance sees what its locks do.
        /// </summary>
        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void Acquire_AfterCloseUsesTheGates_AfterDisposeThrows(bool closeTheOwner)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var opener = new BufferReadWrite(name))
            {
                BufferReadWrite closed = closeTheOwner ? owner : opener;
                BufferReadWrite other = closeTheOwner ? opener : owner;
                string which = closeTheOwner ? "the closed owner" : "the closed opener";

                closed.Close();
                Assert.IsFalse(closed.IsOpen, which + " should not be open");

                foreach (string kind in new[] { Read, Write })
                {
                    Assert.IsTrue(Acquire(closed, kind, 0), which + ": its " + kind + " lock");
                    Assert.IsFalse(Acquire(other, Other(kind), 0), "The other instance's " + Other(kind) + " lock while " + which + " holds a " + kind + " lock");
                    Release(closed, kind);
                    Assert.IsTrue(Acquire(other, Other(kind), 0), "The other instance's " + Other(kind) + " lock once " + which + " released its " + kind + " lock");
                    Assert.IsFalse(Acquire(closed, kind, 0), which + ": its " + kind + " lock while the other instance holds a " + Other(kind) + " lock");
                    Release(other, Other(kind));
                }

                closed.Dispose();
                foreach (string kind in new[] { Read, Write })
                {
                    foreach (int timeout in new[] { 0, 100 })
                    {
                        string lockKind = kind;
                        int wait = timeout;
                        Assert.ThrowsExactly<ObjectDisposedException>(() => Acquire(closed, lockKind, wait),
                            String.Format("{0} after Dispose: its {1} lock, timeout {2}", which, kind, timeout));
                    }
                }

                // The other instance's gates still work
                Assert.IsTrue(Acquire(other, Read, 0), "The other instance's read lock after the Dispose");
                Release(other, Read);
                Assert.IsTrue(Acquire(other, Write, 0), "The other instance's write lock after the Dispose");
                Release(other, Write);
            }
        }
    }
}

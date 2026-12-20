#if !LIBRARY_NET35
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// <see cref="BufferWithLocks"/>'s TryAcquireReadLock and TryAcquireWriteLock: an open gate and a closed one, a release in
    /// another process, the token before and during the wait, the timeouts, a closed instance, and the processor time of a long
    /// wait with a token. A read lock waits at the read gate and then closes the write gate; a write lock waits at the write gate
    /// and then closes the read gate. Every instance of a buffer shares its gates, so one instance holds a lock and another tries
    /// for one; a third, the probe, shows which gates are open through today's array calls, which wait at a gate and change
    /// neither. Not against the .NET Framework 3.5 build, which has neither call.
    /// </summary>
    [TestClass]
    public class TryAcquireLockTests
    {
        const int Size = 1024;
        const string Read = "read";
        const string Write = "write";
        const string BothOpen = "read gate open, write gate open";

        // A 100 ms call's bounds. With a token the call waits in slices against a stopwatch deadline, and returns only once the
        // deadline has passed: 99 ms allows for the stopwatch's milliseconds being truncated. Without one it waits once, as
        // AcquireReadLock does, and Windows can end that wait up to a timer tick (15.6 ms) early. At most its timeout, one slice
        // (up to a 15.6 ms tick on Windows) and 60 ms for a slow machine's scheduling (CircularBufferWaitTests.TimedCallLimit)
        const int TimedLowerWithAToken = 100 - 1;
        const int TimedLowerWithout = 100 - 16;
        const int TimedUpper = 100 + 16 + 60;
        // How soon a wait with a token returns once it is cancelled or its instance closed: one slice (up to a 15.6 ms tick on
        // Windows), and the rest for scheduling
        const int SoonLimit = 50;

        static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
        static readonly TimeSpan Infinite = TimeSpan.FromMilliseconds(-1);

        static bool TryAcquire(BufferWithLocks buffer, string kind, TimeSpan timeout, CancellationToken cancellationToken)
        {
            return kind == Read ? buffer.TryAcquireReadLock(timeout, cancellationToken) : buffer.TryAcquireWriteLock(timeout, cancellationToken);
        }

        // With the token left out, as most callers will
        static bool TryAcquire(BufferWithLocks buffer, string kind, TimeSpan timeout)
        {
            return kind == Read ? buffer.TryAcquireReadLock(timeout) : buffer.TryAcquireWriteLock(timeout);
        }

        static bool TryAcquire(BufferWithLocks buffer, string kind, TimeSpan timeout, CancellationTokenSource tokenOrNone)
        {
            return tokenOrNone == null ? TryAcquire(buffer, kind, timeout) : TryAcquire(buffer, kind, timeout, tokenOrNone.Token);
        }

        // Today's call, which the tests use to hold a lock
        static bool Acquire(BufferWithLocks buffer, string kind)
        {
            return kind == Read ? buffer.AcquireReadLock(0) : buffer.AcquireWriteLock(0);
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

        // An instance that shows the gates: its reads and writes look at their gate once, with ReadWriteTimeout 0
        static BufferReadWrite Probe(string name)
        {
            return new BufferReadWrite(name) { ReadWriteTimeout = 0 };
        }

        static bool GateOpen(BufferReadWrite probe, string gate)
        {
            try
            {
                if (gate == Read)
                    probe.Read(new byte[1]);
                else
                    probe.Write(new byte[1]);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        static string Gates(BufferReadWrite probe)
        {
            return "read gate " + (GateOpen(probe, Read) ? "open" : "closed") + ", write gate " + (GateOpen(probe, Write) ? "open" : "closed");
        }

        // The gates once a lock of this kind is held: it closes the other kind's gate
        static string Held(string kind)
        {
            return kind == Read ? "read gate open, write gate closed" : "read gate closed, write gate open";
        }

        static string Call(string kind, TimeSpan timeout, bool withAToken)
        {
            return String.Format("TryAcquire{0}Lock({1} ms{2})", kind == Read ? "Read" : "Write", timeout.TotalMilliseconds, withAToken ? ", a token" : "");
        }

        /// <summary>
        /// At an open gate each call returns true and closes the other kind's gate, which today's array calls of that kind then
        /// find closed until the lock is released; its own gate stays open.
        /// </summary>
        [TestMethod]
        [DataRow(Read, false)]
        [DataRow(Read, true)]
        [DataRow(Write, false)]
        [DataRow(Write, true)]
        public void TryAcquire_GateOpen_TrueAndClosesTheOtherGate(string kind, bool withAToken)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var probe = Probe(name))
            using (var cancel = new CancellationTokenSource())
            {
                string call = Call(kind, Second, withAToken);
                Assert.AreEqual(BothOpen, Gates(probe), "Before the call");
                Assert.IsTrue(TryAcquire(owner, kind, Second, withAToken ? cancel : null), call);
                Assert.AreEqual(Held(kind), Gates(probe), call + ": the gates while the lock is held");
                Release(owner, kind);
                Assert.AreEqual(BothOpen, Gates(probe), call + ": the gates once the lock is released");
            }
        }

        /// <summary>
        /// At a gate the other kind's lock holds closed, each call with 100 ms returns false at the timeout, and leaves both gates
        /// as they were.
        /// </summary>
        [TestMethod]
        [DataRow(Read, false)]
        [DataRow(Read, true)]
        [DataRow(Write, false)]
        [DataRow(Write, true)]
        public void TryAcquire_GateClosed_FalseAtTheTimeout(string kind, bool withAToken)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var opener = new BufferReadWrite(name))
            using (var probe = Probe(name))
            using (var cancel = new CancellationTokenSource())
            {
                TimeSpan timeout = TimeSpan.FromMilliseconds(100);
                string call = Call(kind, timeout, withAToken);
                Assert.IsTrue(Acquire(owner, Other(kind)), "The owner's " + Other(kind) + " lock");
                string before = Gates(probe);
                Assert.AreEqual(Held(Other(kind)), before);

                var clock = Stopwatch.StartNew();
                bool got = TryAcquire(opener, kind, timeout, withAToken ? cancel : null);
                long took = clock.ElapsedMilliseconds;
                Console.WriteLine("{0} at a closed gate returned {1} after {2} ms", call, got, took);
                Assert.IsFalse(got, call + " at a closed gate");
                AssertWithin(took, withAToken ? TimedLowerWithAToken : TimedLowerWithout, TimedUpper, call);
                Assert.AreEqual(before, Gates(probe), call + ": the gates");
                Release(owner, Other(kind));
            }
        }

        /// <summary>
        /// Another process holds the other kind's lock; a call here with no timeout, with a token and then without one, waits,
        /// and gets through once that process releases its lock 1.5 s later.
        /// </summary>
        [TestMethod]
        [DataRow(Read)]
        [DataRow(Write)]
        public void TryAcquire_ReleasedInAnotherProcess_GetsThrough(string kind)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var probe = Probe(name))
            using (var peer = PeerProcess.Start())
            using (var cancel = new CancellationTokenSource())
            {
                peer.Ok("open readwrite " + name);
                foreach (bool withAToken in new[] { true, false })
                {
                    string call = Call(kind, Infinite, withAToken);
                    peer.Ok("lock " + Other(kind));
                    Assert.AreEqual(Held(Other(kind)), Gates(probe), "The gates while the other process holds its " + Other(kind) + " lock");

                    CancellationTokenSource token = withAToken ? cancel : null;
                    Task<bool> waiting = Start(() => TryAcquire(owner, kind, Infinite, token));
                    Thread.Sleep(1500);
                    Assert.IsFalse(waiting.IsCompleted, call + " should still be waiting");
                    peer.Ok("unlock " + Other(kind));
                    Assert.IsTrue(Finished(waiting), call + " did not return once the other process released its lock");
                    Assert.IsTrue(waiting.Result, call);
                    Assert.AreEqual(Held(kind), Gates(probe), call + ": the gates while the lock is held");
                    Release(owner, kind);
                }
                peer.Exit();
            }
        }

        /// <summary>
        /// A token already cancelled throws <see cref="OperationCanceledException"/> with that token, though the gate is open, and
        /// closes no gate.
        /// </summary>
        [TestMethod]
        [DataRow(Read)]
        [DataRow(Write)]
        public void TryAcquire_TokenCancelledBefore_ThrowsAndLeavesTheGates(string kind)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var probe = Probe(name))
            using (var cancel = new CancellationTokenSource())
            {
                cancel.Cancel();
                var thrown = Assert.ThrowsExactly<OperationCanceledException>(() => TryAcquire(owner, kind, Second, cancel.Token), kind + " lock");
                Assert.AreEqual(cancel.Token, thrown.CancellationToken, "The exception's token");
                Assert.AreEqual(BothOpen, Gates(probe), "The gates after the call");
            }
        }

        /// <summary>
        /// A call with no timeout waits at a closed gate; a cancel 200 ms in throws <see cref="OperationCanceledException"/> with
        /// the token within one slice, and the other gate is left as it was.
        /// </summary>
        [TestMethod]
        [DataRow(Read)]
        [DataRow(Write)]
        public void TryAcquire_TokenCancelledDuringTheWait_ThrowsSoon(string kind)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var opener = new BufferReadWrite(name))
            using (var probe = Probe(name))
            using (var cancel = new CancellationTokenSource())
            {
                string call = Call(kind, Infinite, true);
                Assert.IsTrue(Acquire(owner, Other(kind)), "The owner's " + Other(kind) + " lock");
                string before = Gates(probe);
                var clock = Stopwatch.StartNew();
                long thrownAt = -1;
                Task<bool> waiting = Start(() =>
                {
                    try
                    {
                        return TryAcquire(opener, kind, Infinite, cancel.Token);
                    }
                    finally
                    {
                        thrownAt = clock.ElapsedMilliseconds;
                    }
                });

                Thread.Sleep(200);
                Assert.IsFalse(waiting.IsCompleted, call + " should still be waiting");
                long cancelledAt = clock.ElapsedMilliseconds;
                cancel.Cancel();

                Assert.IsTrue(Finished(waiting), call + " did not return once cancelled");
                var thrown = waiting.Exception == null ? null : waiting.Exception.InnerException as OperationCanceledException;
                Assert.IsNotNull(thrown, call + " should have thrown OperationCanceledException, but " + (waiting.IsFaulted ? "threw " + waiting.Exception.InnerException : "returned " + waiting.Result));
                Assert.AreEqual(cancel.Token, thrown.CancellationToken, call + ": the exception's token");
                Console.WriteLine("{0} lock threw {1} ms after the cancel", kind, thrownAt - cancelledAt);
                TimeBound.AtMost(thrownAt - cancelledAt, SoonLimit, call + " threw " + (thrownAt - cancelledAt) + " ms after the cancel");
                Assert.AreEqual(before, Gates(probe), call + ": the gates after the cancel");
                Release(owner, Other(kind));
            }
        }

        /// <summary>
        /// A cancel or a Close during a wait with a token, and at once a release that opens the gate and ends the slice: the call
        /// throws for the cancel or the Close, which came first, rather than take the lock, and leaves the other gate as it was.
        /// </summary>
        [TestMethod]
        [DataRow(Read, "Cancel")]
        [DataRow(Read, "Close")]
        [DataRow(Write, "Cancel")]
        [DataRow(Write, "Close")]
        public void TryAcquire_CancelOrCloseThenTheGateOpens_Throws(string kind, string how)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var opener = new BufferReadWrite(name))
            using (var probe = Probe(name))
            using (var cancel = new CancellationTokenSource())
            {
                string call = Call(kind, Infinite, true);
                Assert.IsTrue(Acquire(owner, Other(kind)), "The owner's " + Other(kind) + " lock");
                Task<bool> waiting = Start(() => TryAcquire(opener, kind, Infinite, cancel.Token));

                Thread.Sleep(200);
                Assert.IsFalse(waiting.IsCompleted, call + " should still be waiting");
                if (how == "Cancel")
                    cancel.Cancel();
                else
                    opener.Close();
                Release(owner, Other(kind));

                Assert.IsTrue(Finished(waiting), call + " did not return after the " + how + " and the release");
                Exception thrown = waiting.Exception == null ? null : waiting.Exception.InnerException;
                Type expected = how == "Cancel" ? typeof(OperationCanceledException) : typeof(ObjectDisposedException);
                Assert.IsTrue(thrown != null && thrown.GetType() == expected,
                    call + " should have thrown " + expected.Name + ", but " + (waiting.IsFaulted ? "threw " + thrown : "returned " + waiting.Result));
                Assert.AreEqual(BothOpen, Gates(probe), call + ": the gates after the " + how + " and the release");
            }
        }

        /// <summary>
        /// A token whose source is disposed before the call, or while it waits at a closed gate: no ObjectDisposedException from
        /// the token, and the call goes on to its timeout and returns false, with the gates as they were.
        /// </summary>
        [TestMethod]
        [DataRow(Read, "before")]
        [DataRow(Read, "during")]
        [DataRow(Write, "before")]
        [DataRow(Write, "during")]
        public void TryAcquire_TokenSourceDisposed_TheCallGoesOnToItsTimeout(string kind, string when)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var opener = new BufferReadWrite(name))
            using (var probe = Probe(name))
            {
                string call = Call(kind, TimeSpan.FromMilliseconds(300), true) + ", its source disposed " + when;
                Assert.IsTrue(Acquire(owner, Other(kind)), "The owner's " + Other(kind) + " lock");
                string before = Gates(probe);
                var source = new CancellationTokenSource();
                CancellationToken token = source.Token;
                if (when == "before")
                    source.Dispose();

                long took = -1;
                Task<bool> waiting = Start(() =>
                {
                    var clock = Stopwatch.StartNew();
                    try
                    {
                        return TryAcquire(opener, kind, TimeSpan.FromMilliseconds(300), token);
                    }
                    finally
                    {
                        took = clock.ElapsedMilliseconds;
                    }
                });
                if (when == "during")
                {
                    Thread.Sleep(100);
                    Assert.IsFalse(waiting.IsCompleted, call + " should be waiting");
                    source.Dispose();
                }

                Assert.IsTrue(Finished(waiting), call + " should return");
                Assert.IsFalse(waiting.IsFaulted, call + " threw " + (waiting.Exception == null ? null : waiting.Exception.InnerException));
                Console.WriteLine("{0} returned {1} after {2} ms", call, waiting.Result, took);
                Assert.IsFalse(waiting.Result, call);
                // Its deadline is on the stopwatch, and the upper bound allows a slice and 60 ms, as TimedUpper does
                Assert.IsTrue(took >= 300 - 1, call + " returned after " + took + " ms");
                TimeBound.AtMost(took, 300 + 16 + 60, call + " returned after " + took + " ms");
                Assert.AreEqual(before, Gates(probe), call + ": the gates after the call");
                Release(owner, Other(kind));
            }
        }

        /// <summary>
        /// The ring's timeout rule, with and without a token: -2 ms, -1.5 ms and Int32.MaxValue + 1 ms throw
        /// <see cref="ArgumentOutOfRangeException"/> for <c>timeout</c>, before a token already cancelled, and close no gate; -1 ms (Timeout.InfiniteTimeSpan), 0
        /// and Int32.MaxValue ms are accepted, and get through an open gate.
        /// </summary>
        [TestMethod]
        [DataRow(Read, -20000L, false)]
        [DataRow(Read, -15000L, false)]
        [DataRow(Read, (int.MaxValue + 1L) * 10000, false)]
        [DataRow(Read, -10000L, true)]
        [DataRow(Read, 0L, true)]
        [DataRow(Read, int.MaxValue * 10000L, true)]
        [DataRow(Write, -20000L, false)]
        [DataRow(Write, -15000L, false)]
        [DataRow(Write, (int.MaxValue + 1L) * 10000, false)]
        [DataRow(Write, -10000L, true)]
        [DataRow(Write, 0L, true)]
        [DataRow(Write, int.MaxValue * 10000L, true)]
        public void TryAcquire_Timeouts_AsTheRing(string kind, long ticks, bool accepted)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var probe = Probe(name))
            using (var cancel = new CancellationTokenSource())
            {
                // .NET Framework's TimeSpan.FromMilliseconds rounds to whole milliseconds, so the timeouts are in ticks
                TimeSpan timeout = TimeSpan.FromTicks(ticks);
                foreach (bool withAToken in new[] { false, true })
                {
                    string call = Call(kind, timeout, withAToken);
                    if (accepted)
                    {
                        Assert.IsTrue(TryAcquire(owner, kind, timeout, withAToken ? cancel : null), call + " at an open gate");
                        Assert.AreEqual(Held(kind), Gates(probe), call + ": the gates while the lock is held");
                        Release(owner, kind);
                    }
                    else
                    {
                        var thrown = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TryAcquire(owner, kind, timeout, withAToken ? cancel : null), call);
                        Assert.AreEqual("timeout", thrown.ParamName, call);
                        StringAssert.Contains(thrown.Message, "from zero to Int32.MaxValue milliseconds, or Timeout.InfiniteTimeSpan", call);
                        if (withAToken)
                            using (var cancelled = new CancellationTokenSource())
                            {
                                cancelled.Cancel();
                                thrown = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TryAcquire(owner, kind, timeout, cancelled.Token), call + ", the token already cancelled");
                                Assert.AreEqual("timeout", thrown.ParamName, call + ", the token already cancelled");
                            }
                    }
                    Assert.AreEqual(BothOpen, Gates(probe), call + ": the gates after the call");
                }
            }
        }

        /// <summary>
        /// At a gate the other kind's lock holds closed, TimeSpan.Zero looks once without waiting, with and without a token: each
        /// of 10 calls returns false, their median takes under 1 ms, where a call that waited a slice would take 10 ms or more,
        /// and at most one takes 15 ms or more, as a pause of the test's process can make one. An out-of-range timeout there
        /// throws before any wait, within 15 ms. Neither changes a gate.
        /// </summary>
        [TestMethod]
        [DataRow(Read, false)]
        [DataRow(Read, true)]
        [DataRow(Write, false)]
        [DataRow(Write, true)]
        public void TryAcquire_GateClosedTimeoutZero_LooksOnce(string kind, bool withAToken)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var opener = new BufferReadWrite(name))
            using (var probe = Probe(name))
            using (var cancel = new CancellationTokenSource())
            {
                string call = Call(kind, TimeSpan.Zero, withAToken);
                CancellationTokenSource token = withAToken ? cancel : null;
                Assert.IsTrue(Acquire(owner, Other(kind)), "The owner's " + Other(kind) + " lock");
                string before = Gates(probe);
                // The first calls compile what they call, and build the first exception
                Assert.IsFalse(TryAcquire(opener, kind, TimeSpan.Zero, token), call + " at a closed gate");
                Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TryAcquire(opener, kind, TimeSpan.FromTicks(-20000), token), call.Replace("0 ms", "-2 ms") + " at a closed gate");

                var times = new List<long>();
                for (int i = 0; i < 10; i++)
                {
                    var timer = Stopwatch.StartNew();
                    bool got = TryAcquire(opener, kind, TimeSpan.Zero, token);
                    timer.Stop();
                    Assert.IsFalse(got, call + " at a closed gate");
                    times.Add(timer.ElapsedTicks * 1000000 / Stopwatch.Frequency);
                }
                Exception rejected = null;
                var outOfRange = Stopwatch.StartNew();
                try
                {
                    TryAcquire(opener, kind, TimeSpan.FromTicks(-20000), token);
                }
                catch (Exception e)
                {
                    rejected = e;
                }
                outOfRange.Stop();
                long threwAfter = outOfRange.ElapsedTicks * 1000000 / Stopwatch.Frequency;
                Assert.IsInstanceOfType(rejected, typeof(ArgumentOutOfRangeException), call.Replace("0 ms", "-2 ms") + " at a closed gate");

                times.Sort();
                Console.WriteLine("10 calls of {0} took {1} to {2} us each, median {3}; -2 ms threw after {4} us", call, times[0], times[9], times[5], threwAfter);
                TimeBound.Below(times[8], 15000, "Two calls took 15 ms or more: " + times[9] + " and " + times[8] + " us");
                TimeBound.Below(times[5], 1000, "The median call took " + times[5] + " us");
                TimeBound.Below(threwAfter, 15000, "-2 ms threw after " + threwAfter + " us");
                Assert.AreEqual(before, Gates(probe), call + ": the gates after the calls");
                Release(owner, Other(kind));
            }
        }

        /// <summary>
        /// The token comes before the instance, as in the ring's Try calls: a closed instance with a token already cancelled
        /// throws <see cref="OperationCanceledException"/>, and with a token that is not, <see cref="ObjectDisposedException"/>.
        /// </summary>
        [TestMethod]
        [DataRow(Read)]
        [DataRow(Write)]
        public void TryAcquire_ClosedWithATokenCancelled_ThrowsOperationCanceledException(string kind)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var closed = new BufferReadWrite(name))
            using (var cancelled = new CancellationTokenSource())
            using (var live = new CancellationTokenSource())
            {
                closed.Close();
                cancelled.Cancel();
                var thrown = Assert.ThrowsExactly<OperationCanceledException>(() => TryAcquire(closed, kind, Second, cancelled.Token), kind + " lock after Close, a cancelled token");
                Assert.AreEqual(cancelled.Token, thrown.CancellationToken, "The exception's token");
                Assert.AreEqual(name, Assert.ThrowsExactly<ObjectDisposedException>(() => TryAcquire(closed, kind, Second, live.Token), kind + " lock after Close, a token not cancelled").ObjectName);
            }
        }

        /// <summary>
        /// After Close, and after Dispose, both calls throw <see cref="ObjectDisposedException"/> naming the buffer, with and
        /// without a token, at timeouts 0 and 100 ms at open gates, and at once with 1 s at a gate another instance holds closed,
        /// and close no gate: unlike AcquireReadLock and AcquireWriteLock, which work on after Close.
        /// </summary>
        [TestMethod]
        [DataRow("Close")]
        [DataRow("Dispose")]
        public void TryAcquire_AfterCloseOrDispose_ThrowsObjectDisposedException(string how)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var probe = Probe(name))
            using (var cancel = new CancellationTokenSource())
            {
                var closed = new BufferReadWrite(name);
                try
                {
                    if (how == "Close")
                        closed.Close();
                    else
                        closed.Dispose();

                    foreach (string kind in new[] { Read, Write })
                        foreach (bool withAToken in new[] { false, true })
                            foreach (TimeSpan timeout in new[] { TimeSpan.Zero, TimeSpan.FromMilliseconds(100) })
                            {
                                string call = Call(kind, timeout, withAToken) + " after " + how;
                                string lockKind = kind;
                                TimeSpan wait = timeout;
                                CancellationTokenSource token = withAToken ? cancel : null;
                                var thrown = Assert.ThrowsExactly<ObjectDisposedException>(() => TryAcquire(closed, lockKind, wait, token), call);
                                Assert.AreEqual(name, thrown.ObjectName, call + ": the exception's object name");
                                Assert.AreEqual(BothOpen, Gates(probe), call + ": the gates after the call");
                            }

                    // At a gate the owner holds closed, at once rather than after a wait
                    foreach (string kind in new[] { Read, Write })
                    {
                        Assert.IsTrue(Acquire(owner, Other(kind)), "The owner's " + Other(kind) + " lock");
                        string before = Gates(probe);
                        foreach (bool withAToken in new[] { false, true })
                        {
                            string call = Call(kind, Second, withAToken) + " after " + how + ", at a closed gate";
                            string lockKind = kind;
                            CancellationTokenSource token = withAToken ? cancel : null;
                            var clock = Stopwatch.StartNew();
                            var thrown = Assert.ThrowsExactly<ObjectDisposedException>(() => TryAcquire(closed, lockKind, Second, token), call);
                            Assert.AreEqual(name, thrown.ObjectName, call + ": the exception's object name");
                            TimeBound.Below(clock.ElapsedMilliseconds, SoonLimit, call + " threw after " + clock.ElapsedMilliseconds + " ms");
                            Assert.AreEqual(before, Gates(probe), call + ": the gates after the call");
                        }
                        Release(owner, Other(kind));
                    }
                }
                finally
                {
                    closed.Dispose();
                }
            }
        }

        /// <summary>
        /// Another thread closes, or disposes, the instance 200 ms into a call's wait with a token at a closed gate: the call throws
        /// <see cref="ObjectDisposedException"/> naming the buffer within one slice, and the other gate is left as it was.
        /// </summary>
        [TestMethod]
        [DataRow(Read, "Close")]
        [DataRow(Read, "Dispose")]
        [DataRow(Write, "Close")]
        [DataRow(Write, "Dispose")]
        public void TryAcquire_CloseDuringASlicedWait_ThrowsObjectDisposedException(string kind, string how)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var probe = Probe(name))
            using (var cancel = new CancellationTokenSource())
            {
                var opener = new BufferReadWrite(name);
                try
                {
                    string call = Call(kind, Infinite, true);
                    Assert.IsTrue(Acquire(owner, Other(kind)), "The owner's " + Other(kind) + " lock");
                    string before = Gates(probe);
                    var clock = Stopwatch.StartNew();
                    long thrownAt = -1;
                    Task<bool> waiting = Start(() =>
                    {
                        try
                        {
                            return TryAcquire(opener, kind, Infinite, cancel.Token);
                        }
                        finally
                        {
                            thrownAt = clock.ElapsedMilliseconds;
                        }
                    });

                    Thread.Sleep(200);
                    Assert.IsFalse(waiting.IsCompleted, call + " should still be waiting");
                    long closedAt = clock.ElapsedMilliseconds;
                    if (how == "Close")
                        opener.Close();
                    else
                        opener.Dispose();

                    Assert.IsTrue(Finished(waiting), call + " did not return after the " + how);
                    Exception thrown = waiting.Exception == null ? null : waiting.Exception.InnerException;
                    Assert.IsTrue(thrown != null && thrown.GetType() == typeof(ObjectDisposedException),
                        call + " should have thrown ObjectDisposedException, but " + (waiting.IsFaulted ? "threw " + thrown : "returned " + waiting.Result));
                    Assert.AreEqual(name, ((ObjectDisposedException)thrown).ObjectName, call + ": the exception's object name");
                    Console.WriteLine("{0} lock threw {1} ms after the {2}", kind, thrownAt - closedAt, how);
                    TimeBound.AtMost(thrownAt - closedAt, SoonLimit, call + " threw " + (thrownAt - closedAt) + " ms after the " + how);
                    Assert.AreEqual(before, Gates(probe), call + ": the gates after the " + how);
                    Release(owner, Other(kind));
                }
                finally
                {
                    opener.Dispose();
                }
            }
        }

        /// <summary>
        /// Without a token the call waits once, as AcquireReadLock does: a Close on another thread 200 ms in does not end the
        /// wait, which Close leaves on the buffer's events, and a release lets it through, closing the other gate.
        /// </summary>
        [TestMethod]
        [DataRow(Read)]
        [DataRow(Write)]
        public void TryAcquire_CloseDuringAWaitWithoutAToken_TheWaitGoesOn(string kind)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var opener = new BufferReadWrite(name))
            using (var probe = Probe(name))
            {
                TimeSpan timeout = TimeSpan.FromSeconds(10);
                string call = Call(kind, timeout, false);
                Assert.IsTrue(Acquire(owner, Other(kind)), "The owner's " + Other(kind) + " lock");
                Task<bool> waiting = Start(() => TryAcquire(opener, kind, timeout));
                Thread.Sleep(200);
                Assert.IsFalse(waiting.IsCompleted, call + " should still be waiting");
                opener.Close();
                Thread.Sleep(200);
                Assert.IsFalse(waiting.IsCompleted, call + " should still be waiting after the Close");

                Release(owner, Other(kind));
                Assert.IsTrue(Finished(waiting), call + " did not return once the owner released its lock");
                Assert.IsTrue(waiting.Result, call + " should get through once the owner released its lock");
                Assert.AreEqual(Held(kind), Gates(probe), call + ": the gates while the closed instance holds the lock");
                Release(opener, kind);
                Assert.AreEqual(BothOpen, Gates(probe), "The gates once the closed instance released its lock");
            }
        }

        /// <summary>
        /// A read lock with no timeout, blocked for 5 s at a closed gate with a token that can be cancelled and never is, uses
        /// under 50 ms of the process's CPU time; a release then lets it through. Not on macOS, where the runtime's own threads use
        /// 35 to 65 ms in those 5 s while the call sleeps (NamedEventTests.CircularBuffer_ReaderBlockedFor5s_UsesUnder50msOfCpu).
        /// </summary>
        [TestMethod]
        [TestCategory("CpuTime")]
        [OSCondition(ConditionMode.Exclude, OperatingSystems.OSX)]
        public void TryAcquire_BlockedFor5sWithAToken_UsesLittleCpu()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var opener = new BufferReadWrite(name))
            using (var never = new CancellationTokenSource())
            {
                Assert.IsTrue(owner.AcquireWriteLock(0), "The owner's write lock");
                Assert.IsFalse(opener.TryAcquireReadLock(TimeSpan.FromMilliseconds(30), never.Token), "The read gate should be closed");
                // Its first call compiles what it calls; do that before the measurement
                ProcessorTime();
                string settled = WaitForBackgroundCompilation();

                Task<bool> waiting = Start(() => opener.TryAcquireReadLock(Infinite, never.Token));
                TimeSpan before = ProcessorTime();
                var watch = Stopwatch.StartNew();
                Thread.Sleep(5000);
                TimeSpan used = ProcessorTime() - before;
                watch.Stop();
                Assert.IsFalse(waiting.IsCompleted, "The read lock should still be waiting");

                Console.WriteLine(settled + "; blocked " + watch.ElapsedMilliseconds + " ms, process CPU time " + used.TotalMilliseconds.ToString("F1") + " ms");
                Assert.IsTrue(used.TotalMilliseconds < 50, "The process used " + used.TotalMilliseconds + " ms of CPU time");
                owner.ReleaseWriteLock();
                Assert.IsTrue(Finished(waiting), "The read lock should get through once the write lock is released");
                Assert.IsTrue(waiting.Result);
                opener.ReleaseReadLock();
            }
        }

        #region Helpers

        static Task<T> Start<T>(Func<T> call)
        {
            var started = new ManualResetEventSlim(false);
            Task<T> task = Task.Factory.StartNew(() =>
            {
                started.Set();
                return call();
            }, TaskCreationOptions.LongRunning);
            Assert.IsTrue(started.Wait(5000), "The call's thread did not start");
            return task;
        }

        // Whether the call returned or threw within 5 s
        static bool Finished(Task call)
        {
            try
            {
                return call.Wait(5000);
            }
            catch (AggregateException)
            {
                return true;
            }
        }

        static void AssertWithin(long milliseconds, int lower, int upper, string what)
        {
            Assert.IsTrue(milliseconds >= lower, String.Format("{0} took {1} ms, outside {2} to {3} ms", what, milliseconds, lower, upper));
            TimeBound.AtMost(milliseconds, upper, String.Format("{0} took {1} ms, outside {2} to {3} ms", what, milliseconds, lower, upper));
        }

        static TimeSpan ProcessorTime()
        {
            using (var self = Process.GetCurrentProcess())
                return self.TotalProcessorTime;
        }

        /// <summary>
        /// Waits, up to 30 s, until the runtime has compiled no method for 1 s. .NET Framework has no background compilation.
        /// </summary>
        static string WaitForBackgroundCompilation()
        {
#if NET
            var watch = Stopwatch.StartNew();
            long count = System.Runtime.JitInfo.GetCompiledMethodCount();
            for (var quiet = Stopwatch.StartNew(); quiet.ElapsedMilliseconds < 1000 && watch.ElapsedMilliseconds < 30000; )
            {
                Thread.Sleep(100);
                long now = System.Runtime.JitInfo.GetCompiledMethodCount();
                if (now != count)
                {
                    count = now;
                    quiet.Restart();
                }
            }
            return "waited " + watch.ElapsedMilliseconds + " ms for background compilation to stop";
#else
            return "no background compilation";
#endif
        }

        #endregion
    }
}
#endif

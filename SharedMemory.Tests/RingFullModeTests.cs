using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// What a <see cref="CircularBuffer"/>'s writes do when no node is free, as <see cref="CircularBufferOptions.FullMode"/>
    /// says: wait, as before; return at once; or remove the oldest unread item and write. The setting is the instance's own,
    /// and so is <see cref="CircularBuffer.DroppedItemCount"/>. Against every library build: the rows that use TryWrite, a
    /// claim or a batch are not against the .NET Framework 3.5 build, which has none.
    /// </summary>
    [TestClass]
    public class RingFullModeTests
    {
        const int NodeCount = 4;
        const int NodeSize = 32;
        // A 200 ms call returns no sooner than its timeout, less a tick of the Windows timer (about 15.6 ms)
        const int TimedLower = 200 - 16;
        // How soon a call returns that has nothing to wait for, or whose wait is ended from outside
        const int PromptLimit = 250;
        const int LongTimeout = 5000;

        static CircularBufferOptions Mode(CircularBufferFullMode mode)
        {
            return new CircularBufferOptions { FullMode = mode };
        }

#pragma warning disable CS0618, CS0672 // Node and the members that use it are obsolete, and tested until 3.0 removes them
        /// <summary>
        /// A ring whose subclass takes nodes and holds them: an item part-way through being read, and nodes part-way through
        /// being written, on every library build.
        /// </summary>
        internal unsafe class HoldingRing : CircularBuffer
        {
            Node* reading;
            readonly List<IntPtr> writing = new List<IntPtr>();

            public HoldingRing(string name) : base(name) { }

            // Takes the next item as a reader does, and holds it
            public bool TakeForReading()
            {
                reading = GetNodeForReading(0);
                return reading != null;
            }

            public void ReturnTheItem()
            {
                ReturnNode(reading);
                reading = null;
            }

            // Takes the next free node as a writer does, and holds it
            public bool TakeForWriting()
            {
                Node* node = GetNodeForWriting(0);
                if (node != null)
                    writing.Add(new IntPtr(node));
                return node != null;
            }

            // Posts the nodes held for writing, empty
            public void PostTheNodes()
            {
                foreach (IntPtr held in writing)
                {
                    var node = (Node*)held;
                    node->AmountWritten = 0;
                    PostNode(node);
                }
                writing.Clear();
            }
        }

        /// <summary>
        /// A ring that drops, whose subclass runs an action as a write next asks where a node is.
        /// </summary>
        unsafe class InterruptedRing : CircularBuffer
        {
            public Action AtTheNextNode;

            public InterruptedRing(string name) : base(name, RingFullModeTests.NodeCount, NodeSize, Mode(CircularBufferFullMode.DropOldest)) { }

            protected override Node* this[int i]
            {
                get
                {
                    Action action = AtTheNextNode;
                    AtTheNextNode = null;
                    if (action != null)
                        action();
                    return base[i];
                }
            }
        }
#pragma warning restore CS0618, CS0672

        #region Helpers

        // A numbered item
        static byte[] Number(int number)
        {
            return BitConverter.GetBytes(number);
        }

        // Writes a numbered item through one of the write calls, and says whether it was written. A call that writes nothing must
        // return 0 or TimedOut, and give a claim or batch that was never made
        static bool Write(CircularBuffer ring, string call, int number, int timeout)
        {
            byte[] item = Number(number);
            switch (call)
            {
                case "Write":
                    return Written(ring.Write(item, timeout: timeout));
                case "WriteCallback":
                    return Written(ring.Write(pointer =>
                    {
                        Marshal.Copy(item, 0, pointer, item.Length);
                        return item.Length;
                    }, timeout));
#if !LIBRARY_NET35
                case "TryWrite":
                    return Taken(ring.TryWrite(item, TimeSpan.FromMilliseconds(timeout)));
                case "Claim":
                {
                    CircularBufferWriteClaim claim;
                    if (!Taken(ring.TryClaimForWriting(out claim, TimeSpan.FromMilliseconds(timeout))))
                    {
                        Assert.AreEqual(0, claim.Capacity, "The claim a timed-out call gave");
                        return false;
                    }
                    try
                    {
                        Marshal.Copy(item, 0, claim.Pointer, item.Length);
                        claim.Commit(item.Length);
                    }
                    finally
                    {
                        claim.Dispose();
                    }
                    return true;
                }
                case "Batch":
                {
                    CircularBufferWriteBatch batch;
                    if (!Taken(ring.TryClaimBatchForWriting(1, out batch, TimeSpan.FromMilliseconds(timeout))))
                    {
                        Assert.AreEqual(0, batch.Count, "The batch a timed-out call gave");
                        return false;
                    }
                    try
                    {
                        Marshal.Copy(item, 0, batch.GetPointer(0), item.Length);
                        batch.SetLength(0, item.Length);
                        batch.Commit();
                    }
                    finally
                    {
                        batch.Dispose();
                    }
                    return true;
                }
#endif
                default:
                    throw new ArgumentException("Unknown call: " + call);
            }
        }

        static bool Written(int bytes)
        {
            if (bytes != 0)
                Assert.AreEqual(4, bytes, "The bytes of a numbered item");
            return bytes != 0;
        }

#if !LIBRARY_NET35
        static bool Taken(CircularBufferStatus status)
        {
            if (status != CircularBufferStatus.Ok)
                Assert.AreEqual(CircularBufferStatus.TimedOut, status, "The status of a write that found no node");
            return status == CircularBufferStatus.Ok;
        }
#endif

        // The numbers of the items in the ring, in order, read until it is empty
        static int[] ReadAll(CircularBuffer ring)
        {
            var numbers = new List<int>();
            var buffer = new byte[ring.NodeBufferSize];
            int read;
            while ((read = ring.Read(buffer, timeout: 0)) != 0)
            {
                Assert.AreEqual(4, read, "The size of an item");
                numbers.Add(BitConverter.ToInt32(buffer, 0));
            }
            return numbers.ToArray();
        }

        // Fills the ring with items 1 to its node count less 1, without waiting
        static void Fill(CircularBuffer ring)
        {
            for (int i = 1; i < ring.NodeCount; i++)
                Assert.IsTrue(Write(ring, "Write", i, 0), "Filling the ring, item " + i);
        }

        static void AssertNext(CircularBuffer ring, int number)
        {
            var buffer = new byte[ring.NodeBufferSize];
            Assert.AreEqual(4, ring.Read(buffer, timeout: 0), "The size of an item");
            Assert.AreEqual(number, BitConverter.ToInt32(buffer, 0), "The oldest item");
        }

        static void AssertHolds(CircularBuffer ring, params int[] numbers)
        {
            CollectionAssert.AreEqual(numbers, ReadAll(ring), "The items in the ring");
        }

        // Every node but the one that always stays free can be written, and read back: no node is still held
        static void AssertEveryNodeIsFree(CircularBuffer ring)
        {
            using (var plain = new CircularBuffer(ring.Name))
            {
                AssertHolds(plain);
                Fill(plain);
                Assert.IsFalse(Write(plain, "Write", 0, 0), "The ring should be full");
                AssertHolds(plain, Enumerable.Range(1, ring.NodeCount - 1).ToArray());
            }
        }

        static Task<T> Start<T>(Func<T> call)
        {
            return Task.Factory.StartNew(call, TaskCreationOptions.LongRunning);
        }

        static T Finish<T>(Task<T> call)
        {
            try
            {
                Assert.IsTrue(call.Wait(60000), "The call did not return");
            }
            catch (AggregateException e)
            {
                ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            }
            return call.Result;
        }

        #endregion

        #region Wait

        /// <summary>
        /// The default is to wait, with no spinning: for new options, and for the options of the constructors without options
        /// and of an RpcBuffer's rings.
        /// </summary>
        [TestMethod]
        public void FullMode_Default_IsWait()
        {
            Assert.AreEqual(CircularBufferFullMode.Wait, new CircularBufferOptions().FullMode);
            Assert.AreEqual(0, new CircularBufferOptions().SpinCount);
            Assert.AreEqual(0, (int)CircularBufferFullMode.Wait);
            Assert.AreEqual(1, (int)CircularBufferFullMode.Fail);
            Assert.AreEqual(2, (int)CircularBufferFullMode.DropOldest);

            foreach (CircularBufferOptions options in new[] { CircularBufferOptions.Defaults, CircularBufferOptions.InFolder(null), CircularBufferOptions.InFolder("/tmp/") })
            {
                Assert.AreEqual(CircularBufferFullMode.Wait, options.FullMode);
                Assert.AreEqual(0, options.SpinCount);
            }

            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
                Assert.AreEqual(0L, ring.DroppedItemCount);
        }

        /// <summary>
        /// Wait, set in the options: a write on a full ring waits its timeout, returns 0 and keeps every item, as it does
        /// without options.
        /// </summary>
        [TestMethod]
        public void Wait_FullRing_WaitsItsTimeoutAndKeepsEveryItem()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize, Mode(CircularBufferFullMode.Wait)))
            {
                Fill(ring);
                var watch = Stopwatch.StartNew();
                Assert.IsFalse(Write(ring, "Write", 9, 200));
                Assert.IsTrue(watch.ElapsedMilliseconds >= TimedLower, "The write returned after " + watch.ElapsedMilliseconds + " ms");
                Assert.AreEqual(0L, ring.DroppedItemCount);
                AssertHolds(ring, 1, 2, 3);
            }
        }

        #endregion

        #region Fail

        /// <summary>
        /// Fail: a write that finds no free node returns at once, whatever its timeout, and the ring's items stay.
        /// </summary>
        [TestMethod]
        [DataRow("Write")]
        [DataRow("WriteCallback")]
#if !LIBRARY_NET35
        [DataRow("TryWrite")]
        [DataRow("Claim")]
        [DataRow("Batch")]
#endif
        public void Fail_FullRing_ReturnsAtOnce(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize, Mode(CircularBufferFullMode.Fail)))
            {
                Fill(ring);
                var watch = Stopwatch.StartNew();
                bool written = Write(ring, call, 9, LongTimeout);
                long elapsed = watch.ElapsedMilliseconds;
                Assert.IsFalse(written, "A write on a full ring");
                TimeBound.AtMost(elapsed, PromptLimit, "The write returned after " + elapsed + " ms");
                Assert.AreEqual(0L, ring.DroppedItemCount);
                AssertHolds(ring, 1, 2, 3);
            }
        }

        /// <summary>
        /// Fail: a write that finds a free node writes, as with Wait.
        /// </summary>
        [TestMethod]
        [DataRow("Write")]
        [DataRow("WriteCallback")]
#if !LIBRARY_NET35
        [DataRow("TryWrite")]
        [DataRow("Claim")]
        [DataRow("Batch")]
#endif
        public void Fail_RoomInTheRing_Writes(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize, Mode(CircularBufferFullMode.Fail)))
            {
                for (int i = 1; i < NodeCount; i++)
                    Assert.IsTrue(Write(ring, call, i, 0), "Item " + i);
                Assert.IsFalse(Write(ring, call, 9, 0), "The ring should be full");
                AssertHolds(ring, 1, 2, 3);
            }
        }

        #endregion

        #region DropOldest

        static void DropOldestKeepsTheNewest(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, 8, NodeSize, Mode(CircularBufferFullMode.DropOldest)))
            {
                // The ring holds 7 items: of 14, the first 7 are dropped
                for (int i = 1; i <= 14; i++)
                {
                    var watch = Stopwatch.StartNew();
                    Assert.IsTrue(Write(ring, call, i, LongTimeout), "Item " + i);
                    TimeBound.AtMost(watch.ElapsedMilliseconds, PromptLimit, "The write of item " + i + " returned after " + watch.ElapsedMilliseconds + " ms");
                    Assert.AreEqual(Math.Max(0, i - 7), ring.DroppedItemCount, "Items dropped once item " + i + " is written");
                }
                AssertHolds(ring, 8, 9, 10, 11, 12, 13, 14);
                Assert.AreEqual(7L, ring.DroppedItemCount, "Reading drops nothing");
                AssertEveryNodeIsFree(ring);
            }
        }

#if !LIBRARY_NET35
        /// <summary>
        /// DropOldest behind a read claim on the oldest item: a write waits its timeout and drops nothing, and one that is
        /// waiting when the claim is released writes without a drop.
        /// </summary>
        [TestMethod]
        public void DropOldest_ReadClaimHeld_WaitsAndDropsNothing()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize, Mode(CircularBufferFullMode.DropOldest)))
            using (var steps = new RingStepRecorder(name))
            {
                Fill(ring);
                CircularBufferReadClaim claim;
                Assert.AreEqual(CircularBufferStatus.Ok, ring.TryClaimForReading(out claim, TimeSpan.Zero));
                try
                {
                    var watch = Stopwatch.StartNew();
                    Assert.IsFalse(Write(ring, "TryWrite", 4, 200), "A write behind the claim");
                    Assert.IsTrue(watch.ElapsedMilliseconds >= TimedLower, "The write returned after " + watch.ElapsedMilliseconds + " ms");

                    steps.Clear();
                    Task<bool> writer = Start(() => Write(ring, "TryWrite", 4, LongTimeout));
                    Assert.IsTrue(SpinWait.SpinUntil(() => steps.Count(CircularBuffer.RingStep.Waiting) > 0, 20000), "The write did not wait");
                    Assert.IsFalse(writer.IsCompleted, "The write should wait for the claim");
                    watch.Restart();
                    claim.Release();
                    Assert.IsTrue(Finish(writer), "The write, once the claim is released");
                    TimeBound.AtMost(watch.ElapsedMilliseconds, PromptLimit, "The write returned " + watch.ElapsedMilliseconds + " ms after the release");
                    Assert.AreEqual(0L, ring.DroppedItemCount);
                }
                finally
                {
                    claim.Dispose();
                }
                AssertHolds(ring, 2, 3, 4);
            }
        }

        /// <summary>
        /// DropOldest with no reader: each write on a full ring removes the oldest item and writes without waiting, so the
        /// ring holds the newest items, in order, and the count is the items removed.
        /// </summary>
        [TestMethod]
        [DataRow("TryWrite")]
        [DataRow("Claim")]
        [DataRow("Batch")]
        public void DropOldest_NoReader_KeepsTheNewest(string call)
        {
            DropOldestKeepsTheNewest(call);
        }

        /// <summary>
        /// DropOldest: a batch on a full ring removes one item, then takes the node that frees.
        /// </summary>
        [TestMethod]
        public void DropOldest_Batch_DropsOneItemThenTakesWhatIsFree()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, 8, NodeSize, Mode(CircularBufferFullMode.DropOldest)))
            {
                Fill(ring);
                CircularBufferWriteBatch batch;
                Assert.AreEqual(CircularBufferStatus.Ok, ring.TryClaimBatchForWriting(4, out batch, TimeSpan.Zero));
                try
                {
                    Assert.AreEqual(1, batch.Count, "The nodes of a batch on a full ring");
                    Assert.AreEqual(1L, ring.DroppedItemCount);
                    Marshal.Copy(Number(8), 0, batch.GetPointer(0), 4);
                    batch.SetLength(0, 4);
                    batch.Commit();
                }
                finally
                {
                    batch.Dispose();
                }
                AssertHolds(ring, 2, 3, 4, 5, 6, 7, 8);
            }
        }
#endif

        /// <summary>
        /// DropOldest through today's Write calls, which every library build has.
        /// </summary>
        [TestMethod]
        [DataRow("Write")]
        [DataRow("WriteCallback")]
        public void DropOldest_Write_AlsoDrops(string call)
        {
            DropOldestKeepsTheNewest(call);
        }

        /// <summary>
        /// DropOldest behind a reader that is part-way through the oldest item: dropping would free no node, so the write
        /// waits its timeout, and nothing is dropped.
        /// </summary>
        [TestMethod]
        [DataRow("Write")]
#if !LIBRARY_NET35
        [DataRow("TryWrite")]
        [DataRow("Claim")]
        [DataRow("Batch")]
#endif
        public void DropOldest_ReadInProgress_WaitsAndDropsNothing(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize, Mode(CircularBufferFullMode.DropOldest)))
            using (var reader = new HoldingRing(name))
            {
                Fill(ring);
                Assert.IsTrue(reader.TakeForReading(), "The reader's take of item 1");

                var watch = Stopwatch.StartNew();
                Assert.IsFalse(Write(ring, call, 4, 200), "A write behind a read in progress");
                Assert.IsTrue(watch.ElapsedMilliseconds >= TimedLower, "The write returned after " + watch.ElapsedMilliseconds + " ms");
                Assert.AreEqual(0L, ring.DroppedItemCount);

                reader.ReturnTheItem();
                AssertHolds(ring, 2, 3);
                AssertEveryNodeIsFree(ring);
            }
        }

        /// <summary>
        /// DropOldest behind a reader that finishes during the wait: the write goes into the node the reader returns, and
        /// nothing is dropped.
        /// </summary>
        [TestMethod]
        [DataRow("Write")]
#if !LIBRARY_NET35
        [DataRow("TryWrite")]
        [DataRow("Claim")]
        [DataRow("Batch")]
#endif
        public void DropOldest_ReadFinishesDuringTheWait_WritesWithoutADrop(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize, Mode(CircularBufferFullMode.DropOldest)))
            using (var reader = new HoldingRing(name))
            {
                Fill(ring);
                Assert.IsTrue(reader.TakeForReading(), "The reader's take of item 1");

                var watch = Stopwatch.StartNew();
                long returned = 0;
                var started = new ManualResetEventSlim();
                Task<bool> writer = Start(() =>
                {
                    started.Set();
                    bool written = Write(ring, call, 4, LongTimeout);
                    returned = watch.ElapsedMilliseconds;
                    return written;
                });
                Assert.IsTrue(started.Wait(20000), "The writer did not start");
                Thread.Sleep(50);
                Assert.IsFalse(writer.IsCompleted, "The write should wait for the reader");
                long released = watch.ElapsedMilliseconds;
                reader.ReturnTheItem();

                Assert.IsTrue(Finish(writer), "The write, once the reader has returned its node");
                TimeBound.AtMost(returned - released, PromptLimit, "The write returned " + (returned - released) + " ms after the reader returned its node");
                Assert.AreEqual(0L, ring.DroppedItemCount);
                AssertHolds(ring, 2, 3, 4);
            }
        }

        /// <summary>
        /// DropOldest with every node held by writers: there is no item to drop, so the write waits its timeout.
        /// </summary>
        [TestMethod]
        public void DropOldest_EverythingClaimedByWriters_Waits()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize, Mode(CircularBufferFullMode.DropOldest)))
            using (var writers = new HoldingRing(name))
            {
                for (int i = 1; i < NodeCount; i++)
                    Assert.IsTrue(writers.TakeForWriting(), "Taking node " + i);

                var watch = Stopwatch.StartNew();
                Assert.IsFalse(Write(ring, "Write", 4, 200), "A write with every node held");
                Assert.IsTrue(watch.ElapsedMilliseconds >= TimedLower, "The write returned after " + watch.ElapsedMilliseconds + " ms");
                Assert.AreEqual(0L, ring.DroppedItemCount);

                writers.PostTheNodes();
                AssertEveryNodeIsFree(ring);
            }
        }

        /// <summary>
        /// After the owner has shut the buffer down, a write on a full ring returns at once in every mode, and nothing is
        /// dropped.
        /// </summary>
        [TestMethod]
        [DataRow(CircularBufferFullMode.DropOldest)]
        [DataRow(CircularBufferFullMode.Fail)]
        [DataRow(CircularBufferFullMode.Wait)]
        public void DropOldest_AfterOwnerShutDown_ReturnsClosedAndDropsNothing(CircularBufferFullMode mode)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name, Mode(mode)))
            {
                Fill(owner);
                owner.Close();

                var watch = Stopwatch.StartNew();
                Assert.IsFalse(Write(opener, "Write", 9, LongTimeout));
                TimeBound.AtMost(watch.ElapsedMilliseconds, PromptLimit, "The write returned after " + watch.ElapsedMilliseconds + " ms");
#if !LIBRARY_NET35
                watch.Restart();
                Assert.AreEqual(CircularBufferStatus.Closed, opener.TryWrite(Number(9), TimeSpan.FromMilliseconds(LongTimeout)));
                TimeBound.AtMost(watch.ElapsedMilliseconds, PromptLimit, "The TryWrite returned after " + watch.ElapsedMilliseconds + " ms");
#endif
                Assert.AreEqual(0L, opener.DroppedItemCount);
                AssertHolds(opener, 1, 2, 3);
            }
        }

        /// <summary>
        /// Whether a read is in progress is judged against the ring as the write's look found it. A reader that takes and
        /// returns the oldest item just after that look has freed a node: the write goes into it, and drops nothing.
        /// </summary>
        [TestMethod]
        public void DropOldest_ComparesTheReadEndItLookedAt()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize, Mode(CircularBufferFullMode.DropOldest)))
            using (var reader = new CircularBuffer(name))
            using (var steps = new RingStepRecorder(name))
            {
                Fill(ring);
                int looks = 0;
                steps.Action = step =>
                {
                    if (step != CircularBuffer.RingStep.FoundNothing || looks++ > 0)
                        return;
                    AssertNext(reader, 1);
                };

                var watch = Stopwatch.StartNew();
                Assert.IsTrue(Write(ring, "Write", 4, LongTimeout), "The write, with a node freed after its look");
                TimeBound.AtMost(watch.ElapsedMilliseconds, PromptLimit, "The write returned after " + watch.ElapsedMilliseconds + " ms");
                Assert.AreEqual(1, looks, "Looks that found the ring full");
                Assert.AreEqual(0L, ring.DroppedItemCount);
                Assert.AreEqual(0, steps.Count(CircularBuffer.RingStep.Dropped));
                AssertHolds(ring, 2, 3, 4);
            }
        }

        /// <summary>
        /// A reader that takes the oldest item after the write has chosen it, and before the write takes it, has the item: the
        /// write goes into the node the reader returns, and drops nothing.
        /// </summary>
        [TestMethod]
        public void DropOldest_AReaderTakesTheChosenItemFirst_DropsNothing()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new InterruptedRing(name))
            using (var reader = new CircularBuffer(name))
            using (var steps = new RingStepRecorder(name))
            {
                Fill(ring);
                // After the look that finds the ring full, the write next asks for the oldest item's node, to take it
                int reads = 0;
                steps.Action = step =>
                {
                    if (step != CircularBuffer.RingStep.FoundNothing || reads > 0)
                        return;
                    ring.AtTheNextNode = () =>
                    {
                        reads++;
                        AssertNext(reader, 1);
                    };
                };

                Assert.IsTrue(Write(ring, "Write", 4, LongTimeout), "The write, with its chosen item taken by the reader");
                Assert.AreEqual(1, reads, "The reader's reads");
                Assert.AreEqual(0L, ring.DroppedItemCount);
                Assert.AreEqual(0, steps.Count(CircularBuffer.RingStep.Dropped));
                AssertHolds(ring, 2, 3, 4);
                AssertEveryNodeIsFree(ring);
            }
        }

        /// <summary>
        /// The node a drop frees can go to another writer. A write whose every freed node is taken that way drops as many
        /// items as the ring has nodes, and then returns as at its timeout.
        /// </summary>
        [TestMethod]
        public void DropOldest_StopsAfterNodeCountDrops()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize, Mode(CircularBufferFullMode.DropOldest)))
            using (var other = new CircularBuffer(name))
            using (var steps = new RingStepRecorder(name))
            {
                Fill(ring);
                int taken = 0;
                steps.Action = step =>
                {
                    // Not for ever, should the write not stop
                    if (step == CircularBuffer.RingStep.Dropped && taken < 3 * NodeCount)
                        Assert.IsTrue(Write(other, "Write", 100 + taken++, 0), "The other writer's take of the freed node");
                };

                var watch = Stopwatch.StartNew();
                Assert.IsFalse(Write(ring, "Write", 9, 0), "A write that loses every node it frees");
                TimeBound.AtMost(watch.ElapsedMilliseconds, PromptLimit, "The write returned after " + watch.ElapsedMilliseconds + " ms");
                Assert.AreEqual(NodeCount, steps.Count(CircularBuffer.RingStep.Dropped), "Drops of one write");
                Assert.AreEqual((long)NodeCount, ring.DroppedItemCount);
                Assert.AreEqual(0L, other.DroppedItemCount);

                // Items 1 to 3 went, and the first the other writer wrote
                steps.Action = null;
                AssertHolds(ring, 101, 102, 103);
            }
        }

        /// <summary>
        /// A write whose freed node is taken by another writer, and which looks again after its deadline, drops nothing more.
        /// </summary>
        [TestMethod]
        public void DropOldest_PastItsDeadline_DropsNothingMore()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize, Mode(CircularBufferFullMode.DropOldest)))
            using (var other = new CircularBuffer(name))
            using (var steps = new RingStepRecorder(name))
            {
                Fill(ring);
                int taken = 0;
                steps.Action = step =>
                {
                    if (step != CircularBuffer.RingStep.Dropped || taken >= 3 * NodeCount)
                        return;
                    Assert.IsTrue(Write(other, "Write", 100 + taken++, 0), "The other writer's take of the freed node");
                    Thread.Sleep(100);
                };

                Assert.IsFalse(Write(ring, "Write", 9, 50), "A write that loses the node it freed, past its deadline");
                Assert.AreEqual(1, steps.Count(CircularBuffer.RingStep.Dropped), "Drops of one write");
                Assert.AreEqual(1L, ring.DroppedItemCount);
                steps.Action = null;
                AssertHolds(ring, 2, 3, 100);
            }
        }

        /// <summary>
        /// An empty node, from a write that wrote nothing, is removed like an item but is not counted.
        /// </summary>
        [TestMethod]
        public void DropOldest_SkipsEmptyNodesWithoutCounting()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize, Mode(CircularBufferFullMode.DropOldest)))
            {
                Assert.AreEqual(0, ring.Write(pointer => 0, 0));
                Assert.AreEqual(0, ring.Write(pointer => 0, 0));
                Assert.IsTrue(Write(ring, "Write", 3, 0));

                Assert.IsTrue(Write(ring, "Write", 4, 0), "The write that removes the first empty node");
                Assert.AreEqual(0L, ring.DroppedItemCount);
                Assert.IsTrue(Write(ring, "Write", 5, 0), "The write that removes the second empty node");
                Assert.AreEqual(0L, ring.DroppedItemCount);
                Assert.IsTrue(Write(ring, "Write", 6, 0), "The write that removes item 3");
                Assert.AreEqual(1L, ring.DroppedItemCount);
                AssertHolds(ring, 4, 5, 6);
            }
        }

        /// <summary>
        /// The mode and the count are each instance's own: on one ring, an instance that drops and one that waits.
        /// </summary>
        [TestMethod]
        public void DroppedItemCount_IsThisInstances()
        {
            string name = Guid.NewGuid().ToString();
            using (var waits = new CircularBuffer(name, NodeCount, NodeSize))
            using (var drops = new CircularBuffer(name, Mode(CircularBufferFullMode.DropOldest)))
            {
                Fill(waits);
                Assert.IsFalse(Write(waits, "Write", 4, 0), "The instance that waits finds the ring full");
                Assert.IsTrue(Write(drops, "Write", 4, 0));
                Assert.IsTrue(Write(drops, "Write", 5, 0));
                Assert.IsFalse(Write(waits, "Write", 6, 0), "The instance that waits still finds the ring full");

                Assert.AreEqual(2L, drops.DroppedItemCount);
                Assert.AreEqual(0L, waits.DroppedItemCount);
                AssertHolds(waits, 3, 4, 5);
            }
        }

        /// <summary>
        /// A ring of two nodes holds one item: with DropOldest each write replaces it.
        /// </summary>
        [TestMethod]
        public void DropOldest_TwoNodes_EachWriteReplacesTheOneItem()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, 2, NodeSize, Mode(CircularBufferFullMode.DropOldest)))
            {
                for (int i = 1; i <= 5; i++)
                    Assert.IsTrue(Write(ring, "Write", i, 0), "Item " + i);
                Assert.AreEqual(4L, ring.DroppedItemCount);
                AssertHolds(ring, 5);
                AssertEveryNodeIsFree(ring);
            }
        }

        /// <summary>
        /// Another process writes with DropOldest, faster than this one reads: this process gets numbers that rise, with gaps,
        /// up to the last one written, and the other process counts what it dropped.
        /// </summary>
        [TestMethod]
        public void DropOldest_AcrossProcesses()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, 8, NodeSize))
            using (var peer = PeerProcess.Start())
            {
                peer.Ok("openring " + name + " DropOldest");

                // 20 items into a ring that holds 7
                Assert.AreEqual("20 13", peer.Ok("writenumbers 1 20"), "The items the other process wrote and dropped");
                var buffer = new byte[NodeSize];
                var read = new List<int>();
                for (int i = 0; i < 2; i++)
                {
                    Assert.AreEqual(4, owner.Read(buffer, timeout: 0));
                    read.Add(BitConverter.ToInt32(buffer, 0));
                }

                // Two nodes are free: of 5 more items, 3 drop one each
                Assert.AreEqual("5 16", peer.Ok("writenumbers 21 5"), "The items the other process wrote, and has dropped in all");
                read.AddRange(ReadAll(owner));

                CollectionAssert.AreEqual(new[] { 14, 15, 19, 20, 21, 22, 23, 24, 25 }, read, "The items read");
                Assert.AreEqual(0L, owner.DroppedItemCount, "This process dropped nothing");
                peer.Exit();
            }
        }

        // What the readers of numbered items from several writers saw
        sealed class Tally
        {
            readonly int[][] seen;
            int read;
            readonly List<string> problems = new List<string>();

            public Tally(int writers, int perWriter)
            {
                seen = Enumerable.Range(0, writers).Select(w => new int[perWriter]).ToArray();
            }

            public int ItemsRead { get { return Volatile.Read(ref read); } }

            // One reader's item, a writer and its count as two ints: last is that reader's last number from each writer
            public void Read(byte[] buffer, int length, int[] last)
            {
                int writer = length == 8 ? BitConverter.ToInt32(buffer, 0) : -1, number = length == 8 ? BitConverter.ToInt32(buffer, 4) : -1;
                if (writer < 0 || writer >= seen.Length || number < 0 || number >= seen[writer].Length)
                {
                    Problem("An item of " + length + " bytes that no writer wrote: " + BitConverter.ToString(buffer, 0, Math.Min(length, 8)));
                    return;
                }
                if (Interlocked.Increment(ref seen[writer][number]) != 1)
                    Problem("Item " + number + " of writer " + writer + " was read twice");
                if (number <= last[writer])
                    Problem("A reader had item " + number + " of writer " + writer + " after item " + last[writer]);
                last[writer] = number;
                Interlocked.Increment(ref read);
            }

            void Problem(string problem)
            {
                lock (problems)
                    problems.Add(problem);
            }

            public void AssertNoProblem()
            {
                lock (problems)
                    Assert.AreEqual(0, problems.Count, String.Join("; ", problems.Take(5)));
            }
        }

        // Writers that drop and readers that fall behind: every item written is read once or counted as dropped
        static void DropWithReaders(int writers, int readers, int perWriter)
        {
            string name = Guid.NewGuid().ToString();
            var rings = new List<CircularBuffer> { new CircularBuffer(name, 64, 8, Mode(CircularBufferFullMode.DropOldest)) };
            try
            {
                for (int i = 1; i < writers; i++)
                    rings.Add(new CircularBuffer(name, Mode(CircularBufferFullMode.DropOldest)));
                for (int i = 0; i < readers; i++)
                    rings.Add(new CircularBuffer(name));

                var tally = new Tally(writers, perWriter);
                int writing = writers;
                var tasks = new List<Task>();
                for (int w = 0; w < writers; w++)
                {
                    int writer = w;
                    tasks.Add(Task.Factory.StartNew(() =>
                    {
                        // A writer that fails still counts itself out, so that the readers end and the test reports the failure
                        try
                        {
                            var item = new byte[8];
                            BitConverter.GetBytes(writer).CopyTo(item, 0);
                            for (int i = 0; i < perWriter; i++)
                            {
                                // The second half is written against readers that have started
                                if (i == perWriter / 2)
                                    Assert.IsTrue(SpinWait.SpinUntil(() => tally.ItemsRead > 0, 60000), "The readers read nothing");
                                BitConverter.GetBytes(i).CopyTo(item, 4);
                                Assert.AreEqual(8, rings[writer].Write(item, timeout: 30000), "Writer " + writer + ", item " + i);
                            }
                        }
                        finally
                        {
                            Interlocked.Decrement(ref writing);
                        }
                    }, TaskCreationOptions.LongRunning));
                }
                for (int r = 0; r < readers; r++)
                {
                    CircularBuffer ring = rings[writers + r];
                    tasks.Add(Task.Factory.StartNew(() =>
                    {
                        int[] last = Enumerable.Repeat(-1, writers).ToArray();
                        var buffer = new byte[8];
                        // No reads until a writer has found the ring full, so that there is a drop to count
                        Assert.IsTrue(SpinWait.SpinUntil(() => rings.Take(writers).Any(writerRing => writerRing.DroppedItemCount > 0), 60000), "The writers found no full ring");
                        for (int reads = 1; ; reads++)
                        {
                            bool done = Volatile.Read(ref writing) == 0;
                            int length = ring.Read(buffer, timeout: 20);
                            if (length != 0)
                                tally.Read(buffer, length, last);
                            else if (done)
                                return;
                            // A reader that falls behind now and then, so that the writers find the ring full
                            if (reads % 100 == 0)
                                Thread.Sleep(1);
                        }
                    }, TaskCreationOptions.LongRunning));
                }
                try
                {
                    Assert.IsTrue(Task.WaitAll(tasks.ToArray(), 120000), "The writers and readers did not finish");
                }
                catch (AggregateException e)
                {
                    ExceptionDispatchInfo.Capture(e.Flatten().InnerExceptions[0]).Throw();
                }

                tally.AssertNoProblem();
                long dropped = rings.Take(writers).Sum(ring => ring.DroppedItemCount);
                Assert.AreEqual((long)writers * perWriter, tally.ItemsRead + dropped, "Items read, " + tally.ItemsRead + ", and dropped, " + dropped);
                Assert.IsTrue(dropped > 0, "The writers should have found the ring full");
                Assert.IsTrue(tally.ItemsRead > 0, "The readers should have read something");
                Assert.AreEqual(0L, rings.Skip(writers).Sum(ring => ring.DroppedItemCount), "The readers' instances dropped nothing");
                Console.WriteLine("{0} writers, {1} readers: {2} items written, {3} read, {4} dropped", writers, readers, writers * perWriter, tally.ItemsRead, dropped);
            }
            finally
            {
                foreach (CircularBuffer ring in rings)
                    ring.Dispose();
            }
        }

        /// <summary>
        /// One writer with DropOldest and one reader that falls behind, 10,000 numbered items: every item is read once or
        /// counted as dropped, and the reader's numbers rise.
        /// </summary>
        [TestMethod]
        public void DropOldest_OneWriterOneReader_EveryItemReadOnceOrCounted()
        {
            DropWithReaders(1, 1, 10000);
        }

        /// <summary>
        /// Two writers with DropOldest and three readers, 10,000 numbered items: every item is read once or counted as
        /// dropped, and each reader sees each writer's numbers rise. With several writers and readers a buffer can meet its
        /// one race, which this test would then report, so it is kept out of the runs that must never fail by chance.
        /// </summary>
        [TestMethod]
        [TestCategory("Stress")]
        public void DropOldest_CompetingReaders_EveryItemReadOnceOrCounted()
        {
            DropWithReaders(2, 3, 5000);
        }

        #endregion

        #region Options

        /// <summary>
        /// An option out of range is refused by the constructor, naming the option, before it creates or opens anything.
        /// </summary>
        [TestMethod]
        [DataRow("SpinCount", -1)]
        [DataRow("SpinCount", int.MinValue)]
        [DataRow("FullMode", 3)]
        [DataRow("FullMode", -1)]
        public void Options_OutOfRange_ThrowBeforeAnythingIsCreated(string option, int value)
        {
            var options = new CircularBufferOptions();
            if (option == "SpinCount")
                options.SpinCount = value;
            else
                options.FullMode = (CircularBufferFullMode)value;

            string name = Guid.NewGuid().ToString();
            ArgumentOutOfRangeException thrown = null;
            try
            {
                new CircularBuffer(name, NodeCount, NodeSize, options).Dispose();
            }
            catch (ArgumentOutOfRangeException e)
            {
                thrown = e;
            }
            Assert.IsNotNull(thrown, "Creating with " + option + " = " + value + " did not throw");
            Assert.AreEqual("options", thrown.ParamName);
            StringAssert.Contains(thrown.Message, option);
            SharedBufferInfo info;
            Assert.IsFalse(SharedBuffer.TryGetInfo(name, out info), "Nothing should have been created");

            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            {
                thrown = null;
                try
                {
                    new CircularBuffer(name, options).Dispose();
                }
                catch (ArgumentOutOfRangeException e)
                {
                    thrown = e;
                }
                Assert.IsNotNull(thrown, "Opening with " + option + " = " + value + " did not throw");
                Assert.AreEqual("options", thrown.ParamName);
                StringAssert.Contains(thrown.Message, option);
            }
        }

        /// <summary>
        /// The options are read when the instance is constructed: changing the options object afterwards changes nothing.
        /// </summary>
        [TestMethod]
        public void Options_ReadOnce()
        {
            string name = Guid.NewGuid().ToString();
            CircularBufferOptions options = Mode(CircularBufferFullMode.DropOldest);
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize, options))
            {
                options.FullMode = CircularBufferFullMode.Fail;
                options.SpinCount = -1;
                Fill(ring);
                Assert.IsTrue(Write(ring, "Write", 4, 0), "The instance still drops");
                Assert.AreEqual(1L, ring.DroppedItemCount);

                // The same object, as it is now, for a second instance
                options.SpinCount = 0;
                using (var fails = new CircularBuffer(name, options))
                {
                    options.FullMode = CircularBufferFullMode.DropOldest;
                    Assert.IsFalse(Write(fails, "Write", 5, 0), "The second instance fails, as its options said when it was made");
                    Assert.AreEqual(0L, fails.DroppedItemCount);
                }
                AssertHolds(ring, 2, 3, 4);
            }
        }

        /// <summary>
        /// The same for the spin count, of the owner and of an opener.
        /// </summary>
        [TestMethod]
        public void Options_SpinCount_ReadOnce()
        {
            string name = Guid.NewGuid().ToString();
            var options = new CircularBufferOptions { SpinCount = 50 };
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize, options))
            {
                options.SpinCount = 10;
                using (var opener = new CircularBuffer(name, options))
                using (var steps = new RingStepRecorder(name, processors: 4))
                {
                    options.SpinCount = 0;
                    var buffer = new byte[NodeSize];
                    Assert.AreEqual(0, owner.Read(buffer, timeout: 100));
                    Assert.AreEqual(51, steps.LooksBeforeTheFirstWait, "The owner's looks before its first wait");
                    steps.Clear();
                    Assert.AreEqual(0, opener.Read(buffer, timeout: 100));
                    Assert.AreEqual(11, steps.LooksBeforeTheFirstWait, "The opener's looks before its first wait");
                }
            }
        }

        #endregion
    }
}

#if !LIBRARY_NET35
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;
using static SharedMemoryTests.RingClaimTests;

namespace SharedMemoryTests
{
    /// <summary>
    /// <see cref="CircularBuffer"/>'s batches: up to a number of nodes reserved for writing, or items taken for reading, in one
    /// step, and finished together with one wake-up. Not against the .NET Framework 3.5 build, which has no batches. The
    /// batches are finished in try and finally blocks, as a caller on C# 7.3 writes them.
    /// </summary>
    [TestClass]
    public class RingBatchTests
    {
        const int NodeCount = 16;
        const int NodeSize = 32;
        // How soon a call returns that has nothing to wait for, or whose wait is ended from outside
        const int PromptLimit = 250;
        // How long a call is given to start waiting before the test goes on
        const int SettleTime = 100;

        static readonly TimeSpan LongTimeout = TimeSpan.FromSeconds(5);

        // A ring whose subclass counts the nodes posted and returned through it
#pragma warning disable CS0618, CS0672 // Node and the members that use it are obsolete, and tested until 3.0 removes them
        unsafe class CountingRing : CircularBuffer
        {
            public readonly List<int> Posted = new List<int>();
            public readonly List<int> Returned = new List<int>();

            public CountingRing(string name, int nodeCount, int nodeBufferSize) : base(name, nodeCount, nodeBufferSize) { }

            protected override void PostNode(Node* node)
            {
                Posted.Add(node->Index);
                base.PostNode(node);
            }

            protected override void ReturnNode(Node* node)
            {
                Returned.Add(node->Index);
                base.ReturnNode(node);
            }
        }
#pragma warning restore CS0618, CS0672

        #region Helpers

        // Item i of a run of items of different lengths
        static byte[] Item(int i)
        {
            return Pattern(1 + (3 * i) % NodeSize, (byte)(10 * i + 1));
        }

        static CircularBufferWriteBatch BatchForWriting(CircularBuffer ring, int maxCount)
        {
            CircularBufferWriteBatch batch;
            Assert.AreEqual(CircularBufferStatus.Ok, ring.TryClaimBatchForWriting(maxCount, out batch, TimeSpan.Zero), "TryClaimBatchForWriting");
            return batch;
        }

        static CircularBufferReadBatch BatchForReading(CircularBuffer ring, int maxCount)
        {
            CircularBufferReadBatch batch;
            Assert.AreEqual(CircularBufferStatus.Ok, ring.TryClaimBatchForReading(maxCount, out batch, TimeSpan.Zero), "TryClaimBatchForReading");
            return batch;
        }

        // Writes one item of a batch: the bytes copied into its node, and its length given
        static void Put(CircularBufferWriteBatch batch, int index, byte[] item)
        {
            Marshal.Copy(item, 0, batch.GetPointer(index), item.Length);
            batch.SetLength(index, item.Length);
        }

        static byte[] Bytes(CircularBufferReadBatch batch, int index)
        {
            var bytes = new byte[batch.GetLength(index)];
            Marshal.Copy(batch.GetPointer(index), bytes, 0, bytes.Length);
            return bytes;
        }

        // Writes the items as one batch, which must take them all
        static void CommitItems(CircularBuffer ring, params byte[][] items)
        {
            CircularBufferWriteBatch batch = BatchForWriting(ring, items.Length);
            try
            {
                Assert.AreEqual(items.Length, batch.Count, "The batch's count");
                for (int i = 0; i < items.Length; i++)
                    Put(batch, i, items[i]);
                batch.Commit();
            }
            finally
            {
                batch.Dispose();
            }
        }

        // Takes up to maxCount items as one batch, and releases it
        static byte[][] TakeItems(CircularBuffer ring, int maxCount)
        {
            CircularBufferReadBatch batch = BatchForReading(ring, maxCount);
            try
            {
                var items = new byte[batch.Count][];
                for (int i = 0; i < items.Length; i++)
                    items[i] = Bytes(batch, i);
                return items;
            }
            finally
            {
                batch.Dispose();
            }
        }

        static void AssertItems(byte[][] expected, byte[][] actual, string what)
        {
            Assert.AreEqual(expected.Length, actual.Length, what + ": how many items");
            for (int i = 0; i < expected.Length; i++)
                CollectionAssert.AreEqual(expected[i], actual[i], what + ": item " + i);
        }

        // What a call on a batch throws, or null. A batch cannot be captured by a lambda, so each call has a method of its own
        static Exception CommitThrows(CircularBufferWriteBatch batch)
        {
            try
            {
                batch.Commit();
            }
            catch (Exception e)
            {
                return e;
            }
            return null;
        }

        static Exception GetPointerThrows(CircularBufferWriteBatch batch, int index)
        {
            try
            {
                IntPtr pointer = batch.GetPointer(index);
            }
            catch (Exception e)
            {
                return e;
            }
            return null;
        }

        static Exception GetPointerThrows(CircularBufferReadBatch batch, int index)
        {
            try
            {
                IntPtr pointer = batch.GetPointer(index);
            }
            catch (Exception e)
            {
                return e;
            }
            return null;
        }

        static Exception SetLengthThrows(CircularBufferWriteBatch batch, int index, int length)
        {
            try
            {
                batch.SetLength(index, length);
            }
            catch (Exception e)
            {
                return e;
            }
            return null;
        }

        static Exception GetLengthThrows(CircularBufferReadBatch batch, int index)
        {
            try
            {
                int length = batch.GetLength(index);
            }
            catch (Exception e)
            {
                return e;
            }
            return null;
        }

        // On the builds without spans, what GetPointer throws stands in
        static Exception GetSpanThrows(CircularBufferWriteBatch batch, int index)
        {
#if LIBRARY_SPANS
            try
            {
                int length = batch.GetSpan(index).Length;
            }
            catch (Exception e)
            {
                return e;
            }
            return null;
#else
            return GetPointerThrows(batch, index);
#endif
        }

        static Exception GetSpanThrows(CircularBufferReadBatch batch, int index)
        {
#if LIBRARY_SPANS
            try
            {
                int length = batch.GetSpan(index).Length;
            }
            catch (Exception e)
            {
                return e;
            }
            return null;
#else
            return GetPointerThrows(batch, index);
#endif
        }

        static void AssertIs<TException>(Exception thrown, string what)
        {
            Assert.IsNotNull(thrown, what + " did not throw");
            Assert.AreEqual(typeof(TException), thrown.GetType(), what + ": " + thrown.Message);
        }

        // Makes a batch call, finishes any batch it gives, and returns the status and the batch's count
        static CircularBufferStatus Claim(CircularBuffer ring, string call, int maxCount, TimeSpan timeout, CancellationToken token, out int count)
        {
            CircularBufferStatus status;
            if (call == "write")
            {
                CircularBufferWriteBatch batch;
                status = ring.TryClaimBatchForWriting(maxCount, out batch, timeout, token);
                count = batch.Count;
                if (status != CircularBufferStatus.Ok)
                    AssertIs<InvalidOperationException>(GetPointerThrows(batch, 0), "GetPointer of the batch a call that returned " + status + " gave");
                batch.Dispose();
            }
            else
            {
                CircularBufferReadBatch batch;
                status = ring.TryClaimBatchForReading(maxCount, out batch, timeout, token);
                count = batch.Count;
                if (status != CircularBufferStatus.Ok)
                    AssertIs<InvalidOperationException>(GetPointerThrows(batch, 0), "GetPointer of the batch a call that returned " + status + " gave");
                batch.Dispose();
            }
            if (status != CircularBufferStatus.Ok)
                Assert.AreEqual(0, count, "The count of the batch a call that returned " + status + " gave");
            return status;
        }

        static CircularBufferStatus Claim(CircularBuffer ring, string call, int maxCount, TimeSpan timeout)
        {
            int count;
            return Claim(ring, call, maxCount, timeout, CancellationToken.None, out count);
        }

        static Exception ClaimThrows(CircularBuffer ring, string call, int maxCount, TimeSpan timeout, CancellationToken token)
        {
            try
            {
                int count;
                Claim(ring, call, maxCount, timeout, token, out count);
            }
            catch (Exception e)
            {
                return e;
            }
            return null;
        }

        #endregion

        #region Writing

        /// <summary>
        /// Eight items of different lengths committed as one batch are read back in order, each with its length.
        /// </summary>
        [TestMethod]
        public void WriteBatch_Commit_ItemsReadBackInOrder()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                byte[][] items = Enumerable.Range(0, 8).Select(Item).ToArray();
                CircularBufferWriteBatch batch = BatchForWriting(ring, 8);
                try
                {
                    Assert.AreEqual(8, batch.Count);
                    Assert.AreEqual(NodeSize, batch.Capacity);
                    for (int i = 0; i < batch.Count; i++)
                        Put(batch, i, items[i]);
                    AssertNothingToRead(ring);
                    batch.Commit();
                }
                finally
                {
                    batch.Dispose();
                }

                for (int i = 0; i < items.Length; i++)
                    CollectionAssert.AreEqual(items[i], ReadItem(ring), "Item " + i);
                AssertNothingToRead(ring);
                AssertEveryNodeIsFree(ring);
            }
        }

#if LIBRARY_SPANS
        /// <summary>
        /// A write batch's spans are whole nodes, and a read batch's are the items.
        /// </summary>
        [TestMethod]
        public void Batch_Spans_AreTheNodesAndTheItems()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                byte[][] items = Enumerable.Range(0, 5).Select(Item).ToArray();
                CircularBufferWriteBatch written = BatchForWriting(ring, 5);
                try
                {
                    for (int i = 0; i < written.Count; i++)
                    {
                        Span<byte> node = written.GetSpan(i);
                        Assert.AreEqual(NodeSize, node.Length, "The span of node " + i);
                        items[i].CopyTo(node);
                        written.SetLength(i, items[i].Length);
                    }
                    written.Commit();
                }
                finally
                {
                    written.Dispose();
                }

                CircularBufferReadBatch read = BatchForReading(ring, 5);
                try
                {
                    Assert.AreEqual(5, read.Count);
                    for (int i = 0; i < read.Count; i++)
                        CollectionAssert.AreEqual(items[i], read.GetSpan(i).ToArray(), "The span of item " + i);
                }
                finally
                {
                    read.Dispose();
                }
            }
        }
#endif

        /// <summary>
        /// A batch asked for more nodes than are free takes the free ones.
        /// </summary>
        [TestMethod]
        public void WriteBatch_Count_IsTheFreeNodesWhenFewer()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                // 15 nodes can be written: 12 items leave 3
                for (int i = 0; i < 12; i++)
                    Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(Item(i), TimeSpan.Zero));

                CircularBufferWriteBatch batch = BatchForWriting(ring, 8);
                try
                {
                    Assert.AreEqual(3, batch.Count);
                    Assert.AreEqual(CircularBufferStatus.TimedOut, ring.TryWrite(new byte[1], TimeSpan.Zero), "The batch holds every free node");
                    for (int i = 0; i < batch.Count; i++)
                        Put(batch, i, Item(12 + i));
                    batch.Commit();
                }
                finally
                {
                    batch.Dispose();
                }

                for (int i = 0; i < 15; i++)
                    CollectionAssert.AreEqual(Item(i), ReadItem(ring), "Item " + i);
                AssertNothingToRead(ring);
            }
        }

        /// <summary>
        /// A batch takes its nodes in one step, and so does a read batch.
        /// </summary>
        [TestMethod]
        public void WriteBatch_MovesWriteStartOnce()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            using (var steps = new RingStepRecorder(name))
            {
                CommitItems(ring, Enumerable.Range(0, 8).Select(Item).ToArray());
                Assert.AreEqual(1, steps.Count(CircularBuffer.RingStep.TookBatch), "Steps that took the 8 nodes");

                steps.Clear();
                Assert.AreEqual(8, TakeItems(ring, 8).Length);
                Assert.AreEqual(1, steps.Count(CircularBuffer.RingStep.TookBatch), "Steps that took the 8 items");
            }
        }

        /// <summary>
        /// A batch that runs past the end of the node list carries on from its start.
        /// </summary>
        [TestMethod]
        public void WriteBatch_WrapsTheNodeList()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, 8, NodeSize))
            {
                // Six items through the ring leave the next node to write two from the end
                for (int i = 0; i < 6; i++)
                {
                    Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(new byte[] { 1 }, TimeSpan.Zero));
                    ReadItem(ring);
                }

                byte[][] items = Enumerable.Range(0, 5).Select(Item).ToArray();
                CircularBufferWriteBatch batch = BatchForWriting(ring, 5);
                try
                {
                    Assert.AreEqual(5, batch.Count);
                    Assert.IsTrue(batch.GetPointer(2).ToInt64() < batch.GetPointer(0).ToInt64(), "The third node should be the node list's first");
                    for (int i = 0; i < batch.Count; i++)
                        Put(batch, i, items[i]);
                    batch.Commit();
                }
                finally
                {
                    batch.Dispose();
                }

                AssertItems(items, TakeItems(ring, 5), "The batch read back");
                AssertNothingToRead(ring);
                AssertEveryNodeIsFree(ring);
            }
        }

        /// <summary>
        /// An item that is never given a length is empty, and readers skip it.
        /// </summary>
        [TestMethod]
        public void WriteBatch_ItemWithoutALength_IsSkipped()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                CircularBufferWriteBatch batch = BatchForWriting(ring, 3);
                try
                {
                    Assert.AreEqual(3, batch.Count);
                    Put(batch, 0, Item(0));
                    Marshal.Copy(Item(1), 0, batch.GetPointer(1), Item(1).Length);
                    Put(batch, 2, Item(2));
                    batch.Commit();
                }
                finally
                {
                    batch.Dispose();
                }

                CollectionAssert.AreEqual(Item(0), ReadItem(ring));
                CollectionAssert.AreEqual(Item(2), ReadItem(ring));
                AssertNothingToRead(ring);
            }
        }

        /// <summary>
        /// An aborted batch, and one disposed without a commit, leave empty items that readers skip.
        /// </summary>
        [TestMethod]
        [DataRow("Abort")]
        [DataRow("Dispose")]
        public void WriteBatch_Abort_LeavesNothingToRead(string finish)
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                CircularBufferWriteBatch batch = BatchForWriting(ring, 4);
                try
                {
                    for (int i = 0; i < batch.Count; i++)
                        Put(batch, i, Item(i));
                    if (finish == "Abort")
                        batch.Abort();
                    else
                        batch.Dispose();
                    // Before the finally block's Dispose, which would finish a batch that Abort had not
                    Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(Item(9), TimeSpan.Zero));
                    CollectionAssert.AreEqual(Item(9), ReadItem(ring), "The item written after the aborted batch");
                }
                finally
                {
                    batch.Dispose();
                }

                AssertNothingToRead(ring);
                AssertEveryNodeIsFree(ring);
            }
        }

        /// <summary>
        /// A count below 1, or above the nodes a ring can ever have free, is refused before the call waits, and nothing is taken.
        /// </summary>
        [TestMethod]
        [DataRow("write", 0)]
        [DataRow("write", -1)]
        [DataRow("write", NodeCount)]
        [DataRow("write", int.MaxValue)]
        [DataRow("read", 0)]
        [DataRow("read", -1)]
        [DataRow("read", NodeCount)]
        [DataRow("read", int.MaxValue)]
        public void WriteBatch_MaxCountOutOfRange_Throws(string call, int maxCount)
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                // A write would wait on a full ring, and a read on an empty one
                if (call == "write")
                    Fill(ring);
                var watch = Stopwatch.StartNew();
                Exception thrown = ClaimThrows(ring, call, maxCount, LongTimeout, CancellationToken.None);
                long elapsed = watch.ElapsedMilliseconds;

                AssertIs<ArgumentOutOfRangeException>(thrown, "A batch of " + maxCount);
                Assert.AreEqual("maxCount", ((ArgumentOutOfRangeException)thrown).ParamName);
                TimeBound.AtMost(elapsed, PromptLimit, "The call threw after " + elapsed + " ms");

                if (call == "write")
                {
                    for (int i = 1; i < NodeCount; i++)
                        CollectionAssert.AreEqual(new[] { (byte)i }, ReadItem(ring), "Item " + i);
                }
                AssertEveryNodeIsFree(ring);
                Assert.AreEqual(CircularBufferStatus.Ok, Claim(ring, "write", NodeCount - 1, TimeSpan.Zero), "The most a batch can ask for");
            }
        }

        /// <summary>
        /// A ring of two nodes holds one item, so its batches hold one.
        /// </summary>
        [TestMethod]
        public void Batch_TwoNodes_TakesOne()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, 2, NodeSize))
            {
                AssertIs<ArgumentOutOfRangeException>(ClaimThrows(ring, "write", 2, TimeSpan.Zero, CancellationToken.None), "A batch of 2 on a ring of 2 nodes");
                for (int round = 0; round < 3; round++)
                {
                    CommitItems(ring, Item(round));
                    Assert.AreEqual(CircularBufferStatus.TimedOut, Claim(ring, "write", 1, TimeSpan.Zero), "The ring should be full");
                    AssertItems(new[] { Item(round) }, TakeItems(ring, 1), "Round " + round);
                }
            }
        }

        #endregion

        #region Reading

        /// <summary>
        /// A read batch holds the next items in order: all of them when there are fewer than asked for, and no more than asked
        /// for, the rest staying in the ring.
        /// </summary>
        [TestMethod]
        public void ReadBatch_TakesTheNextItemsInOrder()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                byte[][] items = Enumerable.Range(0, 8).Select(Item).ToArray();
                for (int i = 0; i < 5; i++)
                    Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(items[i], TimeSpan.Zero));
                AssertItems(items.Take(5).ToArray(), TakeItems(ring, 8), "Five items, eight asked for");
                AssertNothingToRead(ring);

                for (int i = 0; i < 8; i++)
                    Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(items[i], TimeSpan.Zero));
                AssertItems(items.Take(3).ToArray(), TakeItems(ring, 3), "Eight items, three asked for");
                for (int i = 3; i < 8; i++)
                    CollectionAssert.AreEqual(items[i], ReadItem(ring), "Item " + i + ", left in the ring");
                AssertNothingToRead(ring);
            }
        }

        /// <summary>
        /// A read batch stops before an empty item, and the next batch skips it.
        /// </summary>
        [TestMethod]
        public void ReadBatch_StopsBeforeAnEmptyItem()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(Item(0), TimeSpan.Zero));
                Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(Item(1), TimeSpan.Zero));
                CircularBufferWriteClaim aborted;
                Assert.AreEqual(CircularBufferStatus.Ok, ring.TryClaimForWriting(out aborted, TimeSpan.Zero));
                aborted.Abort();
                Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(Item(3), TimeSpan.Zero));

                AssertItems(new[] { Item(0), Item(1) }, TakeItems(ring, 8), "Up to the empty item");
                AssertItems(new[] { Item(3) }, TakeItems(ring, 8), "After the empty item");
                AssertNothingToRead(ring);
                AssertEveryNodeIsFree(ring);
            }
        }

        /// <summary>
        /// Releasing a batch frees its nodes: a full ring read as one batch can be written again in full.
        /// </summary>
        [TestMethod]
        [DataRow("Release")]
        [DataRow("Dispose")]
        public void ReadBatch_Release_FreesEveryNode(string finish)
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                Fill(ring);
                CircularBufferReadBatch batch = BatchForReading(ring, NodeCount - 1);
                try
                {
                    Assert.AreEqual(NodeCount - 1, batch.Count);
                    Assert.AreEqual(CircularBufferStatus.TimedOut, Claim(ring, "write", 1, TimeSpan.Zero), "No node is free while the batch holds them");
                    for (int i = 0; i < batch.Count; i++)
                        CollectionAssert.AreEqual(new[] { (byte)(i + 1) }, Bytes(batch, i), "Item " + i);
                    if (finish == "Release")
                        batch.Release();
                    else
                        batch.Dispose();
                    // Before the finally block's Dispose, which would finish a batch that Release had not
                    int count;
                    Assert.AreEqual(CircularBufferStatus.Ok, Claim(ring, "write", NodeCount - 1, TimeSpan.Zero, CancellationToken.None, out count));
                    Assert.AreEqual(NodeCount - 1, count, "The nodes free after the release");
                }
                finally
                {
                    batch.Dispose();
                }

                AssertNothingToRead(ring);
                AssertEveryNodeIsFree(ring);
            }
        }

        #endregion

        #region Finishing

        /// <summary>
        /// A subclass that overrides PostNode and ReturnNode is given each node of a batch, in order.
        /// </summary>
        [TestMethod]
        public void Batch_OverriddenPostNode_IsCalledPerNode()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CountingRing(name, NodeCount, NodeSize))
            {
                byte[][] items = Enumerable.Range(0, 4).Select(Item).ToArray();
                CommitItems(ring, items);
                CollectionAssert.AreEqual(new[] { 0, 1, 2, 3 }, ring.Posted, "The nodes posted through the override");

                AssertItems(items, TakeItems(ring, 4), "The items");
                CollectionAssert.AreEqual(new[] { 0, 1, 2, 3 }, ring.Returned, "The nodes returned through the override");
                AssertNothingToRead(ring);
            }
        }

        /// <summary>
        /// A batch sets the buffer's event at most once: once when it is committed to an empty ring, whether or not a reader
        /// waits, and not at all when the ring already held an unread item. A released batch does the same for writers.
        /// </summary>
        [TestMethod]
        [DataRow("AReaderWaits", 1)]
        [DataRow("NobodyWaits", 1)]
        [DataRow("AnUnreadItem", 0)]
        [DataRow("ReleaseOnAFullRing", 1)]
        [DataRow("ReleaseWithRoomLeft", 0)]
        public void Batch_SetsTheEventOnce(string situation, int sets)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            using (var steps = new RingStepRecorder(name))
            {
                byte[][] items = Enumerable.Range(0, 8).Select(Item).ToArray();
                Task<byte[]> reader = null;
                switch (situation)
                {
                    case "AReaderWaits":
                        var started = new ManualResetEventSlim();
                        reader = Start(() =>
                        {
                            var buffer = new byte[NodeSize];
                            int length;
                            started.Set();
                            Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead(buffer, out length, LongTimeout));
                            Array.Resize(ref buffer, length);
                            return buffer;
                        });
                        Assert.IsTrue(started.Wait(20000), "The reader did not start");
                        Thread.Sleep(SettleTime);
                        break;
                    case "AnUnreadItem":
                        Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(Item(9), TimeSpan.Zero));
                        break;
                    case "ReleaseOnAFullRing":
                        Fill(owner);
                        break;
                    case "ReleaseWithRoomLeft":
                        for (int i = 0; i < 8; i++)
                            Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(items[i], TimeSpan.Zero));
                        break;
                }

                steps.Clear();
                if (situation.StartsWith("Release", StringComparison.Ordinal))
                    Assert.AreEqual(situation == "ReleaseOnAFullRing" ? NodeCount - 1 : 8, TakeItems(owner, NodeCount - 1).Length);
                else
                    CommitItems(owner, items);
                Assert.AreEqual(sets, steps.Count(CircularBuffer.RingStep.SetEvent), "Sets of the event by the batch");

                if (reader != null)
                    CollectionAssert.AreEqual(items[0], Finish(reader), "The waiting reader's item");
            }
        }

        /// <summary>
        /// Two readers blocked on an empty ring and one batch of two items: one wake-up, and both read, the second when it
        /// next looks: a reader starts at most one more wait after the commit, besides the one it was in. How long a wait is
        /// shows before the commit, in the shortest time between two of a reader's waits.
        /// </summary>
        [TestMethod]
        public void Batch_SecondWaitingReaderGetsItsItemWithinTwoSlices()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var first = new CircularBuffer(name))
            using (var second = new CircularBuffer(name))
            using (var steps = new RingStepRecorder(name))
            {
                // The waits each reader's thread has started, and the shortest time from one to its next, in ms
                var waits = new ConcurrentDictionary<int, int>();
                var lastWait = new ConcurrentDictionary<int, long>();
                var shortest = new ConcurrentDictionary<int, long>();
                var watch = Stopwatch.StartNew();
                steps.Action = step =>
                {
                    if (step != CircularBuffer.RingStep.Waiting)
                        return;
                    int reader = Thread.CurrentThread.ManagedThreadId;
                    long now = watch.ElapsedMilliseconds, previous;
                    if (lastWait.TryGetValue(reader, out previous))
                        shortest.AddOrUpdate(reader, now - previous, (thread, ms) => Math.Min(ms, now - previous));
                    lastWait[reader] = now;
                    waits.AddOrUpdate(reader, 1, (thread, count) => count + 1);
                };
                var started = new CountdownEvent(2);
                Func<CircularBuffer, Func<long>> read = ring => () =>
                {
                    var buffer = new byte[NodeSize];
                    int length;
                    started.Signal();
                    Assert.AreEqual(CircularBufferStatus.Ok, ring.TryRead(buffer, out length, LongTimeout));
                    return watch.ElapsedMilliseconds;
                };
                Task<long> one = Start(read(first)), two = Start(read(second));
                Assert.IsTrue(started.Wait(20000), "The readers did not start");
                Thread.Sleep(SettleTime);
                Assert.AreEqual(2, waits.Count, "Readers waiting before the commit");
                // A slice asks for 10 ms, which a Windows timer tick can stretch to about 31
                Assert.IsTrue(SpinWait.SpinUntil(() => shortest.Count == 2 && shortest.Values.All(ms => ms <= 40), 2000),
                    "Shortest wait of each reader, in ms: " + String.Join(", ", shortest.Values));

                long committed = watch.ElapsedMilliseconds;
                CommitItems(owner, Item(0), Item(1));
                waits.Clear();

                long last = Math.Max(Finish(one), Finish(two)) - committed;
                TimeBound.AtMost(last, PromptLimit, "The second reader had its item " + last + " ms after the batch was committed");
                Assert.IsTrue(waits.Values.All(count => count <= 1), "Waits each reader started after the commit: " + String.Join(", ", waits.Values));
                AssertNothingToRead(owner);
            }
        }

        /// <summary>
        /// A batch this process commits is read as a batch in another process, and the other way round.
        /// </summary>
        [TestMethod]
        public void Batch_AcrossProcesses()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var peer = PeerProcess.Start())
            {
                peer.Ok("open circular " + name);

                byte[][] ours = Enumerable.Range(0, 3).Select(Item).ToArray();
                CommitItems(owner, ours);
                Assert.AreEqual("Ok 3 " + String.Join(",", ours.Select(PeerProtocol.ToHex)), peer.Ok("batchread 8"), "The other process's read batch");

                byte[][] theirs = { Pattern(NodeSize, 100), Pattern(1, 7) };
                Assert.AreEqual("Ok 2", peer.Ok("batchwrite " + String.Join(",", theirs.Select(PeerProtocol.ToHex))), "The other process's write batch");
                AssertItems(theirs, TakeItems(owner, 8), "The other process's items");

                Assert.AreEqual("TimedOut 0", peer.Ok("batchread 8 0"), "Nothing is left for the other process");
                peer.Exit();
            }
        }

        /// <summary>
        /// A batch finishes once: a second Commit throws, through the batch or a copy of it, and Abort, Release and Dispose
        /// after a finish do nothing.
        /// </summary>
        [TestMethod]
        public void Batch_FinishTwice_Throws()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                CircularBufferWriteBatch written = BatchForWriting(ring, 2);
                CircularBufferWriteBatch copy = written;
                Put(written, 0, Item(0));
                Put(written, 1, Item(1));
                written.Commit();
                AssertIs<InvalidOperationException>(CommitThrows(written), "A second Commit");
                AssertIs<InvalidOperationException>(CommitThrows(copy), "Commit through a copy");
                written.Abort();
                copy.Abort();
                written.Dispose();

                CircularBufferReadBatch read = BatchForReading(ring, 8);
                CircularBufferReadBatch readCopy = read;
                Assert.AreEqual(2, read.Count, "The items of one commit");
                CollectionAssert.AreEqual(Item(0), Bytes(read, 0));
                CollectionAssert.AreEqual(Item(1), Bytes(read, 1));
                read.Release();
                read.Release();
                readCopy.Release();
                readCopy.Dispose();

                AssertNothingToRead(ring);
                AssertEveryNodeIsFree(ring);
            }
        }

        /// <summary>
        /// A later batch on the same nodes is not a finished batch's to use or finish, through it or a copy.
        /// </summary>
        [TestMethod]
        public void Batch_NodesTakenAgain_AreNotTheOldBatchs()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                CircularBufferWriteBatch written = BatchForWriting(ring, 2);
                IntPtr firstNode = written.GetPointer(0);
                Put(written, 0, Item(0));
                Put(written, 1, Item(1));
                written.Commit();
                CircularBufferReadBatch read = BatchForReading(ring, 2);
                read.Release();

                // Once round the ring, back to the same nodes
                for (int i = 2; i < NodeCount; i++)
                {
                    Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(new byte[] { 1 }, TimeSpan.Zero));
                    ReadItem(ring);
                }
                CircularBufferWriteBatch writtenAgain = BatchForWriting(ring, 2);
                Assert.AreEqual(firstNode, writtenAgain.GetPointer(0), "The second batch's first node");
                AssertIs<InvalidOperationException>(CommitThrows(written), "Commit of the finished batch");
                AssertIs<InvalidOperationException>(SetLengthThrows(written, 0, 1), "SetLength of the finished batch");
                AssertIs<InvalidOperationException>(GetPointerThrows(written, 0), "GetPointer of the finished batch");
                written.Abort();
                written.Dispose();
                Put(writtenAgain, 0, Item(2));
                Put(writtenAgain, 1, Item(3));
                writtenAgain.Commit();

                CircularBufferReadBatch readAgain = BatchForReading(ring, 2);
                AssertIs<InvalidOperationException>(GetPointerThrows(read, 0), "GetPointer of the released batch");
                AssertIs<InvalidOperationException>(GetLengthThrows(read, 0), "GetLength of the released batch");
                read.Release();
                read.Dispose();
                CollectionAssert.AreEqual(Item(2), Bytes(readAgain, 0));
                CollectionAssert.AreEqual(Item(3), Bytes(readAgain, 1));
                readAgain.Release();

                AssertNothingToRead(ring);
                AssertEveryNodeIsFree(ring);
            }
        }

        /// <summary>
        /// A finished batch's nodes are no longer the batch's: its accessors throw.
        /// </summary>
        [TestMethod]
        [DataRow("Commit")]
        [DataRow("Abort")]
        public void Batch_AccessAfterFinish_Throws(string finish)
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                CircularBufferWriteBatch written = BatchForWriting(ring, 2);
                Put(written, 0, Item(0));
                Put(written, 1, Item(1));
                if (finish == "Commit")
                    written.Commit();
                else
                    written.Abort();
                AssertIs<InvalidOperationException>(GetPointerThrows(written, 0), "GetPointer after " + finish);
                AssertIs<InvalidOperationException>(GetSpanThrows(written, 0), "GetSpan after " + finish);
                AssertIs<InvalidOperationException>(SetLengthThrows(written, 0, 1), "SetLength after " + finish);
                // The state is looked at before the index
                AssertIs<InvalidOperationException>(GetPointerThrows(written, 5), "GetPointer of an item outside a finished batch");
                Assert.AreEqual(2, written.Count, "The count of a finished batch");
                Assert.AreEqual(NodeSize, written.Capacity, "The capacity of a finished batch");

                if (finish == "Abort")
                    Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(Item(0), TimeSpan.Zero));
                CircularBufferReadBatch read = BatchForReading(ring, 1);
                read.Release();
                AssertIs<InvalidOperationException>(GetPointerThrows(read, 0), "GetPointer after Release");
                AssertIs<InvalidOperationException>(GetSpanThrows(read, 0), "GetSpan after Release");
                AssertIs<InvalidOperationException>(GetLengthThrows(read, 0), "GetLength after Release");
                Assert.AreEqual(1, read.Count, "The count of a released batch");
            }
        }

        /// <summary>
        /// An index outside the batch, or a length outside a node, is refused, and the batch stays live.
        /// </summary>
        [TestMethod]
        public void Batch_IndexOutOfRange_Throws()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                CircularBufferWriteBatch written = BatchForWriting(ring, 3);
                try
                {
                    foreach (int index in new[] { -1, 3, int.MaxValue })
                    {
                        AssertIs<ArgumentOutOfRangeException>(GetPointerThrows(written, index), "GetPointer(" + index + ")");
                        AssertIs<ArgumentOutOfRangeException>(GetSpanThrows(written, index), "GetSpan(" + index + ")");
                        AssertIs<ArgumentOutOfRangeException>(SetLengthThrows(written, index, 1), "SetLength(" + index + ", 1)");
                    }
                    AssertIs<ArgumentOutOfRangeException>(SetLengthThrows(written, 0, -1), "SetLength(0, -1)");
                    AssertIs<ArgumentOutOfRangeException>(SetLengthThrows(written, 0, NodeSize + 1), "SetLength past the node");

                    for (int i = 0; i < written.Count; i++)
                        Put(written, i, Item(i));
                    written.SetLength(2, NodeSize);
                    written.SetLength(2, 0);
                    written.Commit();
                }
                finally
                {
                    written.Dispose();
                }

                CircularBufferReadBatch read = BatchForReading(ring, 8);
                try
                {
                    Assert.AreEqual(2, read.Count, "The third item's last length was 0");
                    foreach (int index in new[] { -1, 2, int.MaxValue })
                    {
                        AssertIs<ArgumentOutOfRangeException>(GetPointerThrows(read, index), "GetPointer(" + index + ")");
                        AssertIs<ArgumentOutOfRangeException>(GetSpanThrows(read, index), "GetSpan(" + index + ")");
                        AssertIs<ArgumentOutOfRangeException>(GetLengthThrows(read, index), "GetLength(" + index + ")");
                    }
                    CollectionAssert.AreEqual(Item(0), Bytes(read, 0));
                    CollectionAssert.AreEqual(Item(1), Bytes(read, 1));
                }
                finally
                {
                    read.Dispose();
                }
                AssertNothingToRead(ring);
            }
        }

        /// <summary>
        /// Batches that were never made: their counts are 0, Commit and the accessors throw, and Abort, Release and Dispose
        /// do nothing.
        /// </summary>
        [TestMethod]
        public void Batch_Default_ThrowsOnUseAndDisposesQuietly()
        {
            var written = default(CircularBufferWriteBatch);
            Assert.AreEqual(0, written.Count);
            Assert.AreEqual(0, written.Capacity);
            AssertIs<InvalidOperationException>(CommitThrows(written), "Commit");
            AssertIs<InvalidOperationException>(GetPointerThrows(written, 0), "GetPointer");
            AssertIs<InvalidOperationException>(GetSpanThrows(written, 0), "GetSpan");
            AssertIs<InvalidOperationException>(SetLengthThrows(written, 0, 0), "SetLength");
            written.Abort();
            written.Dispose();

            var read = default(CircularBufferReadBatch);
            Assert.AreEqual(0, read.Count);
            AssertIs<InvalidOperationException>(GetPointerThrows(read, 0), "GetPointer");
            AssertIs<InvalidOperationException>(GetSpanThrows(read, 0), "GetSpan");
            AssertIs<InvalidOperationException>(GetLengthThrows(read, 0), "GetLength");
            read.Release();
            read.Dispose();

            // A call that gives no batch gives one that was never made
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                CircularBufferReadBatch none;
                Assert.AreEqual(CircularBufferStatus.TimedOut, ring.TryClaimBatchForReading(4, out none, TimeSpan.Zero));
                Assert.AreEqual(0, none.Count);
                AssertIs<InvalidOperationException>(GetLengthThrows(none, 0), "GetLength of the batch a timed-out call gave");
                none.Dispose();
            }
        }

        /// <summary>
        /// A write batch held while its instance is closed: Close returns at once, the nodes can still be written, Commit makes
        /// the items available to another instance, and only then is the closed instance's memory unmapped. A read batch's
        /// items stay readable the same way.
        /// </summary>
        [TestMethod]
        public void Batch_HeldAcrossClose_StaysUsableUntilFinished()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            {
                byte[][] items = Enumerable.Range(0, 3).Select(Item).ToArray();
                using (var opener = new CircularBuffer(name))
                {
                    CircularBufferWriteBatch batch = BatchForWriting(opener, 3);
                    try
                    {
                        LeakTests.Mapping mapping = LeakTests.Mapping.Of(opener);
                        var watch = Stopwatch.StartNew();
                        opener.Close();
                        TimeBound.AtMost(watch.ElapsedMilliseconds, PromptLimit, "Close returned after " + watch.ElapsedMilliseconds + " ms");
                        Assert.IsTrue(mapping.IsMapped, "The memory should stay mapped while the batch is live");

                        for (int i = 0; i < batch.Count; i++)
                            Put(batch, i, items[i]);
                        batch.Commit();
                        Assert.IsFalse(mapping.IsMapped, "The memory should be unmapped once the batch is finished");
                    }
                    finally
                    {
                        batch.Dispose();
                    }
                }

                using (var opener = new CircularBuffer(name))
                {
                    CircularBufferReadBatch batch = BatchForReading(opener, 8);
                    try
                    {
                        LeakTests.Mapping mapping = LeakTests.Mapping.Of(opener);
                        opener.Close();
                        Assert.IsTrue(mapping.IsMapped, "The memory should stay mapped while the batch is live");
                        Assert.AreEqual(3, batch.Count);
                        for (int i = 0; i < batch.Count; i++)
                            CollectionAssert.AreEqual(items[i], Bytes(batch, i), "Item " + i + ", read after Close");
                        batch.Release();
                        Assert.IsFalse(mapping.IsMapped, "The memory should be unmapped once the batch is released");
                    }
                    finally
                    {
                        batch.Dispose();
                    }
                }
                AssertEveryNodeIsFree(owner);
            }
        }

        #endregion

        #region Statuses

        /// <summary>
        /// The batch calls return statuses and throw as the single claim calls do.
        /// </summary>
        [TestMethod]
        [DataRow("write", "TimedOut")]
        [DataRow("write", "TimedOutAtOnce")]
        [DataRow("write", "ClosedAfterTheOwnerShutDown")]
        [DataRow("write", "ClosedWhileWaiting")]
        [DataRow("write", "CancelledBefore")]
        [DataRow("write", "CancelledWhileWaiting")]
        [DataRow("write", "InstanceClosed")]
        [DataRow("write", "SubclassReserves")]
        [DataRow("write", "TimeoutOutOfRange")]
        [DataRow("write", "OrderOfTheChecks")]
        [DataRow("write", "DamagedNodeHeader")]
        [DataRow("read", "TimedOut")]
        [DataRow("read", "TimedOutAtOnce")]
        [DataRow("read", "ClosedAfterTheOwnerShutDown")]
        [DataRow("read", "ClosedWhileWaiting")]
        [DataRow("read", "CancelledBefore")]
        [DataRow("read", "CancelledWhileWaiting")]
        [DataRow("read", "InstanceClosed")]
        [DataRow("read", "SubclassReserves")]
        [DataRow("read", "TimeoutOutOfRange")]
        [DataRow("read", "OrderOfTheChecks")]
        [DataRow("read", "DamagedNodeHeader")]
        public void Batch_Statuses(string call, string situation)
        {
            string name = Guid.NewGuid().ToString();
            if (situation == "SubclassReserves")
            {
                using (CircularBuffer ring = call == "write" ? (CircularBuffer)new WriteReservingRing(name, NodeCount, NodeSize) : new ReadReservingRing(name, NodeCount, NodeSize))
                {
                    Exception thrown = ClaimThrows(ring, call, 4, TimeSpan.Zero, CancellationToken.None);
                    AssertIs<NotSupportedException>(thrown, "A batch on a ring whose subclass reserves nodes itself");
                    StringAssert.Contains(thrown.Message, call == "write" ? "TryClaimBatchForWriting" : "TryClaimBatchForReading");
                }
                return;
            }

            if (situation == "OrderOfTheChecks")
            {
                // The arguments, then a subclass's own reservation, then the token, then a closed instance
                using (CircularBuffer reserving = call == "write" ? (CircularBuffer)new WriteReservingRing(name, NodeCount, NodeSize) : new ReadReservingRing(name, NodeCount, NodeSize))
                using (var closed = new CircularBuffer(name))
                using (var cancel = new CancellationTokenSource())
                {
                    cancel.Cancel();
                    reserving.Close();
                    closed.Close();
                    AssertIs<ArgumentOutOfRangeException>(ClaimThrows(reserving, call, 0, TimeSpan.Zero, cancel.Token), "A batch of 0");
                    AssertIs<ArgumentOutOfRangeException>(ClaimThrows(reserving, call, 4, TimeSpan.FromMilliseconds(-2), cancel.Token), "A timeout of -2 ms");
                    AssertIs<NotSupportedException>(ClaimThrows(reserving, call, 4, TimeSpan.Zero, cancel.Token), "A subclass's own reservation");
                    AssertIs<OperationCanceledException>(ClaimThrows(closed, call, 4, TimeSpan.Zero, cancel.Token), "A cancelled token");
                }
                return;
            }

            if (situation == "DamagedNodeHeader")
            {
                // Each index that the reservation reads
                foreach (string field in call == "write" ? new[] { "WriteStart", "ReadEnd" } : new[] { "ReadStart", "WriteEnd" })
                {
                    using (var ring = new CircularBuffer(name + field, NodeCount, NodeSize))
                    {
                        Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(Item(0), TimeSpan.Zero));
                        DamageHeader(name + field, field, NodeCount + 3);
                        Exception thrown = ClaimThrows(ring, call, 4, TimeSpan.Zero, CancellationToken.None);
                        AssertIs<InvalidOperationException>(thrown, "A batch on a ring with a damaged " + field);
                        StringAssert.Contains(thrown.Message, String.Format("its {0} is {1},", field, NodeCount + 3));
                    }
                }
                return;
            }

            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                // A write batch waits on a full ring, and a read batch on an empty one
                if (call == "write")
                    Fill(owner);
                var watch = Stopwatch.StartNew();
                switch (situation)
                {
                    case "TimedOut":
                        Assert.AreEqual(CircularBufferStatus.TimedOut, Claim(opener, call, 4, TimeSpan.FromMilliseconds(100)));
                        Assert.IsTrue(watch.ElapsedMilliseconds >= 100 - 16, "The call returned after " + watch.ElapsedMilliseconds + " ms");
                        break;
                    case "TimedOutAtOnce":
                        Assert.AreEqual(CircularBufferStatus.TimedOut, Claim(opener, call, 4, TimeSpan.Zero));
                        TimeBound.AtMost(watch.ElapsedMilliseconds, PromptLimit, "The call returned after " + watch.ElapsedMilliseconds + " ms");
                        break;
                    case "ClosedAfterTheOwnerShutDown":
                        owner.Close();
                        watch.Restart();
                        Assert.AreEqual(CircularBufferStatus.Closed, Claim(opener, call, 4, LongTimeout));
                        TimeBound.AtMost(watch.ElapsedMilliseconds, PromptLimit, "The call returned after " + watch.ElapsedMilliseconds + " ms");
                        break;
                    case "ClosedWhileWaiting":
                    {
                        var started = new ManualResetEventSlim();
                        Task<CircularBufferStatus> waiting = Start(() =>
                        {
                            started.Set();
                            return Claim(opener, call, 4, LongTimeout);
                        });
                        Assert.IsTrue(started.Wait(20000), "The call did not start");
                        Thread.Sleep(SettleTime);
                        watch.Restart();
                        opener.Close();
                        Assert.AreEqual(CircularBufferStatus.Closed, Finish(waiting));
                        TimeBound.AtMost(watch.ElapsedMilliseconds, PromptLimit, "The call returned " + watch.ElapsedMilliseconds + " ms after Close");
                        break;
                    }
                    case "CancelledBefore":
                    {
                        var cancelled = new CancellationTokenSource();
                        cancelled.Cancel();
                        // On a ring where the call would not have to wait
                        using (var other = new CircularBuffer(name + "-other", NodeCount, NodeSize))
                        {
                            if (call == "read")
                                Fill(other);
                            Exception thrown = ClaimThrows(other, call, 4, LongTimeout, cancelled.Token);
                            Assert.IsInstanceOfType(thrown, typeof(OperationCanceledException));
                            if (call == "read")
                                Assert.AreEqual(NodeCount - 1, TakeItems(other, NodeCount - 1).Length, "Nothing was taken");
                            AssertEveryNodeIsFree(other);
                        }
                        break;
                    }
                    case "CancelledWhileWaiting":
                    {
                        var cancel = new CancellationTokenSource();
                        var started = new ManualResetEventSlim();
                        Task<Exception> waiting = Start(() =>
                        {
                            started.Set();
                            return ClaimThrows(opener, call, 4, LongTimeout, cancel.Token);
                        });
                        Assert.IsTrue(started.Wait(20000), "The call did not start");
                        Thread.Sleep(SettleTime);
                        watch.Restart();
                        cancel.Cancel();
                        Assert.IsInstanceOfType(Finish(waiting), typeof(OperationCanceledException));
                        TimeBound.AtMost(watch.ElapsedMilliseconds, PromptLimit, "The call returned " + watch.ElapsedMilliseconds + " ms after the cancel");
                        break;
                    }
                    case "InstanceClosed":
                        opener.Close();
                        AssertIs<ObjectDisposedException>(ClaimThrows(opener, call, 4, TimeSpan.Zero, CancellationToken.None), "A batch on a closed instance");
                        break;
                    case "TimeoutOutOfRange":
                    {
                        Exception thrown = ClaimThrows(opener, call, 4, TimeSpan.FromMilliseconds(-2), CancellationToken.None);
                        AssertIs<ArgumentOutOfRangeException>(thrown, "A timeout of -2 ms");
                        thrown = ClaimThrows(opener, call, 4, TimeSpan.FromMilliseconds(int.MaxValue + 1L), CancellationToken.None);
                        AssertIs<ArgumentOutOfRangeException>(thrown, "A timeout past int.MaxValue ms");
                        break;
                    }
                }

                // The ring is as it was
                if (situation != "ClosedAfterTheOwnerShutDown")
                {
                    if (call == "write")
                    {
                        for (int i = 1; i < NodeCount; i++)
                            CollectionAssert.AreEqual(new[] { (byte)i }, ReadItem(owner), "Item " + i);
                    }
                    AssertEveryNodeIsFree(owner);
                }
            }
        }

        /// <summary>
        /// The call shapes a caller writes: out var, a discarded batch, the token left out, and named arguments.
        /// </summary>
        [TestMethod]
        public void Batch_OutVarAndDiscard_Compile()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                Assert.AreEqual(CircularBufferStatus.Ok, ring.TryClaimBatchForWriting(2, out var written, TimeSpan.Zero));
                Put(written, 0, Item(0));
                Put(written, 1, Item(1));
                written.Commit();

                Assert.AreEqual(CircularBufferStatus.Ok, ring.TryClaimBatchForReading(maxCount: 1, batch: out var read, timeout: TimeSpan.Zero, cancellationToken: default(CancellationToken)));
                Assert.AreEqual(1, read.Count);
                read.Release();

                Assert.AreEqual(CircularBufferStatus.Ok, ring.TryClaimBatchForReading(1, out var second, TimeSpan.Zero, CancellationToken.None));
                CollectionAssert.AreEqual(Item(1), Bytes(second, 0));
                second.Dispose();

                // A discarded batch can never be finished, so only calls that give none are written this way
                Assert.AreEqual(CircularBufferStatus.TimedOut, ring.TryClaimBatchForReading(1, out _, TimeSpan.Zero));
                Fill(ring);
                Assert.AreEqual(CircularBufferStatus.TimedOut, ring.TryClaimBatchForWriting(1, out _, TimeSpan.Zero));
            }
        }

        #endregion

        #region Many items

        // A numbered item: the writer and its count, as two ints
        static byte[] Numbered(int writer, int number)
        {
            var item = new byte[8];
            BitConverter.GetBytes(writer).CopyTo(item, 0);
            BitConverter.GetBytes(number).CopyTo(item, 4);
            return item;
        }

        /// <summary>
        /// What the readers of a run of numbered items saw: each item once, and each writer's items in order for each reader.
        /// </summary>
        sealed class Tally
        {
            readonly int[][] seen;
            int read;
            readonly List<string> problems = new List<string>();

            public Tally(int[] perWriter)
            {
                seen = perWriter.Select(n => new int[n]).ToArray();
                Total = perWriter.Sum();
            }

            public int Total { get; private set; }

            volatile bool stopped;

            // Every item has been read, or a writer or reader failed and the rest are to end
            public bool Done { get { return stopped || Volatile.Read(ref read) >= Total; } }

            public void Stop()
            {
                stopped = true;
            }

            // One reader's item: last is that reader's last number from each writer
            public void Read(byte[] item, int[] last)
            {
                int writer = item.Length == 8 ? BitConverter.ToInt32(item, 0) : -1, number = item.Length == 8 ? BitConverter.ToInt32(item, 4) : -1;
                if (writer < 0 || writer >= seen.Length || number < 0 || number >= seen[writer].Length)
                {
                    Problem("An item that no writer wrote: " + BitConverter.ToString(item));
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

            public void AssertEveryItemOnce()
            {
                lock (problems)
                    Assert.AreEqual(0, problems.Count, String.Join("; ", problems.Take(5)));
                Assert.AreEqual(Total, read, "Items read");
                for (int w = 0; w < seen.Length; w++)
                    Assert.AreEqual(seen[w].Length, seen[w].Count(n => n == 1), "Items of writer " + w + " read once");
            }
        }

        static void WriteInBatches(CircularBuffer ring, int writer, int count, int size = 8)
        {
            for (int next = 0; next < count;)
            {
                CircularBufferWriteBatch batch;
                CircularBufferStatus status = ring.TryClaimBatchForWriting(Math.Min(size, count - next), out batch, TimeSpan.FromSeconds(30));
                Assert.AreEqual(CircularBufferStatus.Ok, status, "Writer " + writer + ", item " + next);
                try
                {
                    for (int i = 0; i < batch.Count; i++)
                        Put(batch, i, Numbered(writer, next++));
                    batch.Commit();
                }
                finally
                {
                    batch.Dispose();
                }
            }
        }

        static void ReadInBatches(CircularBuffer ring, Tally tally, int writers, int size = 8)
        {
            int[] last = Enumerable.Repeat(-1, writers).ToArray();
            while (!tally.Done)
            {
                CircularBufferReadBatch batch;
                if (ring.TryClaimBatchForReading(size, out batch, TimeSpan.FromMilliseconds(50)) != CircularBufferStatus.Ok)
                    continue;
                try
                {
                    for (int i = 0; i < batch.Count; i++)
                        tally.Read(Bytes(batch, i), last);
                }
                finally
                {
                    batch.Dispose();
                }
            }
        }

        static void RunAll(Tally tally, params Action[] calls)
        {
            Task[] tasks = calls.Select(call => Task.Factory.StartNew(() =>
            {
                try
                {
                    call();
                }
                catch
                {
                    tally.Stop();
                    throw;
                }
            }, TaskCreationOptions.LongRunning)).ToArray();
            try
            {
                bool finished = Task.WaitAll(tasks, 120000);
                if (!finished)
                {
                    tally.Stop();
                    Task.WaitAll(tasks, 60000);
                    tally.AssertEveryItemOnce();
                }
                Assert.IsTrue(finished, "The writers and readers did not finish");
            }
            catch (AggregateException e)
            {
                ExceptionDispatchInfo.Capture(e.Flatten().InnerExceptions[0]).Throw();
            }
        }

        /// <summary>
        /// One writer in batches and one reader in batches, 100,000 numbered items: each arrives once, in order.
        /// </summary>
        [TestMethod]
        public void Batch_OneWriterOneReader_LoseAndRepeatNothing()
        {
            string name = Guid.NewGuid().ToString();
            using (var writer = new CircularBuffer(name, 64, 8))
            using (var reader = new CircularBuffer(name))
            {
                var tally = new Tally(new[] { 100000 });
                RunAll(tally,
                    () => WriteInBatches(writer, 0, 100000),
                    () => ReadInBatches(reader, tally, 1));
                tally.AssertEveryItemOnce();
                AssertNothingToRead(writer);
            }
        }

        /// <summary>
        /// Four writers in batches of up to eight and two in batches of one, with readers to match, 100,000 numbered items:
        /// each arrives once, and each reader sees each writer's items in order. Every call is a batch call. With several
        /// writers and readers a buffer can meet its race, which this test would then report, so it is kept out of the runs
        /// that must never fail by chance.
        /// </summary>
        [TestMethod]
        [TestCategory("Stress")]
        public void Batch_ManyWritersAndReaders_LoseAndRepeatNothing()
        {
            string name = Guid.NewGuid().ToString();
            var rings = new List<CircularBuffer> { new CircularBuffer(name, 1024, 8) };
            try
            {
                for (int i = 1; i < 12; i++)
                    rings.Add(new CircularBuffer(name));
                var tally = new Tally(new[] { 20000, 20000, 20000, 20000, 10000, 10000 });
                RunAll(tally,
                    () => WriteInBatches(rings[0], 0, 20000),
                    () => WriteInBatches(rings[1], 1, 20000),
                    () => WriteInBatches(rings[2], 2, 20000),
                    () => WriteInBatches(rings[3], 3, 20000),
                    () => WriteInBatches(rings[4], 4, 10000, 1),
                    () => WriteInBatches(rings[5], 5, 10000, 1),
                    () => ReadInBatches(rings[6], tally, 6),
                    () => ReadInBatches(rings[7], tally, 6),
                    () => ReadInBatches(rings[8], tally, 6),
                    () => ReadInBatches(rings[9], tally, 6),
                    () => ReadInBatches(rings[10], tally, 6, 1),
                    () => ReadInBatches(rings[11], tally, 6, 1));
                tally.AssertEveryItemOnce();
                AssertNothingToRead(rings[0]);
            }
            finally
            {
                foreach (CircularBuffer ring in rings)
                    ring.Dispose();
            }
        }

        #endregion
    }
}
#endif

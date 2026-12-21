#if !LIBRARY_NET35
using System;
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
    /// <see cref="CircularBuffer"/>'s claims: a node claimed for writing is written in place and committed or aborted, an item
    /// claimed for reading is read in place and released, a claim keeps the buffer's memory mapped until it is finished, and it
    /// finishes once, however often it is copied. Not against the .NET Framework 3.5 build, which has no claims. The claims
    /// are finished in try and finally blocks, as a caller on C# 7.3 writes them.
    /// </summary>
    [TestClass]
    public class RingClaimTests
    {
        const int NodeCount = 4;
        const int NodeSize = 32;
        // A 100 ms call returns no sooner than its timeout, less a tick of the Windows timer (about 15.6 ms)
        const int TimedLower = 100 - 16;
        // How soon a call returns that has nothing to wait for, or whose wait is ended from outside
        const int PromptLimit = 250;

        static readonly TimeSpan LongTimeout = TimeSpan.FromSeconds(5);
        static readonly TimeSpan Infinite = TimeSpan.FromMilliseconds(-1);

        // Rings whose subclass reserves nodes itself
#pragma warning disable CS0618, CS0672 // Node and the members that use it are obsolete, and tested until 3.0 removes them
        internal unsafe class WriteReservingRing : CircularBuffer
        {
            public int Reservations;

            public WriteReservingRing(string name, int nodeCount, int nodeBufferSize) : base(name, nodeCount, nodeBufferSize) { }

            protected override Node* GetNodeForWriting(int timeout)
            {
                Reservations++;
                return base.GetNodeForWriting(timeout);
            }
        }
#pragma warning restore CS0618, CS0672

#pragma warning disable CS0618, CS0672 // Node and the members that use it are obsolete, and tested until 3.0 removes them
        internal unsafe class ReadReservingRing : CircularBuffer
        {
            public int Reservations;

            public ReadReservingRing(string name, int nodeCount, int nodeBufferSize) : base(name, nodeCount, nodeBufferSize) { }

            protected override Node* GetNodeForReading(int timeout)
            {
                Reservations++;
                return base.GetNodeForReading(timeout);
            }
        }
#pragma warning restore CS0618, CS0672

        // A ring that can be opened again after Close
        class ReopenableRing : CircularBuffer
        {
            public ReopenableRing(string name, int nodeCount, int nodeBufferSize) : base(name, nodeCount, nodeBufferSize) { }

            public bool Reopen()
            {
                return Open();
            }
        }

        #region Helpers

        internal static byte[] Pattern(int length, byte first)
        {
            return Enumerable.Range(0, length).Select(i => (byte)(first + i)).ToArray();
        }

        static CircularBufferWriteClaim ClaimForWriting(CircularBuffer ring)
        {
            CircularBufferWriteClaim claim;
            Assert.AreEqual(CircularBufferStatus.Ok, ring.TryClaimForWriting(out claim, TimeSpan.Zero), "TryClaimForWriting");
            return claim;
        }

        static CircularBufferReadClaim ClaimForReading(CircularBuffer ring)
        {
            CircularBufferReadClaim claim;
            Assert.AreEqual(CircularBufferStatus.Ok, ring.TryClaimForReading(out claim, TimeSpan.Zero), "TryClaimForReading");
            return claim;
        }

        // Writes an item through a claim: the bytes copied into the node, then committed
        static void CommitItem(CircularBuffer ring, byte[] item)
        {
            CircularBufferWriteClaim claim = ClaimForWriting(ring);
            try
            {
                Marshal.Copy(item, 0, claim.Pointer, item.Length);
                claim.Commit(item.Length);
            }
            finally
            {
                claim.Dispose();
            }
        }

        static byte[] Bytes(CircularBufferReadClaim claim)
        {
            var bytes = new byte[claim.Length];
            Marshal.Copy(claim.Pointer, bytes, 0, bytes.Length);
            return bytes;
        }

        // Reads the next item with TryRead, which must be there
        internal static byte[] ReadItem(CircularBuffer ring)
        {
            var buffer = new byte[ring.NodeBufferSize];
            int length;
            Assert.AreEqual(CircularBufferStatus.Ok, ring.TryRead(buffer, out length, TimeSpan.Zero), "TryRead");
            Array.Resize(ref buffer, length);
            return buffer;
        }

        internal static void AssertNothingToRead(CircularBuffer ring)
        {
            int length;
            Assert.AreEqual(CircularBufferStatus.TimedOut, ring.TryRead(new byte[ring.NodeBufferSize], out length, TimeSpan.Zero), "The ring should hold nothing to read");
        }

        // Every node but the one that always stays free can be written, and read back: no node is still held
        internal static void AssertEveryNodeIsFree(CircularBuffer ring)
        {
            for (byte i = 1; i < ring.NodeCount; i++)
                Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(new[] { i }, TimeSpan.Zero), "Writing item " + i + " of a ring with every node free");
            Assert.AreEqual(CircularBufferStatus.TimedOut, ring.TryWrite(new byte[] { 0 }, TimeSpan.Zero), "The ring should be full");
            for (byte i = 1; i < ring.NodeCount; i++)
                CollectionAssert.AreEqual(new[] { i }, ReadItem(ring), "Item " + i);
            AssertNothingToRead(ring);
        }

        // Fills the ring with items of one byte, 1 to NodeCount - 1
        internal static void Fill(CircularBuffer ring)
        {
            for (byte i = 1; i < ring.NodeCount; i++)
                Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(new[] { i }, TimeSpan.Zero), "Filling the ring, item " + i);
        }

        static void AssertHoldsTheItemsItWasFilledWith(CircularBuffer ring)
        {
            for (byte i = 1; i < ring.NodeCount; i++)
                CollectionAssert.AreEqual(new[] { i }, ReadItem(ring), "Item " + i);
            AssertNothingToRead(ring);
        }

        static void AssertCommitThrows<TException>(CircularBufferWriteClaim claim, int length, string what)
            where TException : Exception
        {
            try
            {
                claim.Commit(length);
            }
            catch (TException e)
            {
                Assert.AreEqual(typeof(TException), e.GetType(), what);
                return;
            }
            Assert.Fail(what + ": Commit(" + length + ") did not throw " + typeof(TException).Name);
        }

        static void AssertPointerThrows(CircularBufferWriteClaim claim, string what)
        {
            try
            {
                IntPtr pointer = claim.Pointer;
            }
            catch (InvalidOperationException e)
            {
                Assert.AreEqual(typeof(InvalidOperationException), e.GetType(), what);
                AssertSpanThrows(claim, what);
                return;
            }
            Assert.Fail(what + ": Pointer did not throw");
        }

        static void AssertPointerThrows(CircularBufferReadClaim claim, string what)
        {
            try
            {
                IntPtr pointer = claim.Pointer;
            }
            catch (InvalidOperationException e)
            {
                Assert.AreEqual(typeof(InvalidOperationException), e.GetType(), what);
                AssertSpanThrows(claim, what);
                return;
            }
            Assert.Fail(what + ": Pointer did not throw");
        }

        static void AssertSpanThrows(CircularBufferWriteClaim claim, string what)
        {
#if LIBRARY_SPANS
            try
            {
                int length = claim.Span.Length;
            }
            catch (InvalidOperationException e)
            {
                Assert.AreEqual(typeof(InvalidOperationException), e.GetType(), what);
                return;
            }
            Assert.Fail(what + ": Span did not throw");
#endif
        }

        static void AssertSpanThrows(CircularBufferReadClaim claim, string what)
        {
#if LIBRARY_SPANS
            try
            {
                int length = claim.Span.Length;
            }
            catch (InvalidOperationException e)
            {
                Assert.AreEqual(typeof(InvalidOperationException), e.GetType(), what);
                return;
            }
            Assert.Fail(what + ": Span did not throw");
#endif
        }

        // Runs a call on a thread of its own
        internal static Task<T> Start<T>(Func<T> call)
        {
            return Task.Factory.StartNew(call, TaskCreationOptions.LongRunning);
        }

        // The call's result, or the exception it threw, as the call threw it
        internal static T Finish<T>(Task<T> call)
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

        #region Writing

        /// <summary>
        /// An item committed through a claim is read back intact by TryRead, by today's Read, and by a read claim.
        /// </summary>
        [TestMethod]
        [DataRow("TryRead")]
        [DataRow("Read")]
        [DataRow("claim")]
#if LIBRARY_SPANS
        [DataRow("Span")]
#endif
        public void WriteClaim_Commit_ItemIsReadBack(string reader)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                byte[] item = Pattern(5, 40);
                CircularBufferWriteClaim claim = ClaimForWriting(owner);
                try
                {
#if LIBRARY_SPANS
                    if (reader == "Span")
                        item.CopyTo(claim.Span);
                    else
#endif
                        Marshal.Copy(item, 0, claim.Pointer, item.Length);
                    claim.Commit(item.Length);
                }
                finally
                {
                    claim.Dispose();
                }

                byte[] read;
                switch (reader)
                {
                    case "TryRead":
                        read = ReadItem(opener);
                        break;
                    case "Read":
                        read = new byte[NodeSize];
                        Array.Resize(ref read, opener.Read(read, timeout: 0));
                        break;
                    default:
                        CircularBufferReadClaim taken = ClaimForReading(opener);
                        try
                        {
                            Assert.AreEqual(item.Length, taken.Length, "Length");
#if LIBRARY_SPANS
                            read = reader == "Span" ? taken.Span.ToArray() : Bytes(taken);
#else
                            read = Bytes(taken);
#endif
                        }
                        finally
                        {
                            taken.Dispose();
                        }
                        break;
                }

                CollectionAssert.AreEqual(item, read);
                AssertNothingToRead(opener);
                AssertEveryNodeIsFree(owner);
            }
        }

        [TestMethod]
        [DataRow(1)]
        [DataRow(7)]
        [DataRow(4096)]
        public void WriteClaim_Capacity_IsNodeBufferSize(int nodeSize)
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, nodeSize))
            {
                CircularBufferWriteClaim claim = ClaimForWriting(ring);
                try
                {
                    Assert.AreEqual(nodeSize, claim.Capacity, "Capacity");
                    Assert.AreEqual(nodeSize, ring.NodeBufferSize);
#if LIBRARY_SPANS
                    Assert.AreEqual(nodeSize, claim.Span.Length, "Span.Length");
#endif
                    // The whole node can be written and committed
                    byte[] item = Pattern(nodeSize, 3);
                    Marshal.Copy(item, 0, claim.Pointer, item.Length);
                    claim.Commit(nodeSize);
                    CollectionAssert.AreEqual(item, ReadItem(ring));
                }
                finally
                {
                    claim.Dispose();
                }
            }
        }

        /// <summary>
        /// An item this process commits is read by a claim, by TryRead and by Read in another process, and one a claim in the
        /// other process commits is read by a claim here.
        /// </summary>
        [TestMethod]
        public void WriteClaim_AcrossProcesses_ItemIsReadBack()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var peer = PeerProcess.Start())
            {
                peer.Ok("open circular " + name);

                byte[] ours = Pattern(12, 1);
                CommitItem(owner, ours);
                Assert.AreEqual("Ok " + ours.Length + " " + PeerProtocol.ToHex(ours), peer.Ok("claimread"), "The other process's read claim");
                CommitItem(owner, ours);
                Assert.AreEqual("Ok " + ours.Length + " " + PeerProtocol.ToHex(ours), peer.Ok("tryread " + NodeSize), "The other process's TryRead");
                CommitItem(owner, ours);
                Assert.AreEqual(PeerProtocol.ToHex(ours), peer.Ok("read " + NodeSize), "The other process's Read");

                byte[] theirs = Pattern(NodeSize, 100);
                Assert.AreEqual("Ok", peer.Ok("claimwrite " + PeerProtocol.ToHex(theirs)), "The other process's write claim");
                CircularBufferReadClaim claim = ClaimForReading(owner);
                try
                {
                    CollectionAssert.AreEqual(theirs, Bytes(claim));
                }
                finally
                {
                    claim.Dispose();
                }

                Assert.AreEqual("TimedOut 0", peer.Ok("claimread 0"), "Nothing is left for the other process");
                peer.Exit();
            }
        }

        [TestMethod]
        public void WriteClaim_Abort_LeavesAnEmptyItemThatReadersSkip()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                CircularBufferWriteClaim aborted = ClaimForWriting(ring);
                Marshal.Copy(Pattern(8, 1), 0, aborted.Pointer, 8);
                aborted.Abort();

                byte[] item = Pattern(6, 50);
                CommitItem(ring, item);

                CollectionAssert.AreEqual(item, ReadItem(ring), "The next read should skip the aborted node");
                AssertNothingToRead(ring);
                AssertEveryNodeIsFree(ring);
            }
        }

        [TestMethod]
        public void WriteClaim_DisposeWithoutCommit_Aborts()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                CircularBufferWriteClaim claim = ClaimForWriting(ring);
                try
                {
                    Marshal.Copy(Pattern(8, 1), 0, claim.Pointer, 8);
                }
                finally
                {
                    claim.Dispose();
                }
                AssertPointerThrows(claim, "After Dispose");

                byte[] item = Pattern(6, 50);
                CommitItem(ring, item);

                CollectionAssert.AreEqual(item, ReadItem(ring), "The next read should skip the disposed claim's node");
                AssertNothingToRead(ring);
                AssertEveryNodeIsFree(ring);
            }
        }

        [TestMethod]
        public void WriteClaim_CommitZero_IsAnEmptyItem()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                CircularBufferWriteClaim empty = ClaimForWriting(ring);
                empty.Commit(0);
                AssertNothingToRead(ring);

                byte[] item = Pattern(6, 50);
                CommitItem(ring, item);
                CollectionAssert.AreEqual(item, ReadItem(ring), "The next read should skip the empty item");
                AssertEveryNodeIsFree(ring);
            }
        }

        [TestMethod]
        public void WriteClaim_CommitOutOfRange_ThrowsAndStaysLive()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                CircularBufferWriteClaim claim = ClaimForWriting(ring);
                try
                {
                    AssertCommitThrows<ArgumentOutOfRangeException>(claim, -1, "A negative length");
                    AssertCommitThrows<ArgumentOutOfRangeException>(claim, claim.Capacity + 1, "A length over the capacity");
                    AssertNothingToRead(ring);

                    Marshal.WriteByte(claim.Pointer, 77);
                    claim.Commit(1);
                }
                finally
                {
                    claim.Dispose();
                }

                CollectionAssert.AreEqual(new byte[] { 77 }, ReadItem(ring));
                AssertEveryNodeIsFree(ring);
            }
        }

        #endregion

        #region Reading

        [TestMethod]
        [DataRow(1)]
        [DataRow(5)]
        [DataRow(NodeSize)]
        public void ReadClaim_Length_IsTheItemsBytes(int length)
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                byte[] item = Pattern(length, 9);
                Assert.AreEqual(length, ring.Write(item, timeout: 0));

                CircularBufferReadClaim claim = ClaimForReading(ring);
                try
                {
                    Assert.AreEqual(length, claim.Length, "Length");
                    CollectionAssert.AreEqual(item, Bytes(claim));
#if LIBRARY_SPANS
                    Assert.AreEqual(length, claim.Span.Length, "Span.Length");
                    CollectionAssert.AreEqual(item, claim.Span.ToArray(), "Span");
#endif
                }
                finally
                {
                    claim.Dispose();
                }
                AssertNothingToRead(ring);
            }
        }

        [TestMethod]
        public void ReadClaim_Release_FreesTheNode()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                Fill(ring);
                Assert.AreEqual(CircularBufferStatus.TimedOut, ring.TryWrite(new byte[] { 9 }, TimeSpan.Zero), "The ring should be full");

                CircularBufferReadClaim claim = ClaimForReading(ring);
                try
                {
                    CollectionAssert.AreEqual(new byte[] { 1 }, Bytes(claim));
                    Assert.AreEqual(CircularBufferStatus.TimedOut, ring.TryWrite(new byte[] { 9 }, TimeSpan.Zero), "The claim still holds its node");
                    claim.Release();
                    AssertPointerThrows(claim, "After Release");
                }
                finally
                {
                    claim.Dispose();
                }

                var watch = Stopwatch.StartNew();
                Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(new byte[] { 9 }, LongTimeout), "A write after the release");
                TimeBound.AtMost(watch.ElapsedMilliseconds, PromptLimit, "The write returned after " + watch.ElapsedMilliseconds + " ms");

                foreach (byte expected in new byte[] { 2, 3, 9 })
                    CollectionAssert.AreEqual(new[] { expected }, ReadItem(ring));
                AssertNothingToRead(ring);
            }
        }

        [TestMethod]
        public void ReadClaim_SkipsEmptyItems()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                ClaimForWriting(ring).Abort();
                ClaimForWriting(ring).Commit(0);
                byte[] item = Pattern(4, 20);
                CommitItem(ring, item);

                CircularBufferReadClaim claim = ClaimForReading(ring);
                try
                {
                    Assert.AreEqual(item.Length, claim.Length);
                    CollectionAssert.AreEqual(item, Bytes(claim));
                }
                finally
                {
                    claim.Dispose();
                }
                AssertEveryNodeIsFree(ring);
            }
        }

        #endregion

        #region The lease

        /// <summary>
        /// A write claim held while its instance is closed: Close returns at once, the node can still be written, Commit makes
        /// the item available to another instance, and only then is the closed instance's memory unmapped.
        /// </summary>
        [TestMethod]
        public void Claim_HeldAcrossClose_StaysUsableUntilFinished()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                CircularBufferWriteClaim claim = ClaimForWriting(opener);
                try
                {
                    LeakTests.Mapping mapping = LeakTests.Mapping.Of(opener);

                    var watch = Stopwatch.StartNew();
                    opener.Close();
                    TimeBound.AtMost(watch.ElapsedMilliseconds, PromptLimit, "Close returned after " + watch.ElapsedMilliseconds + " ms");
                    Assert.IsTrue(mapping.IsMapped, "The memory should stay mapped while the claim is live");
                    Assert.AreEqual(NodeSize, claim.Capacity);

                    byte[] item = Pattern(NodeSize, 60);
#if LIBRARY_SPANS
                    item.CopyTo(claim.Span);
#else
                    Marshal.Copy(item, 0, claim.Pointer, item.Length);
#endif
                    claim.Commit(item.Length);

                    CollectionAssert.AreEqual(item, ReadItem(owner), "The item committed after Close");
                    Assert.IsFalse(mapping.IsMapped, "The memory should be unmapped once the claim is finished");
                    AssertPointerThrows(claim, "After Commit on a closed instance");
                }
                finally
                {
                    claim.Dispose();
                }
                AssertEveryNodeIsFree(owner);
            }
        }

        /// <summary>
        /// A write claim given up after its instance is closed, behind an item another instance has committed since: the closed
        /// instance's memory is unmapped, and the later item is the next one read.
        /// </summary>
        [TestMethod]
        [DataRow("Abort")]
        [DataRow("Dispose")]
        public void WriteClaim_GivenUpAfterClose_UnmapsAndLeavesTheLaterItem(string how)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                CircularBufferWriteClaim claim = ClaimForWriting(opener);
                try
                {
                    byte[] later = Pattern(6, 50);
                    CommitItem(owner, later);
                    AssertNothingToRead(owner);

                    LeakTests.Mapping mapping = LeakTests.Mapping.Of(opener);
                    opener.Close();
                    Assert.IsTrue(mapping.IsMapped, "The memory should stay mapped while the claim is live");
                    if (how == "Abort")
                        claim.Abort();
                    else
                        claim.Dispose();
                    Assert.IsFalse(mapping.IsMapped, "The memory should be unmapped once the claim is given up");

                    CollectionAssert.AreEqual(later, ReadItem(owner), "The item committed behind the claim");
                }
                finally
                {
                    claim.Dispose();
                }
                AssertEveryNodeIsFree(owner);
            }
        }

        /// <summary>
        /// A read claim held while its instance is closed: the item's bytes stay readable until Release, which returns the node
        /// and lets the closed instance's memory go.
        /// </summary>
        [TestMethod]
        public void ReadClaim_HeldAcrossClose_BytesStayReadable()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                byte[] item = Pattern(NodeSize, 60);
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(item, TimeSpan.Zero));

                CircularBufferReadClaim claim = ClaimForReading(opener);
                try
                {
                    LeakTests.Mapping mapping = LeakTests.Mapping.Of(opener);

                    var watch = Stopwatch.StartNew();
                    opener.Close();
                    TimeBound.AtMost(watch.ElapsedMilliseconds, PromptLimit, "Close returned after " + watch.ElapsedMilliseconds + " ms");
                    Assert.IsTrue(mapping.IsMapped, "The memory should stay mapped while the claim is live");

                    Assert.AreEqual(item.Length, claim.Length);
                    CollectionAssert.AreEqual(item, Bytes(claim), "The item's bytes after Close");
#if LIBRARY_SPANS
                    CollectionAssert.AreEqual(item, claim.Span.ToArray(), "The item's span after Close");
#endif
                    claim.Release();
                    Assert.IsFalse(mapping.IsMapped, "The memory should be unmapped once the claim is released");
                }
                finally
                {
                    claim.Dispose();
                }
                AssertEveryNodeIsFree(owner);
            }
        }

        /// <summary>
        /// A claim held while its instance is closed and opened again: Open is refused while the claim is live, as it is while
        /// a write's callback runs, and after the claim is finished and the instance is open again, a copy of the claim
        /// commits nothing, though a new claim holds the same node.
        /// </summary>
        [TestMethod]
        public void Claim_HeldAcrossCloseAndReopen_OpenIsRefusedUntilTheClaimIsFinished()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new ReopenableRing(name, NodeCount, NodeSize))
            {
                var opener = new CircularBuffer(name);
                try
                {
                    CircularBufferWriteClaim claim = ClaimForWriting(owner);
                    CircularBufferWriteClaim copy = claim;
                    try
                    {
                        owner.Close();
                        Assert.ThrowsExactly<InvalidOperationException>(() => owner.Reopen(), "Open while a claim is live");

                        Marshal.WriteByte(claim.Pointer, 88);
                        claim.Commit(1);
                    }
                    finally
                    {
                        claim.Dispose();
                    }
                    CollectionAssert.AreEqual(new byte[] { 88 }, ReadItem(opener), "The item committed after Close");

                    opener.Dispose();
                    Assert.IsTrue(owner.Reopen(), "Open once the claim is finished");
                    opener = new CircularBuffer(name);

                    // The new ring's first node, as the first claim's was
                    CircularBufferWriteClaim next = ClaimForWriting(owner);
                    try
                    {
                        Marshal.WriteByte(next.Pointer, 99);
                        AssertCommitThrows<InvalidOperationException>(copy, 1, "A copy of the claim, after the instance was opened again");
                        copy.Abort();
                        next.Commit(1);
                    }
                    finally
                    {
                        next.Dispose();
                    }
                    CollectionAssert.AreEqual(new byte[] { 99 }, ReadItem(opener), "The new claim's item");
                    AssertNothingToRead(opener);
                    AssertEveryNodeIsFree(owner);
                }
                finally
                {
                    opener.Dispose();
                }
            }
        }

        #endregion

        #region A claim finishes once

        [TestMethod]
        public void Claim_CommitTwice_Throws()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                CircularBufferWriteClaim claim = ClaimForWriting(ring);
                Marshal.WriteByte(claim.Pointer, 5);
                claim.Commit(1);
                AssertCommitThrows<InvalidOperationException>(claim, 1, "A second Commit");

                CollectionAssert.AreEqual(new byte[] { 5 }, ReadItem(ring));
                AssertNothingToRead(ring);
                AssertEveryNodeIsFree(ring);
            }
        }

        [TestMethod]
        public void Claim_CommitThroughACopy_Throws()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                CircularBufferWriteClaim claim = ClaimForWriting(ring);
                CircularBufferWriteClaim copy = claim;
                Marshal.WriteByte(copy.Pointer, 5);
                copy.Commit(1);
                AssertCommitThrows<InvalidOperationException>(claim, 1, "A Commit after the copy's");
                AssertPointerThrows(claim, "After the copy's Commit");

                // A later claim on the same node is not the first claim's to finish. The ring goes once round, back to that node
                CollectionAssert.AreEqual(new byte[] { 5 }, ReadItem(ring));
                for (int i = 0; i < NodeCount - 1; i++)
                    ClaimForWriting(ring).Abort();
                AssertNothingToRead(ring);
                CircularBufferWriteClaim sameNode = ClaimForWriting(ring);
                AssertCommitThrows<InvalidOperationException>(copy, 1, "The first claim's copy, with its node claimed again");
                AssertPointerThrows(claim, "The first claim, with its node claimed again");
                copy.Abort();
                claim.Dispose();
                Marshal.WriteByte(sameNode.Pointer, 6);
                sameNode.Commit(1);

                CollectionAssert.AreEqual(new byte[] { 6 }, ReadItem(ring));
                AssertNothingToRead(ring);
                AssertEveryNodeIsFree(ring);
            }
        }

        [TestMethod]
        public void Claim_AbortAfterCommit_DoesNothing()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                CircularBufferWriteClaim claim = ClaimForWriting(ring);
                Marshal.WriteByte(claim.Pointer, 5);
                claim.Commit(1);
                claim.Abort();
                claim.Dispose();
                claim.Abort();

                CollectionAssert.AreEqual(new byte[] { 5 }, ReadItem(ring));
                AssertNothingToRead(ring);

                // And a read claim: Release, then Release and Dispose again
                CommitItem(ring, new byte[] { 6 });
                CircularBufferReadClaim taken = ClaimForReading(ring);
                taken.Release();
                taken.Release();
                taken.Dispose();
                AssertEveryNodeIsFree(ring);
            }
        }

        [TestMethod]
        public void Claim_AccessAfterFinish_Throws()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                CircularBufferWriteClaim committed = ClaimForWriting(ring);
                Marshal.WriteByte(committed.Pointer, 5);
                committed.Commit(1);
                AssertPointerThrows(committed, "After Commit");
                Assert.AreEqual(NodeSize, committed.Capacity, "Capacity after Commit");

                CircularBufferWriteClaim aborted = ClaimForWriting(ring);
                aborted.Abort();
                AssertPointerThrows(aborted, "After Abort");

                CircularBufferReadClaim released = ClaimForReading(ring);
                released.Release();
                AssertPointerThrows(released, "After Release");
                Assert.AreEqual(1, released.Length, "Length after Release");

                try
                {
                    IntPtr pointer = committed.Pointer;
                    Assert.Fail("Pointer did not throw");
                }
                catch (InvalidOperationException e)
                {
                    StringAssert.Contains(e.Message, name, "The message should name the buffer");
                }
                // The aborted claim's empty item is still to be skipped
                AssertNothingToRead(ring);
                AssertEveryNodeIsFree(ring);
            }
        }

        [TestMethod]
        public void Claim_Default_ThrowsOnUseAndDisposesQuietly()
        {
            var write = default(CircularBufferWriteClaim);
            Assert.AreEqual(0, write.Capacity, "Capacity");
            AssertCommitThrows<InvalidOperationException>(write, 0, "A claim that was never made");
            AssertPointerThrows(write, "A write claim that was never made");
            write.Abort();
            write.Dispose();

            var read = default(CircularBufferReadClaim);
            Assert.AreEqual(0, read.Length, "Length");
            AssertPointerThrows(read, "A read claim that was never made");
            read.Release();
            read.Dispose();

            // The claim a call gives when it does not return Ok is such a claim
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                CircularBufferReadClaim none;
                Assert.AreEqual(CircularBufferStatus.TimedOut, ring.TryClaimForReading(out none, TimeSpan.Zero));
                Assert.AreEqual(0, none.Length);
                AssertPointerThrows(none, "The claim of a call that timed out");
                none.Dispose();
            }
        }

        /// <summary>
        /// The stamp that tells a live claim from a finished one is never 0, also when its counter wraps: a claim made as the
        /// counter passes 0 is live, and finishes once.
        /// </summary>
        [TestMethod]
        public void Claim_AfterTheStampCounterWraps_StillFinishesOnce()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                foreach (int last in new[] { int.MaxValue - 1, int.MaxValue, -2, -1, 0 })
                {
                    ring.SetLastClaimStamp(last);
                    for (byte i = 0; i < 3; i++)
                    {
                        string at = "counter " + last + ", claim " + i;
                        CircularBufferWriteClaim claim = ClaimForWriting(ring);
                        CircularBufferWriteClaim copy = claim;
                        Marshal.WriteByte(claim.Pointer, i);
                        claim.Commit(1);
                        AssertCommitThrows<InvalidOperationException>(copy, 1, at);
                        AssertPointerThrows(copy, at);

                        CircularBufferReadClaim taken = ClaimForReading(ring);
                        CollectionAssert.AreEqual(new[] { i }, Bytes(taken), at);
                        taken.Release();
                        AssertPointerThrows(taken, at);
                        AssertNothingToRead(ring);
                    }
                }
                AssertEveryNodeIsFree(ring);
            }
        }

#if NET
        /// <summary>
        /// A claim allocates nothing: the first claim of an instance makes the instance's stamps, and the claims after it none.
        /// </summary>
        [TestMethod]
        public void Claim_ManyClaims_AllocateNothingAfterTheFirst()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                ClaimForWriting(ring).Commit(1);
                ClaimForReading(ring).Release();

                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 1000000; i++)
                {
                    CircularBufferWriteClaim claim;
                    if (ring.TryClaimForWriting(out claim, TimeSpan.Zero) != CircularBufferStatus.Ok)
                        throw new InvalidOperationException("No node to claim at " + i);
                    claim.Commit(1);
                    CircularBufferReadClaim taken;
                    if (ring.TryClaimForReading(out taken, TimeSpan.Zero) != CircularBufferStatus.Ok)
                        throw new InvalidOperationException("No item to claim at " + i);
                    taken.Release();
                }
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

                Console.WriteLine("1,000,000 write claims and read claims allocated {0} bytes", allocated);
                Assert.AreEqual(0, allocated, "Bytes allocated by 1,000,000 write claims and read claims");
            }
        }
#endif

        #endregion

        #region Statuses and exceptions

        // Makes the claim call, and finishes a claim it gives: a write claim commits one byte, 42. The size is the claim's
        // Capacity or Length, 0 for a claim that was never made.
        static CircularBufferStatus Claim(CircularBuffer ring, string call, TimeSpan timeout, CancellationToken token, out int size)
        {
            CircularBufferStatus status;
            if (call == "write")
            {
                CircularBufferWriteClaim claim;
                status = ring.TryClaimForWriting(out claim, timeout, token);
                size = claim.Capacity;
                if (status == CircularBufferStatus.Ok)
                {
                    Marshal.WriteByte(claim.Pointer, 42);
                    claim.Commit(1);
                }
                else
                    claim.Dispose();
            }
            else
            {
                CircularBufferReadClaim claim;
                status = ring.TryClaimForReading(out claim, timeout, token);
                size = claim.Length;
                claim.Dispose();
            }
            return status;
        }

        static CircularBufferStatus Claim(CircularBuffer ring, string call, TimeSpan timeout)
        {
            int size;
            return Claim(ring, call, timeout, CancellationToken.None, out size);
        }

        // A ring on which the call has to wait: full for a write claim, empty for a read claim
        static void MakeTheCallWait(CircularBuffer ring, string call)
        {
            if (call == "write")
                Fill(ring);
        }

        // The ring is as MakeTheCallWait left it: nothing was claimed
        static void AssertNothingWasClaimed(CircularBuffer ring, string call)
        {
            if (call == "write")
                AssertHoldsTheItemsItWasFilledWith(ring);
            else
                AssertNothingToRead(ring);
            AssertEveryNodeIsFree(ring);
        }

        [TestMethod]
        [DataRow("write", "Ok")]
        [DataRow("write", "TimedOut")]
        [DataRow("write", "Closed, the owner shut down")]
        [DataRow("write", "Closed, this instance closed during the wait")]
        [DataRow("write", "cancelled before the call")]
        [DataRow("write", "cancelled during the wait")]
        [DataRow("write", "closed before the call")]
        [DataRow("write", "a subclass reserves nodes itself")]
        [DataRow("write", "timeout out of range")]
        [DataRow("write", "the order of the checks")]
        [DataRow("write", "a damaged node header")]
        [DataRow("write", "a node header damaged while the claim is held")]
        [DataRow("read", "Ok")]
        [DataRow("read", "TimedOut")]
        [DataRow("read", "Closed, the owner shut down")]
        [DataRow("read", "Closed, this instance closed during the wait")]
        [DataRow("read", "cancelled before the call")]
        [DataRow("read", "cancelled during the wait")]
        [DataRow("read", "closed before the call")]
        [DataRow("read", "a subclass reserves nodes itself")]
        [DataRow("read", "timeout out of range")]
        [DataRow("read", "the order of the checks")]
        [DataRow("read", "a damaged node header")]
        [DataRow("read", "a node header damaged while the claim is held")]
        public void Claim_Statuses(string call, string situation)
        {
            string name = Guid.NewGuid().ToString();
            int size;
            switch (situation)
            {
                case "Ok":
                    using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
                    {
                        if (call == "read")
                            Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(new byte[] { 42, 43 }, TimeSpan.Zero));
                        Assert.AreEqual(CircularBufferStatus.Ok, Claim(ring, call, Infinite, CancellationToken.None, out size));
                        Assert.AreEqual(call == "write" ? NodeSize : 2, size, "The claim's size");
                        if (call == "write")
                            CollectionAssert.AreEqual(new byte[] { 42 }, ReadItem(ring));
                        AssertEveryNodeIsFree(ring);
                    }
                    break;

                case "TimedOut":
                    using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
                    {
                        MakeTheCallWait(ring, call);

                        var watch = Stopwatch.StartNew();
                        CircularBufferStatus status = Claim(ring, call, TimeSpan.FromMilliseconds(100), CancellationToken.None, out size);
                        long elapsed = watch.ElapsedMilliseconds;
                        Assert.AreEqual(CircularBufferStatus.TimedOut, status);
                        Assert.AreEqual(0, size, "The claim should be one that was never made");
                        Assert.IsTrue(elapsed >= TimedLower, "The call returned after " + elapsed + " ms");
                        TimeBound.AtMost(elapsed, PromptLimit, "The call returned after " + elapsed + " ms");

                        watch = Stopwatch.StartNew();
                        Assert.AreEqual(CircularBufferStatus.TimedOut, Claim(ring, call, TimeSpan.Zero));
                        TimeBound.AtMost(watch.ElapsedMilliseconds, PromptLimit, "The call with no timeout returned after " + watch.ElapsedMilliseconds + " ms");
                        AssertNothingWasClaimed(ring, call);
                    }
                    break;

                case "Closed, the owner shut down":
                    using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
                    using (var opener = new CircularBuffer(name))
                    {
                        MakeTheCallWait(owner, call);
                        owner.Close();

                        var watch = Stopwatch.StartNew();
                        CircularBufferStatus status = Claim(opener, call, LongTimeout, CancellationToken.None, out size);
                        Assert.AreEqual(CircularBufferStatus.Closed, status);
                        Assert.AreEqual(0, size, "The claim should be one that was never made");
                        TimeBound.AtMost(watch.ElapsedMilliseconds, PromptLimit, "The call returned after " + watch.ElapsedMilliseconds + " ms");

                        // With an item to read, or a node to write, the call takes it as before the owner shut down
                        if (call == "read")
                            Assert.AreEqual(CircularBufferStatus.Ok, opener.TryWrite(new byte[] { 42 }, TimeSpan.Zero));
                        else
                            ReadItem(opener);
                        Assert.AreEqual(CircularBufferStatus.Ok, Claim(opener, call, TimeSpan.Zero, CancellationToken.None, out size));
                        Assert.AreEqual(call == "write" ? NodeSize : 1, size, "The size of the claim made after the shutdown");
                        if (call == "write")
                        {
                            foreach (byte expected in new byte[] { 2, 3, 42 })
                                CollectionAssert.AreEqual(new[] { expected }, ReadItem(opener));
                        }
                        Assert.AreEqual(CircularBufferStatus.Closed, Claim(opener, "read", TimeSpan.Zero), "Nothing is left to read");
                    }
                    break;

                case "Closed, this instance closed during the wait":
                    using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
                    using (var opener = new CircularBuffer(name))
                    {
                        MakeTheCallWait(owner, call);
                        var watch = Stopwatch.StartNew();
                        long returned = 0;
                        var started = new ManualResetEvent(false);
                        Task<CircularBufferStatus> waiting = Start(() =>
                        {
                            started.Set();
                            CircularBufferStatus status = Claim(opener, call, LongTimeout);
                            Interlocked.Exchange(ref returned, watch.ElapsedMilliseconds);
                            return status;
                        });
                        Assert.IsTrue(started.WaitOne(LongTimeout), "The waiting call never started");
                        long begun = watch.ElapsedMilliseconds;
                        Thread.Sleep(100);
                        long closed = watch.ElapsedMilliseconds;
                        opener.Close();

                        Assert.AreEqual(CircularBufferStatus.Closed, Finish(waiting));
                        long after = Interlocked.Read(ref returned) - closed;
                        Assert.IsTrue(closed - begun >= 100, "The call returned " + after + " ms after its instance closed");
                        TimeBound.AtMost(after, PromptLimit, "The call returned " + after + " ms after its instance closed");
                        AssertNothingWasClaimed(owner, call);
                    }
                    break;

                case "cancelled before the call":
                    using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
                    using (var cancel = new CancellationTokenSource())
                    {
                        // With a node to claim, and an item: a cancelled token still claims nothing
                        Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(new byte[] { 1 }, TimeSpan.Zero));
                        cancel.Cancel();
                        Assert.ThrowsExactly<OperationCanceledException>(() => Claim(ring, call, LongTimeout, cancel.Token, out size));
                        CollectionAssert.AreEqual(new byte[] { 1 }, ReadItem(ring));
                        AssertEveryNodeIsFree(ring);
                    }
                    break;

                case "cancelled during the wait":
                    using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
                    using (var cancel = new CancellationTokenSource())
                    {
                        MakeTheCallWait(ring, call);
                        var watch = Stopwatch.StartNew();
                        long threw = 0;
                        var started = new ManualResetEvent(false);
                        Task<CircularBufferStatus> waiting = Start(() =>
                        {
                            started.Set();
                            try
                            {
                                int claimed;
                                return Claim(ring, call, Infinite, cancel.Token, out claimed);
                            }
                            finally
                            {
                                Interlocked.Exchange(ref threw, watch.ElapsedMilliseconds);
                            }
                        });
                        Assert.IsTrue(started.WaitOne(LongTimeout), "The waiting call never started");
                        long begun = watch.ElapsedMilliseconds;
                        Thread.Sleep(100);
                        long cancelled = watch.ElapsedMilliseconds;
                        cancel.Cancel();

                        Assert.ThrowsExactly<OperationCanceledException>(() => Finish(waiting));
                        long after = Interlocked.Read(ref threw) - cancelled;
                        Assert.IsTrue(cancelled - begun >= 100, "The call threw " + after + " ms after the cancel");
                        TimeBound.AtMost(after, PromptLimit, "The call threw " + after + " ms after the cancel");
                        AssertNothingWasClaimed(ring, call);
                    }
                    break;

                case "closed before the call":
                    using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
                    using (var opener = new CircularBuffer(name))
                    {
                        Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(new byte[] { 1 }, TimeSpan.Zero));
                        opener.Close();
                        Assert.ThrowsExactly<ObjectDisposedException>(() => Claim(opener, call, LongTimeout));
                        CollectionAssert.AreEqual(new byte[] { 1 }, ReadItem(owner));
                        AssertEveryNodeIsFree(owner);
                    }
                    break;

                case "a subclass reserves nodes itself":
                    if (call == "write")
                    {
                        using (var ring = new WriteReservingRing(name, NodeCount, NodeSize))
                        {
                            NotSupportedException refused = Assert.ThrowsExactly<NotSupportedException>(() => Claim(ring, call, LongTimeout));
                            StringAssert.Contains(refused.Message, "TryClaimForWriting");
                            StringAssert.Contains(refused.Message, "GetNodeForWriting");
                            Assert.AreEqual(0, ring.Reservations, "The subclass's reservation should not be called");
                            // The other claim does not go through that reservation
                            Assert.AreEqual(1, ring.Write(new byte[] { 1 }, timeout: 0));
                            Assert.AreEqual(CircularBufferStatus.Ok, Claim(ring, "read", TimeSpan.Zero));
                        }
                    }
                    else
                    {
                        using (var ring = new ReadReservingRing(name, NodeCount, NodeSize))
                        {
                            Assert.AreEqual(CircularBufferStatus.Ok, Claim(ring, "write", TimeSpan.Zero));
                            NotSupportedException refused = Assert.ThrowsExactly<NotSupportedException>(() => Claim(ring, call, LongTimeout));
                            StringAssert.Contains(refused.Message, "TryClaimForReading");
                            StringAssert.Contains(refused.Message, "GetNodeForReading");
                            Assert.AreEqual(0, ring.Reservations, "The subclass's reservation should not be called");
                            Assert.AreEqual(1, ring.Read(new byte[NodeSize], timeout: 0), "The item should still be there");
                        }
                    }
                    break;

                case "timeout out of range":
                    using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
                    {
                        Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(new byte[] { 1 }, TimeSpan.Zero));
                        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Claim(ring, call, TimeSpan.FromMilliseconds(-2)));
                        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Claim(ring, call, TimeSpan.FromMilliseconds(int.MaxValue + 1L)));
                        CollectionAssert.AreEqual(new byte[] { 1 }, ReadItem(ring));
                        AssertEveryNodeIsFree(ring);
                    }
                    break;

                case "the order of the checks":
                    // The timeout, then a subclass's own reservation, then the token, then a closed instance
                    using (CircularBuffer reserving = call == "write"
                        ? (CircularBuffer)new WriteReservingRing(name, NodeCount, NodeSize)
                        : new ReadReservingRing(name, NodeCount, NodeSize))
                    using (var opener = new CircularBuffer(name))
                    using (var cancel = new CancellationTokenSource())
                    {
                        cancel.Cancel();
                        reserving.Close();
                        opener.Close();
                        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Claim(reserving, call, TimeSpan.FromMilliseconds(-2), cancel.Token, out size));
                        Assert.ThrowsExactly<NotSupportedException>(() => Claim(reserving, call, LongTimeout, cancel.Token, out size));
                        Assert.ThrowsExactly<OperationCanceledException>(() => Claim(opener, call, LongTimeout, cancel.Token, out size));
                        Assert.ThrowsExactly<ObjectDisposedException>(() => Claim(opener, call, LongTimeout));
                    }
                    break;

                case "a damaged node header":
                    // An index outside the node list, met as the call reserves its node
                    using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
                    {
                        Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(new byte[] { 1 }, TimeSpan.Zero));
                        string field = call == "write" ? "WriteStart" : "ReadStart";
                        DamageHeader(name, field, NodeCount + 3);

                        InvalidOperationException damaged = Assert.ThrowsExactly<InvalidOperationException>(() => Claim(ring, call, LongTimeout));
                        StringAssert.Contains(damaged.Message, "\"" + name + "\"");
                        StringAssert.Contains(damaged.Message, String.Format("its {0} is {1},", field, NodeCount + 3));
                    }
                    break;

                case "a node header damaged while the claim is held":
                    // The claim is given, and meets the index as it posts or returns its node
                    using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
                    {
                        Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(new byte[] { 1 }, TimeSpan.Zero));
                        string field = call == "write" ? "WriteEnd" : "ReadEnd";
                        InvalidOperationException damaged = FinishOnADamagedHeader(ring, call, field);
                        Assert.IsNotNull(damaged, "Finishing the claim should throw");
                        StringAssert.Contains(damaged.Message, "\"" + name + "\"");
                        StringAssert.Contains(damaged.Message, String.Format("its {0} is {1},", field, NodeCount + 3));
                    }
                    break;

                default:
                    Assert.Fail("Unknown situation " + situation);
                    break;
            }
        }

        /// <summary>
        /// The call shapes a caller writes: the claim as out var and as a discard, default for the token, and named arguments.
        /// </summary>
        [TestMethod]
        public void Claim_OutVarAndDiscard_Compile()
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = new CircularBuffer(name, NodeCount, NodeSize))
            {
                // A discard, where no claim is made: nothing to read yet
                Assert.AreEqual(CircularBufferStatus.TimedOut, ring.TryClaimForReading(out _, TimeSpan.Zero));

                if (ring.TryClaimForWriting(out var claim, TimeSpan.FromSeconds(1)) == CircularBufferStatus.Ok)
                {
                    try
                    {
                        Marshal.WriteByte(claim.Pointer, 7);
                        claim.Commit(1);
                    }
                    finally
                    {
                        claim.Dispose();
                    }
                }

                Assert.AreEqual(CircularBufferStatus.Ok, ring.TryClaimForReading(out var item, TimeSpan.Zero, default));
                try
                {
                    Assert.AreEqual(7, Marshal.ReadByte(item.Pointer));
                }
                finally
                {
                    item.Dispose();
                }

                Assert.AreEqual(CircularBufferStatus.Ok, ring.TryClaimForWriting(claim: out var named, timeout: TimeSpan.Zero, cancellationToken: CancellationToken.None));
                named.Abort();
                Assert.AreEqual(CircularBufferStatus.TimedOut, ring.TryClaimForReading(timeout: TimeSpan.Zero, claim: out _));

                // A full ring: a discard for the write claim that is not made
                Fill(ring);
                Assert.AreEqual(CircularBufferStatus.TimedOut, ring.TryClaimForWriting(out _, TimeSpan.Zero, default(CancellationToken)));
                AssertHoldsTheItemsItWasFilledWith(ring);
            }
        }

        #endregion

        /// <summary>
        /// Writes <paramref name="value"/> over an index in the ring's node header, as another process that opens its shared memory can.
        /// </summary>
        internal static void DamageHeader(string name, string field, int value)
        {
#pragma warning disable CS0618 // NodeHeader is obsolete, and tested until 3.0 removes it
            long position = Marshal.OffsetOf(typeof(CircularBuffer.NodeHeader), field).ToInt64();
#pragma warning restore CS0618
            using (var mapping = new EventFreeBuffer(name))
                mapping.WriteBytes(BitConverter.GetBytes(value), position);
        }

        /// <summary>
        /// Takes a claim, damages <paramref name="field"/>, and finishes the claim.
        /// </summary>
        /// <returns>What finishing the claim threw, or null.</returns>
        static InvalidOperationException FinishOnADamagedHeader(CircularBuffer ring, string call, string field)
        {
            if (call == "write")
            {
                CircularBufferWriteClaim claim;
                Assert.AreEqual(CircularBufferStatus.Ok, ring.TryClaimForWriting(out claim, TimeSpan.Zero));
                DamageHeader(ring.Name, field, NodeCount + 3);
                try
                {
                    claim.Commit(1);
                }
                catch (InvalidOperationException e)
                {
                    return e;
                }
            }
            else
            {
                CircularBufferReadClaim claim;
                Assert.AreEqual(CircularBufferStatus.Ok, ring.TryClaimForReading(out claim, TimeSpan.Zero));
                DamageHeader(ring.Name, field, NodeCount + 3);
                try
                {
                    claim.Release();
                }
                catch (InvalidOperationException e)
                {
                    return e;
                }
            }
            return null;
        }
    }
}
#endif

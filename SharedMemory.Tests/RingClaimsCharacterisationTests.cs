using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// What <see cref="CircularBuffer"/>'s reads and writes do on a full ring and on an empty one, with the constructors that take
    /// no options and with default <see cref="CircularBufferOptions"/>: a write on a full ring waits its timeout and keeps every
    /// item, a waiting call is woken by the other side, a failed write leaves an empty node that reads skip, and a subclass
    /// reserves and posts nodes through the protected members.
    /// </summary>
    [TestClass]
    public class RingClaimsCharacterisationTests
    {
        const int NodeCount = 4;
        const int NodeSize = 32;
        // A 100 ms call returns no sooner than its timeout, less a tick of the Windows timer (about 15.6 ms)
        const int TimedLower = 100 - 16;
        // How soon a call returns once it has nothing to wait for, or once the other side has written or read: two slices of the
        // wait (up to a 15.6 ms tick each on Windows), and the rest for a slow machine's scheduling
        const int PromptLimit = 250;
        const int LongTimeout = 5000;
        // How long a call is given to start waiting before the test goes on
        const int SettleTime = 100;

        class CallbackException : Exception
        {
        }

#pragma warning disable CS0618 // Node is obsolete, and tested until 3.0 removes it
        /// <summary>
        /// A ring whose subclass reserves, posts, takes and returns nodes itself.
        /// </summary>
        unsafe class NodeRing : CircularBuffer
        {
            public NodeRing(string name, int nodeCount, int nodeBufferSize) : base(name, nodeCount, nodeBufferSize) { }
            public NodeRing(string name, int nodeCount, int nodeBufferSize, CircularBufferOptions options) : base(name, nodeCount, nodeBufferSize, options) { }

            public bool Put(byte[] data)
            {
                Node* node = GetNodeForWriting(0);
                if (node == null)
                    return false;
                Marshal.Copy(data, 0, new IntPtr(BufferStartPtr + node->Offset), data.Length);
                node->AmountWritten = data.Length;
                PostNode(node);
                return true;
            }

            public byte[] Take()
            {
                Node* node = GetNodeForReading(0);
                if (node == null)
                    return null;
                var data = new byte[node->AmountWritten];
                Marshal.Copy(new IntPtr(BufferStartPtr + node->Offset), data, 0, data.Length);
                ReturnNode(node);
                return data;
            }
        }
#pragma warning restore CS0618

        static CircularBuffer Create(string name, bool withOptions)
        {
            return withOptions
                ? new CircularBuffer(name, NodeCount, NodeSize, new CircularBufferOptions())
                : new CircularBuffer(name, NodeCount, NodeSize);
        }

        static CircularBuffer Open(string name, bool withOptions)
        {
            return withOptions ? new CircularBuffer(name, new CircularBufferOptions()) : new CircularBuffer(name);
        }

        static byte[] Item(byte value)
        {
            return Enumerable.Repeat(value, NodeSize).ToArray();
        }

        // Fills the ring: one node always stays free
        static void Fill(CircularBuffer ring)
        {
            for (byte i = 1; i < NodeCount; i++)
                Assert.AreEqual(NodeSize, ring.Write(Item(i), timeout: 0), "Filling the ring, item " + i);
        }

        // Reads every item the full ring held, in order
        static void AssertHoldsEveryItem(CircularBuffer ring)
        {
            var buffer = new byte[NodeSize];
            for (byte i = 1; i < NodeCount; i++)
            {
                Assert.AreEqual(NodeSize, ring.Read(buffer, timeout: 0), "Reading item " + i);
                CollectionAssert.AreEqual(Item(i), buffer, "Item " + i);
            }
            Assert.AreEqual(0, ring.Read(buffer, timeout: 0), "The ring should hold nothing more");
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void Write_FullRing_WaitsItsTimeoutThenReturns0AndKeepsEveryItem(bool withOptions)
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = Create(name, withOptions))
            {
                Fill(ring);

                var watch = Stopwatch.StartNew();
                int written = ring.Write(Item(9), timeout: 100);
                long elapsed = watch.ElapsedMilliseconds;

                Assert.AreEqual(0, written);
                Assert.IsTrue(elapsed >= TimedLower, "The write returned after " + elapsed + " ms");
                TimeBound.AtMost(elapsed, PromptLimit, "The write returned after " + elapsed + " ms");
                AssertHoldsEveryItem(ring);
            }
        }

#if !LIBRARY_NET35
        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void TryWrite_FullRing_ReturnsTimedOutAndKeepsEveryItem(bool withOptions)
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = Create(name, withOptions))
            {
                Fill(ring);

                var watch = Stopwatch.StartNew();
                CircularBufferStatus status = ring.TryWrite(Item(9), TimeSpan.FromMilliseconds(100));
                long elapsed = watch.ElapsedMilliseconds;
                Assert.AreEqual(CircularBufferStatus.TimedOut, status);
                Assert.IsTrue(elapsed >= TimedLower, "The write returned after " + elapsed + " ms");
                TimeBound.AtMost(elapsed, PromptLimit, "The write returned after " + elapsed + " ms");

                watch = Stopwatch.StartNew();
                status = ring.TryWrite(Item(9), TimeSpan.Zero);
                elapsed = watch.ElapsedMilliseconds;
                Assert.AreEqual(CircularBufferStatus.TimedOut, status);
                TimeBound.AtMost(elapsed, PromptLimit, "The write with no timeout returned after " + elapsed + " ms");

                AssertHoldsEveryItem(ring);
            }
        }
#endif

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void Write_FullRingAfterOwnerShutDown_ReturnsAtOnce(bool withOptions)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = Create(name, withOptions))
            using (var opener = Open(name, withOptions))
            {
                Fill(owner);
                owner.Close();

                var watch = Stopwatch.StartNew();
                int written = opener.Write(Item(9), timeout: LongTimeout);
                long elapsed = watch.ElapsedMilliseconds;
                Assert.AreEqual(0, written);
                TimeBound.AtMost(elapsed, PromptLimit, "The write returned after " + elapsed + " ms");

#if !LIBRARY_NET35
                watch = Stopwatch.StartNew();
                CircularBufferStatus status = opener.TryWrite(Item(9), TimeSpan.FromMilliseconds(LongTimeout));
                elapsed = watch.ElapsedMilliseconds;
                Assert.AreEqual(CircularBufferStatus.Closed, status);
                TimeBound.AtMost(elapsed, PromptLimit, "The TryWrite returned after " + elapsed + " ms");
#endif

                AssertHoldsEveryItem(opener);
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void Read_BlockedOnEmptyRing_WakesOnAWrite(bool withOptions)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = Create(name, withOptions))
            using (var opener = Open(name, withOptions))
            {
                var watch = Stopwatch.StartNew();
                long returned = 0;
                var buffer = new byte[NodeSize];
                Task<int> reader = Task.Factory.StartNew(() =>
                {
                    int read = opener.Read(buffer, timeout: LongTimeout);
                    Interlocked.Exchange(ref returned, watch.ElapsedMilliseconds);
                    return read;
                }, TaskCreationOptions.LongRunning);
                Thread.Sleep(SettleTime);

                long wrote = watch.ElapsedMilliseconds;
                Assert.AreEqual(NodeSize, owner.Write(Item(7), timeout: 0));

                Assert.IsTrue(reader.Wait(LongTimeout * 2), "The reader did not return");
                Assert.AreEqual(NodeSize, reader.Result);
                CollectionAssert.AreEqual(Item(7), buffer);
                long waited = Interlocked.Read(ref returned) - wrote;
                TimeBound.AtMost(waited, PromptLimit, "The reader returned " + waited + " ms after the write");
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void Write_BlockedOnFullRing_WakesOnARead(bool withOptions)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = Create(name, withOptions))
            using (var opener = Open(name, withOptions))
            {
                Fill(owner);

                var watch = Stopwatch.StartNew();
                long returned = 0;
                Task<int> writer = Task.Factory.StartNew(() =>
                {
                    int written = opener.Write(Item(NodeCount), timeout: LongTimeout);
                    Interlocked.Exchange(ref returned, watch.ElapsedMilliseconds);
                    return written;
                }, TaskCreationOptions.LongRunning);
                Thread.Sleep(SettleTime);

                long read = watch.ElapsedMilliseconds;
                var buffer = new byte[NodeSize];
                Assert.AreEqual(NodeSize, owner.Read(buffer, timeout: 0));
                CollectionAssert.AreEqual(Item(1), buffer);

                Assert.IsTrue(writer.Wait(LongTimeout * 2), "The writer did not return");
                Assert.AreEqual(NodeSize, writer.Result);
                long waited = Interlocked.Read(ref returned) - read;
                TimeBound.AtMost(waited, PromptLimit, "The writer returned " + waited + " ms after the read");

                // The items left, in order, the blocked writer's last
                for (byte i = 2; i <= NodeCount; i++)
                {
                    Assert.AreEqual(NodeSize, owner.Read(buffer, timeout: 0), "Reading item " + i);
                    CollectionAssert.AreEqual(Item(i), buffer, "Item " + i);
                }
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void Read_TwoBlockedReadersTwoWrites_BothReadWithinTwoSlices(bool withOptions)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = Create(name, withOptions))
            using (var opener = Open(name, withOptions))
            {
                var watch = Stopwatch.StartNew();
                var returned = new long[2];
                var readers = new Task<byte[]>[2];
                for (int r = 0; r < readers.Length; r++)
                {
                    int reader = r;
                    readers[r] = Task.Factory.StartNew(() =>
                    {
                        var buffer = new byte[NodeSize];
                        int read = opener.Read(buffer, timeout: LongTimeout);
                        Interlocked.Exchange(ref returned[reader], watch.ElapsedMilliseconds);
                        return read == NodeSize ? buffer : null;
                    }, TaskCreationOptions.LongRunning);
                }
                Thread.Sleep(SettleTime);

                long wrote = watch.ElapsedMilliseconds;
                Assert.AreEqual(NodeSize, owner.Write(Item(1), timeout: 0));
                Assert.AreEqual(NodeSize, owner.Write(Item(2), timeout: 0));

                Assert.IsTrue(Task.WaitAll(readers, LongTimeout * 2), "A reader did not return");
                Assert.IsTrue(readers.All(r => r.Result != null), "A reader returned without an item");
                CollectionAssert.AreEqual(new byte[] { 1, 2 }, readers.Select(r => r.Result[0]).OrderBy(b => b).ToArray());
                long slower = Math.Max(Interlocked.Read(ref returned[0]), Interlocked.Read(ref returned[1])) - wrote;
                TimeBound.AtMost(slower, PromptLimit, "The slower reader returned " + slower + " ms after the writes");
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void Write_CallbackThrows_NextReadSkipsTheEmptyNode(bool withOptions)
        {
            string name = Guid.NewGuid().ToString();
            using (var ring = Create(name, withOptions))
            {
                Func<IntPtr, int> failing = pointer => { throw new CallbackException(); };
                Assert.ThrowsExactly<CallbackException>(() => ring.Write(failing, 0));
                Assert.AreEqual(NodeSize, ring.Write(Item(5), timeout: 0));

                var buffer = new byte[NodeSize];
                Assert.AreEqual(NodeSize, ring.Read(buffer, timeout: 0), "The read should skip the empty node");
                CollectionAssert.AreEqual(Item(5), buffer);
                Assert.AreEqual(0, ring.Read(buffer, timeout: 0), "The ring should hold nothing more");
            }
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void Subclass_ReservesAndPostsThroughTheProtectedMembers(bool withOptions)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = withOptions
                ? new NodeRing(name, NodeCount, NodeSize, new CircularBufferOptions())
                : new NodeRing(name, NodeCount, NodeSize))
            using (var opener = Open(name, withOptions))
            {
                // The subclass writes, an ordinary read takes the item
                Assert.IsTrue(owner.Put(Item(3)));
                var buffer = new byte[NodeSize];
                Assert.AreEqual(NodeSize, opener.Read(buffer, timeout: 0));
                CollectionAssert.AreEqual(Item(3), buffer);

                // An ordinary write, and the subclass takes the item
                Assert.AreEqual(NodeSize, opener.Write(Item(4), timeout: 0));
                CollectionAssert.AreEqual(Item(4), owner.Take());

                // The subclass fills the ring and empties it: one node always stays free
                for (byte i = 1; i < NodeCount; i++)
                    Assert.IsTrue(owner.Put(Item(i)), "Putting item " + i);
                Assert.IsFalse(owner.Put(Item(9)), "The ring should be full");
                for (byte i = 1; i < NodeCount; i++)
                    CollectionAssert.AreEqual(Item(i), owner.Take(), "Taking item " + i);
                Assert.IsNull(owner.Take(), "The ring should be empty");
            }
        }
    }
}

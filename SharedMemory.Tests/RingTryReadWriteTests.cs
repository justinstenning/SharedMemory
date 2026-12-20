#if !LIBRARY_NET35
using System;
using System.Collections.Generic;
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
    /// <see cref="CircularBuffer"/>'s TryRead and TryWrite calls: the status each returns, a source too big for a node, a
    /// destination too small for the next item, which leaves the item in the ring, TimeSpan timeouts, the token, and the
    /// refusal of a subclass that reserves nodes itself. Not against the .NET Framework 3.5 build, which has none of them.
    /// A row names a call by what it reads or writes; the span rows run against the builds with spans.
    /// </summary>
    [TestClass]
    public class RingTryReadWriteTests
    {
        const int NodeCount = 4;
        const int NodeSize = 32;

        // A byte, and an int of such bytes, that no item holds, to show what a read left alone
        const byte Untouched = 0xEE;
        const int UntouchedInt = unchecked((int)0xEEEEEEEE);

        // A 100 ms call's bounds. The call's deadline is on the stopwatch, and it returns only once the deadline has passed, so
        // never before its timeout: 99 ms allows for the stopwatch's milliseconds being truncated. At most its timeout, one slice
        // (up to a 15.6 ms tick on Windows) and 60 ms for a slow machine's scheduling, the suite's limit for a 100 ms call
        // (CircularBufferWaitTests.TimedCallLimit)
        const int TimedLower = 100 - 1;
        const int TimedUpper = 100 + 16 + 60;
        // How soon a call returns that has nothing to wait for, or is cancelled while it waits: one slice of the wait (up to a
        // 15.6 ms tick on Windows), and the rest for scheduling
        const int SoonLimit = 50;
        // How soon a call returns once its own instance closes: the suite's limit for that, as in CircularBufferWaitTests
        const int PromptLimit = 250;

        static readonly TimeSpan LongTimeout = TimeSpan.FromSeconds(5);
        static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
        static readonly TimeSpan Infinite = TimeSpan.FromMilliseconds(-1);

        // 16 bytes, the size of a 16-byte item
        [StructLayout(LayoutKind.Sequential)]
        struct Sixteen
        {
            public int A, B, C, D;
        }

        // 36 bytes, bigger than a 32-byte node
        [StructLayout(LayoutKind.Sequential)]
        struct ThirtySix
        {
            public int A, B, C, D, E, F, G, H, I;
        }

        class CallbackException : Exception
        {
        }

        /// <summary>
        /// A ring that shows its metadata, the node header and the node list, which a read or write that took no node must leave
        /// as they were. It reserves nodes as CircularBuffer does.
        /// </summary>
        unsafe class PeekRing : CircularBuffer
        {
            public PeekRing(string name, int nodeCount, int nodeBufferSize) : base(name, nodeCount, nodeBufferSize) { }

            public byte[] Metadata()
            {
                var bytes = new byte[NodeBufferOffset - NodeHeaderOffset];
                Marshal.Copy(new IntPtr(BufferStartPtr + NodeHeaderOffset), bytes, 0, bytes.Length);
                return bytes;
            }
        }

        // Rings whose subclass reserves nodes itself
#pragma warning disable CS0618, CS0672 // Node and the members that use it are obsolete, and tested until 3.0 removes them
        unsafe class ReadReservingRing : CircularBuffer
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

#pragma warning disable CS0618, CS0672 // Node and the members that use it are obsolete, and tested until 3.0 removes them
        unsafe class WriteReservingRing : CircularBuffer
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

        // The calls, by what they read or write. "T" is TryWrite(ref T) and TryRead(out T) of a 16-byte structure; "Func" the
        // callbacks; "T[]", "ArraySegment<T>" and "Span<T>" are of ints.
        static readonly string[] Calls =
        {
            "byte[]", "T[]", "ArraySegment<T>", "T", "IntPtr", "Func",
#if LIBRARY_SPANS
            "Span<byte>", "Span<T>",
#endif
        };

        #region The statuses

        [TestMethod]
        public void Status_Values()
        {
            Assert.AreEqual(0, (int)CircularBufferStatus.Ok);
            Assert.AreEqual(1, (int)CircularBufferStatus.TimedOut);
            Assert.AreEqual(2, (int)CircularBufferStatus.Closed);
            Assert.AreEqual(3, (int)CircularBufferStatus.TooSmall);
            CollectionAssert.AreEqual(new[] { "Ok", "TimedOut", "Closed", "TooSmall" }, Enum.GetNames(typeof(CircularBufferStatus)));
        }

        #endregion

        #region Writes

        /// <summary>
        /// An item written by each TryWrite call is read intact by TryRead and by today's Read, and an item written by today's
        /// Write is read intact by each TryRead call. The owner writes and an opener reads.
        /// </summary>
        [TestMethod]
        [DataRow("byte[]")]
        [DataRow("T[]")]
        [DataRow("ArraySegment<T>")]
        [DataRow("T")]
        [DataRow("IntPtr")]
        [DataRow("Func")]
#if LIBRARY_SPANS
        [DataRow("Span<byte>")]
        [DataRow("Span<T>")]
#endif
        public void TryWrite_EachCall_RoundTrips(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                byte[] item = Pattern(16, 1);

                Assert.AreEqual(CircularBufferStatus.Ok, TryWriteWith(call, owner, item, Second), call + ": TryWrite");
                var destination = new byte[NodeSize];
                int length;
                Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead(destination, out length, Second), call + ": TryRead of its item");
                Assert.AreEqual(item.Length, length, call + ": TryRead's length");
                CollectionAssert.AreEqual(item, Take(destination, length), call + ": what TryRead read");

                byte[] second = Pattern(16, 101);
                Assert.AreEqual(CircularBufferStatus.Ok, TryWriteWith(call, owner, second, Second), call + ": the second TryWrite");
                Assert.AreEqual(second.Length, opener.Read(destination, timeout: 1000), call + ": Read of its item");
                CollectionAssert.AreEqual(second, Take(destination, second.Length), call + ": what Read read");

                byte[] third = Pattern(16, 201);
                Assert.AreEqual(third.Length, owner.Write(third, timeout: 1000), call + ": Write");
                Read read = TryReadWith(call, opener, 16 / ElementSize(call), Second);
                Assert.AreEqual(CircularBufferStatus.Ok, read.Status, call + ": TryRead of Write's item");
                Assert.AreEqual(call == "T" ? 16 : 16 / ElementSize(call), read.Length, call + ": TryRead's length, in its unit");
                CollectionAssert.AreEqual(third, Take(read.Got, 16), call + ": what TryRead read");

                Assert.AreEqual(CircularBufferStatus.TimedOut, opener.TryRead(destination, out length, TimeSpan.Zero), call + ": the ring should be empty");
            }
        }

        /// <summary>
        /// A TryWrite with a timeout of 100 ms to a full ring returns TimedOut after 100 ms, within one slice.
        /// </summary>
        [TestMethod]
        public void TryWrite_FullRing_TimesOut()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            {
                Fill(owner);
                // The first call compiles what it calls; do that before the timed one
                Assert.AreEqual(CircularBufferStatus.TimedOut, owner.TryWrite(Pattern(8, 1), TimeSpan.Zero));

                var timer = Stopwatch.StartNew();
                CircularBufferStatus status = owner.TryWrite(Pattern(8, 1), TimeSpan.FromMilliseconds(100));
                timer.Stop();

                Console.WriteLine("TryWrite(100 ms) to a full ring returned {0} after {1} ms", status, timer.ElapsedMilliseconds);
                Assert.AreEqual(CircularBufferStatus.TimedOut, status);
                AssertWithin(timer.ElapsedMilliseconds, TimedLower, TimedUpper, "TryWrite(100 ms) to a full ring");
            }
        }

        /// <summary>
        /// The owner closes a full ring: an opener's TryWrite with a 5 s timeout returns Closed at once.
        /// </summary>
        [TestMethod]
        public void TryWrite_FullRingAfterOwnerClosed_ClosedAtOnce()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                Fill(owner);
                owner.Close();
                Assert.IsTrue(opener.ShuttingDown);
                Assert.AreEqual(CircularBufferStatus.Closed, opener.TryWrite(Pattern(8, 1), TimeSpan.Zero), "The first call compiles what it calls");

                var timer = Stopwatch.StartNew();
                CircularBufferStatus status = opener.TryWrite(Pattern(8, 1), LongTimeout);
                timer.Stop();

                Console.WriteLine("TryWrite(5 s) to a full ring after the owner closed returned {0} after {1} ms", status, timer.ElapsedMilliseconds);
                Assert.AreEqual(CircularBufferStatus.Closed, status);
                TimeBound.Below(timer.ElapsedMilliseconds, SoonLimit, "TryWrite(5 s) took " + timer.ElapsedMilliseconds + " ms");
            }
        }

        /// <summary>
        /// The owner closes with room left: an opener's TryWrite still writes, and returns Ok, as Write does.
        /// </summary>
        [TestMethod]
        public void TryWrite_RoomAfterOwnerClosed_Ok()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                owner.Close();
                Assert.IsTrue(opener.ShuttingDown);

                byte[] item = Pattern(8, 1);
                Assert.AreEqual(CircularBufferStatus.Ok, opener.TryWrite(item, LongTimeout));
                var destination = new byte[NodeSize];
                int length;
                Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead(destination, out length, TimeSpan.Zero));
                CollectionAssert.AreEqual(item, Take(destination, length));
            }
        }

        /// <summary>
        /// An empty source posts an empty item, Ok; the next TryRead skips it and gets the item after.
        /// </summary>
        [TestMethod]
        [DataRow("byte[]")]
        [DataRow("T[]")]
        [DataRow("ArraySegment<T>")]
        [DataRow("IntPtr")]
#if LIBRARY_SPANS
        [DataRow("Span<byte>")]
        [DataRow("Span<T>")]
#endif
        public void TryWrite_EmptySource_PostsAnEmptyItem(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                Assert.AreEqual(CircularBufferStatus.Ok, TryWriteWith(call, owner, new byte[0], TimeSpan.Zero), call + ": TryWrite of nothing");
                Assert.AreEqual(1, Queued(owner), call + ": the empty item should be posted");

                byte[] item = Pattern(8, 1);
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(item, TimeSpan.Zero));
                var destination = new byte[NodeSize];
                int length;
                Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead(destination, out length, TimeSpan.Zero), call + ": TryRead after the empty item");
                CollectionAssert.AreEqual(item, Take(destination, length), call + ": TryRead should skip the empty item");
                Assert.AreEqual(0, Queued(owner), call + ": both items taken");
            }
        }

        /// <summary>
        /// A source one byte, one element or one structure field too big for a node throws ArgumentException naming both sizes,
        /// at once on a full ring with a 5 s timeout, and leaves the ring's metadata as it was, as it does with a token already
        /// cancelled and with a node free: the next read and write work.
        /// </summary>
        [TestMethod]
        [DataRow("byte[]", 33)]
        [DataRow("T[]", 36)]
        [DataRow("ArraySegment<T>", 36)]
        [DataRow("T", 36)]
        [DataRow("IntPtr", 33)]
#if LIBRARY_SPANS
        [DataRow("Span<byte>", 33)]
        [DataRow("Span<T>", 36)]
#endif
        public void TryWrite_SourceBiggerThanANode_Throws(string call, int bytes)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new PeekRing(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                byte[] first = Fill(owner);
                byte[] before = owner.Metadata();

                Action<CancellationToken> tooBig = token =>
                {
                    if (call == "T")
                    {
                        var big = new ThirtySix();
                        owner.TryWrite(ref big, LongTimeout, token);
                    }
                    else
                        TryWriteWith(call, owner, Pattern(bytes, 1), LongTimeout, token);
                };
                var timer = Stopwatch.StartNew();
                ArgumentException thrown = Assert.ThrowsExactly<ArgumentException>(() => tooBig(CancellationToken.None), call);
                timer.Stop();

                Console.WriteLine("{0}: {1} after {2} ms", call, thrown.Message, timer.ElapsedMilliseconds);
                StringAssert.Contains(thrown.Message, bytes + " bytes", call + ": the source's size");
                StringAssert.Contains(thrown.Message, "holds " + NodeSize, call + ": the node's size");
                StringAssert.Contains(thrown.Message, name, call + ": the buffer's name");
                Assert.AreEqual(call == "T" ? "T" : call == "IntPtr" ? "length" : "source", thrown.ParamName, call);
                TimeBound.Below(timer.ElapsedMilliseconds, PromptLimit, call + ": it should throw before it waits, but took " + timer.ElapsedMilliseconds + " ms");
                CollectionAssert.AreEqual(before, owner.Metadata(), call + ": the ring's metadata changed");
                using (var cancelled = new CancellationTokenSource())
                {
                    cancelled.Cancel();
                    Assert.ThrowsExactly<ArgumentException>(() => tooBig(cancelled.Token), call + ", with a token already cancelled");
                }
                CollectionAssert.AreEqual(before, owner.Metadata(), call + ", with a token already cancelled: the ring's metadata changed");

                var destination = new byte[NodeSize];
                int length;
                Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead(destination, out length, TimeSpan.Zero), call + ": the next read");
                CollectionAssert.AreEqual(first, Take(destination, length), call + ": the first item");

                // With a node free, the same, before the node is taken
                before = owner.Metadata();
                Assert.ThrowsExactly<ArgumentException>(() => tooBig(CancellationToken.None), call + ", with a node free");
                CollectionAssert.AreEqual(before, owner.Metadata(), call + ", with a node free: the ring's metadata changed");
                byte[] next = Pattern(NodeSize, 200);
                Assert.AreEqual(CircularBufferStatus.Ok, TryWriteWith(call == "T" ? "byte[]" : call, owner, next, TimeSpan.Zero), call + ": the next write, of a whole node");
            }
        }

        /// <summary>
        /// A write callback's return below 0 or over the node's size is held to 0 to NodeBufferSize, as Write(Func) holds it: the
        /// call's length and the item posted.
        /// </summary>
        [TestMethod]
        [DataRow(-1, 0)]
        [DataRow(NodeSize + 1, NodeSize)]
        public void TryWrite_CallbackReturnOutOfRange_HeldToTheNode(int returned, int held)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                byte[] node = Pattern(NodeSize, 1);
                int length;
                int size = -1;
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite((p, s) => { size = s; Marshal.Copy(node, 0, p, node.Length); return returned; }, out length, TimeSpan.Zero));
                Assert.AreEqual(NodeSize, size, "The callback gets the node's size");
                Assert.AreEqual(held, length, "TryWrite's length for a callback that returned " + returned);
                Assert.AreEqual(1, Queued(owner), "The item posted, empty or not");

                byte[] marker = Pattern(4, 99);
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(marker, TimeSpan.Zero));
                var destination = new byte[NodeSize];
                Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead(destination, out length, TimeSpan.Zero));
                if (held == 0)
                    CollectionAssert.AreEqual(marker, Take(destination, length), "The empty item should be skipped");
                else
                {
                    CollectionAssert.AreEqual(node, Take(destination, length), "The item held to the node's size");
                    Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead(destination, out length, TimeSpan.Zero));
                    CollectionAssert.AreEqual(marker, Take(destination, length));
                }
            }
        }

        /// <summary>
        /// A write callback that throws: the exception reaches the caller, the node is posted empty, and readers skip it.
        /// </summary>
        [TestMethod]
        public void TryWrite_CallbackThrows_PostsEmptyAndRethrows()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                int length;
                Assert.ThrowsExactly<CallbackException>(() => owner.TryWrite((p, s) => { throw new CallbackException(); }, out length, TimeSpan.Zero));
                Assert.AreEqual(1, Queued(owner), "The node should be posted, empty");

                byte[] marker = Pattern(4, 99);
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(marker, TimeSpan.Zero));
                var destination = new byte[NodeSize];
                Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead(destination, out length, TimeSpan.Zero));
                CollectionAssert.AreEqual(marker, Take(destination, length), "The empty node should be skipped");
            }
        }

        #endregion

        #region Reads

        /// <summary>
        /// A TryRead with a timeout of 100 ms of an empty ring returns TimedOut after 100 ms, within one slice, with length 0.
        /// </summary>
        [TestMethod]
        public void TryRead_EmptyRing_TimesOut()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            {
                var destination = new byte[NodeSize];
                int length;
                Assert.AreEqual(CircularBufferStatus.TimedOut, owner.TryRead(destination, out length, TimeSpan.Zero), "The first call compiles what it calls");

                var timer = Stopwatch.StartNew();
                CircularBufferStatus status = owner.TryRead(destination, out length, TimeSpan.FromMilliseconds(100));
                timer.Stop();

                Console.WriteLine("TryRead(100 ms) of an empty ring returned {0} after {1} ms", status, timer.ElapsedMilliseconds);
                Assert.AreEqual(CircularBufferStatus.TimedOut, status);
                Assert.AreEqual(0, length);
                AssertWithin(timer.ElapsedMilliseconds, TimedLower, TimedUpper, "TryRead(100 ms) of an empty ring");
            }
        }

        /// <summary>
        /// The owner closes with two items left: an opener's TryRead gets both, Ok, then returns Closed at once with a 5 s
        /// timeout.
        /// </summary>
        [TestMethod]
        public void TryRead_OwnerClosedWithItemsLeft_ReadsThemThenClosed()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                byte[] first = Pattern(8, 1), second = Pattern(12, 50);
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(first, TimeSpan.Zero));
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(second, TimeSpan.Zero));
                owner.Close();
                Assert.IsTrue(opener.ShuttingDown);

                var destination = new byte[NodeSize];
                int length;
                Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead(destination, out length, LongTimeout));
                CollectionAssert.AreEqual(first, Take(destination, length));
                Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead(destination, out length, LongTimeout));
                CollectionAssert.AreEqual(second, Take(destination, length));

                var timer = Stopwatch.StartNew();
                CircularBufferStatus status = opener.TryRead(destination, out length, LongTimeout);
                timer.Stop();

                Console.WriteLine("TryRead(5 s) of the empty ring after the owner closed returned {0} after {1} ms", status, timer.ElapsedMilliseconds);
                Assert.AreEqual(CircularBufferStatus.Closed, status);
                Assert.AreEqual(0, length);
                TimeBound.Below(timer.ElapsedMilliseconds, SoonLimit, "TryRead(5 s) took " + timer.ElapsedMilliseconds + " ms");
            }
        }

        /// <summary>
        /// An empty item, from today's Write of an empty array, then an item: TryRead skips the empty one and gets the item.
        /// </summary>
        [TestMethod]
        public void TryRead_SkipsEmptyItems()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                Assert.AreEqual(0, owner.Write(new byte[0], timeout: 0));
                byte[] item = Pattern(8, 1);
                Assert.AreEqual(item.Length, owner.Write(item, timeout: 0));
                Assert.AreEqual(2, Queued(owner));

                var destination = new byte[NodeSize];
                int length;
                Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead(destination, out length, TimeSpan.Zero));
                CollectionAssert.AreEqual(item, Take(destination, length));
                Assert.AreEqual(0, Queued(owner));
            }
        }

        /// <summary>
        /// A read callback gets the item's length, for items of 1 byte, 100 bytes and a whole node, and the call's length is what
        /// the callback returns, unchecked: 7, -1 and more than a node.
        /// </summary>
        [TestMethod]
        public void TryRead_Callback_GetsTheItemsLength()
        {
            const int bigNode = 128;
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, bigNode))
            using (var opener = new CircularBuffer(name))
            {
                int[] sizes = { 1, 100, bigNode }, returns = { 7, -1, bigNode + 1 };
                for (int i = 0; i < sizes.Length; i++)
                {
                    int size = sizes[i], returned = returns[i];
                    byte[] item = Pattern(size, (byte)size);
                    Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(item, TimeSpan.Zero));
                    int given = -1;
                    byte[] got = null;
                    int length;
                    Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead((p, n) =>
                    {
                        given = n;
                        got = new byte[n];
                        Marshal.Copy(p, got, 0, n);
                        return returned;
                    }, out length, TimeSpan.Zero), size + " bytes");
                    Assert.AreEqual(size, given, "The callback's length for an item of " + size + " bytes");
                    CollectionAssert.AreEqual(item, got, size + " bytes");
                    Assert.AreEqual(returned, length, "The call's length is the callback's return");
                }
            }
        }

        /// <summary>
        /// A destination one byte, one element, or for the structure call one byte, smaller than the next item: TooSmall, the
        /// length the item's size in the call's unit, nothing copied and the ring's metadata as it was. The next read with room
        /// gets the whole item, and then the item after it.
        /// </summary>
        [TestMethod]
        [DataRow("byte[]")]
        [DataRow("T[]")]
        [DataRow("ArraySegment<T>")]
        [DataRow("T")]
        [DataRow("IntPtr")]
#if LIBRARY_SPANS
        [DataRow("Span<byte>")]
        [DataRow("Span<T>")]
#endif
        public void TryRead_DestinationTooSmall_TooSmallAndTheItemStays(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new PeekRing(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                // 16 bytes, or 17 for the 16-byte structure
                byte[] item = Pattern(call == "T" ? 17 : 16, 1);
                byte[] after = Pattern(8, 100);
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(item, TimeSpan.Zero));
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(after, TimeSpan.Zero));
                byte[] before = owner.Metadata();

                int size = 16 / ElementSize(call);
                Read read = TryReadWith(call, opener, size - 1, LongTimeout);
                Assert.AreEqual(CircularBufferStatus.TooSmall, read.Status, call);
                Assert.AreEqual(call == "T" ? 17 : size, read.Length, call + ": the item's size in the call's unit");
                if (call != "T")
                    Assert.IsTrue(read.Got.All(b => b == Untouched), call + ": nothing should be copied");
                CollectionAssert.AreEqual(before, owner.Metadata(), call + ": the ring's metadata changed");

                if (call == "T")
                {
                    var destination = new byte[NodeSize];
                    int length;
                    Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead(destination, out length, TimeSpan.Zero), call + ": the next read");
                    CollectionAssert.AreEqual(item, Take(destination, length), call + ": the whole item");
                }
                else
                {
                    read = TryReadWith(call, opener, size, TimeSpan.Zero);
                    Assert.AreEqual(CircularBufferStatus.Ok, read.Status, call + ": the next read, with room");
                    Assert.AreEqual(size, read.Length, call);
                    CollectionAssert.AreEqual(item, Take(read.Got, item.Length), call + ": the whole item");
                }
                read = TryReadWith("byte[]", opener, NodeSize, TimeSpan.Zero);
                Assert.AreEqual(CircularBufferStatus.Ok, read.Status, call + ": the read after");
                CollectionAssert.AreEqual(after, Take(read.Got, read.Length), call + ": the item after");
            }
        }

        /// <summary>
        /// TooSmall on one instance leaves the item for another reader: a second instance in this process, or one in another
        /// process, gets the whole item, and then the items after it, in order.
        /// </summary>
        [TestMethod]
        [DataRow("this process")]
        [DataRow("another process")]
        public void TryRead_TooSmall_AnotherReaderGetsTheItem(string where)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                byte[] item = Pattern(20, 1);
                byte[][] after = { Pattern(6, 100), Pattern(10, 150) };
                foreach (byte[] queued in new[] { item, after[0], after[1] })
                    Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(queued, TimeSpan.Zero));
                int length;
                Assert.AreEqual(CircularBufferStatus.TooSmall, owner.TryRead(new byte[19], out length, TimeSpan.Zero));
                Assert.AreEqual(item.Length, length);

                if (where == "this process")
                {
                    foreach (byte[] expected in new[] { item, after[0], after[1] })
                    {
                        var destination = new byte[NodeSize];
                        Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead(destination, out length, TimeSpan.Zero));
                        CollectionAssert.AreEqual(expected, Take(destination, length));
                    }
                }
                else
                {
                    using (var peer = PeerProcess.Start())
                    {
                        peer.Ok("open circular " + name);
                        foreach (byte[] expected in new[] { item, after[0], after[1] })
                            Assert.AreEqual("Ok " + expected.Length + " " + PeerProtocol.ToHex(expected), peer.Ok("tryread " + NodeSize + " 1000"));
                        peer.Exit();
                    }
                }
                Assert.AreEqual(0, Queued(owner));
            }
        }

        /// <summary>
        /// A destination of 0 elements gets TooSmall and the next item's size, and one of that size then gets the item.
        /// </summary>
        [TestMethod]
        [DataRow("byte[]")]
        [DataRow("T[]")]
        [DataRow("ArraySegment<T>")]
        [DataRow("IntPtr")]
#if LIBRARY_SPANS
        [DataRow("Span<byte>")]
        [DataRow("Span<T>")]
#endif
        public void TryRead_ZeroCapacity_GivesTheNextItemsSize(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                byte[] item = Pattern(24, 1);
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(item, TimeSpan.Zero));

                Read read = TryReadWith(call, opener, 0, TimeSpan.Zero);
                Assert.AreEqual(CircularBufferStatus.TooSmall, read.Status, call);
                Assert.AreEqual(24 / ElementSize(call), read.Length, call + ": the item's size in the call's unit");

                int size = read.Length;
                read = TryReadWith(call, opener, size, TimeSpan.Zero);
                Assert.AreEqual(CircularBufferStatus.Ok, read.Status, call);
                Assert.AreEqual(size, read.Length, call + ": the length of the read with room");
                CollectionAssert.AreEqual(item, Take(read.Got, item.Length), call);
            }
        }

        /// <summary>
        /// A 10-byte item read into an int[2] and into an int[3]: Ok, with 2 whole elements, and its last 2 bytes not copied, as
        /// Read&lt;T&gt;(T[]) reads it.
        /// </summary>
        [TestMethod]
        [DataRow(2)]
        [DataRow(3)]
        public void TryRead_ItemNotWholeElements_AsRead(int elements)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                byte[] item = Pattern(10, 1);
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(item, TimeSpan.Zero));

                int[] destination = Enumerable.Repeat(UntouchedInt, elements).ToArray();
                int length;
                Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead(destination, out length, TimeSpan.Zero));
                Assert.AreEqual(2, length);
                CollectionAssert.AreEqual(Take(item, 8), Take(Bytes(destination), 8));
                Assert.IsTrue(destination.Skip(2).All(e => e == UntouchedInt), "The elements past the item's whole ones");
                Assert.AreEqual(0, Queued(owner), "The item is taken");
            }
        }

        /// <summary>
        /// The same 10-byte item through each typed call: into 1 element, TooSmall with 2, its whole elements, nothing copied and
        /// the item left; into 2 and 3, Ok with 2, its last 2 bytes not copied. The array call into 2 and 3 is
        /// TryRead_ItemNotWholeElements_AsRead.
        /// </summary>
        [TestMethod]
        [DataRow("T[]", 1)]
        [DataRow("ArraySegment<T>", 1)]
        [DataRow("ArraySegment<T>", 2)]
        [DataRow("ArraySegment<T>", 3)]
#if LIBRARY_SPANS
        [DataRow("Span<T>", 1)]
        [DataRow("Span<T>", 2)]
        [DataRow("Span<T>", 3)]
#endif
        public void TryRead_ItemNotWholeElements_EachTypedCall(string call, int elements)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                byte[] item = Pattern(10, 1);
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(item, TimeSpan.Zero));

                Read read = TryReadWith(call, opener, elements, TimeSpan.Zero);
                Assert.AreEqual(2, read.Length, call + " into " + elements + ": the item's whole elements");
                if (elements < 2)
                {
                    Assert.AreEqual(CircularBufferStatus.TooSmall, read.Status, call + " into " + elements);
                    Assert.IsTrue(read.Got.All(b => b == Untouched), call + " into " + elements + ": nothing copied");
                    Assert.AreEqual(1, Queued(owner), call + " into " + elements + ": the item is left");
                    var whole = new byte[NodeSize];
                    int length;
                    Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead(whole, out length, TimeSpan.Zero), call + " into " + elements + ": the read after");
                    CollectionAssert.AreEqual(item, Take(whole, length), call + " into " + elements + ": the item left, whole");
                }
                else
                {
                    Assert.AreEqual(CircularBufferStatus.Ok, read.Status, call + " into " + elements);
                    CollectionAssert.AreEqual(Take(item, 8), Take(read.Got, 8), call + " into " + elements + ": the whole elements");
                    Assert.IsTrue(read.Got.Skip(8).All(b => b == Untouched), call + " into " + elements + ": the bytes past the whole elements");
                    Assert.AreEqual(0, Queued(owner), call + " into " + elements + ": the item is taken");
                }
            }
        }

        /// <summary>
        /// A 2-byte item read as ints, into 0 elements and into 1: the item holds no whole element, so it fits either
        /// destination, the empty one included. Ok, with a length of 0, nothing copied and the item taken; the next read gets the
        /// item after it whole.
        /// </summary>
        [TestMethod]
        [DataRow("T[]", 0)]
        [DataRow("T[]", 1)]
        [DataRow("ArraySegment<T>", 0)]
        [DataRow("ArraySegment<T>", 1)]
#if LIBRARY_SPANS
        [DataRow("Span<T>", 0)]
        [DataRow("Span<T>", 1)]
#endif
        public void TryRead_ItemWithNoWholeElement_OkAndTaken(string call, int capacity)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                byte[] item = Pattern(2, 1);
                byte[] after = Pattern(8, 100);
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(item, TimeSpan.Zero));
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(after, TimeSpan.Zero));

                Read read = TryReadWith(call, opener, capacity, TimeSpan.Zero);
                Assert.AreEqual(CircularBufferStatus.Ok, read.Status, call + " of " + capacity);
                Assert.AreEqual(0, read.Length, call + " of " + capacity + ": no whole element");
                Assert.IsTrue(read.Got.All(b => b == Untouched), call + " of " + capacity + ": nothing should be copied");
                Assert.AreEqual(1, Queued(owner), call + " of " + capacity + ": the item is taken and the one after it left");

                read = TryReadWith(call, opener, after.Length / sizeof(int), TimeSpan.Zero);
                Assert.AreEqual(CircularBufferStatus.Ok, read.Status, call + ": the next read");
                Assert.AreEqual(after.Length / sizeof(int), read.Length, call + ": the next read");
                CollectionAssert.AreEqual(after, read.Got, call + ": the item after, whole");
                Assert.AreEqual(0, Queued(owner), call + ": the ring is empty");
            }
        }

        /// <summary>
        /// TryRead(out T) of an item bigger than T: TooSmall with its size, and the item stays; of one shorter than T: Ok with its
        /// size, reading all of T from the node as Read(out T) does, the bytes past the item what the node held before; of one of
        /// T's size: Ok.
        /// </summary>
        [TestMethod]
        public void TryReadStruct_ItemSizes()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                // Each node first holds 16 known bytes, and the ring comes round to its first node
                var held = new byte[NodeCount][];
                var scratch = new byte[NodeSize];
                for (int i = 0; i < NodeCount; i++)
                {
                    held[i] = Pattern(16, (byte)(200 + 16 * i));
                    Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(held[i], TimeSpan.Zero));
                    Assert.AreEqual(16, owner.Read(scratch, timeout: 0));
                }

                // In the first three nodes
                byte[] bigger = Pattern(20, 1), shorter = Pattern(12, 50), exact = Pattern(16, 100);
                foreach (byte[] item in new[] { bigger, shorter, exact })
                    Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(item, TimeSpan.Zero));

                Sixteen value;
                int length;
                Assert.AreEqual(CircularBufferStatus.TooSmall, opener.TryRead(out value, out length, TimeSpan.Zero), "An item bigger than T");
                Assert.AreEqual(20, length);
                Assert.AreEqual(default(Sixteen), value);
                var destination = new byte[NodeSize];
                Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead(destination, out length, TimeSpan.Zero), "The bigger item stays");
                CollectionAssert.AreEqual(bigger, Take(destination, length));

                Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead(out value, out length, TimeSpan.Zero), "An item shorter than T");
                Assert.AreEqual(12, length);
                CollectionAssert.AreEqual(shorter.Concat(held[1].Skip(12)).ToArray(), FastStructure.ToBytes(ref value), "The item, then the rest of its node");

                Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead(out value, out length, TimeSpan.Zero), "An item of T's size");
                Assert.AreEqual(16, length);
                CollectionAssert.AreEqual(exact, FastStructure.ToBytes(ref value));
            }
        }

        /// <summary>
        /// TryRead(out T) of a structure bigger than a node throws ArgumentException before it waits, and before it looks at a
        /// token already cancelled; with an item waiting, the item stays, and the ring's metadata is as it was.
        /// </summary>
        [TestMethod]
        public void TryReadStruct_TBiggerThanANode_Throws()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new PeekRing(name, NodeCount, NodeSize))
            {
                var timer = Stopwatch.StartNew();
                ThirtySix value;
                int length;
                ArgumentException thrown = Assert.ThrowsExactly<ArgumentException>(() => owner.TryRead(out value, out length, LongTimeout));
                timer.Stop();
                Console.WriteLine("{0} after {1} ms", thrown.Message, timer.ElapsedMilliseconds);
                Assert.AreEqual("T", thrown.ParamName);
                StringAssert.Contains(thrown.Message, "36 bytes");
                StringAssert.Contains(thrown.Message, "holds " + NodeSize);
                TimeBound.Below(timer.ElapsedMilliseconds, PromptLimit, "It should throw before it waits, but took " + timer.ElapsedMilliseconds + " ms");
                using (var cancelled = new CancellationTokenSource())
                {
                    cancelled.Cancel();
                    Assert.ThrowsExactly<ArgumentException>(() => owner.TryRead(out value, out length, LongTimeout, cancelled.Token), "With a token already cancelled");
                }

                // With an item waiting: the same, and the item stays, whole
                byte[] item = Pattern(20, 1);
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(item, TimeSpan.Zero));
                byte[] before = owner.Metadata();
                Assert.ThrowsExactly<ArgumentException>(() => owner.TryRead(out value, out length, LongTimeout), "With an item waiting");
                CollectionAssert.AreEqual(before, owner.Metadata(), "With an item waiting: the ring's metadata changed");
                var destination = new byte[NodeSize];
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryRead(destination, out length, TimeSpan.Zero));
                CollectionAssert.AreEqual(item, Take(destination, length), "The item waiting, read after");
            }
        }

        #endregion

        #region Timeouts

        /// <summary>
        /// TimeSpan.Zero looks once without waiting: a read of an empty ring and a write to a full one each return TimedOut. Of
        /// 10 calls of each, the median takes under 1 ms, where a call that waited a slice would take 10 ms or more, and at most
        /// one takes 15 ms or more, as a pause of the test's process can make one.
        /// </summary>
        [TestMethod]
        public void Timeout_Zero_LooksOnce()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, 2, NodeSize))
            {
                var destination = new byte[NodeSize];
                int length;
                // The first calls compile what they call
                Assert.AreEqual(CircularBufferStatus.TimedOut, owner.TryRead(destination, out length, TimeSpan.Zero));
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(Pattern(8, 1), TimeSpan.Zero));
                Assert.AreEqual(CircularBufferStatus.TimedOut, owner.TryWrite(Pattern(8, 1), TimeSpan.Zero));

                byte[] item = Pattern(8, 1);
                var writes = new List<long>();
                for (int i = 0; i < 10; i++)
                {
                    var timer = Stopwatch.StartNew();
                    CircularBufferStatus status = owner.TryWrite(item, TimeSpan.Zero);
                    timer.Stop();
                    Assert.AreEqual(CircularBufferStatus.TimedOut, status, "A write to the full ring");
                    writes.Add(timer.ElapsedTicks * 1000000 / Stopwatch.Frequency);
                }
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryRead(destination, out length, TimeSpan.Zero));
                var reads = new List<long>();
                for (int i = 0; i < 10; i++)
                {
                    var timer = Stopwatch.StartNew();
                    CircularBufferStatus status = owner.TryRead(destination, out length, TimeSpan.Zero);
                    timer.Stop();
                    Assert.AreEqual(CircularBufferStatus.TimedOut, status, "A read of the empty ring");
                    reads.Add(timer.ElapsedTicks * 1000000 / Stopwatch.Frequency);
                }

                writes.Sort();
                reads.Sort();
                Console.WriteLine("10 writes took {0} to {1} us each, median {2}; 10 reads {3} to {4} us, median {5}", writes.Min(), writes.Max(), writes[5], reads.Min(), reads.Max(), reads[5]);
                TimeBound.Below(writes[8], 15000, "Two writes took 15 ms or more: " + writes[9] + " and " + writes[8] + " us");
                TimeBound.Below(reads[8], 15000, "Two reads took 15 ms or more: " + reads[9] + " and " + reads[8] + " us");
                TimeBound.Below(writes[5], 1000, "The median write took " + writes[5] + " us");
                TimeBound.Below(reads[5], 1000, "The median read took " + reads[5] + " us");
            }
        }

        /// <summary>
        /// Timeout.InfiniteTimeSpan waits past a second: a read gets an item written 1.5 s later, and a write gets a node freed
        /// 1.5 s later.
        /// </summary>
        [TestMethod]
        [DataRow("Read")]
        [DataRow("Write")]
        public void Timeout_Infinite_WaitsPastASecond(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                byte[] item = Pattern(8, 1);
                var destination = new byte[NodeSize];
                int length = 0;
                if (call == "Write")
                    Fill(owner);
                var timer = Stopwatch.StartNew();
                Task<CircularBufferStatus> waiting = Start(call == "Read"
                    ? (Func<CircularBufferStatus>)(() => opener.TryRead(destination, out length, Infinite))
                    : () => opener.TryWrite(item, Infinite));

                Thread.Sleep(1500);
                Assert.IsFalse(waiting.IsCompleted, call + " should still be waiting");
                if (call == "Read")
                    Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(item, TimeSpan.Zero));
                else
                    Assert.AreEqual(8, owner.Read(new byte[NodeSize], timeout: 0), "A read of one of the ring's items");

                Assert.IsTrue(Finished(waiting), call + " should return");
                Console.WriteLine("{0} returned {1} after {2} ms", call, waiting.Result, timer.ElapsedMilliseconds);
                Assert.AreEqual(CircularBufferStatus.Ok, waiting.Result, call);
                Assert.IsTrue(timer.ElapsedMilliseconds >= 1500 - 16, call + " returned after " + timer.ElapsedMilliseconds + " ms");
                if (call == "Read")
                    CollectionAssert.AreEqual(item, Take(destination, length));
            }
        }

        /// <summary>
        /// -2 ms, -1.5 ms, Int32.MaxValue ms and one tick, and Int32.MaxValue + 1 ms, for a read with an item waiting and a write
        /// with a node free: each throws ArgumentOutOfRangeException for timeout before anything waits or changes, and before the
        /// call looks at a token already cancelled. -1.5 ms and
        /// Int32.MaxValue ms and one tick would pass a check made after truncating to milliseconds.
        /// </summary>
        [TestMethod]
        [DataRow("Read", -20000L)]
        [DataRow("Read", -15000L)]
        [DataRow("Read", int.MaxValue * 10000L + 1)]
        [DataRow("Read", (int.MaxValue + 1L) * 10000)]
        [DataRow("Write", -20000L)]
        [DataRow("Write", -15000L)]
        [DataRow("Write", int.MaxValue * 10000L + 1)]
        [DataRow("Write", (int.MaxValue + 1L) * 10000)]
        public void Timeout_OutOfRange_Throws(string call, long ticks)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new PeekRing(name, NodeCount, NodeSize))
            {
                byte[] item = Pattern(8, 1);
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(item, TimeSpan.Zero));
                byte[] before = owner.Metadata();
                TimeSpan timeout = TimeSpan.FromTicks(ticks);

                int length;
                ArgumentOutOfRangeException thrown = call == "Read"
                    ? Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => owner.TryRead(new byte[NodeSize], out length, timeout))
                    : Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => owner.TryWrite(item, timeout));
                Assert.AreEqual("timeout", thrown.ParamName, call + " " + timeout);
                StringAssert.Contains(thrown.Message, "from zero to Int32.MaxValue milliseconds, or Timeout.InfiniteTimeSpan", call + " " + timeout);
                CollectionAssert.AreEqual(before, owner.Metadata(), call + " " + timeout + ": the ring's metadata changed");

                using (var cancelled = new CancellationTokenSource())
                {
                    cancelled.Cancel();
                    thrown = call == "Read"
                        ? Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => owner.TryRead(new byte[NodeSize], out length, timeout, cancelled.Token))
                        : Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => owner.TryWrite(item, timeout, cancelled.Token));
                }
                Assert.AreEqual("timeout", thrown.ParamName, call + " " + timeout + ", with a token already cancelled");
                CollectionAssert.AreEqual(before, owner.Metadata(), call + " " + timeout + ", with a token already cancelled: the ring's metadata changed");
            }
        }

        /// <summary>
        /// -1 ms (Timeout.InfiniteTimeSpan), 0 and Int32.MaxValue ms are accepted, for a read with an item waiting and a write
        /// with a node free.
        /// </summary>
        [TestMethod]
        [DataRow("Read", -10000L)]
        [DataRow("Read", 0L)]
        [DataRow("Read", int.MaxValue * 10000L)]
        [DataRow("Write", -10000L)]
        [DataRow("Write", 0L)]
        [DataRow("Write", int.MaxValue * 10000L)]
        public void Timeout_Limits_Accepted(string call, long ticks)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            {
                byte[] item = Pattern(8, 1);
                TimeSpan timeout = TimeSpan.FromTicks(ticks);
                if (call == "Read")
                {
                    Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(item, TimeSpan.Zero));
                    var destination = new byte[NodeSize];
                    int length;
                    Assert.AreEqual(CircularBufferStatus.Ok, owner.TryRead(destination, out length, timeout), "TryRead with " + timeout);
                    CollectionAssert.AreEqual(item, Take(destination, length));
                }
                else
                {
                    Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(item, timeout), "TryWrite with " + timeout);
                    Assert.AreEqual(1, Queued(owner));
                }
            }
        }

        /// <summary>
        /// The conversion every Try call's timeout goes through: whole milliseconds, a fraction truncated (one tick and 0.9999 ms
        /// give 0, 1.5 ms gives 1), -1 ms Timeout.Infinite, and Int32.MaxValue ms itself.
        /// </summary>
        [TestMethod]
        [DataRow(1L, 0)]
        [DataRow(9999L, 0)]
        [DataRow(15000L, 1)]
        [DataRow(-10000L, -1)]
        [DataRow(int.MaxValue * 10000L, int.MaxValue)]
        public void Timeout_Conversion_TruncatesToWholeMilliseconds(long ticks, int milliseconds)
        {
            Assert.AreEqual(milliseconds, WaitTimeout.ToMilliseconds(TimeSpan.FromTicks(ticks)));
        }

        /// <summary>
        /// A null array or callback, a default segment, and a negative length or capacity: each call throws ArgumentNullException or
        /// ArgumentOutOfRangeException naming the argument, before it looks at its token, which is already cancelled, and with
        /// the ring's metadata as it was.
        /// </summary>
        [TestMethod]
        [DataRow("TryWrite T[]", "source")]
        [DataRow("TryWrite ArraySegment<T>", "source")]
        [DataRow("TryWrite IntPtr", "length")]
        [DataRow("TryWrite Func", "writeFunc")]
        [DataRow("TryRead T[]", "destination")]
        [DataRow("TryRead ArraySegment<T>", "destination")]
        [DataRow("TryRead IntPtr", "capacity")]
        [DataRow("TryRead Func", "readFunc")]
        public void Arguments_Invalid_ThrowBeforeTheToken(string call, string parameter)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new PeekRing(name, NodeCount, NodeSize))
            using (var cancel = new CancellationTokenSource())
            {
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(Pattern(8, 1), TimeSpan.Zero), "An item for the reads");
                byte[] before = owner.Metadata();
                cancel.Cancel();
                CancellationToken token = cancel.Token;
                int length;
                IntPtr memory = Marshal.AllocHGlobal(NodeSize);
                try
                {
                    Action invalid;
                    switch (call)
                    {
                        case "TryWrite T[]": invalid = () => owner.TryWrite((int[])null, Second, token); break;
                        case "TryWrite ArraySegment<T>": invalid = () => owner.TryWrite(default(ArraySegment<int>), Second, token); break;
                        case "TryWrite IntPtr": invalid = () => owner.TryWrite(memory, -1, Second, token); break;
                        case "TryWrite Func": invalid = () => owner.TryWrite((Func<IntPtr, int, int>)null, out length, Second, token); break;
                        case "TryRead T[]": invalid = () => owner.TryRead((int[])null, out length, Second, token); break;
                        case "TryRead ArraySegment<T>": invalid = () => owner.TryRead(default(ArraySegment<int>), out length, Second, token); break;
                        case "TryRead IntPtr": invalid = () => owner.TryRead(memory, -1, out length, Second, token); break;
                        case "TryRead Func": invalid = () => owner.TryRead((Func<IntPtr, int, int>)null, out length, Second, token); break;
                        default: throw new ArgumentException("Unknown call: " + call);
                    }

                    ArgumentException thrown = parameter == "length" || parameter == "capacity"
                        ? Assert.ThrowsExactly<ArgumentOutOfRangeException>(invalid, call)
                        : (ArgumentException)Assert.ThrowsExactly<ArgumentNullException>(invalid, call);
                    Assert.AreEqual(parameter, thrown.ParamName, call);
                    CollectionAssert.AreEqual(before, owner.Metadata(), call + ": the ring's metadata changed");
                }
                finally
                {
                    Marshal.FreeHGlobal(memory);
                }
            }
        }

        #endregion

        #region The token

        /// <summary>
        /// A token already cancelled, with an item waiting for each TryRead call and a node free for each TryWrite call:
        /// OperationCanceledException with that token, the ring's metadata as it was, and the item still there for the next read.
        /// </summary>
        [TestMethod]
        [DataRow("Read")]
        [DataRow("Write")]
        public void Token_CancelledBefore_ThrowsAndTheItemStays(string kind)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new PeekRing(name, NodeCount, NodeSize))
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                byte[] item = Pattern(16, 1);
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(item, TimeSpan.Zero));
                byte[] before = owner.Metadata();

                foreach (string call in Calls)
                {
                    OperationCanceledException thrown = kind == "Read"
                        ? Assert.ThrowsExactly<OperationCanceledException>(() => TryReadWith(call, owner, NodeSize, Second, cancelled.Token), call)
                        : Assert.ThrowsExactly<OperationCanceledException>(() => TryWriteWith(call, owner, Pattern(16, 50), Second, cancelled.Token), call);
                    Assert.AreEqual(cancelled.Token, thrown.CancellationToken, call + ": the exception's token");
                    CollectionAssert.AreEqual(before, owner.Metadata(), call + ": the ring's metadata changed");
                }

                var destination = new byte[NodeSize];
                int length;
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryRead(destination, out length, TimeSpan.Zero), "The item should still be there");
                CollectionAssert.AreEqual(item, Take(destination, length));
                Assert.AreEqual(0, Queued(owner));
            }
        }

        /// <summary>
        /// A token cancelled 200 ms into an infinite read of an empty ring, or an infinite write to a full one: the call throws
        /// OperationCanceledException with that token within 50 ms of the cancel, and then a write and a read work at both ends.
        /// </summary>
        [TestMethod]
        [DataRow("Read")]
        [DataRow("Write")]
        public void Token_CancelledDuringTheWait_ThrowsSoon(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            using (var cancel = new CancellationTokenSource())
            {
                if (call == "Write")
                    Fill(owner);
                var clock = Stopwatch.StartNew();
                long thrownAt = -1;
                int length;
                Task<CircularBufferStatus> waiting = Start(() =>
                {
                    try
                    {
                        return call == "Read"
                            ? opener.TryRead(new byte[NodeSize], out length, Infinite, cancel.Token)
                            : opener.TryWrite(Pattern(8, 1), Infinite, cancel.Token);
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

                Assert.IsTrue(SpinWait.SpinUntil(() => waiting.IsCompleted, 5000), call + " did not return once cancelled");
                var thrown = waiting.Exception == null ? null : waiting.Exception.InnerException as OperationCanceledException;
                Assert.IsNotNull(thrown, call + " should have thrown OperationCanceledException, but " + (waiting.IsFaulted ? "threw " + waiting.Exception.InnerException : "returned " + waiting.Result));
                Assert.AreEqual(cancel.Token, thrown.CancellationToken, call + ": the exception's token");
                Console.WriteLine("{0} threw {1} ms after the cancel", call, thrownAt - cancelledAt);
                TimeBound.AtMost(thrownAt - cancelledAt, SoonLimit, call + " threw " + (thrownAt - cancelledAt) + " ms after the cancel");

                // The ring works on, both ways, from both instances
                if (call == "Write")
                    for (int i = 0; i < NodeCount - 1; i++)
                        Assert.AreEqual(8, owner.Read(new byte[NodeSize], timeout: 0), "A read of one of the ring's items");
                foreach (CircularBuffer writer in new CircularBuffer[] { owner, opener })
                    foreach (CircularBuffer reader in new CircularBuffer[] { owner, opener })
                    {
                        byte[] item = Pattern(8, 77);
                        Assert.AreEqual(CircularBufferStatus.Ok, writer.TryWrite(item, Second));
                        var destination = new byte[NodeSize];
                        Assert.AreEqual(CircularBufferStatus.Ok, reader.TryRead(destination, out length, Second));
                        CollectionAssert.AreEqual(item, Take(destination, length));
                    }
            }
        }

        /// <summary>
        /// A token cancelled by the callback itself, once the call holds its node: the call finishes and returns Ok, since the
        /// token is not looked at once a node is taken. The read's item is taken once, and the write's item posted once.
        /// </summary>
        [TestMethod]
        [DataRow("Read")]
        [DataRow("Write")]
        public void Token_CancelledInTheCallback_TheCallFinishesOk(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            using (var cancel = new CancellationTokenSource())
            {
                byte[] item = Pattern(12, 1), next = Pattern(8, 50);
                var destination = new byte[NodeSize];
                int length;
                if (call == "Read")
                {
                    Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(item, TimeSpan.Zero));
                    Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(next, TimeSpan.Zero));
                    byte[] got = null;
                    Assert.AreEqual(CircularBufferStatus.Ok, opener.TryRead((p, n) =>
                    {
                        cancel.Cancel();
                        got = new byte[n];
                        Marshal.Copy(p, got, 0, n);
                        return n;
                    }, out length, Second, cancel.Token), "The read cancelled in its callback");
                    Assert.AreEqual(item.Length, length, "The read's length");
                    CollectionAssert.AreEqual(item, got, "The read's item");
                }
                else
                {
                    Assert.AreEqual(CircularBufferStatus.Ok, opener.TryWrite((p, size) =>
                    {
                        cancel.Cancel();
                        Marshal.Copy(item, 0, p, item.Length);
                        return item.Length;
                    }, out length, Second, cancel.Token), "The write cancelled in its callback");
                    Assert.AreEqual(item.Length, length, "The write's length");
                    Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(next, TimeSpan.Zero));
                    Assert.AreEqual(CircularBufferStatus.Ok, owner.TryRead(destination, out length, TimeSpan.Zero));
                    CollectionAssert.AreEqual(item, Take(destination, length), "The write's item");
                }

                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryRead(destination, out length, TimeSpan.Zero));
                CollectionAssert.AreEqual(next, Take(destination, length), "The item after, next");
                Assert.AreEqual(0, Queued(owner));
            }
        }

        /// <summary>
        /// A reader in another process waits beside a reader here; the one here is cancelled, and the other process's reader
        /// still gets the next item.
        /// </summary>
        [TestMethod]
        public void Token_CancelBesideAWaiterInAnotherProcess()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            using (var peer = PeerProcess.Start())
            using (var cancel = new CancellationTokenSource())
            {
                peer.Ok("open circular " + name);
                peer.Post("tryread " + NodeSize + " 10000");
                int length;
                Task<CircularBufferStatus> waiting = Start(() => opener.TryRead(new byte[NodeSize], out length, Infinite, cancel.Token));
                Thread.Sleep(200);
                Assert.IsFalse(waiting.IsCompleted, "The reader here should be waiting");
                Assert.ThrowsExactly<TimeoutException>(() => peer.ReplyTo("tryread", 100), "The other process's reader should be waiting");
                cancel.Cancel();
                Assert.IsTrue(SpinWait.SpinUntil(() => waiting.IsCompleted, 5000), "The reader here did not return once cancelled");
                Assert.IsInstanceOfType(waiting.Exception == null ? null : waiting.Exception.InnerException, typeof(OperationCanceledException));

                byte[] item = Pattern(12, 1);
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(item, Second));
                Assert.AreEqual("ok Ok " + item.Length + " " + PeerProtocol.ToHex(item), peer.ReplyTo("tryread"), "The other process's reader");
                Assert.AreEqual(0, Queued(owner));
                peer.Exit();
            }
        }

        /// <summary>
        /// A writer in another process waits beside a writer here, at a full ring; the one here is cancelled, and once a node is
        /// freed the other process's writer gets it: its item comes after the ring's items, whole.
        /// </summary>
        [TestMethod]
        public void Token_CancelBesideAWriterInAnotherProcess()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            using (var peer = PeerProcess.Start())
            using (var cancel = new CancellationTokenSource())
            {
                byte[] first = Fill(owner);
                byte[] theirs = Pattern(12, 1);
                peer.Ok("open circular " + name);
                peer.Post("trywrite " + PeerProtocol.ToHex(theirs) + " 10000");
                Task<CircularBufferStatus> waiting = Start(() => opener.TryWrite(Pattern(8, 90), Infinite, cancel.Token));
                Thread.Sleep(200);
                Assert.IsFalse(waiting.IsCompleted, "The writer here should be waiting");
                Assert.ThrowsExactly<TimeoutException>(() => peer.ReplyTo("trywrite", 100), "The other process's writer should be waiting");
                cancel.Cancel();
                Assert.IsTrue(SpinWait.SpinUntil(() => waiting.IsCompleted, 5000), "The writer here did not return once cancelled");
                Assert.IsInstanceOfType(waiting.Exception == null ? null : waiting.Exception.InnerException, typeof(OperationCanceledException));

                var destination = new byte[NodeSize];
                int length;
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryRead(destination, out length, TimeSpan.Zero));
                CollectionAssert.AreEqual(first, Take(destination, length), "The ring's first item");
                Assert.AreEqual("ok Ok", peer.ReplyTo("trywrite"), "The other process's writer");
                for (int i = 1; i < NodeCount - 1; i++)
                    Assert.AreEqual(CircularBufferStatus.Ok, owner.TryRead(destination, out length, TimeSpan.Zero), "The ring's other items");
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryRead(destination, out length, TimeSpan.Zero));
                CollectionAssert.AreEqual(theirs, Take(destination, length), "The other process's item, last");
                Assert.AreEqual(0, Queued(owner));
                peer.Exit();
            }
        }

        #endregion

        #region Closing, and a subclass's own reservation

        /// <summary>
        /// Another thread closes the instance 200 ms into its read of an empty ring, or its write to a full one: the call returns
        /// Closed, and the next call throws ObjectDisposedException naming the buffer.
        /// </summary>
        [TestMethod]
        [DataRow("Read")]
        [DataRow("Write")]
        public void OwnInstanceClosedDuringTheWait_Closed(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                if (call == "Write")
                    Fill(owner);
                int length;
                Func<CircularBufferStatus> waiting = call == "Read"
                    ? (Func<CircularBufferStatus>)(() => opener.TryRead(new byte[NodeSize], out length, LongTimeout))
                    : () => opener.TryWrite(Pattern(8, 1), LongTimeout);
                var clock = Stopwatch.StartNew();
                long returnedAt = -1;
                Task<CircularBufferStatus> waiter = Start(() =>
                {
                    try
                    {
                        return waiting();
                    }
                    finally
                    {
                        returnedAt = clock.ElapsedMilliseconds;
                    }
                });
                Thread.Sleep(200);
                Assert.IsFalse(waiter.IsCompleted, call + " should be waiting");
                long closedAt = clock.ElapsedMilliseconds;
                opener.Close();

                Assert.IsTrue(Finished(waiter), call + " should return");
                Console.WriteLine("{0} returned {1} {2} ms after its instance closed", call, waiter.Result, returnedAt - closedAt);
                Assert.AreEqual(CircularBufferStatus.Closed, waiter.Result, call);
                TimeBound.Below(returnedAt - closedAt, PromptLimit, call + " returned " + (returnedAt - closedAt) + " ms after its instance closed");
                ObjectDisposedException thrown = Assert.ThrowsExactly<ObjectDisposedException>(() => waiting(), call + " after Close");
                Assert.AreEqual(name, thrown.ObjectName);
            }
        }

        /// <summary>
        /// A subclass that overrides GetNodeForReading gets NotSupportedException from every TryRead call, and its Read still
        /// goes through the override, while TryWrite works; the same the other way round for GetNodeForWriting.
        /// </summary>
        [TestMethod]
        [DataRow("GetNodeForReading")]
        [DataRow("GetNodeForWriting")]
        public void SubclassReservingNodes_TryCallsThrow(string overridden)
        {
            string name = Guid.NewGuid().ToString();
            bool reads = overridden == "GetNodeForReading";
            using (CircularBuffer ring = reads ? (CircularBuffer)new ReadReservingRing(name, NodeCount, NodeSize) : new WriteReservingRing(name, NodeCount, NodeSize))
            {
                byte[] item = Pattern(16, 1);
                Assert.AreEqual(item.Length, ring.Write(item, timeout: 0));
                foreach (string call in Calls)
                {
                    NotSupportedException thrown = reads
                        ? Assert.ThrowsExactly<NotSupportedException>(() => TryReadWith(call, ring, NodeSize, TimeSpan.Zero), call)
                        : Assert.ThrowsExactly<NotSupportedException>(() => TryWriteWith(call, ring, Pattern(16, 50), TimeSpan.Zero), call);
                    StringAssert.Contains(thrown.Message, "overrides " + overridden, call);
                    StringAssert.Contains(thrown.Message, reads ? "Read reserves" : "Write reserves", call + ": the message names today's call");
                }
                Assert.AreEqual(1, Queued(ring), "The refused calls should leave the item");

                // The other kind of Try call is not refused, and today's call goes through the override
                var destination = new byte[NodeSize];
                int length;
                if (reads)
                {
                    Assert.AreEqual(CircularBufferStatus.Ok, ring.TryWrite(Pattern(8, 2), TimeSpan.Zero));
                    Assert.AreEqual(item.Length, ring.Read(destination, timeout: 0));
                    Assert.AreEqual(1, ((ReadReservingRing)ring).Reservations, "Read should go through the override");
                }
                else
                {
                    Assert.AreEqual(CircularBufferStatus.Ok, ring.TryRead(destination, out length, TimeSpan.Zero));
                    CollectionAssert.AreEqual(item, Take(destination, length));
                    int before = ((WriteReservingRing)ring).Reservations;
                    Assert.AreEqual(8, ring.Write(Pattern(8, 2), timeout: 0));
                    Assert.AreEqual(before + 1, ((WriteReservingRing)ring).Reservations, "Write should go through the override");
                }
            }
        }

        #endregion

        #region The cost of waiting

        /// <summary>
        /// A TryRead with no timeout, blocked for 5 s on an empty ring with a token that can be cancelled and never is, uses
        /// under 50 ms of the process's CPU time; an item written then ends it. Not on macOS, where the runtime's own threads use
        /// 35 to 65 ms in those 5 s while the reader sleeps (NamedEventTests.CircularBuffer_ReaderBlockedFor5s_UsesUnder50msOfCpu).
        /// </summary>
        [TestMethod]
        [TestCategory("CpuTime")]
        [OSCondition(ConditionMode.Exclude, OperatingSystems.OSX)]
        public void TryRead_BlockedFor5sWithAToken_UsesLittleCpu()
        {
            string name = Guid.NewGuid().ToString();
            using (var buffer = new CircularBuffer(name, NodeCount, 64))
            using (var never = new CancellationTokenSource())
            {
                var data = new byte[64];
                int length;
                Assert.AreEqual(CircularBufferStatus.TimedOut, buffer.TryRead(data, out length, TimeSpan.FromMilliseconds(30), never.Token), "The buffer should be empty");
                // Its first call compiles what it calls; do that before the measurement
                ProcessorTime();
                string settled = WaitForBackgroundCompilation();

                Task<CircularBufferStatus> reading = Start(() => buffer.TryRead(data, out length, Infinite, never.Token));
                TimeSpan before = ProcessorTime();
                var watch = Stopwatch.StartNew();
                Thread.Sleep(5000);
                TimeSpan used = ProcessorTime() - before;
                watch.Stop();
                Assert.IsFalse(reading.IsCompleted, "The read should still be waiting");

                Console.WriteLine(settled + "; blocked " + watch.ElapsedMilliseconds + " ms, process CPU time " + used.TotalMilliseconds.ToString("F1") + " ms");
                Assert.IsTrue(used.TotalMilliseconds < 50, "The process used " + used.TotalMilliseconds + " ms of CPU time");
                byte[] item = Pattern(8, 1);
                Assert.AreEqual(CircularBufferStatus.Ok, buffer.TryWrite(item, TimeSpan.Zero));
                Assert.IsTrue(Finished(reading), "The read should return the item");
                Assert.AreEqual(CircularBufferStatus.Ok, reading.Result);
                CollectionAssert.AreEqual(item, Take(data, length));
            }
        }

        #endregion

        #region Races

        /// <summary>
        /// Two readers race for each of 500 items, one with a destination too small for it and one with room: the one with room
        /// gets every item, the other gets TooSmall or nothing, never the item, and no item is lost or left behind.
        /// </summary>
        [TestMethod]
        public void TryRead_TooSmallRacingAReaderWithRoom_NeverTakesTheItem()
        {
            const int rounds = 500;
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var small = new CircularBuffer(name))
            using (var roomy = new CircularBuffer(name))
            {
                int tooSmall = 0, timedOut = 0;
                var failures = new List<string>();
                for (int round = 0; round < rounds && failures.Count < 5; round++)
                {
                    byte[] item = Pattern(20, (byte)round);
                    Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(item, Second));
                    CircularBufferStatus smallStatus = CircularBufferStatus.Ok, roomyStatus = CircularBufferStatus.Ok;
                    int smallLength = -1, roomyLength = -1;
                    var destination = new byte[NodeSize];
                    using (var start = new Barrier(2))
                    {
                        Parallel.Invoke(
                            () => { start.SignalAndWait(); smallStatus = small.TryRead(new byte[19], out smallLength, TimeSpan.Zero); },
                            () => { start.SignalAndWait(); roomyStatus = roomy.TryRead(destination, out roomyLength, Second); });
                    }

                    if (roomyStatus != CircularBufferStatus.Ok || !item.SequenceEqual(Take(destination, roomyLength)))
                        failures.Add("round " + round + ": the reader with room got " + roomyStatus);
                    if (smallStatus == CircularBufferStatus.TooSmall && smallLength == item.Length)
                        tooSmall++;
                    else if (smallStatus == CircularBufferStatus.TimedOut && smallLength == 0)
                        timedOut++;
                    else
                        failures.Add("round " + round + ": the small reader got " + smallStatus + " " + smallLength);
                    if (Queued(owner) != 0)
                        failures.Add("round " + round + ": the ring holds " + Queued(owner) + " items");
                }

                Console.WriteLine("{0} rounds: the small reader saw the item {1} times (TooSmall) and found it gone {2} times", rounds, tooSmall, timedOut);
                Assert.AreEqual(0, failures.Count, String.Join("; ", failures));
            }
        }

        /// <summary>
        /// The ring's ABA hazard, with competing readers: a TryRead that has looked at the next item and found it fits is paused,
        /// through a test hook, while another reader takes that item and the ring goes all the way round, until the same node
        /// holds a bigger item. The TryRead then takes that item: it copies what fits and returns TooSmall with the item's size,
        /// and the item is gone. The ring works on. A test of the limit the docs name, not of a guarantee.
        /// </summary>
        [TestMethod]
        public void TryRead_PausedWhileTheRingGoesRound_TakesTheBiggerItemAsTooSmall()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var racer = new CircularBuffer(name))
            using (var reader = new CircularBuffer(name))
            {
                byte[] looked = Pattern(8, 1), bigger = Pattern(24, 50);
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(looked, TimeSpan.Zero));
                int hooked = 0;
                CircularBuffer.TryReadLookedAtAnItem = n =>
                {
                    if (n != name || hooked++ > 0)
                        return;
                    // Another reader takes the item, and items go through every other node, so that the item's node comes round to
                    // be the next to read again, now holding a bigger item
                    var scratch = new byte[NodeSize];
                    Assert.AreEqual(looked.Length, racer.Read(scratch, timeout: 0), "the other reader's read of the item looked at");
                    for (int i = 1; i < NodeCount; i++)
                    {
                        Assert.AreEqual(4, racer.Write(Pattern(4, (byte)(100 + i)), timeout: 0));
                        Assert.AreEqual(4, racer.Read(scratch, timeout: 0));
                    }
                    Assert.AreEqual(bigger.Length, racer.Write(bigger, timeout: 0));
                };
                var destination = Enumerable.Repeat(Untouched, 16).ToArray();
                int length;
                CircularBufferStatus status;
                try
                {
                    status = reader.TryRead(destination, out length, TimeSpan.Zero);
                }
                finally
                {
                    CircularBuffer.TryReadLookedAtAnItem = null;
                }

                Assert.AreEqual(1, hooked, "The hook should run once");
                Assert.AreEqual(CircularBufferStatus.TooSmall, status);
                Assert.AreEqual(bigger.Length, length, "The length is the bigger item's");
                CollectionAssert.AreEqual(Take(bigger, 16), destination, "What fits of the bigger item");
                Assert.AreEqual(0, Queued(owner), "The bigger item is gone");

                byte[] next = Pattern(12, 200);
                Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(next, TimeSpan.Zero));
                var whole = new byte[NodeSize];
                Assert.AreEqual(CircularBufferStatus.Ok, reader.TryRead(whole, out length, TimeSpan.Zero));
                CollectionAssert.AreEqual(next, Take(whole, length), "The ring works on");
            }
        }

        /// <summary>
        /// A TryRead with a small destination that has found the next item is paused, through a test hook, before it looks at the
        /// item's size, while another reader takes that item and the one after it, and a writer puts a bigger item in the freed
        /// node. ReadStart has moved on, without going round: the TryRead looks again and reads the item now next, rather than
        /// return TooSmall for the bigger item, which is not next.
        /// </summary>
        [TestMethod]
        public void TryRead_ItemTakenAndItsNodeReusedBeforeTheLook_ReadsTheItemNowNext()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var racer = new CircularBuffer(name))
            using (var reader = new CircularBuffer(name))
            {
                byte[] first = Pattern(8, 1), second = Pattern(8, 20), third = Pattern(8, 40), filler = Pattern(4, 60), bigger = Pattern(24, 80);
                // A full ring: three items in four nodes
                foreach (byte[] item in new[] { first, second, third })
                    Assert.AreEqual(CircularBufferStatus.Ok, owner.TryWrite(item, TimeSpan.Zero));
                int hooked = 0;
                CircularBuffer.TryReadFoundAnItem = n =>
                {
                    if (n != name || hooked++ > 0)
                        return;
                    // The other reader takes the first two items, which frees the first item's node for the second write
                    var scratch = new byte[NodeSize];
                    Assert.AreEqual(first.Length, racer.Read(scratch, timeout: 0), "the other reader's read of the first item");
                    Assert.AreEqual(second.Length, racer.Read(scratch, timeout: 0), "the other reader's read of the second item");
                    Assert.AreEqual(filler.Length, racer.Write(filler, timeout: 0), "the write into the empty node");
                    Assert.AreEqual(bigger.Length, racer.Write(bigger, timeout: 0), "the write into the first item's node");
                };
                var destination = new byte[16];
                int length;
                CircularBufferStatus status;
                try
                {
                    status = reader.TryRead(destination, out length, TimeSpan.Zero);
                }
                finally
                {
                    CircularBuffer.TryReadFoundAnItem = null;
                }

                Assert.AreEqual(CircularBufferStatus.Ok, status, "The TryRead should read the item now next, not report " + length + " bytes");
                CollectionAssert.AreEqual(third, Take(destination, length), "The third item");
                Assert.AreEqual(2, hooked, "The hook should run for the first look and the look again");

                var whole = new byte[NodeSize];
                Assert.AreEqual(CircularBufferStatus.Ok, reader.TryRead(whole, out length, TimeSpan.Zero));
                CollectionAssert.AreEqual(filler, Take(whole, length), "The filler, next");
                Assert.AreEqual(CircularBufferStatus.Ok, reader.TryRead(whole, out length, TimeSpan.Zero));
                CollectionAssert.AreEqual(bigger, Take(whole, length), "The bigger item, last");
                Assert.AreEqual(0, Queued(owner));
            }
        }

        /// <summary>
        /// A cancel that lands as an item is posted, over 1,000 rounds: each round the waiting TryRead either gets the item, or
        /// throws OperationCanceledException with the item still in the ring. The item is never lost, and never read twice.
        /// </summary>
        [TestMethod]
        public void Token_CancelAsAnItemIsPosted_NeverLosesTheItem()
        {
            const int rounds = 1000;
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var reader = new CircularBuffer(name))
            {
                int read = 0, cancelled = 0;
                var failures = new List<string>();
                for (int round = 0; round < rounds && failures.Count < 5; round++)
                {
                    byte[] item = Pattern(8, (byte)round);
                    var destination = new byte[NodeSize];
                    int length = 0;
                    using (var cancel = new CancellationTokenSource())
                    using (var start = new Barrier(2))
                    {
                        Task<CircularBufferStatus> waiting = Start(() => reader.TryRead(destination, out length, Second, cancel.Token));
                        Thread.Sleep(round % 3);
                        Parallel.Invoke(
                            () => { start.SignalAndWait(); owner.TryWrite(item, Second); },
                            () => { start.SignalAndWait(); cancel.Cancel(); });
                        bool returned = Finished(waiting);
                        if (!returned)
                        {
                            failures.Add("round " + round + ": the read did not return");
                            break;
                        }

                        var left = new byte[NodeSize];
                        int leftLength;
                        CircularBufferStatus after = reader.TryRead(left, out leftLength, TimeSpan.Zero);
                        if (waiting.Status == TaskStatus.RanToCompletion && waiting.Result == CircularBufferStatus.Ok)
                        {
                            read++;
                            if (!item.SequenceEqual(Take(destination, length)))
                                failures.Add("round " + round + ": the read got another item");
                            if (after != CircularBufferStatus.TimedOut)
                                failures.Add("round " + round + ": the item read is still in the ring");
                        }
                        else if (waiting.IsFaulted && waiting.Exception.InnerException is OperationCanceledException)
                        {
                            cancelled++;
                            if (after != CircularBufferStatus.Ok || !item.SequenceEqual(Take(left, leftLength)))
                                failures.Add("round " + round + ": cancelled, and the item is not in the ring: " + after);
                        }
                        else
                            failures.Add("round " + round + ": the read " + (waiting.IsFaulted ? "threw " + waiting.Exception.InnerException : "returned " + waiting.Result));
                    }
                }

                Console.WriteLine("{0} rounds: the read got the item {1} times, and was cancelled with the item left {2} times", rounds, read, cancelled);
                Assert.AreEqual(0, failures.Count, String.Join("; ", failures));
            }
        }

        /// <summary>
        /// A token whose source is disposed before the call, or while it waits: no ObjectDisposedException from the token, and the
        /// call goes on to its timeout.
        /// </summary>
        [TestMethod]
        [DataRow("Read", "before")]
        [DataRow("Read", "during")]
        [DataRow("Write", "before")]
        [DataRow("Write", "during")]
        public void Token_SourceDisposed_TheCallGoesOnToItsTimeout(string call, string when)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            {
                if (call == "Write")
                    Fill(owner);
                var source = new CancellationTokenSource();
                CancellationToken token = source.Token;
                if (when == "before")
                    source.Dispose();

                var timer = Stopwatch.StartNew();
                int length;
                Task<CircularBufferStatus> waiting = Start(() => call == "Read"
                    ? owner.TryRead(new byte[NodeSize], out length, TimeSpan.FromMilliseconds(300), token)
                    : owner.TryWrite(Pattern(8, 1), TimeSpan.FromMilliseconds(300), token));
                if (when == "during")
                {
                    Thread.Sleep(100);
                    Assert.IsFalse(waiting.IsCompleted, call + " should be waiting");
                    source.Dispose();
                }

                Assert.IsTrue(Finished(waiting), call + " should return");
                timer.Stop();
                Assert.IsFalse(waiting.IsFaulted, call + " threw " + (waiting.Exception == null ? null : waiting.Exception.InnerException));
                Console.WriteLine("{0} with a token whose source was disposed {1} it returned {2} after {3} ms", call, when, waiting.Result, timer.ElapsedMilliseconds);
                Assert.AreEqual(CircularBufferStatus.TimedOut, waiting.Result, call);
                Assert.IsTrue(timer.ElapsedMilliseconds >= 300 - 16, call + " returned after " + timer.ElapsedMilliseconds + " ms");
            }
        }

        #endregion

        #region Helpers

        // The result of a read through one of the calls: its status and length, and the whole destination's bytes afterwards (for
        // the structure, its bytes; for the callback, the item's bytes it read)
        struct Read
        {
            public CircularBufferStatus Status;
            public int Length;
            public byte[] Got;
        }

        // The bytes of one element of the call's unit
        static int ElementSize(string call)
        {
            switch (call)
            {
                case "T[]":
                case "ArraySegment<T>":
                case "Span<T>":
                    return sizeof(int);
                case "T":
                    return 16;
                default:
                    return 1;
            }
        }

        /// <summary>
        /// Writes <paramref name="item"/> through the call, as its elements: ints for the element calls, a 16-byte structure for
        /// "T", whose item must be 16 bytes.
        /// </summary>
        static unsafe CircularBufferStatus TryWriteWith(string call, CircularBuffer ring, byte[] item, TimeSpan timeout, CancellationToken token = default(CancellationToken))
        {
            switch (call)
            {
                case "byte[]":
                    return ring.TryWrite(item, timeout, token);
                case "T[]":
                    return ring.TryWrite(Ints(item), timeout, token);
                case "ArraySegment<T>":
                    {
                        int[] ints = Ints(item);
                        int[] array = Enumerable.Repeat(UntouchedInt, ints.Length + 2).ToArray();
                        Array.Copy(ints, 0, array, 1, ints.Length);
                        return ring.TryWrite(new ArraySegment<int>(array, 1, ints.Length), timeout, token);
                    }
                case "T":
                    {
                        Assert.AreEqual(16, item.Length, "A structure's item is 16 bytes");
                        Sixteen value = FastStructure.FromBytes<Sixteen>(item);
                        return ring.TryWrite(ref value, timeout, token);
                    }
                case "IntPtr":
                    {
                        IntPtr memory = Marshal.AllocHGlobal(Math.Max(1, item.Length));
                        try
                        {
                            Marshal.Copy(item, 0, memory, item.Length);
                            return ring.TryWrite(memory, item.Length, timeout, token);
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(memory);
                        }
                    }
                case "Func":
                    {
                        int length;
                        CircularBufferStatus status = ring.TryWrite((p, size) => { Marshal.Copy(item, 0, p, item.Length); return item.Length; }, out length, timeout, token);
                        Assert.AreEqual(status == CircularBufferStatus.Ok ? item.Length : 0, length, "TryWrite(Func)'s length");
                        return status;
                    }
#if LIBRARY_SPANS
                case "Span<byte>":
                    return ring.TryWrite(new ReadOnlySpan<byte>(item), timeout, token);
                case "Span<T>":
                    return ring.TryWrite(new ReadOnlySpan<int>(Ints(item)), timeout, token);
#endif
                default:
                    throw new ArgumentException("Unknown call: " + call);
            }
        }

        /// <summary>
        /// Reads through the call into a destination of <paramref name="capacity"/> elements of the call's unit, filled with
        /// <see cref="Untouched"/> bytes; "T" and "Func" take no capacity. Checks that the call wrote nothing outside its
        /// destination.
        /// </summary>
        static unsafe Read TryReadWith(string call, CircularBuffer ring, int capacity, TimeSpan timeout, CancellationToken token = default(CancellationToken))
        {
            var read = new Read();
            switch (call)
            {
                case "byte[]":
                    {
                        byte[] destination = Enumerable.Repeat(Untouched, capacity).ToArray();
                        read.Status = ring.TryRead(destination, out read.Length, timeout, token);
                        read.Got = destination;
                        break;
                    }
                case "T[]":
                    {
                        int[] destination = Enumerable.Repeat(UntouchedInt, capacity).ToArray();
                        read.Status = ring.TryRead(destination, out read.Length, timeout, token);
                        read.Got = Bytes(destination);
                        break;
                    }
                case "ArraySegment<T>":
                    {
                        int[] array = Enumerable.Repeat(UntouchedInt, capacity + 2).ToArray();
                        read.Status = ring.TryRead(new ArraySegment<int>(array, 1, capacity), out read.Length, timeout, token);
                        Assert.AreEqual(UntouchedInt, array[0], "The element before the segment");
                        Assert.AreEqual(UntouchedInt, array[capacity + 1], "The element after the segment");
                        read.Got = Bytes(array.Skip(1).Take(capacity).ToArray());
                        break;
                    }
                case "T":
                    {
                        Sixteen value;
                        read.Status = ring.TryRead(out value, out read.Length, timeout, token);
                        read.Got = FastStructure.ToBytes(ref value);
                        break;
                    }
                case "IntPtr":
                    {
                        const int guard = 8;
                        IntPtr memory = Marshal.AllocHGlobal(capacity + guard);
                        try
                        {
                            byte[] filled = Enumerable.Repeat(Untouched, capacity + guard).ToArray();
                            Marshal.Copy(filled, 0, memory, filled.Length);
                            read.Status = ring.TryRead(memory, capacity, out read.Length, timeout, token);
                            Marshal.Copy(memory, filled, 0, filled.Length);
                            Assert.IsTrue(filled.Skip(capacity).All(b => b == Untouched), "The bytes after the destination");
                            read.Got = filled.Take(capacity).ToArray();
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(memory);
                        }
                        break;
                    }
                case "Func":
                    {
                        byte[] got = new byte[0];
                        read.Status = ring.TryRead((p, size) => { got = new byte[size]; Marshal.Copy(p, got, 0, size); return size; }, out read.Length, timeout, token);
                        read.Got = got;
                        break;
                    }
#if LIBRARY_SPANS
                case "Span<byte>":
                    {
                        byte[] destination = Enumerable.Repeat(Untouched, capacity).ToArray();
                        read.Status = ring.TryRead(new Span<byte>(destination), out read.Length, timeout, token);
                        read.Got = destination;
                        break;
                    }
                case "Span<T>":
                    {
                        int[] destination = Enumerable.Repeat(UntouchedInt, capacity).ToArray();
                        read.Status = ring.TryRead(new Span<int>(destination), out read.Length, timeout, token);
                        read.Got = Bytes(destination);
                        break;
                    }
#endif
                default:
                    throw new ArgumentException("Unknown call: " + call);
            }
            return read;
        }

        // Fills the ring, which holds NodeCount - 1 items, and returns the first item written
        static byte[] Fill(CircularBuffer ring)
        {
            byte[] first = null;
            for (int i = 0; i < NodeCount - 1; i++)
            {
                byte[] item = Pattern(8, (byte)(10 * i + 1));
                Assert.AreEqual(item.Length, ring.Write(item, timeout: 0), "Filling the ring");
                if (first == null)
                    first = item;
            }
            Assert.AreEqual(0, ring.Write(new byte[1], timeout: 0), "The ring should be full");
            return first;
        }

        // How many posted items the ring holds
        static int Queued(CircularBuffer ring)
        {
#pragma warning disable CS0618 // NodeHeader and ReadNodeHeader are obsolete, and tested until 3.0 removes them
            CircularBuffer.NodeHeader header = ring.ReadNodeHeader();
#pragma warning restore CS0618
            return (header.WriteEnd - header.ReadStart + NodeCount) % NodeCount;
        }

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

        static byte[] Pattern(int length, byte start)
        {
            var bytes = new byte[length];
            for (int i = 0; i < length; i++)
                bytes[i] = (byte)(start + i);
            return bytes;
        }

        static byte[] Take(byte[] bytes, int count)
        {
            return bytes.Take(count).ToArray();
        }

        static int[] Ints(byte[] bytes)
        {
            Assert.AreEqual(0, bytes.Length % sizeof(int), "An item of ints");
            var ints = new int[bytes.Length / sizeof(int)];
            Buffer.BlockCopy(bytes, 0, ints, 0, bytes.Length);
            return ints;
        }

        static byte[] Bytes(int[] ints)
        {
            var bytes = new byte[ints.Length * sizeof(int)];
            Buffer.BlockCopy(ints, 0, bytes, 0, bytes.Length);
            return bytes;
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

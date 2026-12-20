#if !LIBRARY_NET35
using System;
using System.Diagnostics;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// The segment and span calls of <see cref="BufferReadWrite"/> and <see cref="SharedArray{T}"/>: each copies what the array
    /// call beside it copies, checks the range, waits at its gate and refuses a closed instance as that call does, and copies
    /// nothing for an empty segment or span. A row names a call by its parameter; T is int, and the byte calls take bytes. The
    /// span rows run against the builds with spans. Not against the .NET Framework 3.5 build, which has none of these calls.
    /// </summary>
    [TestClass]
    public class SegmentAndSpanTests
    {
        const int Size = 1024;
        const int Length = 10;

        // The closed-gate rows' ReadWriteTimeout, unlike the default 100 ms. Windows can end a gate wait up to a timer tick
        // (15.6 ms) early. A busy machine can return from the wait 90 ms late or more, so the upper bound is loose: it is
        // there to fail a wait that ignored its timeout, which takes a second or longer
        const int GateTimeout = 150;
        const int GateLower = GateTimeout - 16;
        const int GateUpper = 500;

        static bool Writes(string call)
        {
            return call.StartsWith("Write", StringComparison.Ordinal);
        }

        static bool OfBytes(string call)
        {
            return call.Contains("<byte>");
        }

        /// <summary>
        /// BufferReadWrite's new call, with <paramref name="count"/> elements at <paramref name="position"/>: from a segment or span
        /// of an array of <paramref name="count"/> + 2 elements, from the second on.
        /// </summary>
        static void BufferCall(BufferReadWrite buffer, string call, int count, long position)
        {
            BufferCall(buffer, call, count, position, new int[count + 2], new byte[count + 2]);
        }

        // The same, with the caller's arrays of count + 2 elements
        static void BufferCall(BufferReadWrite buffer, string call, int count, long position, int[] ints, byte[] bytes)
        {
            switch (call)
            {
                case "Write(ArraySegment<T>)": buffer.Write(new ArraySegment<int>(ints, 1, count), position); break;
                case "Read(ArraySegment<T>)": buffer.Read(new ArraySegment<int>(ints, 1, count), position); break;
#if LIBRARY_SPANS
                case "Write(ReadOnlySpan<byte>)": buffer.Write(new ReadOnlySpan<byte>(bytes, 1, count), position); break;
                case "Write(ReadOnlySpan<T>)": buffer.Write(new ReadOnlySpan<int>(ints, 1, count), position); break;
                case "Read(Span<byte>)": buffer.Read(new Span<byte>(bytes, 1, count), position); break;
                case "Read(Span<T>)": buffer.Read(new Span<int>(ints, 1, count), position); break;
#endif
                default: throw new ArgumentException(call);
            }
        }

        // Today's array call that the new call sits beside, with the same elements and position
        static void BufferArrayCall(BufferReadWrite buffer, string call, int count, long position)
        {
            if (OfBytes(call))
            {
                if (Writes(call))
                    buffer.Write(new byte[count], position);
                else
                    buffer.Read(new byte[count], position);
            }
            else if (Writes(call))
                buffer.Write(new int[count], position);
            else
                buffer.Read(new int[count], position);
        }

        static void ArrayCall(SharedArray<int> array, string call, int count, int startIndex)
        {
            ArrayCall(array, call, count, startIndex, new int[count + 2]);
        }

        // The same, with the caller's array of count + 2 elements
        static void ArrayCall(SharedArray<int> array, string call, int count, int startIndex, int[] ints)
        {
            switch (call)
            {
                case "Write(ArraySegment<T>)": array.Write(new ArraySegment<int>(ints, 1, count), startIndex); break;
                case "CopyTo(ArraySegment<T>)": array.CopyTo(new ArraySegment<int>(ints, 1, count), startIndex); break;
#if LIBRARY_SPANS
                case "Write(ReadOnlySpan<T>)": array.Write(new ReadOnlySpan<int>(ints, 1, count), startIndex); break;
                case "CopyTo(Span<T>)": array.CopyTo(new Span<int>(ints, 1, count), startIndex); break;
#endif
                default: throw new ArgumentException(call);
            }
        }

        static void ArrayArrayCall(SharedArray<int> array, string call, int count, int startIndex)
        {
            if (Writes(call))
                array.Write(new int[count], startIndex);
            else
                array.CopyTo(new int[count], startIndex);
        }

        static Exception Thrown(Action call)
        {
            try
            {
                call();
                return null;
            }
            catch (Exception e)
            {
                return e;
            }
        }

        // The new call throws exactly what the array call throws: the type, and the parameter it names
        static void AssertThrowsAsTheArrayCall(Type expected, Action arrayCall, Action call, string what)
        {
            Exception before = Thrown(arrayCall);
            Assert.IsTrue(before != null && before.GetType() == expected, what + ": the array call should throw " + expected.Name + ", but " + (before == null ? "threw nothing" : "threw " + before));
            Exception after = Thrown(call);
            Assert.IsTrue(after != null && after.GetType() == expected, what + " should throw " + expected.Name + ", but " + (after == null ? "threw nothing" : "threw " + after));
            Assert.AreEqual(((ArgumentException)before).ParamName, ((ArgumentException)after).ParamName, what + ": the parameter named");
        }

        static T[] Series<T>(Func<int, T> make, int count, int first)
        {
            var items = new T[count];
            for (int i = 0; i < count; i++)
                items[i] = make(first + i);
            return items;
        }

        /// <summary>
        /// Writes known elements at <paramref name="position"/> less one element, as many as <paramref name="count"/> and one
        /// either side, which a write of <paramref name="count"/> elements at <paramref name="position"/> must leave.
        /// </summary>
        static T[] Around<T>(BufferReadWrite buffer, Func<int, T> make, int count, long position)
            where T : struct
        {
            T[] around = Series(make, count + 2, 300);
            buffer.Write(around, position - FastStructure.SizeOf<T>());
            return around;
        }

        // The elements a write put at position, and the known ones either side of them, as Around wrote them
        static void AssertWrittenWithin<T>(BufferReadWrite buffer, T[] around, T[] written, long position, string what)
            where T : struct
        {
            var read = new T[written.Length + 2];
            buffer.Read(read, position - FastStructure.SizeOf<T>());
            CollectionAssert.AreEqual(new[] { around[0] }.Concat(written).Concat(new[] { around[around.Length - 1] }).ToArray(), read, what);
        }

        static byte[] Bytes(int count, int first)
        {
            return Series(i => (byte)i, count, first);
        }

        static int[] Ints(int count, int first)
        {
            return Series(i => i * 7 + 1, count, first);
        }

        #region BufferReadWrite

        /// <summary>
        /// A segment at an offset in its array, of ints, bytes and a structure holding a DateTime and a decimal: written with the
        /// segment call and read with today's array call, then written with the array call and read into a segment, at a position
        /// one element in. The write leaves the buffer's elements either side as they were, and the read the destination's
        /// elements outside the segment.
        /// </summary>
        [TestMethod]
        [DataRow("int")]
        [DataRow("byte")]
        [DataRow("Stamped")]
        public void BufferReadWrite_Segments_RoundTripWithTheArrayCalls(string type)
        {
            if (type == "int")
                SegmentsRoundTrip(i => i * 7 + 1);
            else if (type == "byte")
                SegmentsRoundTrip(i => (byte)(i * 3 + 5));
            else
                SegmentsRoundTrip(i => Stamped.Series(1, i)[0]);
        }

        static void SegmentsRoundTrip<T>(Func<int, T> make)
            where T : struct
        {
            string name = Guid.NewGuid().ToString();
            using (var writer = new BufferReadWrite(name, Size))
            using (var reader = new BufferReadWrite(name))
            {
                long position = FastStructure.SizeOf<T>();
                T[] around = Around(reader, make, 5, position);
                T[] source = Series(make, 8, 1);
                writer.Write(new ArraySegment<T>(source, 2, 5), position);
                AssertWrittenWithin(reader, around, source.Skip(2).Take(5).ToArray(), position, "A segment's elements, read by the array call, and the elements either side");

                T[] again = Series(make, 5, 100);
                reader.Write(again, position);
                T[] destination = Series(make, 9, 200);
                T[] before = (T[])destination.Clone();
                writer.Read(new ArraySegment<T>(destination, 3, 5), position);
                CollectionAssert.AreEqual(before.Take(3).Concat(again).Concat(before.Skip(8)).ToArray(), destination, "The array call's elements, read into a segment");
            }
        }

#if LIBRARY_SPANS
        /// <summary>
        /// Spans of bytes, read-only spans of bytes, spans of ints, stackalloc spans and spans of a structure holding a DateTime
        /// and a decimal, each written with the span call and read with today's array call, then written with the array call and
        /// read into a span, at position 24 (the structures one structure in). A write leaves the buffer's elements either side
        /// as they were, and a read the elements of the array outside the span.
        /// </summary>
        [TestMethod]
        [DataRow("Span<byte>")]
        [DataRow("ReadOnlySpan<byte>")]
        [DataRow("Span<int>")]
        [DataRow("stackalloc")]
        [DataRow("Span<Stamped>")]
        public void BufferReadWrite_Spans_RoundTripWithTheArrayCalls(string span)
        {
            const long position = 24;
            string name = Guid.NewGuid().ToString();
            using (var writer = new BufferReadWrite(name, Size))
            using (var reader = new BufferReadWrite(name))
            {
                switch (span)
                {
                    case "Span<byte>":
                    {
                        byte[] source = Bytes(20, 1);
                        byte[] around = Around(reader, i => (byte)i, 10, position);
                        writer.Write(source.AsSpan(3, 10), position);
                        AssertWrittenWithin(reader, around, source.Skip(3).Take(10).ToArray(), position, "A span's bytes, read by the array call, and the bytes either side");
                        byte[] again = Bytes(10, 50);
                        reader.Write(again, position);
                        byte[] destination = Bytes(16, 200);
                        byte[] before = (byte[])destination.Clone();
                        writer.Read(destination.AsSpan(4, 10), position);
                        CollectionAssert.AreEqual(before.Take(4).Concat(again).Concat(before.Skip(14)).ToArray(), destination, "The array call's bytes, read into a span");
                        break;
                    }
                    case "ReadOnlySpan<byte>":
                    {
                        byte[] source = Bytes(20, 1);
                        ReadOnlySpan<byte> readOnly = source;
                        byte[] around = Around(reader, i => (byte)i, 12, position);
                        writer.Write(readOnly.Slice(5, 12), position);
                        AssertWrittenWithin(reader, around, source.Skip(5).Take(12).ToArray(), position, "A read-only span's bytes, read by the array call, and the bytes either side");
                        break;
                    }
                    case "Span<int>":
                    {
                        int[] source = Ints(9, 1);
                        int[] around = Around(reader, i => i * 7 + 1, 6, position);
                        writer.Write(source.AsSpan(2, 6), position);
                        AssertWrittenWithin(reader, around, source.Skip(2).Take(6).ToArray(), position, "A span's ints, read by the array call, and the ints either side");
                        int[] again = Ints(6, 50);
                        reader.Write(again, position);
                        int[] destination = Ints(8, 200);
                        int[] before = (int[])destination.Clone();
                        writer.Read(destination.AsSpan(1, 6), position);
                        CollectionAssert.AreEqual(before.Take(1).Concat(again).Concat(before.Skip(7)).ToArray(), destination, "The array call's ints, read into a span");
                        break;
                    }
                    case "stackalloc":
                    {
                        Span<byte> source = stackalloc byte[12];
                        for (int i = 0; i < source.Length; i++)
                            source[i] = (byte)(i + 31);
                        byte[] around = Around(reader, i => (byte)i, 12, position);
                        writer.Write(source, position);
                        AssertWrittenWithin(reader, around, source.ToArray(), position, "A stackalloc span's bytes, read by the array call, and the bytes either side");
                        byte[] again = Bytes(12, 90);
                        reader.Write(again, position);
                        Span<byte> destination = stackalloc byte[12];
                        writer.Read(destination, position);
                        CollectionAssert.AreEqual(again, destination.ToArray(), "The array call's bytes, read into a stackalloc span");
                        break;
                    }
                    case "Span<Stamped>":
                    {
                        Stamped[] source = Stamped.Series(5, 1);
                        // One structure in, so that the one before it fits
                        long at = FastStructure.SizeOf<Stamped>();
                        Stamped[] around = Around(reader, i => Stamped.Series(1, i)[0], 3, at);
                        writer.Write(source.AsSpan(1, 3), at);
                        AssertWrittenWithin(reader, around, source.Skip(1).Take(3).ToArray(), at, "A span's structures, read by the array call, and the structures either side");
                        Stamped[] again = Stamped.Series(3, 50);
                        reader.Write(again, at);
                        Stamped[] destination = Stamped.Series(5, 200);
                        Stamped[] before = (Stamped[])destination.Clone();
                        writer.Read(destination.AsSpan(1, 3), at);
                        CollectionAssert.AreEqual(before.Take(1).Concat(again).Concat(before.Skip(4)).ToArray(), destination, "The array call's structures, read into a span");
                        break;
                    }
                    default:
                        throw new ArgumentException(span);
                }
            }
        }
#endif

        /// <summary>
        /// A position below 0 or at BufferSize, and a copy that runs one element past the end: each new call throws the exception
        /// today's array call of the same kind and elements throws there, ArgumentOutOfRangeException or ArgumentException, naming
        /// the same parameter.
        /// </summary>
        [TestMethod]
        [DataRow("Write(ArraySegment<T>)")]
        [DataRow("Read(ArraySegment<T>)")]
#if LIBRARY_SPANS
        [DataRow("Write(ReadOnlySpan<byte>)")]
        [DataRow("Write(ReadOnlySpan<T>)")]
        [DataRow("Read(Span<byte>)")]
        [DataRow("Read(Span<T>)")]
#endif
        public void BufferReadWrite_SegmentsAndSpans_Bounds(string call)
        {
            const int count = 4;
            int element = OfBytes(call) ? 1 : sizeof(int);
            string name = Guid.NewGuid().ToString();
            using (var buffer = new BufferReadWrite(name, Size))
            {
                foreach (long position in new long[] { -1, Size })
                {
                    long at = position;
                    AssertThrowsAsTheArrayCall(typeof(ArgumentOutOfRangeException), () => BufferArrayCall(buffer, call, count, at),
                        () => BufferCall(buffer, call, count, at), call + " at " + at);
                }
                long pastTheEnd = Size - count * element + element;
                AssertThrowsAsTheArrayCall(typeof(ArgumentException), () => BufferArrayCall(buffer, call, count, pastTheEnd),
                    () => BufferCall(buffer, call, count, pastTheEnd), call + " of " + count + " elements at " + pastTheEnd);

                // The last whole copy fits
                BufferCall(buffer, call, count, pastTheEnd - element);
            }
        }

        /// <summary>
        /// Another instance holds the read lock, which holds writes back, then the write lock, which holds reads back: the new
        /// call, of 4 elements and of none, waits at its gate for ReadWriteTimeout, set to 150 ms, then throws today's array
        /// call's TimeoutException, having copied nothing either way; once the lock is released it goes through.
        /// </summary>
        [TestMethod]
        [DataRow("Write(ArraySegment<T>)")]
        [DataRow("Read(ArraySegment<T>)")]
#if LIBRARY_SPANS
        [DataRow("Write(ReadOnlySpan<byte>)")]
        [DataRow("Write(ReadOnlySpan<T>)")]
        [DataRow("Read(Span<byte>)")]
        [DataRow("Read(Span<T>)")]
#endif
        public void BufferReadWrite_SegmentsAndSpans_AtAClosedGate(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var opener = new BufferReadWrite(name) { ReadWriteTimeout = GateTimeout })
            {
                bool writes = Writes(call);
                byte[] contents = Series(i => (byte)(i * 5 + 3), Size, 0);
                owner.Write(contents);
                Assert.IsTrue(writes ? owner.AcquireReadLock(0) : owner.AcquireWriteLock(0), "The owner's lock");
                foreach (int count in new[] { 4, 0 })
                {
                    int[] ints = Ints(count + 2, 500);
                    byte[] bytes = Bytes(count + 2, 50);
                    int[] intsBefore = (int[])ints.Clone();
                    byte[] bytesBefore = (byte[])bytes.Clone();
                    string what = call + " of " + count;
                    AssertTimesOutAsTheArrayCall(() => BufferArrayCall(opener, call, count, 8), () => BufferCall(opener, call, count, 8, ints, bytes), what);
                    CollectionAssert.AreEqual(intsBefore, ints, what + ": the caller's elements");
                    CollectionAssert.AreEqual(bytesBefore, bytes, what + ": the caller's bytes");
                    if (writes)
                    {
                        // The owner's read lock lets its own reads through
                        var after = new byte[Size];
                        owner.Read(after);
                        CollectionAssert.AreEqual(contents, after, what + ": the buffer");
                    }
                }
                if (writes)
                    owner.ReleaseReadLock();
                else
                    owner.ReleaseWriteLock();
                BufferCall(opener, call, 4, 8);
            }
        }

        static void AssertTimesOutAsTheArrayCall(Action arrayCall, Action call, string what)
        {
            Exception before = Thrown(arrayCall);
            Assert.IsInstanceOfType(before, typeof(TimeoutException), what + ": the array call");
            var clock = Stopwatch.StartNew();
            Exception after = Thrown(call);
            long took = clock.ElapsedMilliseconds;
            Assert.IsTrue(after != null && after.GetType() == typeof(TimeoutException), what + " should throw TimeoutException, but " + (after == null ? "threw nothing" : "threw " + after));
            Assert.AreEqual(before.Message, after.Message, what + ": the message");
            Console.WriteLine("{0} threw TimeoutException after {1} ms", what, took);
            Assert.IsTrue(took >= GateLower, String.Format("{0} threw after {1} ms, outside {2} to {3} ms", what, took, GateLower, GateUpper));
            TimeBound.AtMost(took, GateUpper, String.Format("{0} threw after {1} ms, outside {2} to {3} ms", what, took, GateLower, GateUpper));
        }

        /// <summary>
        /// After Close each new call, of 4 elements and of none, throws ObjectDisposedException naming the buffer, as the array
        /// calls do.
        /// </summary>
        [TestMethod]
        [DataRow("Write(ArraySegment<T>)")]
        [DataRow("Read(ArraySegment<T>)")]
#if LIBRARY_SPANS
        [DataRow("Write(ReadOnlySpan<byte>)")]
        [DataRow("Write(ReadOnlySpan<T>)")]
        [DataRow("Read(Span<byte>)")]
        [DataRow("Read(Span<T>)")]
#endif
        public void BufferReadWrite_SegmentsAndSpans_AfterClose(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var closed = new BufferReadWrite(name))
            {
                closed.Close();
                foreach (int count in new[] { 4, 0 })
                {
                    AssertDisposed(Thrown(() => BufferArrayCall(closed, call, count, 8)), name, call + " of " + count + ": the array call");
                    AssertDisposed(Thrown(() => BufferCall(closed, call, count, 8)), name, call + " of " + count);
                }
            }
        }

        static void AssertDisposed(Exception thrown, string name, string what)
        {
            Assert.IsTrue(thrown != null && thrown.GetType() == typeof(ObjectDisposedException), what + " should throw ObjectDisposedException, but " + (thrown == null ? "threw nothing" : "threw " + thrown));
            Assert.AreEqual(name, ((ObjectDisposedException)thrown).ObjectName, what + ": the exception's object name");
        }

        #endregion

        #region Empty and default

        /// <summary>
        /// An empty segment, and an empty span, copies nothing: in either direction, at position 0 and at the buffer's last byte,
        /// and at a SharedArray's indices 0 and Length. A default segment, whose array is null, throws ArgumentNullException naming
        /// the parameter.
        /// </summary>
        [TestMethod]
        public void SegmentsAndSpans_EmptyAndDefault()
        {
            string name = Guid.NewGuid().ToString();
            using (var buffer = new BufferReadWrite(name, Size))
            {
                byte[] contents = Series(i => (byte)(i * 5 + 3), Size, 0);
                buffer.Write(contents);
                int[] ints = Ints(4, 1);
                int[] untouched = (int[])ints.Clone();
                foreach (long position in new long[] { 0, Size - 1 })
                {
                    buffer.Write(new ArraySegment<int>(ints, 2, 0), position);
                    buffer.Read(new ArraySegment<int>(ints, 2, 0), position);
#if LIBRARY_SPANS
                    buffer.Write(ReadOnlySpan<byte>.Empty, position);
                    buffer.Write(ReadOnlySpan<int>.Empty, position);
                    buffer.Read(Span<byte>.Empty, position);
                    buffer.Read(new Span<int>(ints, 4, 0), position);
#endif
                }
                CollectionAssert.AreEqual(untouched, ints, "The empty reads' array");
                var after = new byte[Size];
                buffer.Read(after);
                CollectionAssert.AreEqual(contents, after, "The buffer after the empty writes");

                Assert.AreEqual("source", Assert.ThrowsExactly<ArgumentNullException>(() => buffer.Write(default(ArraySegment<int>))).ParamName, "BufferReadWrite.Write of a default segment");
                Assert.AreEqual("destination", Assert.ThrowsExactly<ArgumentNullException>(() => buffer.Read(default(ArraySegment<int>))).ParamName, "BufferReadWrite.Read of a default segment");
            }

            using (var array = new SharedArray<int>(name + "-array", Length))
            {
                int[] contents = Ints(Length, 1);
                array.Write(contents);
                int[] ints = Ints(4, 100);
                int[] untouched = (int[])ints.Clone();
                foreach (int startIndex in new[] { 0, Length })
                {
                    array.Write(new ArraySegment<int>(ints, 1, 0), startIndex);
                    array.CopyTo(new ArraySegment<int>(ints, 1, 0), startIndex);
#if LIBRARY_SPANS
                    array.Write(ReadOnlySpan<int>.Empty, startIndex);
                    array.CopyTo(new Span<int>(ints, 4, 0), startIndex);
#endif
                }
                CollectionAssert.AreEqual(untouched, ints, "The empty copies' array");
                var after = new int[Length];
                array.CopyTo(after);
                CollectionAssert.AreEqual(contents, after, "The shared array after the empty writes");

                Assert.AreEqual("source", Assert.ThrowsExactly<ArgumentNullException>(() => array.Write(default(ArraySegment<int>))).ParamName, "SharedArray.Write of a default segment");
                Assert.AreEqual("destination", Assert.ThrowsExactly<ArgumentNullException>(() => array.CopyTo(default(ArraySegment<int>))).ParamName, "SharedArray.CopyTo of a default segment");
            }
        }

        /// <summary>
        /// A default segment is refused before the gate and before the instance is looked at: ArgumentNullException naming the
        /// parameter, at once at a closed gate, where the array calls wait first, and after Close.
        /// </summary>
        [TestMethod]
        public void DefaultSegment_RefusedBeforeTheGateAndAfterClose()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, Size))
            using (var opener = new BufferReadWrite(name) { ReadWriteTimeout = GateTimeout })
            using (var array = new SharedArray<int>(name + "-array", Length))
            using (var arrayOpener = new SharedArray<int>(name + "-array") { ReadWriteTimeout = GateTimeout })
            {
                Action<string, string, Action> refused = (what, parameter, call) =>
                {
                    var clock = Stopwatch.StartNew();
                    Assert.AreEqual(parameter, Assert.ThrowsExactly<ArgumentNullException>(call, what).ParamName, what);
                    TimeBound.Below(clock.ElapsedMilliseconds, GateLower, what + " took " + clock.ElapsedMilliseconds + " ms, as long as a wait at the gate");
                };

                Assert.IsTrue(owner.AcquireReadLock(0) && array.AcquireReadLock(0), "The owners' read locks");
                refused("BufferReadWrite.Write at a closed gate", "source", () => opener.Write(default(ArraySegment<int>)));
                refused("SharedArray.Write at a closed gate", "source", () => arrayOpener.Write(default(ArraySegment<int>)));
                owner.ReleaseReadLock();
                array.ReleaseReadLock();
                Assert.IsTrue(owner.AcquireWriteLock(0) && array.AcquireWriteLock(0), "The owners' write locks");
                refused("BufferReadWrite.Read at a closed gate", "destination", () => opener.Read(default(ArraySegment<int>)));
                refused("SharedArray.CopyTo at a closed gate", "destination", () => arrayOpener.CopyTo(default(ArraySegment<int>)));
                owner.ReleaseWriteLock();
                array.ReleaseWriteLock();

                opener.Close();
                arrayOpener.Close();
                refused("BufferReadWrite.Write after Close", "source", () => opener.Write(default(ArraySegment<int>)));
                refused("BufferReadWrite.Read after Close", "destination", () => opener.Read(default(ArraySegment<int>)));
                refused("SharedArray.Write after Close", "source", () => arrayOpener.Write(default(ArraySegment<int>)));
                refused("SharedArray.CopyTo after Close", "destination", () => arrayOpener.CopyTo(default(ArraySegment<int>)));
            }
        }

        #endregion

        #region SharedArray

        /// <summary>
        /// Each new call at startIndex 0, in the middle and at Length minus the count: a write puts the elements at those indices,
        /// as today's CopyTo reads them, and a read gets those indices' elements into the segment or span alone.
        /// </summary>
        [TestMethod]
        [DataRow("ArraySegment<T>")]
#if LIBRARY_SPANS
        [DataRow("Span<T>")]
#endif
        public void SharedArray_SegmentsAndSpans_RoundTrip(string kind)
        {
            const int count = 4;
            string name = Guid.NewGuid().ToString();
            using (var array = new SharedArray<int>(name, Length))
            using (var opener = new SharedArray<int>(name))
            {
                foreach (int startIndex in new[] { 0, 3, Length - count })
                {
                    array.Write(new int[Length]);
                    int[] source = Ints(count + 3, 10 * startIndex + 1);
                    if (kind == "ArraySegment<T>")
                        array.Write(new ArraySegment<int>(source, 2, count), startIndex);
#if LIBRARY_SPANS
                    else
                        array.Write(new ReadOnlySpan<int>(source, 2, count), startIndex);
#endif
                    var all = new int[Length];
                    opener.CopyTo(all);
                    int[] expected = new int[startIndex].Concat(source.Skip(2).Take(count)).Concat(new int[Length - startIndex - count]).ToArray();
                    CollectionAssert.AreEqual(expected, all, kind + " written at " + startIndex);

                    opener.Write(Ints(Length, 500));
                    int[] destination = Ints(count + 2, 200);
                    int[] before = (int[])destination.Clone();
                    if (kind == "ArraySegment<T>")
                        array.CopyTo(new ArraySegment<int>(destination, 1, count), startIndex);
#if LIBRARY_SPANS
                    else
                        array.CopyTo(new Span<int>(destination, 1, count), startIndex);
#endif
                    CollectionAssert.AreEqual(before.Take(1).Concat(Ints(Length, 500).Skip(startIndex).Take(count)).Concat(before.Skip(count + 1)).ToArray(),
                        destination, kind + " read from " + startIndex);
                }
            }
        }

        /// <summary>
        /// startIndex -1, and one past Length minus the count: each new call throws ArgumentOutOfRangeException for startIndex, as
        /// today's Write(T[], int) and CopyTo(T[], int) do.
        /// </summary>
        [TestMethod]
        [DataRow("Write(ArraySegment<T>)")]
        [DataRow("CopyTo(ArraySegment<T>)")]
#if LIBRARY_SPANS
        [DataRow("Write(ReadOnlySpan<T>)")]
        [DataRow("CopyTo(Span<T>)")]
#endif
        public void SharedArray_SegmentsAndSpans_StartIndex(string call)
        {
            const int count = 4;
            string name = Guid.NewGuid().ToString();
            using (var array = new SharedArray<int>(name, Length))
            {
                foreach (int startIndex in new[] { -1, Length - count + 1 })
                {
                    int at = startIndex;
                    AssertThrowsAsTheArrayCall(typeof(ArgumentOutOfRangeException), () => ArrayArrayCall(array, call, count, at),
                        () => ArrayCall(array, call, count, at), call + " at " + at);
                }
                Assert.AreEqual("startIndex", ((ArgumentException)Thrown(() => ArrayCall(array, call, count, -1))).ParamName);
            }
        }

        /// <summary>
        /// The new calls wait at the gate as the array calls do: with another instance holding the read lock, a write of 4
        /// elements or of none waits for ReadWriteTimeout, set to 150 ms, and throws today's TimeoutException, and with the write
        /// lock held, a read does, having copied nothing either way.
        /// </summary>
        [TestMethod]
        [DataRow("Write(ArraySegment<T>)")]
        [DataRow("CopyTo(ArraySegment<T>)")]
#if LIBRARY_SPANS
        [DataRow("Write(ReadOnlySpan<T>)")]
        [DataRow("CopyTo(Span<T>)")]
#endif
        public void SharedArray_SegmentsAndSpans_AtAClosedGate(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new SharedArray<int>(name, Length))
            using (var opener = new SharedArray<int>(name) { ReadWriteTimeout = GateTimeout })
            {
                bool writes = Writes(call);
                int[] contents = Ints(Length, 1);
                owner.Write(contents);
                Assert.IsTrue(writes ? owner.AcquireReadLock(0) : owner.AcquireWriteLock(0), "The owner's lock");
                foreach (int count in new[] { 4, 0 })
                {
                    int[] ints = Ints(count + 2, 500);
                    int[] before = (int[])ints.Clone();
                    string what = call + " of " + count;
                    AssertTimesOutAsTheArrayCall(() => ArrayArrayCall(opener, call, count, 2), () => ArrayCall(opener, call, count, 2, ints), what);
                    CollectionAssert.AreEqual(before, ints, what + ": the caller's elements");
                    if (writes)
                    {
                        var after = new int[Length];
                        owner.CopyTo(after);
                        CollectionAssert.AreEqual(contents, after, what + ": the shared array");
                    }
                }
                if (writes)
                    owner.ReleaseReadLock();
                else
                    owner.ReleaseWriteLock();
                ArrayCall(opener, call, 4, 2);
            }
        }

        /// <summary>
        /// After Close each new call, of 4 elements and of none, throws ObjectDisposedException naming the array, as the array
        /// calls do.
        /// </summary>
        [TestMethod]
        [DataRow("Write(ArraySegment<T>)")]
        [DataRow("CopyTo(ArraySegment<T>)")]
#if LIBRARY_SPANS
        [DataRow("Write(ReadOnlySpan<T>)")]
        [DataRow("CopyTo(Span<T>)")]
#endif
        public void SharedArray_SegmentsAndSpans_AfterClose(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new SharedArray<int>(name, Length))
            using (var closed = new SharedArray<int>(name))
            {
                closed.Close();
                foreach (int count in new[] { 4, 0 })
                {
                    AssertDisposed(Thrown(() => ArrayArrayCall(closed, call, count, 2)), name, call + " of " + count + ": the array call");
                    AssertDisposed(Thrown(() => ArrayCall(closed, call, count, 2)), name, call + " of " + count);
                }
            }
        }

        #endregion

#if NETFRAMEWORK
        /// <summary>
        /// The peer's .NET 10 build writes structures holding a DateTime and a decimal through a span, and .NET Framework reads them
        /// with today's array call; then .NET Framework writes them from a segment and the .NET 10 build reads them into a span;
        /// then the same through a SharedArray, at indices 1 and 2.
        /// .NET Framework lays these structures out unlike 64-bit .NET 10, so each side copies them field by field or as a block,
        /// into the one layout shared memory gives them. Windows only, as .NET Framework is. A 64-bit .NET 10 process lays them out
        /// as shared memory does, and copies a span as a block; with SHAREDMEMORY_TEST_PEER_DOTNET naming a 32-bit host, the peer
        /// copies the spans field by field (PeerProcess.StartOnNet10).
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Windows)]
        public void SpanWrittenStructure_ReadByNetFramework()
        {
            string name = Guid.NewGuid().ToString();
            using (var buffer = new BufferReadWrite(name, FastStructure.SizeOf<Stamped>() * 6))
            using (var peer = PeerProcess.StartOnNet10())
            {
                string runtime = peer.Ok("runtime");
                Console.WriteLine("The peer: " + runtime);
                StringAssert.StartsWith(runtime, ".NET 10", "The peer's runtime");
                Assert.IsFalse(runtime.Contains("unknown"), "The peer's copy of Stamped: " + runtime);
                peer.Ok("open readwrite " + name);
                peer.Ok("writestamped 4 1");
                var read = new Stamped[4];
                buffer.Read(read);
                Assert.AreEqual(Stamped.Describe(Stamped.Series(4, 1)), Stamped.Describe(read), "Written through a span by .NET 10, read by .NET Framework");

                Stamped[] source = Stamped.Series(6, 40);
                buffer.Write(new ArraySegment<Stamped>(source, 1, 4));
                Assert.AreEqual(Stamped.Describe(source.Skip(1).Take(4).ToArray()), peer.Ok("readstamped 4"), "Written from a segment by .NET Framework, read into a span by .NET 10");

                // The same through SharedArray<T>, at indices 1 and 2
                using (var array = new SharedArray<Stamped>(name + "-array", 6))
                {
                    peer.Ok("close");
                    peer.Ok("open stampedarray " + name + "-array");
                    peer.Ok("arraywritestamped 4 60 1");
                    var copied = new Stamped[4];
                    array.CopyTo(copied, 1);
                    Assert.AreEqual(Stamped.Describe(Stamped.Series(4, 60)), Stamped.Describe(copied), "Written through a span into a SharedArray by .NET 10, read by .NET Framework");

                    Stamped[] more = Stamped.Series(6, 80);
                    array.Write(new ArraySegment<Stamped>(more, 1, 3), 2);
                    Assert.AreEqual(Stamped.Describe(more.Skip(1).Take(3).ToArray()), peer.Ok("arraycopystamped 3 2"), "Written from a segment into a SharedArray by .NET Framework, read into a span by .NET 10");
                }
                peer.Exit();
            }
        }
#endif
    }
}
#endif

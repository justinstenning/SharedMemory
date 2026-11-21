using System;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// What today's <see cref="CircularBuffer"/> Read and Write calls do when an item and the other side's size differ: a
    /// destination smaller than the item, a source bigger than a node, an item that is not a whole number of elements or is
    /// shorter than the structure read, and a read callback's return. Each read test writes the item it looks at and then a
    /// second one, and reads the second after, so that it shows the call took the first item; each write test reads back the one
    /// item it wrote and finds no other. The owner writes and an opener reads.
    /// </summary>
    [TestClass]
    public class ReadWriteCharacterisationTests
    {
        const int NodeCount = 4;
        const int NodeSize = 32;

        // A byte that no item holds, to show what a read left alone
        const byte Untouched = 0xEE;

        // 12 bytes, a size that 32 is not a multiple of
        [StructLayout(LayoutKind.Sequential)]
        struct Twelve
        {
            public int A, B, C;
        }

        /// <summary>
        /// A read into a destination smaller than the next item copies the item's first bytes that fit, returns their count in the
        /// call's unit, and takes the item: the next read gets the next item. The rest of the item is lost.
        /// </summary>
        [TestMethod]
        [DataRow("byte[]")]
        [DataRow("T[]")]
        [DataRow("IntPtr")]
        public void Read_DestinationSmallerThanTheItem_CopiesWhatFitsAndTakesIt(string overload)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                byte[] item = Pattern(24, 1);
                byte[] next = Pattern(8, 101);
                Assert.AreEqual(item.Length, owner.Write(item, timeout: 0), "Write of the item");
                Assert.AreEqual(next.Length, owner.Write(next, timeout: 0), "Write of the next item");

                switch (overload)
                {
                    case "byte[]":
                        {
                            var destination = new byte[10];
                            Assert.AreEqual(10, opener.Read(destination, timeout: 0), "Read(byte[10]) of a 24-byte item");
                            CollectionAssert.AreEqual(Take(item, 10), destination, "The bytes read");
                            break;
                        }
                    case "T[]":
                        {
                            var destination = new int[3];
                            Assert.AreEqual(3, opener.Read(destination, timeout: 0), "Read(int[3]) of a 24-byte item: elements");
                            CollectionAssert.AreEqual(Take(item, 12), Bytes(destination), "The bytes read");
                            break;
                        }
                    case "IntPtr":
                        {
                            byte[] read = ReadIntoNative(16, p => opener.Read(p, 10, timeout: 0), 10, "Read(IntPtr, 10) of a 24-byte item");
                            CollectionAssert.AreEqual(Take(item, 10), Take(read, 10), "The bytes read");
                            for (int i = 10; i < read.Length; i++)
                                Assert.AreEqual(Untouched, read[i], "The destination past its length changed at byte " + i);
                            break;
                        }
                    default:
                        Assert.Fail("Unknown overload " + overload);
                        break;
                }

                AssertNextItemIs(opener, next, overload);
            }
        }

        /// <summary>
        /// A write of a source bigger than a node writes the source's first <see cref="CircularBuffer.NodeBufferSize"/> bytes as one
        /// item and returns their count in the call's unit; a reader gets the cut item. The rest of the source is not written.
        /// </summary>
        [TestMethod]
        [DataRow("byte[]")]
        [DataRow("T[]")]
        [DataRow("IntPtr")]
        public void Write_SourceBiggerThanANode_WritesTheFirstNodeBufferSizeBytes(string overload)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                byte[] source = Pattern(40, 1);
                switch (overload)
                {
                    case "byte[]":
                        Assert.AreEqual(NodeSize, owner.Write(source, timeout: 0), "Write(byte[40]) to 32-byte nodes");
                        break;
                    case "T[]":
                        {
                            var ints = new int[10];
                            Buffer.BlockCopy(source, 0, ints, 0, source.Length);
                            Assert.AreEqual(NodeSize / 4, owner.Write(ints, timeout: 0), "Write(int[10]) to 32-byte nodes: elements");
                            break;
                        }
                    case "IntPtr":
                        {
                            IntPtr p = Marshal.AllocHGlobal(source.Length);
                            try
                            {
                                Marshal.Copy(source, 0, p, source.Length);
                                Assert.AreEqual(NodeSize, owner.Write(p, source.Length, timeout: 0), "Write(IntPtr, 40) to 32-byte nodes");
                            }
                            finally
                            {
                                Marshal.FreeHGlobal(p);
                            }
                            break;
                        }
                    default:
                        Assert.Fail("Unknown overload " + overload);
                        break;
                }

                var read = new byte[2 * NodeSize];
                Assert.AreEqual(NodeSize, opener.Read(read, timeout: 0), overload + ": the item's length");
                CollectionAssert.AreEqual(Take(source, NodeSize), Take(read, NodeSize), overload + ": the item's bytes");
                Assert.AreEqual(0, opener.Read(read, timeout: 0), overload + ": the ring should hold no second item");
            }
        }

        /// <summary>
        /// A write of elements whose size a node is not a multiple of writes the whole elements that fit as one item, and returns
        /// their count: 2 of 4 12-byte elements into 32-byte nodes, an item of 24 bytes. The other elements are not written.
        /// </summary>
        [TestMethod]
        public void Write_ElementsOverANode_WritesTheWholeElementsThatFit()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                var source = new Twelve[4];
                var values = new int[12];
                for (int i = 0; i < source.Length; i++)
                {
                    source[i] = new Twelve { A = 3 * i + 1, B = 3 * i + 2, C = 3 * i + 3 };
                    values[3 * i] = source[i].A;
                    values[3 * i + 1] = source[i].B;
                    values[3 * i + 2] = source[i].C;
                }

                Assert.AreEqual(2, owner.Write(source, timeout: 0), "Write of four 12-byte elements to 32-byte nodes: elements");

                var read = new byte[2 * NodeSize];
                Assert.AreEqual(24, opener.Read(read, timeout: 0), "The item's length");
                CollectionAssert.AreEqual(Take(Bytes(values), 24), Take(read, 24), "The item's bytes: the first two elements");
                Assert.AreEqual(0, opener.Read(read, timeout: 0), "The ring should hold no second item");
            }
        }

        /// <summary>
        /// A typed read of an item that is not a whole number of elements copies the whole elements and returns their count; the
        /// item's last bytes are not copied, and the item is taken. An item shorter than one element gives 0, as a timeout does.
        /// </summary>
        [TestMethod]
        [DataRow(10, 2)]
        [DataRow(3, 0)]
        public void Read_ItemNotWholeElements_ReturnsTheWholeOnes(int itemBytes, int elements)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                byte[] item = Pattern(itemBytes, 1);
                byte[] next = Pattern(8, 101);
                Assert.AreEqual(item.Length, owner.Write(item, timeout: 0), "Write of the item");
                Assert.AreEqual(next.Length, owner.Write(next, timeout: 0), "Write of the next item");

                var destination = new int[8];
                for (int i = 0; i < destination.Length; i++)
                    destination[i] = -1;
                string call = String.Format("Read(int[8]) of a {0}-byte item", itemBytes);

                Assert.AreEqual(elements, opener.Read(destination, timeout: 0), call);
                CollectionAssert.AreEqual(Take(item, 4 * elements), Take(Bytes(destination), 4 * elements), call + ": the elements read");
                for (int i = elements; i < destination.Length; i++)
                    Assert.AreEqual(-1, destination[i], call + ": element " + i + " should not change");

                AssertNextItemIs(opener, next, call);
            }
        }

        /// <summary>
        /// A structure read of an item shorter than the structure returns the structure's size, not the item's, and takes the item.
        /// The structure's bytes past the item are the node's from earlier writes, so the test does not look at them.
        /// </summary>
        [TestMethod]
        public void ReadStruct_ItemShorterThanT_ReturnsSizeOfT()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                byte[] next = Pattern(8, 101);
                Assert.AreEqual(3, owner.Write(Pattern(3, 1), timeout: 0), "Write of a 3-byte item");
                Assert.AreEqual(next.Length, owner.Write(next, timeout: 0), "Write of the next item");

                long value;
                Assert.AreEqual(FastStructure.SizeOf<long>(), opener.Read(out value, timeout: 0), "Read(out long) of a 3-byte item");

                AssertNextItemIs(opener, next, "Read(out long)");
            }
        }

        /// <summary>
        /// A read through a callback returns what the callback returns, whatever the item's length or the node's size, and takes
        /// the item.
        /// </summary>
        [TestMethod]
        [DataRow(1000)]
        [DataRow(-5)]
        [DataRow(2)]
        public void ReadFunc_ReturnsWhatTheCallbackReturns(int returned)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new CircularBuffer(name, NodeCount, NodeSize))
            using (var opener = new CircularBuffer(name))
            {
                byte[] next = Pattern(8, 101);
                Assert.AreEqual(4, owner.Write(Pattern(4, 1), timeout: 0), "Write of a 4-byte item");
                Assert.AreEqual(next.Length, owner.Write(next, timeout: 0), "Write of the next item");

                int calls = 0;
                Assert.AreEqual(returned, opener.Read(p => { calls++; return returned; }, timeout: 0), "Read(Func) of a 4-byte item");
                Assert.AreEqual(1, calls, "The callback's calls");

                AssertNextItemIs(opener, next, "Read(Func) returning " + returned);
            }
        }

        /// <summary>
        /// The next read gets <paramref name="next"/>, the item written after the one the test read, and the ring is then empty.
        /// </summary>
        static void AssertNextItemIs(CircularBuffer reader, byte[] next, string after)
        {
            var read = new byte[NodeSize];
            Assert.AreEqual(next.Length, reader.Read(read, timeout: 0), after + ": the next read should get the next item");
            CollectionAssert.AreEqual(next, Take(read, next.Length), after + ": the next item's bytes");
            Assert.AreEqual(0, reader.Read(read, timeout: 0), after + ": the ring should then be empty");
        }

        /// <summary>
        /// Calls <paramref name="read"/> with unmanaged memory of <paramref name="size"/> bytes, each <see cref="Untouched"/>, checks
        /// it returns <paramref name="expected"/>, and returns the memory's bytes.
        /// </summary>
        static byte[] ReadIntoNative(int size, Func<IntPtr, int> read, int expected, string call)
        {
            IntPtr p = Marshal.AllocHGlobal(size);
            try
            {
                var fill = new byte[size];
                for (int i = 0; i < size; i++)
                    fill[i] = Untouched;
                Marshal.Copy(fill, 0, p, size);
                Assert.AreEqual(expected, read(p), call);
                var result = new byte[size];
                Marshal.Copy(p, result, 0, size);
                return result;
            }
            finally
            {
                Marshal.FreeHGlobal(p);
            }
        }

        static byte[] Pattern(int length, int seed)
        {
            var data = new byte[length];
            for (int i = 0; i < length; i++)
                data[i] = (byte)(seed + i);
            return data;
        }

        static byte[] Take(byte[] data, int count)
        {
            var part = new byte[count];
            Array.Copy(data, part, count);
            return part;
        }

        static byte[] Bytes(int[] values)
        {
            var bytes = new byte[values.Length * 4];
            Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
            return bytes;
        }
    }
}

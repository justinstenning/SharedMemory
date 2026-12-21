using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// What <see cref="FastStructure"/>'s copies move, written against 2.4.0 so that a build which copies another way can be held
    /// to it: the bytes of a structure by every route, the range an array copy moves, and copies whose source and destination
    /// overlap. They use only the public members, on pinned arrays and unmanaged memory, so they run on every OS and against
    /// every build of the library. Padding bytes are never compared: .NET Framework leaves them undefined.
    /// </summary>
    [TestClass]
    public unsafe class CopyCharacterisationTests
    {
        #region The element types

        // Private on purpose: the library must handle element types it cannot see.
        [StructLayout(LayoutKind.Sequential)]
        private struct ThreeFields { public byte A; public int B; public long C; }

        [StructLayout(LayoutKind.Sequential)]
        private struct WithFixedBuffer { public int Length; public fixed byte Data[12]; }

        [StructLayout(LayoutKind.Sequential)]
        private struct WithDateTime { public int Id; public DateTime At; }

        [StructLayout(LayoutKind.Sequential)]
        private struct WithDecimal { public int Id; public decimal Price; }

        [StructLayout(LayoutKind.Explicit)]
        private struct ExplicitBoolChar
        {
            [FieldOffset(0)] public bool On;
            [FieldOffset(4)] public char Letter;
            [FieldOffset(8)] public int Count;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WithIntPtr { public int Id; public IntPtr Handle; }

        /// <summary>
        /// An element type: its size in shared memory, where its fields' bytes are, values that differ by <c>i</c>, and a value's
        /// fields as text.
        /// </summary>
        private sealed class Element<T> where T : struct
        {
            public string Name;
            public int Size;
            /// <summary>Offset and length of each run of field bytes; the rest is padding.</summary>
            public int[][] Fields;
            public Func<int, T> Make;
            public Func<T, string> Show;
        }

        private interface IElementCheck
        {
            void Check<T>(Element<T> element) where T : struct;
        }

        private static string ShowFixedBuffer(WithFixedBuffer value)
        {
            var bytes = new byte[12];
            for (int i = 0; i < 12; i++)
                bytes[i] = value.Data[i];
            return value.Length + " " + BitConverter.ToString(bytes);
        }

        private static WithFixedBuffer MakeFixedBuffer(int i)
        {
            var value = new WithFixedBuffer { Length = 12 + i };
            for (int b = 0; b < 12; b++)
                value.Data[b] = (byte)(0xA0 + b + i);
            return value;
        }

        private static string ShowDecimal(decimal value)
        {
            int[] bits = decimal.GetBits(value);
            return bits[0].ToString("X8") + bits[1].ToString("X8") + bits[2].ToString("X8") + bits[3].ToString("X8");
        }

        private static void With(string name, IElementCheck check)
        {
            switch (name)
            {
                case "byte":
                    check.Check(new Element<byte> { Name = name, Size = 1, Fields = new[] { new[] { 0, 1 } }, Make = i => (byte)(0x40 + i), Show = v => v.ToString("X2") });
                    break;
                case "int":
                    check.Check(new Element<int> { Name = name, Size = 4, Fields = new[] { new[] { 0, 4 } }, Make = i => 0x11223340 + i, Show = v => v.ToString("X8") });
                    break;
                case "long":
                    check.Check(new Element<long> { Name = name, Size = 8, Fields = new[] { new[] { 0, 8 } }, Make = i => 0x1122334455667700 + i, Show = v => v.ToString("X16") });
                    break;
                case "double":
                    check.Check(new Element<double> { Name = name, Size = 8, Fields = new[] { new[] { 0, 8 } }, Make = i => 1234.5 + i, Show = v => BitConverter.DoubleToInt64Bits(v).ToString("X16") });
                    break;
                case "ThreeFields":
                    check.Check(new Element<ThreeFields>
                    {
                        Name = name,
                        Size = 16,
                        Fields = new[] { new[] { 0, 1 }, new[] { 4, 12 } },
                        Make = i => new ThreeFields { A = (byte)(0x10 + i), B = 0x21222324 + i, C = 0x3132333435363738 + i },
                        Show = v => v.A.ToString("X2") + " " + v.B.ToString("X8") + " " + v.C.ToString("X16"),
                    });
                    break;
                case "WithFixedBuffer":
                    check.Check(new Element<WithFixedBuffer> { Name = name, Size = 16, Fields = new[] { new[] { 0, 16 } }, Make = MakeFixedBuffer, Show = ShowFixedBuffer });
                    break;
                case "WithDateTime":
                    check.Check(new Element<WithDateTime>
                    {
                        Name = name,
                        Size = 16,
                        Fields = new[] { new[] { 0, 4 }, new[] { 8, 8 } },
                        Make = i => new WithDateTime { Id = 0x11111110 + i, At = new DateTime(0x0102030405060708 + i, DateTimeKind.Utc) },
                        Show = v => v.Id.ToString("X8") + " " + v.At.Ticks.ToString("X16") + " " + v.At.Kind,
                    });
                    break;
                case "WithDecimal":
                    check.Check(new Element<WithDecimal>
                    {
                        Name = name,
                        Size = 24,
                        Fields = new[] { new[] { 0, 4 }, new[] { 8, 16 } },
                        Make = i => new WithDecimal { Id = 0x22222220 + i, Price = new decimal(0x33333330 + i, 0x44444444, 0x55555555, true, 7) },
                        Show = v => v.Id.ToString("X8") + " " + ShowDecimal(v.Price),
                    });
                    break;
                case "ExplicitBoolChar":
                    check.Check(new Element<ExplicitBoolChar>
                    {
                        Name = name,
                        Size = 12,
                        Fields = new[] { new[] { 0, 1 }, new[] { 4, 2 }, new[] { 8, 4 } },
                        Make = i => new ExplicitBoolChar { On = i % 2 == 1, Letter = (char)('Y' + i), Count = 0x01020300 + i },
                        Show = v => v.On + " " + v.Letter + " " + v.Count.ToString("X8"),
                    });
                    break;
                case "WithIntPtr":
                    check.Check(new Element<WithIntPtr>
                    {
                        Name = name,
                        Size = 2 * IntPtr.Size,
                        Fields = new[] { new[] { 0, 4 }, new[] { IntPtr.Size, IntPtr.Size } },
                        Make = i => new WithIntPtr { Id = 0x66666660 + i, Handle = new IntPtr(0x70717270 + i) },
                        Show = v => v.Id.ToString("X8") + " " + v.Handle.ToInt64().ToString("X"),
                    });
                    break;
                default:
                    Assert.Fail("No element type named " + name);
                    break;
            }
        }

        /// <summary>
        /// The bytes as text, with ?? for every byte that is not a field's.
        /// </summary>
        private static string FieldBytes<T>(Element<T> element, byte[] bytes, int at) where T : struct
        {
            var text = new string[element.Size];
            for (int i = 0; i < text.Length; i++)
                text[i] = "??";
            foreach (int[] field in element.Fields)
            {
                for (int i = field[0]; i < field[0] + field[1]; i++)
                    text[i] = bytes[at + i].ToString("X2");
            }
            return string.Join("-", text);
        }

        private static byte[] BytesAt(byte* memory, int count)
        {
            var bytes = new byte[count];
            Marshal.Copy((IntPtr)memory, bytes, 0, count);
            return bytes;
        }

        private static void Fill(byte* memory, int count, byte value)
        {
            for (int i = 0; i < count; i++)
                memory[i] = value;
        }

        #endregion

        #region A structure by every route

        private class RoundTripCheck : IElementCheck
        {
            public void Check<T>(Element<T> element) where T : struct
            {
                const int at = 3;      // not aligned
                const int guard = 8;
                int size = element.Size;
                T value = element.Make(1);
                T other = element.Make(2);
                string want = element.Show(value);
                Assert.AreNotEqual(want, element.Show(other), "the two values must differ");

                int length = at + 3 * size + guard;
                IntPtr block = Marshal.AllocHGlobal(length);
                try
                {
                    byte* memory = (byte*)block;

                    // The four ways to write one value
                    Fill(memory, length, 0xCC);
                    FastStructure.StructureToPtr(ref value, (IntPtr)(memory + at));
                    string image = FieldBytes(element, BytesAt(memory + at, size), 0);
                    for (int i = 0; i < at; i++)
                        Assert.AreEqual(0xCC, memory[i], "StructureToPtr wrote before the structure, at " + i);
                    for (int i = at + size; i < length; i++)
                        Assert.AreEqual(0xCC, memory[i], "StructureToPtr wrote after the structure, at " + i);

                    Fill(memory, length, 0xCC);
                    FastStructure<T>.StructureToPtr(ref value, (IntPtr)(memory + at));
                    Assert.AreEqual(image, FieldBytes(element, BytesAt(memory + at, size), 0), "FastStructure<T>.StructureToPtr");

                    byte[] bytes = FastStructure.ToBytes(ref value);
                    Assert.AreEqual(size, bytes.Length, "ToBytes' length");
                    Assert.AreEqual(image, FieldBytes(element, bytes, 0), "ToBytes");

                    var buffer = new byte[5 + size + guard];
                    for (int i = 0; i < buffer.Length; i++)
                        buffer[i] = 0xCC;
                    FastStructure.CopyTo(ref value, buffer, 5);
                    Assert.AreEqual(image, FieldBytes(element, buffer, 5), "CopyTo");
                    for (int i = 0; i < buffer.Length; i++)
                    {
                        if (i < 5 || i >= 5 + size)
                            Assert.AreEqual(0xCC, buffer[i], "CopyTo wrote outside the structure, at " + i);
                    }

                    Fill(memory, length, 0xCC);
                    FastStructure.WriteArray((IntPtr)(memory + at), new T[] { other, value, other, value }, 1, 3);
                    byte[] written = BytesAt(memory, length);
                    Assert.AreEqual(image, FieldBytes(element, written, at), "WriteArray, first element");
                    Assert.AreNotEqual(image, FieldBytes(element, written, at + size), "WriteArray, second element");
                    Assert.AreEqual(image, FieldBytes(element, written, at + 2 * size), "WriteArray, third element");
                    for (int i = 0; i < length; i++)
                    {
                        if (i < at || i >= at + 3 * size)
                            Assert.AreEqual(0xCC, written[i], "WriteArray wrote outside its three elements, at " + i);
                    }

                    // The three ways to read it back, from what WriteArray left: value, other, value
                    Assert.AreEqual(want, element.Show(FastStructure.PtrToStructure<T>((IntPtr)(memory + at))), "PtrToStructure");
                    Assert.AreEqual(want, element.Show(FastStructure<T>.PtrToStructure((IntPtr)(memory + at + 2 * size))), "FastStructure<T>.PtrToStructure");
                    Assert.AreEqual(want, element.Show(FastStructure.FromBytes<T>(bytes)), "FromBytes");
                    Assert.AreEqual(want, element.Show(FastStructure.FromBytes<T>(buffer, 5)), "FromBytes at an index");

                    var read = new T[] { other, other, other, other, other };
                    FastStructure.ReadArray(read, (IntPtr)(memory + at), 1, 3);
                    Assert.AreEqual(element.Show(other), element.Show(read[0]), "ReadArray changed the element before its range");
                    Assert.AreEqual(want, element.Show(read[1]), "ReadArray, first element");
                    Assert.AreEqual(element.Show(other), element.Show(read[2]), "ReadArray, second element");
                    Assert.AreEqual(want, element.Show(read[3]), "ReadArray, third element");
                    Assert.AreEqual(element.Show(other), element.Show(read[4]), "ReadArray changed the element after its range");
                }
                finally
                {
                    Marshal.FreeHGlobal(block);
                }
            }
        }

        [TestMethod]
        [DataRow("byte")]
        [DataRow("int")]
        [DataRow("long")]
        [DataRow("double")]
        [DataRow("ThreeFields")]
        [DataRow("WithFixedBuffer")]
        [DataRow("WithDateTime")]
        [DataRow("WithDecimal")]
        [DataRow("ExplicitBoolChar")]
        [DataRow("WithIntPtr")]
        public void Structure_RoundTripsThroughEveryRoute(string elementType)
        {
            With(elementType, new RoundTripCheck());
        }

        private class ImageCheck : IElementCheck
        {
            public string Image;

            public void Check<T>(Element<T> element) where T : struct
            {
                T value = element.Make(1);
                Image = FieldBytes(element, FastStructure.ToBytes(ref value), 0);
            }
        }

        /// <summary>
        /// Shared memory holds these structures in the layout 64-bit .NET 10 gives them, whatever the running runtime's own.
        /// </summary>
        [TestMethod]
        [DataRow("WithDateTime", "11-11-11-11-??-??-??-??-09-07-06-05-04-03-02-41")]                              // Id at 0, At at 8
        [DataRow("WithDecimal", "21-22-22-22-??-??-??-??-00-00-07-80-55-55-55-55-31-33-33-33-44-44-44-44")]      // Id at 0, Price at 8
        [DataRow("ExplicitBoolChar", "01-??-??-??-5A-00-??-??-01-03-02-01")]                                      // On at 0, Letter at 4, Count at 8
        public void Structure_FieldBytes_AreTheSharedLayout(string elementType, string image)
        {
            var check = new ImageCheck();
            With(elementType, check);
            Assert.AreEqual(image, check.Image);
        }

        #endregion

        #region ReadBytes and WriteBytes

        private static byte[] Counting(int length)
        {
            var bytes = new byte[length];
            for (int i = 0; i < length; i++)
                bytes[i] = (byte)(i + 1);
            return bytes;
        }

        [TestMethod]
        [DataRow(0, 16)]
        [DataRow(0, 5)]
        [DataRow(5, 6)]
        [DataRow(11, 5)]
        [DataRow(15, 1)]
        [DataRow(16, 0)]
        [DataRow(0, 0)]
        public void ReadBytesAndWriteBytes_CopyTheRangeAsked(int index, int count)
        {
            const int guard = 4;
            IntPtr block = Marshal.AllocHGlobal(guard + 16 + guard);
            try
            {
                byte* memory = (byte*)block;

                // WriteBytes: buffer[index .. index + count) to the pointer
                Fill(memory, guard + 16 + guard, 0xCC);
                FastStructure.WriteBytes((IntPtr)(memory + guard), Counting(16), index, count);
                for (int i = -guard; i < 16 + guard; i++)
                {
                    byte expected = i >= 0 && i < count ? (byte)(index + i + 1) : (byte)0xCC;
                    Assert.AreEqual(expected, memory[guard + i], "WriteBytes, the byte at " + i + " from the pointer");
                }

                // ReadBytes: from the pointer to buffer[index .. index + count)
                for (int i = 0; i < 16; i++)
                    memory[guard + i] = (byte)(0x80 + i);
                byte[] buffer = Counting(16);
                FastStructure.ReadBytes(buffer, (IntPtr)(memory + guard), index, count);
                for (int i = 0; i < 16; i++)
                {
                    byte expected = i >= index && i < index + count ? (byte)(0x80 + i - index) : (byte)(i + 1);
                    Assert.AreEqual(expected, buffer[i], "ReadBytes, the buffer's byte at " + i);
                }
                for (int i = 0; i < 16; i++)
                    Assert.AreEqual((byte)(0x80 + i), memory[guard + i], "ReadBytes changed its source, at " + i);
            }
            finally
            {
                Marshal.FreeHGlobal(block);
            }
        }

        [TestMethod]
        public void ReadBytesAndWriteBytes_OfNothing_DoNotTouchThePointer()
        {
            byte[] buffer = Counting(4);
            FastStructure.WriteBytes(IntPtr.Zero, buffer, 0, 0);
            FastStructure.WriteBytes(IntPtr.Zero, buffer, 4, 0);
            FastStructure.WriteBytes(IntPtr.Zero, new byte[0], 0, 0);
            FastStructure.ReadBytes(buffer, IntPtr.Zero, 0, 0);
            FastStructure.ReadBytes(buffer, IntPtr.Zero, 4, 0);
            FastStructure.ReadBytes(new byte[0], IntPtr.Zero, 0, 0);
            CollectionAssert.AreEqual(Counting(4), buffer);

            FastStructure.WriteArray(IntPtr.Zero, new int[2], 2, 0);
            FastStructure.ReadArray(new int[2], IntPtr.Zero, 0, 0);
        }

        [TestMethod]
        public void ReadBytesAndWriteBytes_ArgumentExceptions_AndTheirOrder()
        {
            var buffer = new byte[8];
            IntPtr block = Marshal.AllocHGlobal(8);
            try
            {
                // A null buffer first, then count, then index, then the range
                Assert.AreEqual("buffer", Assert.ThrowsExactly<ArgumentNullException>(() => FastStructure.WriteBytes(block, null, -1, -1)).ParamName, "WriteBytes, null");
                Assert.AreEqual("count", Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => FastStructure.WriteBytes(block, buffer, -1, -1)).ParamName, "WriteBytes, count");
                Assert.AreEqual("index", Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => FastStructure.WriteBytes(block, buffer, -1, 9)).ParamName, "WriteBytes, index");
                Assert.ThrowsExactly<ArgumentException>(() => FastStructure.WriteBytes(block, buffer, 0, 9), "WriteBytes, more than the buffer");
                Assert.ThrowsExactly<ArgumentException>(() => FastStructure.WriteBytes(block, buffer, 4, 5), "WriteBytes, past the end");
                Assert.ThrowsExactly<ArgumentException>(() => FastStructure.WriteBytes(block, buffer, 9, 0), "WriteBytes, nothing from past the end");

                Assert.AreEqual("buffer", Assert.ThrowsExactly<ArgumentNullException>(() => FastStructure.ReadBytes(null, block, -1, -1)).ParamName, "ReadBytes, null");
                Assert.AreEqual("count", Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => FastStructure.ReadBytes(buffer, block, -1, -1)).ParamName, "ReadBytes, count");
                Assert.AreEqual("index", Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => FastStructure.ReadBytes(buffer, block, -1, 9)).ParamName, "ReadBytes, index");
                Assert.ThrowsExactly<ArgumentException>(() => FastStructure.ReadBytes(buffer, block, 0, 9), "ReadBytes, more than the buffer");
                Assert.ThrowsExactly<ArgumentException>(() => FastStructure.ReadBytes(buffer, block, 4, 5), "ReadBytes, past the end");
                Assert.ThrowsExactly<ArgumentException>(() => FastStructure.ReadBytes(buffer, block, 9, 0), "ReadBytes, nothing from past the end");

                var numbers = new int[2];
                Assert.AreEqual("buffer", Assert.ThrowsExactly<ArgumentNullException>(() => FastStructure.WriteArray<int>(block, null, -1, -1)).ParamName, "WriteArray, null");
                Assert.AreEqual("count", Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => FastStructure.WriteArray(block, numbers, -1, -1)).ParamName, "WriteArray, count");
                Assert.AreEqual("index", Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => FastStructure.WriteArray(block, numbers, -1, 3)).ParamName, "WriteArray, index");
                Assert.ThrowsExactly<ArgumentException>(() => FastStructure.WriteArray(block, numbers, 1, 2), "WriteArray, past the end");
                Assert.AreEqual("buffer", Assert.ThrowsExactly<ArgumentNullException>(() => FastStructure.ReadArray<int>(null, block, -1, -1)).ParamName, "ReadArray, null");
                Assert.AreEqual("count", Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => FastStructure.ReadArray(numbers, block, -1, -1)).ParamName, "ReadArray, count");
                Assert.AreEqual("index", Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => FastStructure.ReadArray(numbers, block, -1, 3)).ParamName, "ReadArray, index");
                Assert.ThrowsExactly<ArgumentException>(() => FastStructure.ReadArray(numbers, block, 1, 2), "ReadArray, past the end");
            }
            finally
            {
                Marshal.FreeHGlobal(block);
            }
        }

        #endregion

        #region Overlapping ranges

        // The copied range is the middle third of an array of three; the pointer is into the same array
        private const int RangeBytes = 8192;

        private static byte[] Pattern()
        {
            var bytes = new byte[3 * RangeBytes];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)(i * 31 + i / 251);
            return bytes;
        }

        private static byte[] AfterMove(byte[] before, int from, int to)
        {
            var after = (byte[])before.Clone();
            Buffer.BlockCopy(before, from, after, to, RangeBytes);
            return after;
        }

        private static void SameBytes(byte[] expected, byte[] actual, string what)
        {
            for (int i = 0; i < expected.Length; i++)
            {
                if (expected[i] != actual[i])
                    Assert.Fail(what + ": byte " + i + " is " + actual[i].ToString("X2") + ", a move gives " + expected[i].ToString("X2"));
            }
        }

        [TestMethod]
        [DataRow(1)]
        [DataRow(7)]
        [DataRow(64)]
        [DataRow(4096)]
        [DataRow(-1)]
        [DataRow(-7)]
        [DataRow(-64)]
        [DataRow(-4096)]
        public void ArrayCopies_OfOverlappingRanges_MoveAsMemmove(int distance)
        {
            byte[] before = Pattern();

            // WriteBytes: from the array's middle third to a pointer that many bytes ahead of it or behind it
            byte[] bytes = Pattern();
            GCHandle pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                FastStructure.WriteBytes(pin.AddrOfPinnedObject() + RangeBytes + distance, bytes, RangeBytes, RangeBytes);
            }
            finally
            {
                pin.Free();
            }
            SameBytes(AfterMove(before, RangeBytes, RangeBytes + distance), bytes, "WriteBytes");

            // ReadBytes: into the middle third from a pointer that many bytes ahead of it or behind it
            bytes = Pattern();
            pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                FastStructure.ReadBytes(bytes, pin.AddrOfPinnedObject() + RangeBytes + distance, RangeBytes, RangeBytes);
            }
            finally
            {
                pin.Free();
            }
            SameBytes(AfterMove(before, RangeBytes + distance, RangeBytes), bytes, "ReadBytes");

            // The same with an array of int over the same bytes
            const int rangeInts = RangeBytes / sizeof(int);
            var numbers = new int[3 * rangeInts];
            var result = new byte[before.Length];

            Buffer.BlockCopy(before, 0, numbers, 0, before.Length);
            pin = GCHandle.Alloc(numbers, GCHandleType.Pinned);
            try
            {
                FastStructure.WriteArray(pin.AddrOfPinnedObject() + RangeBytes + distance, numbers, rangeInts, rangeInts);
            }
            finally
            {
                pin.Free();
            }
            Buffer.BlockCopy(numbers, 0, result, 0, result.Length);
            SameBytes(AfterMove(before, RangeBytes, RangeBytes + distance), result, "WriteArray<int>");

            Buffer.BlockCopy(before, 0, numbers, 0, before.Length);
            pin = GCHandle.Alloc(numbers, GCHandleType.Pinned);
            try
            {
                FastStructure.ReadArray(numbers, pin.AddrOfPinnedObject() + RangeBytes + distance, rangeInts, rangeInts);
            }
            finally
            {
                pin.Free();
            }
            Buffer.BlockCopy(numbers, 0, result, 0, result.Length);
            SameBytes(AfterMove(before, RangeBytes + distance, RangeBytes), result, "ReadArray<int>");
        }

        #endregion

        #region A large array

        [TestMethod]
        public void ArrayCopies_Of64MiB_AreWhole()
        {
            const int count = 8 * 1024 * 1024;
            var values = new long[count];
            for (int i = 0; i < count; i++)
                values[i] = unchecked(i * 0x1E3779B97F4A7C15 + 1);

            IntPtr block = Marshal.AllocHGlobal(new IntPtr((long)count * sizeof(long)));
            try
            {
                FastStructure.WriteArray(block, values, 0, count);
                long* memory = (long*)block;
                for (int i = 0; i < count; i++)
                {
                    if (memory[i] != values[i])
                        Assert.Fail("WriteArray: element " + i + " of " + count + " is " + memory[i] + " in memory, expected " + values[i]);
                }

                var read = new long[count];
                FastStructure.ReadArray(read, block, 0, count);
                for (int i = 0; i < count; i++)
                {
                    if (read[i] != values[i])
                        Assert.Fail("ReadArray: element " + i + " of " + count + " is " + read[i] + ", expected " + values[i]);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(block);
            }
        }

        #endregion

        #region Sizes and pointers

        private class SizeCheck : IElementCheck
        {
            public void Check<T>(Element<T> element) where T : struct
            {
                T value = element.Make(1);
                Assert.AreEqual(element.Size, FastStructure.SizeOf<T>(), "SizeOf");
                Assert.AreEqual(element.Size, FastStructure<T>.Size, "FastStructure<T>.Size");
                Assert.AreEqual(element.Size, FastStructure.ToBytes(ref value).Length, "the image's length");
            }
        }

        [TestMethod]
        [DataRow("byte")]
        [DataRow("int")]
        [DataRow("long")]
        [DataRow("double")]
        [DataRow("ThreeFields")]
        [DataRow("WithFixedBuffer")]
        [DataRow("WithDateTime")]
        [DataRow("WithDecimal")]
        [DataRow("ExplicitBoolChar")]
        [DataRow("WithIntPtr")]
        public void GetPtr_And_SizeOf_AgreeWithTheImage(string elementType)
        {
            With(elementType, new SizeCheck());
        }

        [TestMethod]
        public void GetPtr_ReturnsItsArgumentsAddress()
        {
            int number = 7;
            Assert.IsTrue(FastStructure.GetPtr(ref number) == &number, "an int");
            Assert.IsTrue(FastStructure<int>.GetPtr(ref number) == &number, "FastStructure<int>.GetPtr");
            *(int*)FastStructure.GetPtr(ref number) = 9;
            Assert.AreEqual(9, number);

            var fields = new ThreeFields { A = 1, B = 2, C = 3 };
            Assert.IsTrue(FastStructure.GetPtr(ref fields) == &fields, "a structure");
            Assert.IsTrue(FastStructure<ThreeFields>.GetPtr(ref fields) == &fields, "FastStructure<ThreeFields>.GetPtr");

            var numbers = new long[4];
            fixed (long* first = numbers)
            {
                Assert.IsTrue(FastStructure.GetPtr(ref numbers[2]) == first + 2, "an array element");
            }
        }

        #endregion

        #region Pointer copies through a buffer

        // Unlike the tests above, these make a buffer, so they run wherever the library build under test has buffers: every
        // build on Windows, and the .NET 10 build on Linux and macOS. Elsewhere they are inconclusive.

        private static BufferReadWrite PatternBuffer()
        {
            BufferReadWrite buffer;
            try
            {
                buffer = new BufferReadWrite(Guid.NewGuid().ToString(), 3 * RangeBytes);
            }
            catch (PlatformNotSupportedException)
            {
                Assert.Inconclusive("This build of the library has no buffers on this OS.");
                throw;
            }
            buffer.Write(Pattern());
            return buffer;
        }

        private static byte[] Contents(BufferReadWrite buffer)
        {
            var bytes = new byte[3 * RangeBytes];
            buffer.Read(bytes);
            return bytes;
        }

        [TestMethod]
        [DataRow(0, 4096)]
        [DataRow(10240, 4096)]
        [DataRow(3 * RangeBytes - 4096, 4096)]
        [DataRow(0, 3 * RangeBytes)]
        [DataRow(3 * RangeBytes - 1, 1)]
        [DataRow(5, 0)]
        public void PointerCopies_ThroughABuffer_ArriveWhole(int position, int length)
        {
            IntPtr source = Marshal.AllocHGlobal(length + 1);
            IntPtr destination = Marshal.AllocHGlobal(length + 1);
            try
            {
                byte* from = (byte*)source;
                byte* to = (byte*)destination;
                for (int i = 0; i < length; i++)
                    from[i] = (byte)(i * 7 + 3);
                to[length] = 0xEE;

                using (BufferReadWrite buffer = PatternBuffer())
                {
                    byte[] expected = Pattern();
                    for (int i = 0; i < length; i++)
                        expected[position + i] = from[i];

                    // Write(IntPtr, int, long): the range asked, and nothing beside it
                    buffer.Write(source, length, position);
                    SameBytes(expected, Contents(buffer), "Write(IntPtr)");

                    // Read(IntPtr, int, long): the same bytes back, and nothing past them
                    buffer.Read(destination, length, position);
                    for (int i = 0; i < length; i++)
                    {
                        if (to[i] != from[i])
                            Assert.Fail("Read(IntPtr): byte " + i + " is " + to[i].ToString("X2") + ", written " + from[i].ToString("X2"));
                    }
                    Assert.AreEqual(0xEE, to[length], "Read(IntPtr) wrote past the length asked");

                    // A second buffer's read, into the first's own range through Write(Action<IntPtr>)
                    using (BufferReadWrite second = PatternBuffer())
                    {
                        byte[] across = Contents(buffer);
                        byte[] pattern = Pattern();
                        int other = 3 * RangeBytes - length - position;
                        for (int i = 0; i < length; i++)
                            across[position + i] = pattern[other + i];

                        buffer.Write(pointer => second.Read(pointer, length, other), position);
                        SameBytes(across, Contents(buffer), "a second buffer's Read(IntPtr) into the first");
                        SameBytes(pattern, Contents(second), "the second buffer after its read");
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(source);
                Marshal.FreeHGlobal(destination);
            }
        }

        [TestMethod]
        [DataRow(1)]
        [DataRow(7)]
        [DataRow(64)]
        [DataRow(4096)]
        [DataRow(-1)]
        [DataRow(-7)]
        [DataRow(-64)]
        [DataRow(-4096)]
        public void PointerCopies_ThroughABuffer_MoveAsMemmove(int distance)
        {
            byte[] before = Pattern();

            // Read(IntPtr, int, long) into a pointer that many bytes from its source, inside the same buffer
            using (BufferReadWrite buffer = PatternBuffer())
            {
                buffer.Write(pointer => buffer.Read(pointer, RangeBytes, RangeBytes + distance), RangeBytes);
                SameBytes(AfterMove(before, RangeBytes + distance, RangeBytes), Contents(buffer), "Read(IntPtr)");
            }

            // Write(IntPtr, int, long) from a pointer that many bytes from its destination, inside the same buffer
            using (BufferReadWrite buffer = PatternBuffer())
            {
                buffer.Read(pointer => buffer.Write(pointer, RangeBytes, RangeBytes + distance), RangeBytes);
                SameBytes(AfterMove(before, RangeBytes, RangeBytes + distance), Contents(buffer), "Write(IntPtr)");
            }
        }

        #endregion
    }
}

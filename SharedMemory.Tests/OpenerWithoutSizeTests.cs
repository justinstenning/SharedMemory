#if !LIBRARY_NET35
using System;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// An opener whose header gave it no buffer size: the header has no layout marker and a size of 16 bytes, the header alone,
    /// so <see cref="SharedBuffer.BufferSize"/> is 0. Such an opener may read and write up to the end of the memory it mapped,
    /// through every overload. On macOS that is the whole buffer, so every overload copies. On Windows and Linux the opener
    /// maps the 16 bytes alone, so every overload refuses the copy. The .NET Framework 3.5 build cannot tell how much it
    /// mapped and refuses too; the tests are not compiled against that build.
    /// </summary>
    [TestClass]
    public class OpenerWithoutSizeTests
    {
        const int Size = 1024;
        const int Count = 24;
        const long Position = 500;

        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
        [DataRow("bytes")]
        [DataRow("elements")]
        [DataRow("pointer")]
        [DataRow("delegate")]
        public void Write_ByAnOpenerWithoutASize_Copies(string overload)
        {
            string name = Guid.NewGuid().ToString();
            byte[] data = Pattern(3);
            using (var owner = new HeaderWithoutASize(name, Size))
            using (var opener = new BufferReadWrite(name))
            {
                Assert.AreEqual(0L, opener.BufferSize, "The opener should have no size.");

                Write(opener, overload, data);

                CollectionAssert.AreEqual(data, owner.ReadBytes(Count, Position));
            }
        }

        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
        [DataRow("bytes")]
        [DataRow("elements")]
        [DataRow("pointer")]
        [DataRow("delegate")]
        public void Read_ByAnOpenerWithoutASize_Copies(string overload)
        {
            string name = Guid.NewGuid().ToString();
            byte[] data = Pattern(7);
            using (var owner = new HeaderWithoutASize(name, Size))
            using (var opener = new BufferReadWrite(name))
            {
                Assert.AreEqual(0L, opener.BufferSize, "The opener should have no size.");
                owner.WriteBytes(data, Position);
                byte[] read = Read(opener, overload);

                CollectionAssert.AreEqual(data, read);
            }
        }

        [TestMethod]
        [OSCondition(OperatingSystems.Windows | OperatingSystems.Linux)]
        [DataRow("bytes")]
        [DataRow("elements")]
        [DataRow("pointer")]
        [DataRow("delegate")]
        public void Write_ByAnOpenerWithoutASize_IsRefused(string overload)
        {
            string name = Guid.NewGuid().ToString();
            byte[] data = Pattern(3);
            using (var owner = new HeaderWithoutASize(name, Size))
            using (var opener = new BufferReadWrite(name))
            {
                Assert.AreEqual(0L, opener.BufferSize, "The opener should have no size.");

                Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Write(opener, overload, data));

                CollectionAssert.AreEqual(new byte[Count], owner.ReadBytes(Count, Position));
            }
        }

        [TestMethod]
        [OSCondition(OperatingSystems.Windows | OperatingSystems.Linux)]
        [DataRow("bytes")]
        [DataRow("elements")]
        [DataRow("pointer")]
        [DataRow("delegate")]
        public void Read_ByAnOpenerWithoutASize_IsRefused(string overload)
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new HeaderWithoutASize(name, Size))
            using (var opener = new BufferReadWrite(name))
            {
                Assert.AreEqual(0L, opener.BufferSize, "The opener should have no size.");
                owner.WriteBytes(Pattern(7), Position);

                Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Read(opener, overload));
            }
        }

        static void Write(BufferReadWrite opener, string overload, byte[] data)
        {
            switch (overload)
            {
                case "bytes":
                    opener.Write(data, Position);
                    break;
                case "elements":
                    opener.Write(ToInts(data), Position);
                    break;
                case "pointer":
                    Pinned(data, p => opener.Write(p, data.Length, Position));
                    break;
                case "delegate":
                    opener.Write(p => Marshal.Copy(data, 0, p, data.Length), Position);
                    break;
                default:
                    throw new InvalidOperationException("Unknown overload " + overload);
            }
        }

        static byte[] Read(BufferReadWrite opener, string overload)
        {
            var read = new byte[Count];

            switch (overload)
            {
                case "bytes":
                    opener.Read(read, Position);
                    break;
                case "elements":
                    var values = new int[Count / sizeof(int)];
                    opener.Read(values, Position);
                    Buffer.BlockCopy(values, 0, read, 0, Count);
                    break;
                case "pointer":
                    Pinned(read, p => opener.Read(p, read.Length, Position));
                    break;
                case "delegate":
                    opener.Read(p => Marshal.Copy(p, read, 0, read.Length), Position);
                    break;
                default:
                    throw new InvalidOperationException("Unknown overload " + overload);
            }

            return read;
        }

        static byte[] Pattern(int seed)
        {
            var bytes = new byte[Count];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = (byte)(seed + i * 7);
            return bytes;
        }

        static int[] ToInts(byte[] bytes)
        {
            var values = new int[bytes.Length / sizeof(int)];
            Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
            return values;
        }

        static void Pinned(byte[] bytes, Action<IntPtr> action)
        {
            GCHandle handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                action(handle.AddrOfPinnedObject());
            }
            finally
            {
                handle.Free();
            }
        }

        /// <summary>
        /// An owner that creates its buffer as every owner does, then sets the header's layout marker to 0 and its size to 16
        /// bytes, the header with no buffer after it. An opener takes that for a buffer from 2.3.x and opens it without a size.
        /// </summary>
        sealed unsafe class HeaderWithoutASize : SharedBuffer
        {
            public HeaderWithoutASize(string name, long bufferSize)
                : base(name, bufferSize, true)
            {
                Open();
                *(int*)((byte*)Header + 12) = 0;
                Header->SharedMemorySize = 16;
            }

            public void WriteBytes(byte[] data, long bufferPosition)
            {
                Write(data, bufferPosition);
            }

            public byte[] ReadBytes(int count, long bufferPosition)
            {
                var data = new byte[count];
                Read(data, bufferPosition);
                return data;
            }
        }
    }
}
#endif

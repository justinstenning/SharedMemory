using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;
using static SharedMemoryTests.CreateOrOpenTests;

namespace SharedMemoryTests
{
    /// <summary>
    /// <see cref="SharedMemoryOptions.UnixDirectory"/> on every OS and build: null keeps today's folders, a value that is not an
    /// absolute path is refused by every constructor that takes options before it makes anything, and Windows ignores a valid
    /// one. The Linux folder itself is <see cref="UnixDirectoryLinuxTests"/>'.
    /// </summary>
    [TestClass]
    public class UnixDirectoryTests
    {
        internal const string Locks = "BufferWithLocks subclass";
        internal const string Plain = "SharedBuffer subclass";

        static readonly string[] Constructors =
        {
            "BufferReadWrite(name, bufferSize, options)",
            "BufferReadWrite(name, options)",
            "SharedArray<int>(name, length, options)",
            "SharedArray<int>(name, options)",
            "CircularBuffer(name, nodeCount, nodeBufferSize, options)",
            "CircularBuffer(name, options)",
            "SharedBuffer(name, bufferSize, true, options)",
            "SharedBuffer(name, 0, false, options)",
            "BufferWithLocks(name, bufferSize, true, options)",
            "BufferWithLocks(name, 0, false, options)",
        };

        /// <summary>
        /// UnixDirectory is null by default, and null keeps today's folders: a buffer made with it and one made with today's
        /// constructors share, both ways, and what appears under the name is what today's constructors make (on Linux the
        /// files in /dev/shm, on macOS the lock files in /var/tmp, on Windows the named objects), and nothing is left after.
        /// </summary>
        [TestMethod]
        [DataRow(ReadWrite)]
        [DataRow(IntArray)]
        [DataRow(Ring)]
        [DataRow(Locks)]
        [DataRow(Plain)]
        public void Null_KeepsTodaysFolders(string kind)
        {
            Assert.IsNull(new SharedMemoryOptions().UnixDirectory, "SharedMemoryOptions' default");
            Assert.IsNull(new CircularBufferOptions().UnixDirectory, "CircularBufferOptions' default");

            string name = NewName();
            SharedMemoryOptions options = OptionsFor(kind, null);
            using (SharedBuffer creator = Make(kind, name, true, options))
            {
                CollectionAssert.AreEquivalent(TodaysEntries(kind, name), Left(name), kind + ": what the creator with null made");
                using (SharedBuffer opener = Make(kind, name, false, null))
                    AssertShares(creator, opener, kind + ": a creator with null, an opener of today's");
            }
            CollectionAssert.AreEqual(new string[0], Left(name), kind + ": what is left once both are disposed");

            using (SharedBuffer creator = Make(kind, name, true, null))
            using (SharedBuffer opener = Make(kind, name, false, options))
            {
                CollectionAssert.AreEquivalent(TodaysEntries(kind, name), Left(name), kind + ": what today's creator made");
                AssertShares(creator, opener, kind + ": today's creator, an opener with null");
            }
            CollectionAssert.AreEqual(new string[0], Left(name), kind + ": what is left at the end");
        }

        /// <summary>
        /// A UnixDirectory that is not an absolute path, empty, relative, a Windows path or holding a NUL character, makes each
        /// constructor that takes options throw ArgumentException naming the options parameter, before it makes anything. The
        /// check runs on every OS and build, before the platform's own.
        /// </summary>
        [TestMethod]
        [DataRow("empty")]
        [DataRow("shm")]
        [DataRow("./shm")]
        [DataRow("~/shm")]
        [DataRow("C:\\shm")]
        [DataRow("NUL")]
        public void Malformed_Throws(string row)
        {
            foreach (string constructor in Constructors)
            {
                string name = NewName();
                SharedMemoryOptions options = constructor.StartsWith(Ring, StringComparison.Ordinal) ? new CircularBufferOptions() : new SharedMemoryOptions();
                options.UnixDirectory = Malformed(row);

                var e = Assert.ThrowsExactly<ArgumentException>(() => Construct(constructor, name, options).Dispose(), constructor);

                Assert.AreEqual("options", e.ParamName, constructor);
                StringAssert.Contains(e.Message, "UnixDirectory must be an absolute path", constructor);
                CollectionAssert.AreEqual(new string[0], Left(name), constructor + ": what is left under the name");
            }
        }

        /// <summary>
        /// Windows: a valid UnixDirectory, a folder that does not exist there, changes nothing. A buffer made with it has today's
        /// named objects and shares with one made without it, both ways.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Windows)]
        [DataRow(ReadWrite)]
        [DataRow(IntArray)]
        [DataRow(Ring)]
        [DataRow(Locks)]
        [DataRow(Plain)]
        public void Windows_Ignored(string kind)
        {
            string name = NewName();
            SharedMemoryOptions options = OptionsFor(kind, "/srv/unix-directory-test." + Guid.NewGuid().ToString("N"));
            using (SharedBuffer creator = Make(kind, name, true, options))
            {
                CollectionAssert.AreEquivalent(TodaysEntries(kind, name), Left(name), kind + ": what the creator with a directory made");
                using (SharedBuffer opener = Make(kind, name, false, null))
                    AssertShares(creator, opener, kind + ": a creator with a directory, an opener without");
            }
            CollectionAssert.AreEqual(new string[0], Left(name), kind + ": what is left once both are disposed");

            using (SharedBuffer creator = Make(kind, name, true, null))
            using (SharedBuffer opener = Make(kind, name, false, options))
                AssertShares(creator, opener, kind + ": a creator without a directory, an opener with one");
            CollectionAssert.AreEqual(new string[0], Left(name), kind + ": what is left at the end");
        }

        /// <summary>
        /// The value of a malformed row. The rows are labels where the value would not show in a test's name: the empty string,
        /// and a path holding a NUL character.
        /// </summary>
        internal static string Malformed(string row)
        {
            return row == "empty" ? "" : row == "NUL" ? "/srv\0/shm" : row;
        }

        internal static string NewName()
        {
            return "UnixDirectory" + Guid.NewGuid().ToString("N");
        }

        /// <summary>
        /// New options of the type <paramref name="kind"/>'s constructors take, with <paramref name="directory"/>.
        /// </summary>
        internal static SharedMemoryOptions OptionsFor(string kind, string directory)
        {
            SharedMemoryOptions options = kind == Ring ? new CircularBufferOptions() : new SharedMemoryOptions();
            options.UnixDirectory = directory;
            return options;
        }

        /// <summary>
        /// Creates (<paramref name="create"/>) or opens a buffer of <paramref name="kind"/> through the constructor with options,
        /// or with null options through today's constructor.
        /// </summary>
        internal static SharedBuffer Make(string kind, string name, bool create, SharedMemoryOptions options)
        {
            if (options == null)
            {
                switch (kind)
                {
                    case ReadWrite: return create ? new BufferReadWrite(name, Size) : new BufferReadWrite(name);
                    case IntArray: return create ? new SharedArray<int>(name, Size / sizeof(int)) : new SharedArray<int>(name);
                    case Ring: return create ? new CircularBuffer(name, NodeCount, NodeSize) : new CircularBuffer(name);
                    case Locks: return new LocksSubclass(name, create);
                    case Plain: return create ? new EventFreeBuffer(name, Size) : new EventFreeBuffer(name);
                }
            }
            else
            {
                switch (kind)
                {
                    case ReadWrite: return create ? new BufferReadWrite(name, Size, options) : new BufferReadWrite(name, options);
                    case IntArray: return create ? new SharedArray<int>(name, Size / sizeof(int), options) : new SharedArray<int>(name, options);
                    case Ring:
                        return create ? new CircularBuffer(name, NodeCount, NodeSize, (CircularBufferOptions)options) : new CircularBuffer(name, (CircularBufferOptions)options);
                    case Locks: return new LocksSubclass(name, create, options);
                    case Plain: return create ? new EventFreeBuffer(name, Size, options) : new EventFreeBuffer(name, options);
                }
            }
            throw new ArgumentException("Unknown kind: " + kind);
        }

        static IDisposable Construct(string constructor, string name, SharedMemoryOptions options)
        {
            switch (constructor)
            {
                case "BufferReadWrite(name, bufferSize, options)": return new BufferReadWrite(name, Size, options);
                case "BufferReadWrite(name, options)": return new BufferReadWrite(name, options);
                case "SharedArray<int>(name, length, options)": return new SharedArray<int>(name, Size / sizeof(int), options);
                case "SharedArray<int>(name, options)": return new SharedArray<int>(name, options);
                case "CircularBuffer(name, nodeCount, nodeBufferSize, options)": return new CircularBuffer(name, NodeCount, NodeSize, (CircularBufferOptions)options);
                case "CircularBuffer(name, options)": return new CircularBuffer(name, (CircularBufferOptions)options);
                case "SharedBuffer(name, bufferSize, true, options)": return new EventFreeBuffer(name, Size, options);
                case "SharedBuffer(name, 0, false, options)": return new EventFreeBuffer(name, options);
                case "BufferWithLocks(name, bufferSize, true, options)": return new LocksSubclass(name, true, options);
                case "BufferWithLocks(name, 0, false, options)": return new LocksSubclass(name, false, options);
                default: throw new ArgumentException("Unknown constructor: " + constructor);
            }
        }

        /// <summary>
        /// The names of a buffer of <paramref name="kind"/> and its events.
        /// </summary>
        internal static string[] ObjectNames(string kind, string name)
        {
            if (kind == Plain)
                return new[] { name };
            if (kind == Ring)
                return new[] { name, name + "_evt_dataexists", name + "_evt_nodeavail" };
            return new[] { name, name + "_evt_write", name + "_evt_read" };
        }

        /// <summary>
        /// What <see cref="CreateOrOpenTests.Left"/> finds under the name while today's constructors hold a buffer of
        /// <paramref name="kind"/>: on Linux the files in /dev/shm, on macOS the lock files, on Windows the objects' names.
        /// </summary>
        static string[] TodaysEntries(string kind, string name)
        {
            string[] names = ObjectNames(kind, name);
#if NET
            if (OperatingSystem.IsLinux())
            {
                uint uid = LinuxUid();
                return names.Select(n => UnixFiles.FileName(n, uid)).ToArray();
            }
            if (OperatingSystem.IsMacOS())
                return names.Select(UnixFiles.LockFileName).ToArray();
#endif
            return names;
        }

#if NET
        /// <summary>
        /// The effective user ID on Linux, from /proc rather than the library.
        /// </summary>
        internal static uint LinuxUid()
        {
            string line = File.ReadAllLines("/proc/self/status").First(l => l.StartsWith("Uid:", StringComparison.Ordinal));
            return uint.Parse(line.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries)[2], System.Globalization.CultureInfo.InvariantCulture);
        }
#endif

        /// <summary>
        /// Writes 4 bytes through <paramref name="writer"/> and checks that <paramref name="reader"/> reads them: the two share
        /// the buffer.
        /// </summary>
        internal static void AssertShares(SharedBuffer writer, SharedBuffer reader, string what)
        {
            byte[] data = BitConverter.GetBytes(Guid.NewGuid().GetHashCode() | 1);
            Put(writer, data);
            CollectionAssert.AreEqual(data, Get(reader, data.Length), what + ": the bytes read through the other instance");
        }

        /// <summary>
        /// Writes <paramref name="data"/> at the start of the buffer, or as one node of a ring.
        /// </summary>
        internal static void Put(SharedBuffer buffer, byte[] data)
        {
            if (buffer is CircularBuffer)
                Assert.AreEqual(data.Length, ((CircularBuffer)buffer).Write(data), "the ring's write");
            else if (buffer is BufferReadWrite)
                ((BufferReadWrite)buffer).Write(data);
            else if (buffer is SharedArray<int>)
            {
                var array = (SharedArray<int>)buffer;
                for (int i = 0; i < data.Length / sizeof(int); i++)
                    array[i] = BitConverter.ToInt32(data, i * sizeof(int));
            }
            else if (buffer is LocksSubclass)
                ((LocksSubclass)buffer).WriteBytes(data);
            else
                ((EventFreeBuffer)buffer).WriteBytes(data);
        }

        /// <summary>
        /// Reads <paramref name="count"/> bytes from the start of the buffer, or one node of a ring.
        /// </summary>
        internal static byte[] Get(SharedBuffer buffer, int count)
        {
            var data = new byte[count];
            if (buffer is CircularBuffer)
                Array.Resize(ref data, ((CircularBuffer)buffer).Read(data));
            else if (buffer is BufferReadWrite)
                ((BufferReadWrite)buffer).Read(data);
            else if (buffer is SharedArray<int>)
            {
                var array = (SharedArray<int>)buffer;
                for (int i = 0; i < count / sizeof(int); i++)
                    BitConverter.GetBytes(array[i]).CopyTo(data, i * sizeof(int));
            }
            else if (buffer is LocksSubclass)
                data = ((LocksSubclass)buffer).ReadBytes(count);
            else
                data = ((EventFreeBuffer)buffer).ReadBytes(count);
            return data;
        }

        /// <summary>
        /// A subclass of BufferWithLocks made through its protected constructors, today's or the one with options.
        /// </summary>
        internal sealed class LocksSubclass : BufferWithLocks
        {
            public LocksSubclass(string name, bool create)
                : base(name, create ? Size : 0, create)
            {
                OpenOrDisposeEvents();
            }

            public LocksSubclass(string name, bool create, SharedMemoryOptions options)
                : base(name, create ? Size : 0, create, options)
            {
                OpenOrDisposeEvents();
            }

            public void WriteBytes(byte[] data)
            {
                Write(data);
            }

            public byte[] ReadBytes(int count)
            {
                var data = new byte[count];
                Read(data);
                return data;
            }

            void OpenOrDisposeEvents()
            {
                try
                {
                    Open();
                }
                catch
                {
                    // As the library's classes do: nobody can dispose an instance whose constructor threw
                    DisposeEvents();
                    throw;
                }
            }
        }
    }
}

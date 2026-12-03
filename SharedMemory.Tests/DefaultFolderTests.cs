#if NET
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// Where a buffer's files go on Linux and macOS when nothing chooses a folder. On Linux a buffer and each of its events is a
    /// file in /dev/shm; on macOS each has a lock file in /var/tmp/.SharedMemory-uid{uid}/, or in /var/tmp/.SharedMemory-global/
    /// for a Global\ name. Each test lists the folder before and after, and compares the SharedMemory entries that appeared with
    /// the names <see cref="UnixFiles"/> gives, so whatever else is in the folder does not matter. The folders are written out
    /// here, not taken from the library. Every name has a random part, so runs side by side and files left by killed processes
    /// never share one.
    /// </summary>
    [TestClass]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    public class DefaultFolderTests
    {
        const string DevShm = "/dev/shm/";
        const string VarTmp = "/var/tmp/";
        const int Size = 1024;
        const int NodeCount = 4;
        const int NodeSize = 64;

        const string ReadWrite = "BufferReadWrite";
        const string IntArray = "SharedArray<int>";
        const string Ring = "CircularBuffer";
        const string Locks = "BufferWithLocks subclass";

        static readonly string[] LockEvents = { "_evt_write", "_evt_read" };
        static readonly string[] RingEvents = { "_evt_dataexists", "_evt_nodeavail" };

        /// <summary>
        /// The objects of an RpcBuffer channel named X: the election, then the ring the owner reads and the one the opener reads,
        /// each with its two events.
        /// </summary>
        static readonly string[] RpcObjects =
        {
            "SharedMemory_OwnerMutex",
            "_Owner_SharedMemory_MMF", "_Owner_SharedMemory_MMF_evt_dataexists", "_Owner_SharedMemory_MMF_evt_nodeavail",
            "_Opener_SharedMemory_MMF", "_Opener_SharedMemory_MMF_evt_dataexists", "_Opener_SharedMemory_MMF_evt_nodeavail",
        };

        /// <summary>
        /// Linux: a BufferReadWrite made with today's constructors or with default options puts its file and its two events' files
        /// in /dev/shm under UnixFiles' names, an opener adds none, and none is left once both are disposed.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow("", false)]
        [DataRow("", true)]
        [DataRow("Local\\", false)]
        [DataRow("Local\\", true)]
        [DataRow("Global\\", false)]
        [DataRow("Global\\", true)]
        public void Linux_BufferReadWrite_FilesInDevShm(string scope, bool withOptions)
        {
            FilesInDevShm(ReadWrite, scope, withOptions);
        }

        /// <summary>
        /// Linux: the same for a SharedArray&lt;int&gt;.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow("", false)]
        [DataRow("", true)]
        [DataRow("Local\\", false)]
        [DataRow("Local\\", true)]
        [DataRow("Global\\", false)]
        [DataRow("Global\\", true)]
        public void Linux_SharedArray_FilesInDevShm(string scope, bool withOptions)
        {
            FilesInDevShm(IntArray, scope, withOptions);
        }

        /// <summary>
        /// Linux: the same for a CircularBuffer, whose events are its data-exists and node-available events.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow("", false)]
        [DataRow("", true)]
        [DataRow("Local\\", false)]
        [DataRow("Local\\", true)]
        [DataRow("Global\\", false)]
        [DataRow("Global\\", true)]
        public void Linux_CircularBuffer_FilesInDevShm(string scope, bool withOptions)
        {
            FilesInDevShm(Ring, scope, withOptions);
        }

        /// <summary>
        /// Linux: the same for a subclass of BufferWithLocks, through its protected constructors.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow("", false)]
        [DataRow("", true)]
        [DataRow("Local\\", false)]
        [DataRow("Local\\", true)]
        [DataRow("Global\\", false)]
        [DataRow("Global\\", true)]
        public void Linux_BufferWithLocksSubclass_FilesInDevShm(string scope, bool withOptions)
        {
            FilesInDevShm(Locks, scope, withOptions);
        }

        /// <summary>
        /// Linux: an RpcBuffer channel with both ends in one process has seven files in /dev/shm under today's names: the
        /// election file and the two rings with their events. The owner makes all seven, the opener none, and none is left once
        /// both are disposed.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow("")]
        [DataRow("Local\\")]
        [DataRow("Global\\")]
        public void Linux_RpcBuffer_SevenFilesInDevShm(string scope)
        {
            uint uid = EffectiveUserId();
            RpcFiles(scope, name => DevShm, objectName => UnixFiles.FileName(objectName, uid), true);
        }

        /// <summary>
        /// Linux: a create of a name in use throws IOException naming the file in /dev/shm, and an open of a name that does not
        /// exist throws FileNotFoundException naming it, in its message and as its FileName.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow(ReadWrite, "", false)]
        [DataRow(ReadWrite, "", true)]
        [DataRow(ReadWrite, "Global\\", false)]
        [DataRow(ReadWrite, "Global\\", true)]
        [DataRow(IntArray, "", false)]
        [DataRow(IntArray, "", true)]
        [DataRow(IntArray, "Global\\", false)]
        [DataRow(IntArray, "Global\\", true)]
        [DataRow(Ring, "", false)]
        [DataRow(Ring, "", true)]
        [DataRow(Ring, "Global\\", false)]
        [DataRow(Ring, "Global\\", true)]
        [DataRow(Locks, "", false)]
        [DataRow(Locks, "", true)]
        [DataRow(Locks, "Global\\", false)]
        [DataRow(Locks, "Global\\", true)]
        public void Linux_Messages_NameDevShm(string kind, string scope, bool withOptions)
        {
            uint uid = EffectiveUserId();
            string name = NewName(scope);
            string path = DevShm + UnixFiles.FileName(name, uid);
            using (Create(kind, name, withOptions))
            {
                var inUse = Assert.ThrowsExactly<IOException>(() => Create(kind, name, withOptions));
                StringAssert.Contains(inUse.Message, "(" + path + ")", kind + ": the in-use message");
                Console.WriteLine("in use: " + inUse.Message);
            }

            string missing = NewName(scope);
            string missingPath = DevShm + UnixFiles.FileName(missing, uid);
            var notFound = Assert.ThrowsExactly<FileNotFoundException>(() => Open(kind, missing, withOptions));
            StringAssert.Contains(notFound.Message, "(" + missingPath + ")", kind + ": the not-found message");
            Assert.AreEqual(missingPath, notFound.FileName, kind + ": the not-found FileName");
            Console.WriteLine("not found: " + notFound.Message);
        }

        /// <summary>
        /// macOS: a BufferReadWrite made with today's constructors or with default options puts the lock files of its object and
        /// its two events in /var/tmp/.SharedMemory-uid{uid}/, or /var/tmp/.SharedMemory-global/ for a Global\ name, under
        /// UnixFiles' names; an opener adds none, and none is left once both are disposed.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
        [DataRow("", false)]
        [DataRow("", true)]
        [DataRow("Local\\", false)]
        [DataRow("Local\\", true)]
        [DataRow("Global\\", false)]
        [DataRow("Global\\", true)]
        public void Mac_BufferReadWrite_LockFilesInVarTmp(string scope, bool withOptions)
        {
            LockFilesInVarTmp(ReadWrite, scope, withOptions);
        }

        /// <summary>
        /// macOS: the same for a SharedArray&lt;int&gt;.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
        [DataRow("", false)]
        [DataRow("", true)]
        [DataRow("Local\\", false)]
        [DataRow("Local\\", true)]
        [DataRow("Global\\", false)]
        [DataRow("Global\\", true)]
        public void Mac_SharedArray_LockFilesInVarTmp(string scope, bool withOptions)
        {
            LockFilesInVarTmp(IntArray, scope, withOptions);
        }

        /// <summary>
        /// macOS: the same for a CircularBuffer.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
        [DataRow("", false)]
        [DataRow("", true)]
        [DataRow("Local\\", false)]
        [DataRow("Local\\", true)]
        [DataRow("Global\\", false)]
        [DataRow("Global\\", true)]
        public void Mac_CircularBuffer_LockFilesInVarTmp(string scope, bool withOptions)
        {
            LockFilesInVarTmp(Ring, scope, withOptions);
        }

        /// <summary>
        /// macOS: the same for a subclass of BufferWithLocks.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
        [DataRow("", false)]
        [DataRow("", true)]
        [DataRow("Local\\", false)]
        [DataRow("Local\\", true)]
        [DataRow("Global\\", false)]
        [DataRow("Global\\", true)]
        public void Mac_BufferWithLocksSubclass_LockFilesInVarTmp(string scope, bool withOptions)
        {
            LockFilesInVarTmp(Locks, scope, withOptions);
        }

        /// <summary>
        /// macOS: an RpcBuffer channel with both ends in one process has seven lock files in the buffers' lock folder under
        /// today's names, the election's among them. The owner makes all seven, the opener none, and none is left once both are
        /// disposed.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
        [DataRow("")]
        [DataRow("Local\\")]
        [DataRow("Global\\")]
        public void Mac_RpcBuffer_LockFilesInVarTmp(string scope)
        {
            uint uid = EffectiveUserId();
            RpcFiles(scope, name => MacLockFolder(name, uid), UnixFiles.LockFileName, false);
        }

        static void FilesInDevShm(string kind, string scope, bool withOptions)
        {
            uint uid = EffectiveUserId();
            Files(kind, scope, withOptions, name => DevShm, name => UnixFiles.FileName(name, uid), true);
        }

        static void LockFilesInVarTmp(string kind, string scope, bool withOptions)
        {
            uint uid = EffectiveUserId();
            Files(kind, scope, withOptions, name => MacLockFolder(name, uid), UnixFiles.LockFileName, false);
        }

        /// <summary>
        /// Creates a buffer of <paramref name="kind"/> and opens it again, and checks the entries that appear in the folder at each
        /// step: exactly the buffer's and its events', named by <paramref name="entryOf"/>, then none once both are disposed.
        /// </summary>
        static void Files(string kind, string scope, bool withOptions, Func<string, string> folderOf, Func<string, string> entryOf, bool linux)
        {
            string name = NewName(scope);
            string folder = folderOf(name);
            string[] expected = new[] { "" }.Concat(kind == Ring ? RingEvents : LockEvents).Select(suffix => entryOf(name + suffix)).ToArray();
            string[] before = Entries(folder, linux);
            using (Create(kind, name, withOptions))
            {
                Check(folder, before, expected, linux, kind + " " + name + ", the creator's");
                using (Open(kind, name, withOptions))
                    Check(folder, before, expected, linux, kind + " " + name + ", with an opener too");
            }
            Check(folder, before, new string[0], linux, kind + " " + name + ", once both are disposed");
        }

        /// <summary>
        /// An RpcBuffer owner, then an opener on the same channel, and the entries that appear in the folder at each step: the
        /// channel's seven, named by <paramref name="entryOf"/>, then none once both have finished disposing.
        /// </summary>
        static void RpcFiles(string scope, Func<string, string> folderOf, Func<string, string> entryOf, bool linux)
        {
            string name = NewName(scope);
            string folder = folderOf(name);
            string[] expected = RpcObjects.Select(suffix => entryOf(name + suffix)).ToArray();
            string[] before = Entries(folder, linux);
            var owner = new RpcBuffer(name, (id, payload) => payload);
            RpcBuffer opener = null;
            try
            {
                Assert.IsTrue(owner.IsChannelOwner, "The first RpcBuffer on the channel is its owner.");
                Check(folder, before, expected, linux, "RpcBuffer " + name + ", the owner's");
                opener = new RpcBuffer(name, (id, payload) => payload);
                Assert.IsFalse(opener.IsChannelOwner, "The second RpcBuffer on the channel is its opener.");
                Check(folder, before, expected, linux, "RpcBuffer " + name + ", with the opener too");
            }
            finally
            {
                if (opener != null)
                    opener.Dispose();
                owner.Dispose();
            }
            WaitForDispose(opener);
            WaitForDispose(owner);
            Check(folder, before, new string[0], linux, "RpcBuffer " + name + ", once both are disposed");
        }

        static void WaitForDispose(RpcBuffer rpc)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (!rpc.DisposeFinished && watch.ElapsedMilliseconds < 5000)
                Thread.Sleep(10);
            Assert.IsTrue(rpc.DisposeFinished, "The RpcBuffer had not finished disposing after 5 s.");
        }

        /// <summary>
        /// Checks that the SharedMemory entries in <paramref name="folder"/> that were not there <paramref name="before"/> are
        /// exactly <paramref name="expected"/>, and writes them to the test's output.
        /// </summary>
        static void Check(string folder, string[] before, string[] expected, bool linux, string what)
        {
            string[] added = Entries(folder, linux).Except(before, StringComparer.Ordinal).OrderBy(e => e, StringComparer.Ordinal).ToArray();
            Console.WriteLine(what + ": " + (added.Length == 0 ? "none" : folder + string.Join(", " + folder, added)));
            CollectionAssert.AreEquivalent(expected, added, what + ": the entries that appeared in " + folder + " were " + string.Join(", ", added));
        }

        /// <summary>
        /// The names in <paramref name="folder"/>, none if it does not exist: on Linux only SharedMemory's (its buffers', events'
        /// and temporary files), since other programs keep files in /dev/shm too; on macOS everything, as the lock folders hold
        /// only SharedMemory's lock files.
        /// </summary>
        static string[] Entries(string folder, bool linux)
        {
            if (!Directory.Exists(folder))
                return new string[0];
            return Directory.GetFileSystemEntries(folder).Select(Path.GetFileName)
                .Where(e => !linux || e.StartsWith("SharedMemory.", StringComparison.Ordinal) || e.StartsWith(".SharedMemory.tmp.", StringComparison.Ordinal))
                .ToArray();
        }

        static string MacLockFolder(string name, uint uid)
        {
            return VarTmp + (name.StartsWith("Global\\", StringComparison.Ordinal)
                ? ".SharedMemory-global/"
                : ".SharedMemory-uid" + uid.ToString(CultureInfo.InvariantCulture) + "/");
        }

        static string NewName(string scope)
        {
            return scope + "DefaultFolder" + Guid.NewGuid().ToString("N");
        }

        static SharedBuffer Create(string kind, string name, bool withOptions)
        {
            switch (kind)
            {
                case ReadWrite:
                    return withOptions ? new BufferReadWrite(name, Size, new SharedMemoryOptions()) : new BufferReadWrite(name, Size);
                case IntArray:
                    return withOptions ? new SharedArray<int>(name, Size / sizeof(int), new SharedMemoryOptions()) : new SharedArray<int>(name, Size / sizeof(int));
                case Ring:
                    return withOptions ? new CircularBuffer(name, NodeCount, NodeSize, new CircularBufferOptions()) : new CircularBuffer(name, NodeCount, NodeSize);
                case Locks:
                    return withOptions ? new LocksSubclass(name, true, new SharedMemoryOptions()) : new LocksSubclass(name, true);
                default:
                    throw new ArgumentException("Unknown kind: " + kind);
            }
        }

        static SharedBuffer Open(string kind, string name, bool withOptions)
        {
            switch (kind)
            {
                case ReadWrite:
                    return withOptions ? new BufferReadWrite(name, new SharedMemoryOptions()) : new BufferReadWrite(name);
                case IntArray:
                    return withOptions ? new SharedArray<int>(name, new SharedMemoryOptions()) : new SharedArray<int>(name);
                case Ring:
                    return withOptions ? new CircularBuffer(name, new CircularBufferOptions()) : new CircularBuffer(name);
                case Locks:
                    return withOptions ? new LocksSubclass(name, false, new SharedMemoryOptions()) : new LocksSubclass(name, false);
                default:
                    throw new ArgumentException("Unknown kind: " + kind);
            }
        }

        static uint EffectiveUserId()
        {
            if (OperatingSystem.IsMacOS())
                return MacEffectiveUserId();
            string line = File.ReadAllLines("/proc/self/status").First(l => l.StartsWith("Uid:", StringComparison.Ordinal));
            return uint.Parse(line.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries)[2], CultureInfo.InvariantCulture);
        }

        [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "geteuid")]
        static extern uint MacEffectiveUserId();

        /// <summary>
        /// A subclass of BufferWithLocks made through its protected constructors, today's or the one with options.
        /// </summary>
        sealed class LocksSubclass : BufferWithLocks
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
#endif

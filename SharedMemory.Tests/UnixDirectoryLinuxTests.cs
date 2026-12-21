#if NET
using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;
using static SharedMemoryTests.CreateOrOpenTests;
using static SharedMemoryTests.UnixDirectoryTests;

namespace SharedMemoryTests
{
    /// <summary>
    /// Linux: with <see cref="SharedMemoryOptions.UnixDirectory"/>, a buffer's file, the temporary file its create writes and
    /// its events' files are made, held and removed in that folder under today's names, and nothing goes to /dev/shm. Everything
    /// a buffer does in /dev/shm it does there, across processes too; a folder that is missing, or is not a folder, throws at once.
    /// Each test makes a folder of its own under /dev/shm, unix-directory-test.{random}, whose name does not start with
    /// SharedMemory., so that a count of the SharedMemory files a run leaves in /dev/shm never includes it, and removes it with
    /// everything in it at the end, even after a failure. The paths
    /// are written out here from <see cref="UnixFiles"/>' names, not taken from the library's backend.
    /// </summary>
    [TestClass]
    [SupportedOSPlatform("linux")]
    public class UnixDirectoryLinuxTests
    {
        const string DevShm = "/dev/shm/";

        static readonly byte[] Data = { 0x0A, 0x0B, 0x0C, 0x0D };

        /// <summary>
        /// Each class in a folder: the entries that appear there are exactly UnixFiles' names for the buffer and its events,
        /// none appears in /dev/shm, an opener in the same folder adds none and shares the buffer, and the folder is empty once
        /// both are disposed.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow(ReadWrite, "")]
        [DataRow(ReadWrite, "Local\\")]
        [DataRow(ReadWrite, "Global\\")]
        [DataRow(IntArray, "")]
        [DataRow(IntArray, "Local\\")]
        [DataRow(IntArray, "Global\\")]
        [DataRow(Ring, "")]
        [DataRow(Ring, "Local\\")]
        [DataRow(Ring, "Global\\")]
        [DataRow(Locks, "")]
        [DataRow(Locks, "Local\\")]
        [DataRow(Locks, "Global\\")]
        [DataRow(Plain, "")]
        [DataRow(Plain, "Local\\")]
        [DataRow(Plain, "Global\\")]
        public void EachClass_FilesInDirectoryOnly(string kind, string scope)
        {
            using (var root = new TestFolder())
            {
                string name = scope + NewName();
                string[] expected = Expected(kind, name);
                using (SharedBuffer creator = Make(kind, name, true, OptionsFor(kind, root.Path)))
                {
                    AssertEntries(root.Path, expected, kind + ": the creator's");
                    AssertNoneInDevShm(name);
                    using (SharedBuffer opener = Make(kind, name, false, OptionsFor(kind, root.Path)))
                    {
                        AssertEntries(root.Path, expected, kind + ": with an opener too");
                        AssertShares(creator, opener, kind);
                    }
                }
                AssertEntries(root.Path, new string[0], kind + ": once both are disposed");
                AssertNoneInDevShm(name);
            }
        }

        /// <summary>
        /// A create writes its temporary files in the folder, the buffer's and each event's, and none in /dev/shm: both folders
        /// are watched while it runs.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        public void Create_TemporaryFilesInDirectory()
        {
            using (var root = new TestFolder())
            using (var inRoot = new Watcher(root.Path, UnixFiles.TemporaryPrefix + "*"))
            using (var inDevShm = new Watcher("/dev/shm", UnixFiles.TemporaryPrefix + "*"))
            {
                using (Make(ReadWrite, NewName(), true, OptionsFor(ReadWrite, root.Path)))
                {
                }
                string[] madeInRoot = inRoot.Seen();
                string[] madeInDevShm = inDevShm.Seen();
                Console.WriteLine("temporary files made in the folder: " + string.Join(", ", madeInRoot));
                Assert.AreEqual(3, madeInRoot.Length, "temporary files made in the folder, one for the buffer and one for each event");
                CollectionAssert.AreEqual(new string[0], madeInDevShm, "temporary files made in /dev/shm");
                AssertEntries(root.Path, new string[0], "the folder once the buffer is disposed");
            }
        }

        /// <summary>
        /// Two instances given the same folder, one without its trailing / and one with it, or through /./, share the buffer.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow(ReadWrite)]
        [DataRow(IntArray)]
        [DataRow(Ring)]
        [DataRow(Locks)]
        [DataRow(Plain)]
        public void SameDirectory_Shares(string kind)
        {
            using (var root = new TestFolder())
            {
                string name = NewName();
                using (SharedBuffer creator = Make(kind, name, true, OptionsFor(kind, root.Path)))
                {
                    AssertEntries(root.Path, Expected(kind, name), kind + ": the creator's");
                    foreach (string same in new[] { root.Path + "/", root.Path + "/./" })
                        using (SharedBuffer opener = Make(kind, name, false, OptionsFor(kind, same)))
                            AssertShares(creator, opener, kind + ": an opener in " + same);
                }
                AssertEntries(root.Path, new string[0], kind + ": once all are disposed");
            }
        }

        /// <summary>
        /// A buffer in one folder is not found from another, nor from /dev/shm, and one in /dev/shm is not found from the folder:
        /// each open throws FileNotFoundException naming the path it looked at, and makes nothing. A create-or-open in another
        /// folder creates a buffer of its own.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow(ReadWrite)]
        [DataRow(IntArray)]
        [DataRow(Ring)]
        [DataRow(Locks)]
        [DataRow(Plain)]
        public void OtherDirectory_DoesNot(string kind)
        {
            using (var root = new TestFolder())
            {
                string a = root.Make("a"), b = root.Make("b");
                string name = NewName();
                uint uid = LinuxUid();
                using (Make(kind, name, true, OptionsFor(kind, a)))
                {
                    var inB = Assert.ThrowsExactly<FileNotFoundException>(() => Make(kind, name, false, OptionsFor(kind, b)).Dispose(), kind + ": an open in another folder");
                    Assert.AreEqual(b + "/" + UnixFiles.FileName(name, uid), inB.FileName, kind + ": the path the open in another folder looked at");
                    var inDevShm = Assert.ThrowsExactly<FileNotFoundException>(() => Make(kind, name, false, OptionsFor(kind, null)).Dispose(), kind + ": an open without a folder");
                    Assert.AreEqual(DevShm + UnixFiles.FileName(name, uid), inDevShm.FileName, kind + ": the path the open without a folder looked at");
                    AssertEntries(b, new string[0], kind + ": the other folder after the open");
                    AssertNoneInDevShm(name);

                    if (kind != Locks && kind != Plain)
                    {
                        SharedMemoryOptions createOrOpen = OptionsFor(kind, b);
                        createOrOpen.OpenMode = SharedMemoryOpenMode.CreateOrOpen;
                        using (SharedBuffer other = Make(kind, name, true, createOrOpen))
                        {
                            Assert.IsTrue(other.CreatedSharedMemory, kind + ": the create-or-open in another folder created");
                            AssertEntries(b, Expected(kind, name), kind + ": the other folder's own buffer");
                        }
                    }
                }

                using (Make(kind, name, true, OptionsFor(kind, null)))
                {
                    var inA = Assert.ThrowsExactly<FileNotFoundException>(() => Make(kind, name, false, OptionsFor(kind, a)).Dispose(), kind + ": an open in a folder of a buffer in /dev/shm");
                    Assert.AreEqual(a + "/" + UnixFiles.FileName(name, uid), inA.FileName, kind + ": the path the open in the folder looked at");
                }
                AssertEntries(a, new string[0], kind + ": the first folder at the end");
                AssertEntries(b, new string[0], kind + ": the other folder at the end");
                AssertNoneInDevShm(name);
            }
        }

        /// <summary>
        /// /dev/shm given as the folder, with or without its trailing /, is today's folder: such a buffer shares with one made
        /// without a folder, both ways.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow("/dev/shm", ReadWrite)]
        [DataRow("/dev/shm/", ReadWrite)]
        [DataRow("/dev/shm", Ring)]
        [DataRow("/dev/shm/", Ring)]
        public void DevShmGiven_IsDefault(string directory, string kind)
        {
            string name = NewName();
            using (SharedBuffer creator = Make(kind, name, true, OptionsFor(kind, directory)))
            using (SharedBuffer opener = Make(kind, name, false, null))
                AssertShares(creator, opener, kind + ": a creator given " + directory + ", an opener without a folder");
            using (SharedBuffer creator = Make(kind, name, true, null))
            using (SharedBuffer opener = Make(kind, name, false, OptionsFor(kind, directory)))
                AssertShares(creator, opener, kind + ": a creator without a folder, an opener given " + directory);
            AssertNoneInDevShm(name);
        }

        /// <summary>
        /// Across processes, with the peer given the folder: a buffer the peer creates there is opened here and reads what the
        /// peer wrote, and one created here is opened by the peer, which reads what this process wrote.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow(ReadWrite)]
        [DataRow(IntArray)]
        [DataRow(Ring)]
        [DataRow(Plain)]
        public void AcrossProcesses_Open(string kind)
        {
            using (var root = new TestFolder())
            using (var peer = PeerProcess.Start())
            {
                peer.Ok("dir " + root.Path);
                string name = NewName();
                peer.Ok("create " + PeerCreate(kind, name));
                AssertEntries(root.Path, Expected(kind, name), kind + ": the peer's buffer");
                AssertNoneInDevShm(name);
                peer.Ok("write " + PeerProtocol.ToHex(Data));
                using (SharedBuffer opener = Make(kind, name, false, OptionsFor(kind, root.Path)))
                    CollectionAssert.AreEqual(Data, Get(opener, Data.Length), kind + ": what the peer wrote, read here");
                peer.Ok("close");
                AssertEntries(root.Path, new string[0], kind + ": once the peer and this process have closed it");

                string mine = NewName();
                using (SharedBuffer creator = Make(kind, mine, true, OptionsFor(kind, root.Path)))
                {
                    Put(creator, Data);
                    peer.Ok("open " + PeerKind(kind) + " " + mine);
                    Assert.AreEqual(PeerProtocol.ToHex(Data), peer.Ok("read " + Data.Length), kind + ": what this process wrote, read by the peer");
                    peer.Ok("close");
                }
                AssertEntries(root.Path, new string[0], kind + ": at the end");
            }
        }

        /// <summary>
        /// Across processes in the folder: a create-or-open here of a buffer the peer created with create-or-open attaches to it.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow(ReadWrite)]
        [DataRow(IntArray)]
        [DataRow(Ring)]
        public void AcrossProcesses_CreateOrOpen_Attaches(string kind)
        {
            using (var root = new TestFolder())
            using (var peer = PeerProcess.Start())
            {
                peer.Ok("dir " + root.Path);
                string name = NewName();
                Assert.AreEqual("created=True owner=True", peer.Ok("createoropen " + PeerCreate(kind, name)), kind + ": the peer's create-or-open");
                AssertEntries(root.Path, Expected(kind, name), kind + ": the peer's buffer");
                peer.Ok("write " + PeerProtocol.ToHex(Data));
                SharedMemoryOptions options = OptionsFor(kind, root.Path);
                options.OpenMode = SharedMemoryOpenMode.CreateOrOpen;
                using (SharedBuffer attached = Make(kind, name, true, options))
                {
                    Assert.IsFalse(attached.CreatedSharedMemory, kind + ": CreatedSharedMemory of the create-or-open here");
                    Assert.IsFalse(attached.IsOwnerOfSharedMemory, kind + ": IsOwnerOfSharedMemory of the create-or-open here");
                    CollectionAssert.AreEqual(Data, Get(attached, Data.Length), kind + ": what the peer wrote, read here");
                    AssertEntries(root.Path, Expected(kind, name), kind + ": with this process attached");
                }
                peer.Ok("close");
                AssertEntries(root.Path, new string[0], kind + ": at the end");
                AssertNoneInDevShm(name);
            }
        }

        /// <summary>
        /// Across processes in the folder: once the owner here has closed a buffer the peer still has open, a create-or-open here
        /// takes it over, and the peer reads the new owner's data.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow(ReadWrite)]
        [DataRow(IntArray)]
        [DataRow(Ring)]
        public void AcrossProcesses_CreateOrOpen_TakesOver(string kind)
        {
            using (var root = new TestFolder())
            using (var peer = PeerProcess.Start())
            {
                peer.Ok("dir " + root.Path);
                string name = NewName();
                try
                {
                    using (Make(kind, name, true, OptionsFor(kind, root.Path)))
                    {
                        peer.Ok("open " + PeerKind(kind) + " " + name);
                        Assert.AreEqual("False", peer.Ok("shuttingdown"), kind + ": before the owner closes");
                    }
                    Assert.AreEqual("True", peer.Ok("shuttingdown"), kind + ": after the owner closed");
                    AssertEntries(root.Path, Expected(kind, name), kind + ": held by the peer alone");

                    SharedMemoryOptions options = OptionsFor(kind, root.Path);
                    options.OpenMode = SharedMemoryOpenMode.CreateOrOpen;
                    using (SharedBuffer restarted = Make(kind, name, true, options))
                    {
                        Assert.IsTrue(restarted.IsOwnerOfSharedMemory, kind + ": IsOwnerOfSharedMemory after the takeover");
                        Assert.IsFalse(restarted.CreatedSharedMemory, kind + ": CreatedSharedMemory after the takeover");
                        Assert.AreEqual("False", peer.Ok("shuttingdown"), kind + ": the peer's ShuttingDown after the takeover");
                        Put(restarted, Data);
                        Assert.AreEqual(PeerProtocol.ToHex(Data), peer.Ok("read " + Data.Length), kind + ": the peer reads the new owner's data");
                    }
                }
                finally
                {
                    // A peer killed holding the buffer would leave it abandoned
                    peer.Send("close");
                }
                AssertEntries(root.Path, new string[0], kind + ": at the end");
                AssertNoneInDevShm(name);
            }
        }

        /// <summary>
        /// Across processes in the folder: an open with an OpenTimeout waits for a name the peer creates there later, and opens it.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow(ReadWrite)]
        [DataRow(Ring)]
        public void AcrossProcesses_OpenTimeout_WaitsForTheName(string kind)
        {
            using (var root = new TestFolder())
            using (var peer = PeerProcess.Start())
            {
                peer.Ok("dir " + root.Path);
                string name = NewName();
                SharedMemoryOptions options = OptionsFor(kind, root.Path);
                options.OpenTimeout = TimeSpan.FromSeconds(10);
                Task<SharedBuffer> opening = Task.Run(() => Make(kind, name, false, options));
                try
                {
                    Thread.Sleep(300);
                    Assert.IsFalse(opening.IsCompleted, kind + ": the open had finished before the name existed: " + opening.Status);
                    peer.Ok("create " + PeerCreate(kind, name));
                    AssertEntries(root.Path, Expected(kind, name), kind + ": the peer's buffer");
                    peer.Ok("write " + PeerProtocol.ToHex(Data));
                    Assert.IsTrue(opening.Wait(10000), kind + ": the open had not finished 10 s after the name appeared");
                    CollectionAssert.AreEqual(Data, Get(opening.Result, Data.Length), kind + ": what the peer wrote, read by the open that waited");
                }
                finally
                {
                    if (opening.Wait(15000) && opening.Status == TaskStatus.RanToCompletion)
                        opening.Result.Dispose();
                    peer.Send("close");
                }
                AssertEntries(root.Path, new string[0], kind + ": at the end");
                AssertNoneInDevShm(name);
            }
        }

        /// <summary>
        /// Across processes in the folder: a ring's reader here, waiting on an empty ring, is woken by the peer's write, well
        /// before its timeout.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        public void AcrossProcesses_RingReaderWokenByWriter()
        {
            using (var root = new TestFolder())
            using (var peer = PeerProcess.Start())
            {
                peer.Ok("dir " + root.Path);
                string name = NewName();
                using (var ring = (CircularBuffer)Make(Ring, name, true, OptionsFor(Ring, root.Path)))
                {
                    AssertEntries(root.Path, Expected(Ring, name), "the ring's files");
                    peer.Ok("open circular " + name);
                    var read = new byte[Data.Length];
                    var watch = new Stopwatch();
                    Task<int> reading = Task.Run(() => ring.Read(read, 0, 5000));
                    Thread.Sleep(200);
                    Assert.IsFalse(reading.IsCompleted, "the read finished before anything was written");
                    watch.Start();
                    peer.Ok("write " + PeerProtocol.ToHex(Data));
                    Assert.IsTrue(reading.Wait(10000), "the read had not returned");
                    watch.Stop();
                    Console.WriteLine("woken " + watch.ElapsedMilliseconds + " ms after the peer's write began");
                    Assert.AreEqual(Data.Length, reading.Result, "bytes read");
                    CollectionAssert.AreEqual(Data, read, "what the peer wrote");
                    Assert.IsTrue(watch.ElapsedMilliseconds < 3000, "the reader woke " + watch.ElapsedMilliseconds + " ms after the write, not at once");
                    peer.Ok("close");
                }
                AssertEntries(root.Path, new string[0], "at the end");
            }
        }

        /// <summary>
        /// Across processes in the folder: a ring's writer here, waiting on a full ring, is woken by the peer's read, well before
        /// its timeout.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        public void AcrossProcesses_RingWriterWokenByReader()
        {
            using (var root = new TestFolder())
            using (var peer = PeerProcess.Start())
            {
                peer.Ok("dir " + root.Path);
                string name = NewName();
                using (var ring = (CircularBuffer)Make(Ring, name, true, OptionsFor(Ring, root.Path)))
                {
                    AssertEntries(root.Path, Expected(Ring, name), "the ring's files");
                    peer.Ok("open circular " + name);
                    int written = 0;
                    while (ring.Write(Data, 0, 0) > 0)
                        Assert.IsTrue(++written <= NodeCount, "the ring of " + NodeCount + " nodes took more writes than it has nodes");
                    var watch = new Stopwatch();
                    Task<int> writing = Task.Run(() => ring.Write(Data, 0, 5000));
                    Thread.Sleep(200);
                    Assert.IsFalse(writing.IsCompleted, "the write into the full ring finished before anything was read");
                    watch.Start();
                    Assert.AreEqual(PeerProtocol.ToHex(Data), peer.Ok("read " + NodeSize), "the peer's read of the first node");
                    Assert.IsTrue(writing.Wait(10000), "the write had not returned");
                    watch.Stop();
                    Console.WriteLine("woken " + watch.ElapsedMilliseconds + " ms after the peer's read began");
                    Assert.AreEqual(Data.Length, writing.Result, "bytes written");
                    Assert.IsTrue(watch.ElapsedMilliseconds < 3000, "the writer woke " + watch.ElapsedMilliseconds + " ms after the read, not at once");
                    peer.Ok("close");
                }
                AssertEntries(root.Path, new string[0], "at the end");
            }
        }

        /// <summary>
        /// A peer killed holding a buffer in the folder leaves its files there, and the next create of the name replaces them:
        /// a new buffer, created, of zeros, under the same names.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow(ReadWrite)]
        [DataRow(Ring)]
        [DataRow(Plain)]
        public void Abandoned_CreateReplacesItsFiles(string kind)
        {
            using (var root = new TestFolder())
            {
                string name = KilledPeersBuffer(kind, root.Path);
                using (SharedBuffer created = Make(kind, name, true, OptionsFor(kind, root.Path)))
                {
                    Assert.IsTrue(created.CreatedSharedMemory, kind + ": CreatedSharedMemory of the create over the abandoned files");
                    if (kind != Ring)
                        CollectionAssert.AreEqual(new byte[Data.Length], Get(created, Data.Length), kind + ": the new buffer's first bytes");
                    AssertEntries(root.Path, Expected(kind, name), kind + ": the new buffer's");
                }
                AssertEntries(root.Path, new string[0], kind + ": once the new buffer is disposed");
                AssertNoneInDevShm(name);
            }
        }

        /// <summary>
        /// A peer killed holding a buffer in the folder leaves its files there, and the next open of the name removes the
        /// buffer's file and throws FileNotFoundException. A ring's events are made only once its buffer is open, so a failed open
        /// of a ring leaves the killed peer's two event files, as it does in /dev/shm; the other classes make their events first,
        /// replacing the killed peer's, and remove them as the constructor fails.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow(ReadWrite)]
        [DataRow(Ring)]
        [DataRow(Plain)]
        public void Abandoned_OpenRemovesItsFiles(string kind)
        {
            using (var root = new TestFolder())
            {
                string name = KilledPeersBuffer(kind, root.Path);
                uint uid = LinuxUid();
                var e = Assert.ThrowsExactly<FileNotFoundException>(() => Make(kind, name, false, OptionsFor(kind, root.Path)).Dispose(), kind);
                Assert.AreEqual(root.Path + "/" + UnixFiles.FileName(name, uid), e.FileName, kind + ": the path the open looked at");
                string[] left = kind == Ring ? Expected(kind, name).Skip(1).ToArray() : new string[0];
                AssertEntries(root.Path, left, kind + ": after the open");
                AssertNoneInDevShm(name);
            }
        }

        /// <summary>
        /// A per-user file in the folder that group or others can write to is refused with UnauthorizedAccessException, by an
        /// open and by a create, and left alone.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupWrite)]
        [DataRow(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherWrite)]
        public void Refusal_PerUserFileOthersCanWrite_RefusedAndLeftAlone(UnixFileMode mode)
        {
            using (var root = new TestFolder())
            {
                string name = NewName();
                string path = root.Path + "/" + UnixFiles.FileName(name, LinuxUid());
                byte[] planted = Enumerable.Repeat((byte)0x2A, Size + 16).ToArray();
                File.WriteAllBytes(path, planted);
                File.SetUnixFileMode(path, mode);

                var open = Assert.ThrowsExactly<UnauthorizedAccessException>(() => Make(Plain, name, false, OptionsFor(Plain, root.Path)).Dispose());
                StringAssert.Contains(open.Message, "group or others can write to it", "the open's");
                var create = Assert.ThrowsExactly<UnauthorizedAccessException>(() => Make(Plain, name, true, OptionsFor(Plain, root.Path)).Dispose());
                StringAssert.Contains(create.Message, "group or others can write to it", "the create's");

                CollectionAssert.AreEqual(planted, File.ReadAllBytes(path), "the planted file's contents");
                Assert.AreEqual(mode, File.GetUnixFileMode(path), "the planted file's mode");
                AssertEntries(root.Path, new[] { Path.GetFileName(path) }, "the folder");
                AssertNoneInDevShm(name);
            }
        }

        /// <summary>
        /// A folder that does not exist, or a path that is a regular file, throws DirectoryNotFoundException naming the folder and
        /// the name, from a create, an open, an open with an OpenTimeout of 5 s and a create-or-open, at once: within 100 ms, timed
        /// after a first attempt has compiled the path. Nothing is made anywhere: not the folder, nothing beside the file, nothing in
        /// /dev/shm. Missing_NamesTheBuffer checks the name the message gives.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow(ReadWrite, "create")]
        [DataRow(ReadWrite, "open")]
        [DataRow(ReadWrite, "open with OpenTimeout 5 s")]
        [DataRow(ReadWrite, "create-or-open")]
        [DataRow(IntArray, "create")]
        [DataRow(IntArray, "open")]
        [DataRow(IntArray, "open with OpenTimeout 5 s")]
        [DataRow(IntArray, "create-or-open")]
        [DataRow(Ring, "create")]
        [DataRow(Ring, "open")]
        [DataRow(Ring, "open with OpenTimeout 5 s")]
        [DataRow(Ring, "create-or-open")]
        [DataRow(Locks, "create")]
        [DataRow(Locks, "open")]
        [DataRow(Locks, "open with OpenTimeout 5 s")]
        [DataRow(Locks, "create-or-open")]
        [DataRow(Plain, "create")]
        [DataRow(Plain, "open")]
        [DataRow(Plain, "open with OpenTimeout 5 s")]
        [DataRow(Plain, "create-or-open")]
        public void Missing_Throws(string kind, string how)
        {
            using (var root = new TestFolder())
            {
                string name = NewName();
                foreach (string directory in MissingFolders(root))
                {
                    SharedMemoryOptions options = OptionsFor(kind, directory);
                    if (how == "open with OpenTimeout 5 s")
                        options.OpenTimeout = TimeSpan.FromSeconds(5);
                    if (how == "create-or-open")
                        options.OpenMode = SharedMemoryOpenMode.CreateOrOpen;
                    bool create = how == "create" || how == "create-or-open";
                    AssertMissing(directory, name, kind + ", " + how, () => Make(kind, name, create, options).Dispose());
                    AssertNothingMade(root, name);
                }
            }
        }

        /// <summary>
        /// A folder that does not exist, or a path that is a regular file: the DirectoryNotFoundException names the buffer by the name
        /// it was given, for every class and each way of opening it, not the event that a class with events makes first.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow(ReadWrite, "create")]
        [DataRow(ReadWrite, "open")]
        [DataRow(ReadWrite, "create-or-open")]
        [DataRow(IntArray, "create")]
        [DataRow(IntArray, "open")]
        [DataRow(IntArray, "create-or-open")]
        [DataRow(Ring, "create")]
        [DataRow(Ring, "open")]
        [DataRow(Ring, "create-or-open")]
        [DataRow(Locks, "create")]
        [DataRow(Locks, "open")]
        [DataRow(Locks, "create-or-open")]
        [DataRow(Plain, "create")]
        [DataRow(Plain, "open")]
        [DataRow(Plain, "create-or-open")]
        public void Missing_NamesTheBuffer(string kind, string how)
        {
            using (var root = new TestFolder())
            {
                string name = NewName();
                foreach (string directory in MissingFolders(root))
                {
                    string what = kind + ", " + how + ", " + directory;
                    SharedMemoryOptions options = OptionsFor(kind, directory);
                    if (how == "create-or-open")
                        options.OpenMode = SharedMemoryOpenMode.CreateOrOpen;
                    var e = Assert.ThrowsExactly<DirectoryNotFoundException>(() => Make(kind, name, how != "open", options).Dispose(), what);
                    Console.WriteLine(what + ": " + e.Message);
                    Assert.AreEqual("The folder '" + directory + "/' for shared memory '" + name + "' does not exist or is not a folder.", e.Message, what);
                    AssertNothingMade(root, name);
                }
            }
        }

        /// <summary>
        /// TryGetInfo in a folder that does not exist, or a path that is a regular file, throws DirectoryNotFoundException at once,
        /// naming it, and makes nothing.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        public void Missing_TryGetInfo_Throws()
        {
            using (var root = new TestFolder())
            {
                string name = NewName();
                foreach (string directory in MissingFolders(root))
                {
                    var options = new SharedMemoryOptions { UnixDirectory = directory };
                    SharedBufferInfo info;
                    AssertMissing(directory, name, "TryGetInfo", () => SharedBuffer.TryGetInfo(name, options, out info));
                    AssertNothingMade(root, name);
                }
            }
        }

        /// <summary>
        /// A folder made after a create failed for want of it is used by the next constructor.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow(ReadWrite)]
        [DataRow(Ring)]
        public void Missing_ThenMade_NextConstructorWorks(string kind)
        {
            using (var root = new TestFolder())
            {
                string name = NewName();
                string later = root.Path + "/later";
                Assert.ThrowsExactly<DirectoryNotFoundException>(() => Make(kind, name, true, OptionsFor(kind, later)).Dispose(), kind + ": the create before the folder exists");
                Directory.CreateDirectory(later);
                using (SharedBuffer created = Make(kind, name, true, OptionsFor(kind, later)))
                {
                    Assert.IsTrue(created.CreatedSharedMemory, kind + ": the create once the folder exists");
                    AssertEntries(later, Expected(kind, name), kind + ": the folder made later");
                }
                AssertEntries(later, new string[0], kind + ": at the end");
            }
        }

        /// <summary>
        /// Each message that names a path names the one in the folder: a name in use, an open of a name that does not exist or
        /// whose file was abandoned, a file refused, and a create with no room for the buffer.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow("in use")]
        [DataRow("not found")]
        [DataRow("abandoned")]
        [DataRow("refused")]
        [DataRow("no room")]
        public void Messages_NameTheDirectory(string row)
        {
            using (var root = new TestFolder())
            {
                string folder = root.Path + "/";
                string name = NewName();
                string path = folder + UnixFiles.FileName(name, LinuxUid());
                SharedMemoryOptions options = OptionsFor(Plain, root.Path);
                Exception e;
                switch (row)
                {
                    case "in use":
                        using (Make(Plain, name, true, options))
                            e = Assert.ThrowsExactly<IOException>(() => Make(Plain, name, true, options).Dispose());
                        StringAssert.Contains(e.Message, "(" + path + ")", row);
                        break;
                    case "not found":
                    case "abandoned":
                        if (row == "abandoned")
                            Assert.AreEqual(name, KilledPeersBuffer(Plain, root.Path, name));
                        e = Assert.ThrowsExactly<FileNotFoundException>(() => Make(Plain, name, false, options).Dispose());
                        StringAssert.Contains(e.Message, "(" + path + ")", row);
                        Assert.AreEqual(path, ((FileNotFoundException)e).FileName, row + ": FileName");
                        break;
                    case "refused":
                        File.WriteAllBytes(path, new byte[Size + 16]);
                        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupWrite);
                        e = Assert.ThrowsExactly<UnauthorizedAccessException>(() => Make(Plain, name, false, options).Dispose());
                        StringAssert.Contains(e.Message, "SharedMemory will not use " + path + " for '" + name + "'", row);
                        File.Delete(path);
                        break;
                    default:
                        long size = new DriveInfo("/dev/shm").TotalSize + 4096;
                        e = Assert.ThrowsExactly<IOException>(() => new EventFreeBuffer(name, size, options).Dispose());
                        // The size with the buffer's 16-byte header
                        StringAssert.Contains(e.Message, "'" + name + "' of " + (size + 16) + " bytes in " + folder + ": ", row);
                        break;
                }
                Console.WriteLine(row + ": " + e.GetType().Name + ": " + e.Message);
                StringAssert.DoesNotMatch(e.Message, new System.Text.RegularExpressions.Regex("/dev/shm/(SharedMemory|\\.SharedMemory)"), row + ": a /dev/shm path in the message");
                AssertEntries(root.Path, new string[0], row + ": the folder at the end");
                AssertNoneInDevShm(name);
            }
        }

        /// <summary>
        /// A folder given through a symbolic link is followed: the files are in the link's target, and an instance given the
        /// target itself shares the buffer.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        public void SymbolicLink_Followed()
        {
            using (var root = new TestFolder())
            {
                string target = root.Make("target");
                string link = root.Path + "/link";
                Directory.CreateSymbolicLink(link, target);
                string name = NewName();
                using (SharedBuffer creator = Make(ReadWrite, name, true, OptionsFor(ReadWrite, link)))
                {
                    AssertEntries(target, Expected(ReadWrite, name), "the link's target");
                    using (SharedBuffer opener = Make(ReadWrite, name, false, OptionsFor(ReadWrite, target)))
                        AssertShares(creator, opener, "a creator given the link, an opener given its target");
                }
                AssertEntries(target, new string[0], "the link's target at the end");
                Assert.IsTrue(new FileInfo(link).LinkTarget != null, "the link is still a link");
            }
        }

        /// <summary>
        /// A name long enough for UnixFiles to shorten has its shortened file names in the folder.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        public void LongName_ShortenedInDirectory()
        {
            using (var root = new TestFolder())
            {
                string name = NewName() + new string('n', 300);
                string[] expected = Expected(ReadWrite, name);
                Assert.IsTrue(expected.All(file => file.Length == UnixFiles.KeptBytes + 1 + UnixFiles.HashCharacters), "the files' names are shortened");
                using (SharedBuffer creator = Make(ReadWrite, name, true, OptionsFor(ReadWrite, root.Path)))
                {
                    AssertEntries(root.Path, expected, "the creator's");
                    using (SharedBuffer opener = Make(ReadWrite, name, false, OptionsFor(ReadWrite, root.Path)))
                        AssertShares(creator, opener, "an opener of the long name");
                }
                AssertEntries(root.Path, new string[0], "at the end");
            }
        }

        /// <summary>
        /// A folder that does not exist, under the test's folder, and a path there that is a regular file.
        /// </summary>
        static string[] MissingFolders(TestFolder root)
        {
            string file = root.Path + "/file";
            if (!File.Exists(file))
                File.WriteAllText(file, "a regular file");
            return new[] { root.Path + "/missing", file };
        }

        static void AssertMissing(string directory, string name, string what, Action action)
        {
            // A first attempt compiles the path, so that the timed one shows whether it waits
            Assert.ThrowsExactly<DirectoryNotFoundException>(action, what + ", " + directory + ": the first attempt");
            var watch = Stopwatch.StartNew();
            var e = Assert.ThrowsExactly<DirectoryNotFoundException>(action, what + ", " + directory);
            watch.Stop();
            Console.WriteLine(what + ", " + directory + ": " + watch.ElapsedMilliseconds + " ms: " + e.Message);
            StringAssert.StartsWith(e.Message, "The folder '" + directory + "/' for shared memory '" + name, what + ", " + directory);
            StringAssert.EndsWith(e.Message, "' does not exist or is not a folder.", what + ", " + directory);
            TimeBound.Below(watch.ElapsedMilliseconds, 100, what + ", " + directory + ": thrown after " + watch.ElapsedMilliseconds + " ms, not at once");
        }

        static void AssertNothingMade(TestFolder root, string name)
        {
            Assert.IsFalse(Directory.Exists(root.Path + "/missing") || File.Exists(root.Path + "/missing"), "the missing folder was made");
            Assert.AreEqual("a regular file", File.ReadAllText(root.Path + "/file"), "the regular file's contents");
            AssertEntries(root.Path, new[] { "file" }, "the test's folder");
            AssertNoneInDevShm(name);
        }

        /// <summary>
        /// A peer, given the folder, creates a buffer of <paramref name="kind"/> there, writes to it and is killed holding it.
        /// Its files stay. Returns the buffer's name.
        /// </summary>
        static string KilledPeersBuffer(string kind, string folder, string name = null)
        {
            name = name ?? NewName();
            using (var peer = PeerProcess.Start())
            {
                peer.Ok("dir " + folder);
                peer.Ok("create " + PeerCreate(kind, name));
                peer.Ok("write " + PeerProtocol.ToHex(Data));
                peer.Kill();
            }
            AssertEntries(folder, Expected(kind, name), kind + ": the killed peer's files, which stay until the name is next used");
            AssertNoneInDevShm(name);
            return name;
        }

        static string PeerKind(string kind)
        {
            switch (kind)
            {
                case ReadWrite: return "readwrite";
                case IntArray: return "array";
                case Ring: return "circular";
                case Plain: return "eventfree";
                default: throw new ArgumentException("The peer has no " + kind);
            }
        }

        /// <summary>
        /// The arguments of the peer's create and createoropen commands for a buffer of <paramref name="kind"/>, the sizes of the
        /// buffers made here.
        /// </summary>
        static string PeerCreate(string kind, string name)
        {
            string sizes = kind == Ring ? NodeCount + " " + NodeSize : kind == IntArray ? (Size / sizeof(int)).ToString() : Size.ToString();
            return PeerKind(kind) + " " + name + " " + sizes;
        }

        /// <summary>
        /// The file names of a buffer of <paramref name="kind"/> and its events, for this user.
        /// </summary>
        static string[] Expected(string kind, string name)
        {
            uint uid = LinuxUid();
            return ObjectNames(kind, name).Select(n => UnixFiles.FileName(n, uid)).ToArray();
        }

        static void AssertEntries(string folder, string[] expected, string what)
        {
            string[] entries = Directory.GetFileSystemEntries(folder).Select(Path.GetFileName).OrderBy(e => e, StringComparer.Ordinal).ToArray();
            CollectionAssert.AreEquivalent(expected, entries, what + ": the entries in " + folder + " were " + string.Join(", ", entries));
        }

        /// <summary>
        /// Checks that no entry in /dev/shm carries <paramref name="name"/>'s random part.
        /// </summary>
        static void AssertNoneInDevShm(string name)
        {
            string token = name.Substring(name.IndexOf("UnixDirectory", StringComparison.Ordinal), "UnixDirectory".Length + 32);
            string[] found = Directory.GetFileSystemEntries(DevShm).Select(Path.GetFileName).Where(e => e.Contains(token, StringComparison.Ordinal)).ToArray();
            CollectionAssert.AreEqual(new string[0], found, "entries in /dev/shm for " + token);
        }

        /// <summary>
        /// A folder of the test's own under /dev/shm, removed with everything in it when disposed.
        /// </summary>
        sealed class TestFolder : IDisposable
        {
            public TestFolder()
            {
                Path = DevShm + "unix-directory-test." + Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(Path);
            }

            /// <summary>
            /// The folder's path, without a trailing /.
            /// </summary>
            public string Path { get; }

            /// <summary>
            /// Makes a folder inside this one and returns its path, without a trailing /.
            /// </summary>
            public string Make(string child)
            {
                string path = Path + "/" + child;
                Directory.CreateDirectory(path);
                return path;
            }

            public void Dispose()
            {
                if (Directory.Exists(Path))
                    Directory.Delete(Path, true);
            }
        }

        /// <summary>
        /// The names of the files made in a folder while it is watched. <see cref="Seen"/> writes a sentinel file and waits for
        /// the watcher to report it, so that the watcher has reported every file made before.
        /// </summary>
        sealed class Watcher : IDisposable
        {
            readonly FileSystemWatcher watcher;
            readonly string sentinel;
            readonly ConcurrentQueue<string> made = new ConcurrentQueue<string>();
            readonly ManualResetEventSlim seen = new ManualResetEventSlim();

            public Watcher(string folder, string filter)
            {
                sentinel = UnixFiles.TemporaryPrefix + "sentinel-" + Guid.NewGuid().ToString("N");
                watcher = new FileSystemWatcher(folder, filter) { NotifyFilter = NotifyFilters.FileName };
                watcher.Created += (sender, e) =>
                {
                    if (e.Name == sentinel)
                        seen.Set();
                    else
                        made.Enqueue(e.Name);
                };
                watcher.EnableRaisingEvents = true;
                this.folder = folder;
            }

            readonly string folder;

            public string[] Seen()
            {
                string path = System.IO.Path.Combine(folder, sentinel);
                File.WriteAllText(path, "");
                File.Delete(path);
                Assert.IsTrue(seen.Wait(5000), "the watcher of " + folder + " did not report the sentinel file");
                return made.ToArray();
            }

            public void Dispose()
            {
                watcher.Dispose();
                seen.Dispose();
            }
        }
    }
}
#endif

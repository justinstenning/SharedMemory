#if HAS_RPC_BUFFER
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
#if NET
using System.Runtime.Versioning;
#endif
using System.Text;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;
#if NET
using Files = SharedMemoryTests.UnixBufferTests.Files;
#endif

namespace SharedMemoryTests
{
    /// <summary>
    /// <see cref="RpcBufferOptions.UnixDirectory"/>: on Linux a channel's seven files, its election file and its two rings with their
    /// events, are made, held and removed in the folder under today's names, and on macOS their lock files under it; nothing goes to
    /// /dev/shm or /var/tmp. Two ends meet only when both give the folder, across processes too, and a killed owner's channel there
    /// goes to the next RpcBuffer; a folder that is missing, or is not a folder, throws at once, naming the channel. Windows checks
    /// the value and ignores it. Each Linux and macOS test makes a folder of its own, unix-directory-test.{random}, under /dev/shm on
    /// Linux and under the temporary folder on macOS, and removes it with everything in it at the end, on macOS each object that a
    /// lock file there names first. The paths are written out here from <see cref="UnixFiles"/>' names, not taken from the library's
    /// backend.
    /// </summary>
    [TestClass]
    public class RpcBufferDirectoryTests
    {
        const string ElectionMutex = "SharedMemory_OwnerMutex";
        const string OwnerReads = "_Owner_SharedMemory_MMF";
        const string OwnerWrites = "_Opener_SharedMemory_MMF";

        /// <summary>
        /// What this process's RpcBuffers add to each byte of a payload they answer. The peer's, and the other end's here, add 1.
        /// </summary>
        const byte Increment = 2;

        static readonly byte[] Payload = { 10, 20, 30, 250 };

        /// <summary>
        /// The suffixes of a channel's seven objects: the election, then the ring the owner reads and the one the opener reads, each
        /// with its two events.
        /// </summary>
        static readonly string[] ChannelObjects =
        {
            ElectionMutex,
            OwnerReads, OwnerReads + "_evt_dataexists", OwnerReads + "_evt_nodeavail",
            OwnerWrites, OwnerWrites + "_evt_dataexists", OwnerWrites + "_evt_nodeavail",
        };

        /// <summary>
        /// Windows: a valid UnixDirectory, a folder that does not exist there, changes nothing. The end made with it, owner or
        /// opener, uses today's named objects, found through the operating system as <see cref="RpcBufferObjectNamesTests"/> finds
        /// them, and pairs with an end made without options; calls are answered both ways.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Windows)]
#if NET
        [SupportedOSPlatform("windows")]
#endif
        [DataRow("the owner")]
        [DataRow("the opener")]
        public void Windows_Ignored(string withDirectory)
        {
            string name = NewName();
            RpcBufferOptions options = RpcEndpoint.InDirectory("/srv/unix-directory-test." + Guid.NewGuid().ToString("N"));
            bool ownerHasIt = withDirectory == "the owner";
            using (var owner = ownerHasIt ? new RpcEndpoint(name, Increment, options) : new RpcEndpoint(name, Increment))
            using (var opener = ownerHasIt ? new RpcEndpoint(name, 1) : new RpcEndpoint(name, 1, options))
            {
                Assert.IsTrue(owner.IsChannelOwner, "The first RpcBuffer on the channel is its owner.");
                Assert.IsFalse(opener.IsChannelOwner, "The second RpcBuffer on the channel is its opener.");
                using (Mutex.OpenExisting(name + ElectionMutex)) { }
                foreach (string buffer in new[] { name + OwnerReads, name + OwnerWrites })
                {
                    using (MemoryMappedFile.OpenExisting(buffer)) { }
                    using (EventWaitHandle.OpenExisting(buffer + "_evt_dataexists")) { }
                    using (EventWaitHandle.OpenExisting(buffer + "_evt_nodeavail")) { }
                }
                CallsAnsweredBothWays(owner, opener);
            }
        }

#if NET
        /// <summary>
        /// Linux: a channel with both ends in this process and a folder: the entries that appear there are exactly its seven files,
        /// under UnixFiles' names; none appears in /dev/shm; and the folder is empty once both ends have finished disposing.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        [DataRow("")]
        [DataRow("Local\\")]
        [DataRow("Global\\")]
        public void Linux_SevenFilesInDirectory(string scope)
        {
            using (var root = new TestFolder())
            {
                string name = scope + NewName();
                RpcBufferOptions options = RpcEndpoint.InDirectory(root.Path);
                var owner = new RpcEndpoint(name, Increment, options);
                RpcEndpoint opener = null;
                try
                {
                    Assert.IsTrue(owner.IsChannelOwner, "The first RpcBuffer on the channel is its owner.");
                    AssertChannelIn(root.Path, name, "the owner's");
                    opener = new RpcEndpoint(name, 1, options);
                    Assert.IsFalse(opener.IsChannelOwner, "The second RpcBuffer on the channel is its opener.");
                    AssertChannelIn(root.Path, name, "with the opener too");
                    CallsAnsweredBothWays(owner, opener);
                }
                finally
                {
                    opener?.Dispose();
                    owner.Dispose();
                }
                WaitForDispose(opener);
                WaitForDispose(owner);
                AssertEntries(root.Path, new string[0], "once both have finished disposing");
                AssertNoneInDefault(name);
            }
        }

        /// <summary>
        /// macOS: a channel with both ends in this process and a folder: the lock folder of the name's scope is made there and holds
        /// exactly the seven lock files, each naming an object; none appears under /var/tmp; and once both ends have finished
        /// disposing, the lock folder is empty and the objects are gone.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
        [SupportedOSPlatform("macos")]
        [DataRow("")]
        [DataRow("Local\\")]
        [DataRow("Global\\")]
        public void Mac_LockFilesUnderDirectory(string scope)
        {
            using (var root = new TestFolder())
            {
                string name = scope + NewName();
                RpcBufferOptions options = RpcEndpoint.InDirectory(root.Path);
                string[] objects;
                var owner = new RpcEndpoint(name, Increment, options);
                RpcEndpoint opener = null;
                try
                {
                    Assert.IsTrue(owner.IsChannelOwner, "The first RpcBuffer on the channel is its owner.");
                    objects = AssertChannelIn(root.Path, name, "the owner's");
                    opener = new RpcEndpoint(name, 1, options);
                    Assert.IsFalse(opener.IsChannelOwner, "The second RpcBuffer on the channel is its opener.");
                    CollectionAssert.AreEqual(objects, AssertChannelIn(root.Path, name, "with the opener too"), "the objects the lock files name");
                    CallsAnsweredBothWays(owner, opener);
                }
                finally
                {
                    opener?.Dispose();
                    owner.Dispose();
                }
                WaitForDispose(opener);
                WaitForDispose(owner);
                AssertEntries(LockFolderOf(root.Path, name), new string[0], "once both have finished disposing");
                foreach (string o in objects)
                    Assert.IsFalse(Files.ObjectExists(o), "the object " + o + " once both have finished disposing");
                AssertNoneInDefault(name);
            }
        }

        /// <summary>
        /// The peer, given the folder, and an end here given it too pair, whichever starts first: one owner, one opener, calls answered
        /// both ways, the channel's files, or on macOS its lock files, in the folder alone; and none left there once both are done.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
        [DataRow("this process")]
        [DataRow("the peer")]
        public void AcrossProcesses_PairInDirectory(string ownerIn)
        {
            using (var root = new TestFolder())
            {
                string name = NewName();
                RpcBufferOptions options = RpcEndpoint.InDirectory(root.Path);
                RpcEndpoint here = null;
                using (var peer = RpcPeerProcess.Start(ownSession: true))
                {
                    peer.Ok("dir " + root.Path);
                    try
                    {
                        if (ownerIn == "this process")
                        {
                            here = new RpcEndpoint(name, Increment, options);
                            Assert.IsTrue(here.IsChannelOwner, "The first RpcBuffer on the channel is its owner.");
                            Assert.AreEqual("opener", peer.Ok("open " + name));
                        }
                        else
                        {
                            Assert.AreEqual("owner", peer.Ok("open " + name));
                            here = new RpcEndpoint(name, Increment, options);
                            Assert.IsFalse(here.IsChannelOwner, "The second RpcBuffer on the channel is its opener.");
                        }
                        AssertChannelIn(root.Path, name, "while the two processes hold the channel");
                        AssertNoneInDefault(name);
                        CallsAnsweredBothWays(here, peer);
                        peer.Ok("close");
                        peer.Exit();
                    }
                    finally
                    {
                        here?.Dispose();
                    }
                }
                WaitForDispose(here);
                AssertEntries(OperatingSystem.IsMacOS() ? LockFolderOf(root.Path, name) : root.Path, new string[0], "once both are done");
                AssertNoneInDefault(name);
            }
        }

        /// <summary>
        /// An end with the folder and an end without it are on two channels, whichever comes first: each is the owner of its own, with
        /// its seven files, or lock files, in its own folder.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
        [DataRow("with the folder first")]
        [DataRow("without it first")]
        public void OneEndWithoutDirectory_TwoChannels(string first)
        {
            using (var root = new TestFolder())
            {
                string name = NewName();
                RpcBufferOptions options = RpcEndpoint.InDirectory(root.Path);
                RpcEndpoint withFolder = null, without = null;
                try
                {
                    if (first == "with the folder first")
                    {
                        withFolder = new RpcEndpoint(name, Increment, options);
                        without = new RpcEndpoint(name, Increment);
                    }
                    else
                    {
                        without = new RpcEndpoint(name, Increment);
                        withFolder = new RpcEndpoint(name, Increment, options);
                    }
                    Assert.IsTrue(withFolder.IsChannelOwner, "The end with the folder owns a channel of its own.");
                    Assert.IsTrue(without.IsChannelOwner, "The end without it owns a channel of its own.");
                    AssertChannelIn(root.Path, name, "the end with the folder");
                    AssertChannelIn(null, name, "the end without it");
                }
                finally
                {
                    withFolder?.Dispose();
                    without?.Dispose();
                }
                WaitForDispose(withFolder);
                WaitForDispose(without);
                AssertEntries(OperatingSystem.IsMacOS() ? LockFolderOf(root.Path, name) : root.Path, new string[0], "once both have finished disposing");
                AssertNoneInDefault(name);
            }
        }

        /// <summary>
        /// The peer, the owner of a channel in the folder, is killed: its files, or lock files, stay there. The next RpcBuffer given
        /// the folder is the owner at its first attempt, made once the killed process has exited, and a new peer opens the channel
        /// and is answered. On macOS the killed owner's objects are gone once the channel is done.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
        public void KilledOwner_NextTakesChannel()
        {
            using (var root = new TestFolder())
            {
                string name = NewName();
                RpcBufferOptions options = RpcEndpoint.InDirectory(root.Path);
                string[] killed;
                using (var peer = RpcPeerProcess.Start(ownSession: true))
                {
                    peer.Ok("dir " + root.Path);
                    Assert.AreEqual("owner", peer.Ok("open " + name));
                    killed = AssertChannelIn(root.Path, name, "the owner peer's");
                    peer.Kill();
                }
                CollectionAssert.AreEqual(killed, AssertChannelIn(root.Path, name, "the killed owner's, which stay until the channel is next used"),
                    "the objects the killed owner's lock files name");

                RpcEndpoint owner = null;
                try
                {
                    owner = new RpcEndpoint(name, Increment, options);
                    Assert.IsTrue(owner.IsChannelOwner, "Once the owner's process has died, the next RpcBuffer on the channel is its owner.");
                    using (var peer = RpcPeerProcess.Start(ownSession: true))
                    {
                        peer.Ok("dir " + root.Path);
                        Assert.AreEqual("opener", peer.Ok("open " + name));
                        AssertChannelIn(root.Path, name, "the new owner's");
                        CallsAnsweredBothWays(owner, peer);
                        peer.Ok("close");
                        peer.Exit();
                    }
                }
                finally
                {
                    owner?.Dispose();
                }
                WaitForDispose(owner);
                AssertEntries(OperatingSystem.IsMacOS() ? LockFolderOf(root.Path, name) : root.Path, new string[0], "once the new owner has finished disposing");
                if (OperatingSystem.IsMacOS())
                    foreach (string o in killed)
                        Assert.IsFalse(Files.ObjectExists(o), "the killed owner's object " + o);
                AssertNoneInDefault(name);
            }
        }

        /// <summary>
        /// A folder that does not exist, or a path that is a regular file, makes each constructor with options throw
        /// DirectoryNotFoundException at once, within 100 ms timed after a first attempt, with a message that names the channel by the
        /// name it was given, not its election file. Nothing is made anywhere: not the folder, nothing beside the file, nothing in
        /// /dev/shm or /var/tmp.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
        [DataRow(RpcBufferOptionsTests.ActionHandler)]
        [DataRow(RpcBufferOptionsTests.AsyncHandler)]
        [DataRow(RpcBufferOptionsTests.ResultHandler)]
        [DataRow(RpcBufferOptionsTests.AsyncResultHandler)]
        [DataRow(RpcBufferOptionsTests.NoHandler)]
        public void Missing_NamesTheChannel(string handler)
        {
            using (var root = new TestFolder())
            {
                string name = NewName();
                foreach (string directory in MissingFolders(root))
                {
                    string what = handler + ", " + directory;
                    RpcBufferOptions options = RpcEndpoint.InDirectory(directory);
                    Action make = () => RpcBufferOptionsTests.WithOptions[handler](name, options, new RpcBufferOptionsTests.Calls()).Dispose();
                    // A first attempt compiles the path, so that the timed one shows whether it waits
                    Assert.ThrowsExactly<DirectoryNotFoundException>(make, what + ": the first attempt");
                    var watch = Stopwatch.StartNew();
                    var e = Assert.ThrowsExactly<DirectoryNotFoundException>(make, what);
                    watch.Stop();
                    Console.WriteLine(what + ": " + watch.ElapsedMilliseconds + " ms: " + e.Message);
                    Assert.AreEqual("The folder '" + directory + "/' for shared memory '" + name + "' does not exist or is not a folder.", e.Message, what);
                    TimeBound.Below(watch.ElapsedMilliseconds, 100, what + ": thrown after " + watch.ElapsedMilliseconds + " ms, not at once");
                    AssertNothingMade(root, name);
                }
            }
        }

        /// <summary>
        /// A folder made after a constructor failed for want of it is used by the next one.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
        public void Missing_ThenMade_NextRpcBufferWorks()
        {
            using (var root = new TestFolder())
            {
                string name = NewName();
                string later = root.Path + "/later";
                RpcBufferOptions options = RpcEndpoint.InDirectory(later);
                Assert.ThrowsExactly<DirectoryNotFoundException>(() => new RpcEndpoint(name, Increment, options).Dispose(), "before the folder is made");
                Directory.CreateDirectory(later);
                RpcEndpoint owner = null;
                try
                {
                    owner = new RpcEndpoint(name, Increment, options);
                    Assert.IsTrue(owner.IsChannelOwner, "The first RpcBuffer on the channel is its owner.");
                    AssertChannelIn(later, name, "once the folder is made");
                }
                finally
                {
                    owner?.Dispose();
                }
                WaitForDispose(owner);
                AssertEntries(OperatingSystem.IsMacOS() ? LockFolderOf(later, name) : later, new string[0], "once the owner has finished disposing");
                AssertNoneInDefault(name);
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

        static void AssertNothingMade(TestFolder root, string name)
        {
            Assert.IsFalse(Directory.Exists(root.Path + "/missing") || File.Exists(root.Path + "/missing"), "the missing folder was made");
            Assert.AreEqual("a regular file", File.ReadAllText(root.Path + "/file"), "the regular file's contents");
            AssertEntries(root.Path, new[] { "file" }, "the test's folder");
            AssertNoneInDefault(name);
        }

        /// <summary>
        /// Checks that the channel <paramref name="name"/>'s seven files are exactly the entries in <paramref name="folder"/> on Linux,
        /// or its seven lock files those in the lock folder of its scope under it on macOS, each naming an object that exists; a null
        /// folder means /dev/shm or /var/tmp, where other entries are left out. Returns the objects on macOS, in
        /// <see cref="ChannelObjects"/>' order, and on Linux none.
        /// </summary>
        static string[] AssertChannelIn(string folder, string name, string what)
        {
            if (OperatingSystem.IsMacOS())
            {
                string lockFolder = LockFolderOf(folder ?? Files.MacFolder, name);
                string[] lockFiles = ChannelObjects.Select(suffix => UnixFiles.LockFileName(name + suffix)).ToArray();
                string[] entries = folder == null ? Entries(lockFolder).Where(e => e.Contains(Token(name), StringComparison.Ordinal)).ToArray() : Entries(lockFolder);
                CollectionAssert.AreEquivalent(lockFiles, entries, what + ": the entries in " + lockFolder + " were " + string.Join(", ", entries));
                var objects = new string[lockFiles.Length];
                for (int i = 0; i < lockFiles.Length; i++)
                {
                    objects[i] = Files.ObjectNamedBy(lockFolder + "/" + lockFiles[i]);
                    Assert.IsTrue(Files.ObjectExists(objects[i]), what + ": the object " + objects[i] + " named in " + lockFolder);
                }
                return objects;
            }
            uint uid = UnixDirectoryTests.LinuxUid();
            string[] files = ChannelObjects.Select(suffix => UnixFiles.FileName(name + suffix, uid)).ToArray();
            string linuxFolder = folder ?? "/dev/shm";
            string[] found = folder == null ? Entries(linuxFolder).Where(e => e.Contains(Token(name), StringComparison.Ordinal)).ToArray() : Entries(linuxFolder);
            CollectionAssert.AreEquivalent(files, found, what + ": the entries in " + linuxFolder + " were " + string.Join(", ", found));
            return new string[0];
        }

        /// <summary>
        /// Checks that nothing in /dev/shm, or in /var/tmp's lock folders, carries <paramref name="name"/>'s random part.
        /// </summary>
        static void AssertNoneInDefault(string name)
        {
            string[] folders = OperatingSystem.IsMacOS()
                ? new[] { Files.MacFolder + ".SharedMemory-uid" + Files.EffectiveUserId().ToString(CultureInfo.InvariantCulture), Files.MacFolder + ".SharedMemory-global" }
                : new[] { "/dev/shm" };
            string[] found = folders.SelectMany(Entries).Where(e => e.Contains(Token(name), StringComparison.Ordinal)).ToArray();
            CollectionAssert.AreEqual(new string[0], found, "entries in " + string.Join(" and ", folders) + " for " + Token(name));
        }

        /// <summary>
        /// The lock folder of <paramref name="name"/>'s scope under <paramref name="root"/>, without its trailing /.
        /// </summary>
        [SupportedOSPlatform("macos")]
        static string LockFolderOf(string root, string name)
        {
            return root.TrimEnd('/') + (name.StartsWith("Global\\", StringComparison.Ordinal)
                ? "/.SharedMemory-global"
                : "/.SharedMemory-uid" + Files.EffectiveUserId().ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// The names in <paramref name="folder"/>, none if it is not a folder.
        /// </summary>
        static string[] Entries(string folder)
        {
            if (!Directory.Exists(folder))
                return new string[0];
            return Directory.GetFileSystemEntries(folder).Select(Path.GetFileName).OrderBy(e => e, StringComparer.Ordinal).ToArray();
        }

        static void AssertEntries(string folder, string[] expected, string what)
        {
            string[] entries = Entries(folder);
            CollectionAssert.AreEquivalent(expected, entries, what + ": the entries in " + folder + " were " + string.Join(", ", entries));
        }

        static void CallsAnsweredBothWays(RpcEndpoint here, RpcPeerProcess peer)
        {
            RpcResponse response = here.RemoteRequest(Payload, 5000);
            Assert.IsTrue(response.Success, "The other process answers a call from this one.");
            CollectionAssert.AreEqual(RpcEndpoint.Add(Payload, 1), response.Data, "The other process answered the call.");
            Assert.AreEqual(PeerProtocol.ToHex(RpcEndpoint.Add(Payload, Increment)), peer.Ok("call " + PeerProtocol.ToHex(Payload)),
                "This process answered the other process's call.");
        }

        /// <summary>
        /// A folder of the test's own, under /dev/shm on Linux and under the temporary folder on macOS, removed with everything in it
        /// when disposed. On macOS a lock file there that nobody removed, one a killed peer left, names an object, which goes first, as
        /// a later create or open would remove it; deleting the file alone would lose the object until the user logs out.
        /// </summary>
        sealed class TestFolder : IDisposable
        {
            public TestFolder()
            {
                string parent = OperatingSystem.IsMacOS() ? System.IO.Path.GetTempPath().TrimEnd('/') : "/dev/shm";
                Path = parent + "/unix-directory-test." + Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(Path);
            }

            /// <summary>
            /// The folder's path, without a trailing /.
            /// </summary>
            public string Path { get; }

            public void Dispose()
            {
                if (!Directory.Exists(Path))
                    return;
                if (OperatingSystem.IsMacOS())
                {
                    foreach (string file in Directory.GetFiles(Path, "*", SearchOption.AllDirectories))
                    {
                        byte[] bytes = File.ReadAllBytes(file);
                        if (bytes.Length > 12 && Encoding.ASCII.GetString(bytes, 0, 4) == "SMLK")
                            Files.RemoveTemporary(file);
                    }
                }
                Directory.Delete(Path, true);
            }
        }
#endif

        static void CallsAnsweredBothWays(RpcEndpoint owner, RpcEndpoint opener)
        {
            RpcResponse response = owner.RemoteRequest(Payload, 5000);
            Assert.IsTrue(response.Success, "The opener answers the owner's call.");
            CollectionAssert.AreEqual(RpcEndpoint.Add(Payload, 1), response.Data, "The opener's answer.");
            response = opener.RemoteRequest(Payload, 5000);
            Assert.IsTrue(response.Success, "The owner answers the opener's call.");
            CollectionAssert.AreEqual(RpcEndpoint.Add(Payload, Increment), response.Data, "The owner's answer.");
        }

        static void WaitForDispose(RpcBuffer rpc)
        {
            if (rpc == null)
                return;
            var watch = Stopwatch.StartNew();
            while (!rpc.DisposeFinished && watch.ElapsedMilliseconds < 5000)
                Thread.Sleep(10);
            Assert.IsTrue(rpc.DisposeFinished, "The RpcBuffer had not finished disposing after 5 s.");
        }

        /// <summary>
        /// A channel name: RpcDirectory and 32 hex digits, the part that <see cref="Token"/> finds in any file of the channel's.
        /// </summary>
        static string NewName()
        {
            return "RpcDirectory" + Guid.NewGuid().ToString("N");
        }

        static string Token(string name)
        {
            return name.Substring(name.IndexOf("RpcDirectory", StringComparison.Ordinal), "RpcDirectory".Length + 32);
        }
    }
}
#endif

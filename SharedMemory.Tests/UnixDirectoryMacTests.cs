#if NET
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;
using static SharedMemoryTests.CreateOrOpenTests;
using static SharedMemoryTests.UnixDirectoryTests;
using Files = SharedMemoryTests.UnixBufferTests.Files;

namespace SharedMemoryTests
{
    /// <summary>
    /// macOS: with <see cref="SharedMemoryOptions.UnixDirectory"/>, the folder replaces /var/tmp as the root of the lock folders.
    /// A buffer's lock files and its events' are in {folder}/.SharedMemory-uid{uid}/ or {folder}/.SharedMemory-global/, made 0700
    /// and 1777 when missing and held to the same rules as under /var/tmp, and nothing goes to /var/tmp; the shm_open objects keep
    /// their random names. Everything a buffer does under /var/tmp it does there, across processes too; a folder that is missing,
    /// or is not a folder, throws at once. Each test makes a folder of its own under the temporary folder,
    /// unix-directory-test.{random}, and removes it with everything in it at the end, even after a failure, each object that a
    /// lock file there names first. The paths are written out here, not taken from the library's backend.
    /// </summary>
    [TestClass]
    [SupportedOSPlatform("macos")]
    public class UnixDirectoryMacTests
    {
        const string VarTmp = "/var/tmp/";
        const UnixFileMode PerUserMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        const UnixFileMode GlobalMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead
            | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute
            | UnixFileMode.StickyBit;
        const UnixFileMode Loose = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

        static readonly byte[] Data = { 0x0A, 0x0B, 0x0C, 0x0D };

        /// <summary>
        /// Each class under a folder: the lock folder of the name's scope is made there, 0700 for a per-user name and 1777 for a
        /// Global\ one, and holds exactly the lock files of the buffer and its events, each naming an object of its own; none
        /// appears under /var/tmp. An opener given the same folder adds none and shares the buffer, and once both are disposed
        /// the lock folder is empty and the objects are gone.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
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
        public void EachClass_LockFilesUnderDirectory(string kind, string scope)
        {
            using (var root = new TestFolder())
            {
                string name = scope + NewName();
                string folder = LockFolderOf(root.Path, name);
                string[] expected = Expected(kind, name);
                string[] objects;
                using (SharedBuffer creator = Make(kind, name, true, OptionsFor(kind, root.Path)))
                {
                    AssertEntries(root.Path, new[] { Path.GetFileName(folder) }, kind + ": the folder's");
                    Assert.AreEqual(scope == "Global\\" ? GlobalMode : PerUserMode, File.GetUnixFileMode(folder), kind + ": the mode of the lock folder made in " + folder);
                    AssertEntries(folder, expected, kind + ": the creator's");
                    objects = ObjectsNamed(folder, expected);
                    AssertNoneInVarTmp(name);
                    using (SharedBuffer opener = Make(kind, name, false, OptionsFor(kind, root.Path)))
                    {
                        AssertEntries(folder, expected, kind + ": with an opener too");
                        AssertShares(creator, opener, kind);
                    }
                }
                AssertEntries(folder, new string[0], kind + ": once both are disposed");
                foreach (string o in objects)
                    Assert.IsFalse(Files.ObjectExists(o), kind + ": the object " + o + " once both are disposed");
                AssertNoneInVarTmp(name);
            }
        }

        /// <summary>
        /// Two instances given the same folder, one without its trailing / and one with it, or through /./, share the buffer.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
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
                string folder = LockFolderOf(root.Path, name);
                using (SharedBuffer creator = Make(kind, name, true, OptionsFor(kind, root.Path)))
                {
                    AssertEntries(folder, Expected(kind, name), kind + ": the creator's");
                    foreach (string same in new[] { root.Path + "/", root.Path + "/./" })
                        using (SharedBuffer opener = Make(kind, name, false, OptionsFor(kind, same)))
                            AssertShares(creator, opener, kind + ": an opener in " + same);
                }
                AssertEntries(folder, new string[0], kind + ": once all are disposed");
                AssertNoneInVarTmp(name);
            }
        }

        /// <summary>
        /// A buffer under one folder is not found from another, nor from /var/tmp, and one under /var/tmp is not found from the
        /// folder: each open throws FileNotFoundException naming the lock file it looked for, and leaves no lock file. A class that
        /// makes its events before its buffer makes the lock folder with them, which stays, empty, as under /var/tmp; the others
        /// make nothing. A create-or-open in another folder creates a buffer of its own.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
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
                using (Make(kind, name, true, OptionsFor(kind, a)))
                {
                    var inB = Assert.ThrowsExactly<FileNotFoundException>(() => Make(kind, name, false, OptionsFor(kind, b)).Dispose(), kind + ": an open in another folder");
                    Assert.AreEqual(LockFolderOf(b, name) + "/" + UnixFiles.LockFileName(name), inB.FileName, kind + ": the lock file the open in another folder looked for");
                    var inVarTmp = Assert.ThrowsExactly<FileNotFoundException>(() => Make(kind, name, false, OptionsFor(kind, null)).Dispose(), kind + ": an open without a folder");
                    Assert.AreEqual(VarTmp + ".SharedMemory-uid" + Uid() + "/" + UnixFiles.LockFileName(name), inVarTmp.FileName, kind + ": the lock file the open without a folder looked for");
                    bool eventsFirst = kind == ReadWrite || kind == IntArray || kind == Locks;
                    AssertEntries(b, eventsFirst ? new[] { Path.GetFileName(LockFolderOf(b, name)) } : new string[0], kind + ": the other folder after the open");
                    AssertEntries(LockFolderOf(b, name), new string[0], kind + ": the other folder's lock folder after the open");
                    AssertNoneInVarTmp(name);

                    if (kind != Locks && kind != Plain)
                    {
                        SharedMemoryOptions createOrOpen = OptionsFor(kind, b);
                        createOrOpen.OpenMode = SharedMemoryOpenMode.CreateOrOpen;
                        using (SharedBuffer other = Make(kind, name, true, createOrOpen))
                        {
                            Assert.IsTrue(other.CreatedSharedMemory, kind + ": the create-or-open in another folder created");
                            AssertEntries(LockFolderOf(b, name), Expected(kind, name), kind + ": the other folder's own buffer");
                        }
                    }
                }

                using (Make(kind, name, true, OptionsFor(kind, null)))
                {
                    var inA = Assert.ThrowsExactly<FileNotFoundException>(() => Make(kind, name, false, OptionsFor(kind, a)).Dispose(), kind + ": an open in a folder of a buffer under /var/tmp");
                    Assert.AreEqual(LockFolderOf(a, name) + "/" + UnixFiles.LockFileName(name), inA.FileName, kind + ": the lock file the open in the folder looked for");
                }
                AssertEntries(LockFolderOf(a, name), new string[0], kind + ": the first folder at the end");
                AssertEntries(LockFolderOf(b, name), new string[0], kind + ": the other folder at the end");
                AssertNoneInVarTmp(name);
            }
        }

        /// <summary>
        /// /var/tmp given as the folder, with or without its trailing /, is today's root: such a buffer shares with one made
        /// without a folder, both ways.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
        [DataRow("/var/tmp", ReadWrite)]
        [DataRow("/var/tmp/", ReadWrite)]
        [DataRow("/var/tmp", Ring)]
        [DataRow("/var/tmp/", Ring)]
        public void VarTmpGiven_IsDefault(string directory, string kind)
        {
            string name = NewName();
            using (SharedBuffer creator = Make(kind, name, true, OptionsFor(kind, directory)))
            using (SharedBuffer opener = Make(kind, name, false, null))
                AssertShares(creator, opener, kind + ": a creator given " + directory + ", an opener without a folder");
            using (SharedBuffer creator = Make(kind, name, true, null))
            using (SharedBuffer opener = Make(kind, name, false, OptionsFor(kind, directory)))
                AssertShares(creator, opener, kind + ": a creator without a folder, an opener given " + directory);
            AssertNoneInVarTmp(name);
        }

        /// <summary>
        /// A lock folder under the folder that may not be used is refused by a create and by an open, as under /var/tmp, with
        /// UnauthorizedAccessException naming it and the reason, and is left alone: a per-user one of mode 0755, a symbolic link,
        /// or a file in its place.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
        [DataRow("per-user, mode 0755")]
        [DataRow("per-user, a symbolic link")]
        [DataRow("per-user, a file")]
        [DataRow("global, a symbolic link")]
        [DataRow("global, a file")]
        public void FolderRules_ApplyUnderDirectory(string row)
        {
            using (var root = new TestFolder())
            {
                string name = (row.StartsWith("global", StringComparison.Ordinal) ? "Global\\" : "") + NewName();
                string folder = LockFolderOf(root.Path, name);
                string aside = root.Make("aside");
                string reason;
                if (row.EndsWith("mode 0755", StringComparison.Ordinal))
                {
                    Directory.CreateDirectory(folder);
                    File.SetUnixFileMode(folder, Loose);
                    reason = "its mode is 0755, not 0700";
                }
                else if (row.EndsWith("a symbolic link", StringComparison.Ordinal))
                {
                    File.CreateSymbolicLink(folder, aside);
                    reason = "it is a symbolic link";
                }
                else
                {
                    File.WriteAllText(folder, "a regular file");
                    reason = "it is not a folder";
                }
                string message = "SharedMemory will not use " + folder + " for '" + name + "': " + reason + ".";

                var create = Assert.ThrowsExactly<UnauthorizedAccessException>(() => Make(Plain, name, true, OptionsFor(Plain, root.Path)).Dispose(), row + ": the create");
                Assert.AreEqual(message, create.Message, row + ": the create's message");
                var open = Assert.ThrowsExactly<UnauthorizedAccessException>(() => Make(Plain, name, false, OptionsFor(Plain, root.Path)).Dispose(), row + ": the open");
                Assert.AreEqual(message, open.Message, row + ": the open's message");

                if (row.EndsWith("mode 0755", StringComparison.Ordinal))
                {
                    Assert.AreEqual(Loose, File.GetUnixFileMode(folder), row + ": the folder's mode");
                    AssertEntries(folder, new string[0], row + ": the refused folder");
                }
                else if (row.EndsWith("a symbolic link", StringComparison.Ordinal))
                    Assert.AreEqual(aside, new FileInfo(folder).LinkTarget, row + ": the link's target");
                else
                    Assert.AreEqual("a regular file", File.ReadAllText(folder), row + ": the file's contents");
                AssertEntries(aside, new string[0], row + ": the folder beside it");
                AssertEntries(root.Path, new[] { "aside", Path.GetFileName(folder) }, row + ": the folder");
                AssertNoneInVarTmp(name);
            }
        }

        /// <summary>
        /// A global lock folder of this user's under the folder, left at another mode as a process killed between its mkdir and
        /// its chmod leaves it, is given 1777 again by the next open or create, which goes ahead at once, as under /var/tmp.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
        public void FolderRules_GlobalOfThisUser_IsGiven1777Again()
        {
            using (var root = new TestFolder())
            {
                string name = "Global\\" + NewName();
                string folder = LockFolderOf(root.Path, name);
                Directory.CreateDirectory(folder);
                var watch = Stopwatch.StartNew();
                File.SetUnixFileMode(folder, Loose);
                Assert.ThrowsExactly<FileNotFoundException>(() => Make(Plain, name, false, OptionsFor(Plain, root.Path)).Dispose(), "the open");
                Assert.AreEqual(GlobalMode, File.GetUnixFileMode(folder), "after an open");

                File.SetUnixFileMode(folder, Loose);
                using (Make(Plain, name, true, OptionsFor(Plain, root.Path)))
                {
                    Assert.AreEqual(GlobalMode, File.GetUnixFileMode(folder), "after a create");
                    AssertEntries(folder, Expected(Plain, name), "the create's lock file");
                }
                Assert.IsTrue(watch.ElapsedMilliseconds < 1000, "took " + watch.ElapsedMilliseconds + " ms; this user's folder needs no wait");
                AssertEntries(folder, new string[0], "at the end");
                AssertNoneInVarTmp(name);
            }
        }

        /// <summary>
        /// A lock folder is given its mode without following links. Under a folder that other users can write and that is not
        /// sticky, another user can rename the lock folder between the mkdir that made it, or the lstat that found a global one of
        /// this user's at another mode, and the setting of its mode, and put something in its place: a link to a file or folder of
        /// this user's, or a file (as a hard link to one of this user's would be). What is there keeps its mode and is left alone,
        /// and the create is refused, as FolderRules_ApplyUnderDirectory's are. The library's hook between the two calls puts it there.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
        [DataRow("per-user, made", "a link to a file")]
        [DataRow("per-user, made", "a link to a folder")]
        [DataRow("per-user, made", "a file")]
        [DataRow("global, made", "a link to a file")]
        [DataRow("global, made", "a link to a folder")]
        [DataRow("global, made", "a file")]
        [DataRow("global, given 1777 again", "a link to a file")]
        [DataRow("global, given 1777 again", "a link to a folder")]
        [DataRow("global, given 1777 again", "a file")]
        public void FolderRules_ReplacedBeforeItsMode_RefusedAndLeftAlone(string lockFolder, string replacement)
        {
            const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            string what = lockFolder + ", " + replacement;
            using (var root = new TestFolder())
            {
                string name = (lockFolder.StartsWith("global", StringComparison.Ordinal) ? "Global\\" : "") + NewName();
                string folder = LockFolderOf(root.Path, name);
                string file = root.Path + "/file", aside = root.Make("aside");
                File.WriteAllText(file, "a file of the test's");
                File.SetUnixFileMode(file, Private);
                File.SetUnixFileMode(aside, Loose);
                if (lockFolder == "global, given 1777 again")
                {
                    Directory.CreateDirectory(folder);
                    File.SetUnixFileMode(folder, Loose);
                }

                int calls = 0;
                UnixFiles.SettingLockFolderMode = path =>
                {
                    if (path != folder)
                        return;
                    calls++;
                    Directory.Delete(path);
                    if (replacement == "a link to a file")
                        File.CreateSymbolicLink(path, file);
                    else if (replacement == "a link to a folder")
                        Directory.CreateSymbolicLink(path, aside);
                    else
                    {
                        File.WriteAllText(path, "a file in its place");
                        File.SetUnixFileMode(path, Private);
                    }
                };
                try
                {
                    var e = Assert.ThrowsExactly<UnauthorizedAccessException>(() => Make(Plain, name, true, OptionsFor(Plain, root.Path)).Dispose(), what + ": the create");
                    UnixFiles.SettingLockFolderMode = null;
                    Console.WriteLine(what + ": " + e.Message);

                    Assert.AreEqual(1, calls, what + ": the hook's calls for the lock folder");
                    string reason = replacement == "a file" ? "it is not a folder" : "it is a symbolic link";
                    Assert.AreEqual("SharedMemory will not use " + folder + " for '" + name + "': " + reason + ".", e.Message, what + ": the create's message");
                    Assert.AreEqual(Private, File.GetUnixFileMode(file), what + ": the mode of the test's file");
                    Assert.AreEqual(Loose, File.GetUnixFileMode(aside), what + ": the mode of the test's folder");
                    Assert.AreEqual("a file of the test's", File.ReadAllText(file), what + ": the test's file's contents");
                    if (replacement == "a file")
                    {
                        Assert.AreEqual(Private, File.GetUnixFileMode(folder), what + ": the mode of the file in the lock folder's place");
                        Assert.AreEqual("a file in its place", File.ReadAllText(folder), what + ": its contents");
                    }
                    else
                        Assert.AreEqual(replacement == "a link to a file" ? file : aside, new FileInfo(folder).LinkTarget, what + ": the link's target");
                    AssertEntries(aside, new string[0], what + ": the test's folder");
                    AssertEntries(root.Path, new[] { "aside", "file", Path.GetFileName(folder) }, what + ": the folder");
                    AssertNoneInVarTmp(name);
                }
                finally
                {
                    UnixFiles.SettingLockFolderMode = null;
                    // What the hook put in the lock folder's place goes first: a link to the test's file would dangle once the clean-up
                    // had deleted the file, and the clean-up would fail on it
                    if (File.Exists(folder) || new FileInfo(folder).LinkTarget != null)
                        File.Delete(folder);
                }
            }
        }

        /// <summary>
        /// A folder that does not exist, or a path that is a regular file, throws DirectoryNotFoundException naming the folder and
        /// the name, from a create, an open, an open with an OpenTimeout of 5 s and a create-or-open, at once: within 100 ms, timed
        /// after a first attempt has compiled the path. Nothing is made anywhere: not the folder, no lock folder or lock file beside
        /// the file, nothing under /var/tmp. Missing_NamesTheBuffer checks the name the message gives.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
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
        [OSCondition(OperatingSystems.OSX)]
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
        /// TryGetInfo with a folder that does not exist, or a path that is a regular file, throws DirectoryNotFoundException at
        /// once, naming it, and makes nothing.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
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
        [OSCondition(OperatingSystems.OSX)]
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
                    AssertEntries(LockFolderOf(later, name), Expected(kind, name), kind + ": the folder made later");
                }
                AssertEntries(LockFolderOf(later, name), new string[0], kind + ": at the end");
                AssertNoneInVarTmp(name);
            }
        }

        /// <summary>
        /// Across processes, with the peer given the folder: a buffer the peer creates there is opened here and reads what the
        /// peer wrote, and one created here is opened by the peer, which reads what this process wrote.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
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
                AssertEntries(LockFolderOf(root.Path, name), Expected(kind, name), kind + ": the peer's buffer");
                AssertNoneInVarTmp(name);
                peer.Ok("write " + PeerProtocol.ToHex(Data));
                using (SharedBuffer opener = Make(kind, name, false, OptionsFor(kind, root.Path)))
                    CollectionAssert.AreEqual(Data, Get(opener, Data.Length), kind + ": what the peer wrote, read here");
                peer.Ok("close");
                AssertEntries(LockFolderOf(root.Path, name), new string[0], kind + ": once the peer and this process have closed it");

                string mine = NewName();
                using (SharedBuffer creator = Make(kind, mine, true, OptionsFor(kind, root.Path)))
                {
                    Put(creator, Data);
                    peer.Ok("open " + PeerKind(kind) + " " + mine);
                    Assert.AreEqual(PeerProtocol.ToHex(Data), peer.Ok("read " + Data.Length), kind + ": what this process wrote, read by the peer");
                    peer.Ok("close");
                }
                AssertEntries(LockFolderOf(root.Path, name), new string[0], kind + ": at the end");
                AssertNoneInVarTmp(mine);
            }
        }

        /// <summary>
        /// Across processes under the folder: a ring's reader here, waiting on an empty ring, is woken by the peer's write, well
        /// before its timeout.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
        public void AcrossProcesses_RingReaderWokenByWriter()
        {
            using (var root = new TestFolder())
            using (var peer = PeerProcess.Start())
            {
                peer.Ok("dir " + root.Path);
                string name = NewName();
                using (var ring = (CircularBuffer)Make(Ring, name, true, OptionsFor(Ring, root.Path)))
                {
                    AssertEntries(LockFolderOf(root.Path, name), Expected(Ring, name), "the ring's lock files");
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
                AssertEntries(LockFolderOf(root.Path, name), new string[0], "at the end");
                AssertNoneInVarTmp(name);
            }
        }

        /// <summary>
        /// Across processes under the folder: a ring's writer here, waiting on a full ring, is woken by the peer's read, well
        /// before its timeout.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
        public void AcrossProcesses_RingWriterWokenByReader()
        {
            using (var root = new TestFolder())
            using (var peer = PeerProcess.Start())
            {
                peer.Ok("dir " + root.Path);
                string name = NewName();
                using (var ring = (CircularBuffer)Make(Ring, name, true, OptionsFor(Ring, root.Path)))
                {
                    AssertEntries(LockFolderOf(root.Path, name), Expected(Ring, name), "the ring's lock files");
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
                AssertEntries(LockFolderOf(root.Path, name), new string[0], "at the end");
                AssertNoneInVarTmp(name);
            }
        }

        /// <summary>
        /// A peer killed holding a buffer under the folder leaves its lock files there, each naming its object, and the next
        /// create of the name replaces them: a new buffer, created, of zeros, under the same lock file names, naming new objects,
        /// the killed peer's objects removed.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
        [DataRow(ReadWrite)]
        [DataRow(Ring)]
        [DataRow(Plain)]
        public void Abandoned_CreateReplacesItsLockFiles(string kind)
        {
            using (var root = new TestFolder())
            {
                string name = KilledPeersBuffer(kind, root.Path);
                string folder = LockFolderOf(root.Path, name);
                string[] expected = Expected(kind, name);
                string[] killed = ObjectsNamed(folder, expected);
                using (SharedBuffer created = Make(kind, name, true, OptionsFor(kind, root.Path)))
                {
                    Assert.IsTrue(created.CreatedSharedMemory, kind + ": CreatedSharedMemory of the create over the abandoned lock files");
                    if (kind != Ring)
                        CollectionAssert.AreEqual(new byte[Data.Length], Get(created, Data.Length), kind + ": the new buffer's first bytes");
                    AssertEntries(folder, expected, kind + ": the new buffer's");
                    string[] now = ObjectsNamed(folder, expected);
                    CollectionAssert.AreEqual(new string[0], now.Intersect(killed).ToArray(), kind + ": the new lock files name the killed peer's objects");
                    foreach (string o in killed)
                        Assert.IsFalse(Files.ObjectExists(o), kind + ": the killed peer's object " + o);
                }
                AssertEntries(folder, new string[0], kind + ": once the new buffer is disposed");
                AssertNoneInVarTmp(name);
            }
        }

        /// <summary>
        /// A peer killed holding a buffer under the folder leaves its lock files there, and the next open of the name removes
        /// the buffer's lock file and its object, and throws FileNotFoundException naming the lock file. A ring's events are made
        /// only once its buffer is open, so a failed open of a ring leaves the killed peer's two event lock files and their
        /// objects, as it does under /var/tmp; the other classes make their events first, replacing the killed peer's, and remove
        /// them as the constructor fails.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
        [DataRow(ReadWrite)]
        [DataRow(Ring)]
        [DataRow(Plain)]
        public void Abandoned_OpenRemovesItsLockFiles(string kind)
        {
            using (var root = new TestFolder())
            {
                string name = KilledPeersBuffer(kind, root.Path);
                string folder = LockFolderOf(root.Path, name);
                string[] expected = Expected(kind, name);
                string[] killed = ObjectsNamed(folder, expected);
                var e = Assert.ThrowsExactly<FileNotFoundException>(() => Make(kind, name, false, OptionsFor(kind, root.Path)).Dispose(), kind);
                Assert.AreEqual(folder + "/" + UnixFiles.LockFileName(name), e.FileName, kind + ": the lock file the open looked for");
                AssertEntries(folder, kind == Ring ? expected.Skip(1).ToArray() : new string[0], kind + ": after the open");
                Assert.IsFalse(Files.ObjectExists(killed[0]), kind + ": the killed peer's buffer object " + killed[0]);
                for (int i = 1; i < killed.Length; i++)
                    Assert.AreEqual(kind == Ring, Files.ObjectExists(killed[i]), kind + ": whether the killed peer's event object " + killed[i] + " is still there");
                AssertNoneInVarTmp(name);
            }
        }

        /// <summary>
        /// Each message that names a lock file or a lock folder names the one under the folder: a name in use, an open of a name
        /// that does not exist or whose lock file was abandoned, a lock file or a lock folder refused, a file that is not a lock
        /// file, and a lock file of another format version.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
        [DataRow("in use")]
        [DataRow("not found")]
        [DataRow("abandoned")]
        [DataRow("refused file")]
        [DataRow("refused folder")]
        [DataRow("not a lock file")]
        [DataRow("other version")]
        public void Messages_NameTheDirectory(string row)
        {
            using (var root = new TestFolder())
            {
                string name = NewName();
                string folder = LockFolderOf(root.Path, name);
                string path = folder + "/" + UnixFiles.LockFileName(name);
                SharedMemoryOptions options = OptionsFor(Plain, root.Path);
                Func<SharedBuffer> open = () => Make(Plain, name, false, options);
                Exception e;
                switch (row)
                {
                    case "in use":
                        using (Make(Plain, name, true, options))
                            e = Assert.ThrowsExactly<IOException>(() => Make(Plain, name, true, options).Dispose());
                        Assert.AreEqual("The shared memory name '" + name + "' is already in use (" + path + ").", e.Message, row);
                        break;
                    case "not found":
                    case "abandoned":
                        if (row == "abandoned")
                            Assert.AreEqual(name, KilledPeersBuffer(Plain, root.Path, name));
                        e = Assert.ThrowsExactly<FileNotFoundException>(() => open().Dispose());
                        Assert.AreEqual("No shared memory named '" + name + "' exists (" + path + ").", e.Message, row);
                        Assert.AreEqual(path, ((FileNotFoundException)e).FileName, row + ": FileName");
                        break;
                    case "refused file":
                        Plant(root, path, Files.LockFile(Files.NewObjectName()), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupWrite);
                        e = Assert.ThrowsExactly<UnauthorizedAccessException>(() => open().Dispose());
                        Assert.AreEqual("SharedMemory will not use " + path + " for '" + name + "': group or others can write to it (mode 0620).", e.Message, row);
                        File.Delete(path);
                        break;
                    case "refused folder":
                        Directory.CreateDirectory(folder);
                        File.SetUnixFileMode(folder, Loose);
                        e = Assert.ThrowsExactly<UnauthorizedAccessException>(() => open().Dispose());
                        Assert.AreEqual("SharedMemory will not use " + folder + " for '" + name + "': its mode is 0755, not 0700.", e.Message, row);
                        File.SetUnixFileMode(folder, PerUserMode);
                        break;
                    case "not a lock file":
                        Plant(root, path, new byte[0], UnixFileMode.UserRead | UnixFileMode.UserWrite);
                        e = Assert.ThrowsExactly<IOException>(() => open().Dispose());
                        Assert.AreEqual("SharedMemory cannot use " + path + " for '" + name + "': it is not a SharedMemory lock file.", e.Message, row);
                        File.Delete(path);
                        break;
                    default:
                        Plant(root, path, Files.LockFile(Files.NewObjectName(), 2), UnixFileMode.UserRead | UnixFileMode.UserWrite);
                        e = Assert.ThrowsExactly<IOException>(() => open().Dispose());
                        Assert.AreEqual("The lock file " + path + " for '" + name + "' has format version 2; this SharedMemory reads version 1.", e.Message, row);
                        File.Delete(path);
                        break;
                }
                Console.WriteLine(row + ": " + e.GetType().Name + ": " + e.Message);
                StringAssert.DoesNotMatch(e.Message, new Regex("/var/tmp/\\.SharedMemory"), row + ": a /var/tmp path in the message");
                AssertEntries(folder, new string[0], row + ": the lock folder at the end");
                AssertNoneInVarTmp(name);
            }
        }

        /// <summary>
        /// A folder given through a symbolic link is followed: the lock folders are made in the link's target, and an instance
        /// given the target itself shares the buffer.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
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
                    AssertEntries(target, new[] { Path.GetFileName(LockFolderOf(target, name)) }, "the link's target");
                    AssertEntries(LockFolderOf(target, name), Expected(ReadWrite, name), "the lock folder in the link's target");
                    using (SharedBuffer opener = Make(ReadWrite, name, false, OptionsFor(ReadWrite, target)))
                        AssertShares(creator, opener, "a creator given the link, an opener given its target");
                }
                AssertEntries(LockFolderOf(target, name), new string[0], "the lock folder in the link's target at the end");
                Assert.IsTrue(new FileInfo(link).LinkTarget != null, "the link is still a link");
                AssertNoneInVarTmp(name);
            }
        }

        /// <summary>
        /// TryGetInfo with options finds a buffer under the folder and reads what the overload without options reads of a twin
        /// under /var/tmp; the overload without options does not find it, nor does the one with options find the twin.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.OSX)]
        [DataRow(ReadWrite)]
        [DataRow(Ring)]
        public void TryGetInfo_InDirectoryOnly(string kind)
        {
            using (var root = new TestFolder())
            {
                string name = NewName(), twin = NewName();
                var options = new SharedMemoryOptions { UnixDirectory = root.Path };
                using (Make(kind, name, true, OptionsFor(kind, root.Path)))
                using (Make(kind, twin, true, null))
                {
                    AssertEntries(LockFolderOf(root.Path, name), Expected(kind, name), kind + ": the buffer's lock files");
                    SharedBufferInfo inFolder, inVarTmp, without, twinInFolder;
                    Assert.IsTrue(SharedBuffer.TryGetInfo(name, options, out inFolder), kind + ": under the folder");
                    Assert.IsTrue(SharedBuffer.TryGetInfo(twin, out inVarTmp), kind + ": its twin under /var/tmp");
                    Assert.AreEqual(name, inFolder.Name, kind + ": Name");
                    Assert.AreEqual(Text(inVarTmp), Text(inFolder), kind + ": the info, against the twin's under /var/tmp");
                    Assert.IsFalse(SharedBuffer.TryGetInfo(name, out without), kind + ": the overload without options, which looks under /var/tmp");
                    Assert.IsFalse(SharedBuffer.TryGetInfo(twin, options, out twinInFolder), kind + ": the twin, looked for under the folder");
                }
                AssertEntries(LockFolderOf(root.Path, name), new string[0], kind + ": at the end");
                AssertNoneInVarTmp(name);
            }
        }

        static string Text(SharedBufferInfo info)
        {
            return "Kind=" + info.Kind + " LayoutVersion=" + info.LayoutVersion + " IsSupported=" + info.IsSupported + " IsReady=" + info.IsReady +
                " ShuttingDown=" + info.ShuttingDown + " BufferSize=" + info.BufferSize + " NodeCount=" + info.NodeCount + " NodeBufferSize=" + info.NodeBufferSize;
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
            AssertNoneInVarTmp(name);
        }

        /// <summary>
        /// Writes <paramref name="contents"/> at <paramref name="path"/>, in the per-user lock folder under the test's folder,
        /// which a create and dispose of another name makes first, and gives it <paramref name="mode"/>.
        /// </summary>
        static void Plant(TestFolder root, string path, byte[] contents, UnixFileMode mode)
        {
            Make(Plain, NewName(), true, OptionsFor(Plain, root.Path)).Dispose();
            File.WriteAllBytes(path, contents);
            File.SetUnixFileMode(path, mode);
        }

        /// <summary>
        /// A peer, given the folder, creates a buffer of <paramref name="kind"/> there, writes to it and is killed holding it.
        /// Its lock files stay, each naming its object. Returns the buffer's name.
        /// </summary>
        static string KilledPeersBuffer(string kind, string root, string name = null)
        {
            name = name ?? NewName();
            using (var peer = PeerProcess.Start())
            {
                peer.Ok("dir " + root);
                peer.Ok("create " + PeerCreate(kind, name));
                peer.Ok("write " + PeerProtocol.ToHex(Data));
                peer.Kill();
            }
            AssertEntries(LockFolderOf(root, name), Expected(kind, name), kind + ": the killed peer's lock files, which stay until the name is next used");
            AssertNoneInVarTmp(name);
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
        /// The arguments of the peer's create command for a buffer of <paramref name="kind"/>, the sizes of the buffers made here.
        /// </summary>
        static string PeerCreate(string kind, string name)
        {
            string sizes = kind == Ring ? NodeCount + " " + NodeSize : kind == IntArray ? (Size / sizeof(int)).ToString(CultureInfo.InvariantCulture) : Size.ToString(CultureInfo.InvariantCulture);
            return PeerKind(kind) + " " + name + " " + sizes;
        }

        static uint Uid()
        {
            return Files.EffectiveUserId();
        }

        /// <summary>
        /// The lock folder of <paramref name="name"/>'s scope under <paramref name="root"/>, without its trailing /.
        /// </summary>
        static string LockFolderOf(string root, string name)
        {
            return root.TrimEnd('/') + (name.StartsWith("Global\\", StringComparison.Ordinal)
                ? "/.SharedMemory-global"
                : "/.SharedMemory-uid" + Uid().ToString(CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// The lock file names of a buffer of <paramref name="kind"/> and its events, the buffer's first.
        /// </summary>
        static string[] Expected(string kind, string name)
        {
            return ObjectNames(kind, name).Select(UnixFiles.LockFileName).ToArray();
        }

        /// <summary>
        /// The objects the lock files <paramref name="lockFiles"/> in <paramref name="folder"/> name, in that order, each checked
        /// to be there.
        /// </summary>
        static string[] ObjectsNamed(string folder, string[] lockFiles)
        {
            string[] objects = lockFiles.Select(f => Files.ObjectNamedBy(folder + "/" + f)).ToArray();
            foreach (string o in objects)
            {
                StringAssert.Matches(o, new Regex("^/SM[A-Z2-7]{26}$"), "an object's name");
                Assert.IsTrue(Files.ObjectExists(o), "the object " + o + " named in " + folder);
            }
            return objects;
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

        /// <summary>
        /// Checks that no entry in /var/tmp's lock folders carries <paramref name="name"/>'s random part.
        /// </summary>
        static void AssertNoneInVarTmp(string name)
        {
            string token = name.Substring(name.IndexOf("UnixDirectory", StringComparison.Ordinal), "UnixDirectory".Length + 32);
            string[] found = new[] { VarTmp + ".SharedMemory-uid" + Uid().ToString(CultureInfo.InvariantCulture), VarTmp + ".SharedMemory-global" }
                .SelectMany(Entries).Where(e => e.Contains(token, StringComparison.Ordinal)).ToArray();
            CollectionAssert.AreEqual(new string[0], found, "entries in /var/tmp's lock folders for " + token);
        }

        /// <summary>
        /// A folder of the test's own under the temporary folder, removed with everything in it when disposed. A lock file there
        /// that nobody removed, one a killed peer left, names an object, which goes first, as a later create or open would remove
        /// it; deleting the file alone would lose the object until the user logs out.
        /// </summary>
        sealed class TestFolder : IDisposable
        {
            public TestFolder()
            {
                Path = System.IO.Path.GetTempPath().TrimEnd('/') + "/unix-directory-test." + Guid.NewGuid().ToString("N");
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
                if (!Directory.Exists(Path))
                    return;
                foreach (string file in Directory.GetFiles(Path, "*", SearchOption.AllDirectories))
                {
                    if (!File.Exists(file))
                        continue;
                    byte[] bytes = File.ReadAllBytes(file);
                    if (bytes.Length > 12 && Encoding.ASCII.GetString(bytes, 0, 4) == "SMLK")
                        Files.RemoveTemporary(file);
                    else
                        File.Delete(file);
                }
                Directory.Delete(Path, true);
            }
        }
    }
}
#endif

#if LIBRARY_PRETOUCH
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// <see cref="SharedMemoryOptions.PreTouchPages"/>: a constructor given it uses every page of its buffer before it returns,
    /// whether it creates the buffer or opens it, and changes no byte in doing so, even while another thread writes. The page
    /// fault tests show that the pages are then there: the process's first write to each takes no fault.
    /// </summary>
    [TestClass]
    public unsafe class PreTouchTests
    {
        const int PageSize = 4096;
        const int Pages = 16;
        const int Large = 64 << 20;

        static SharedMemoryOptions Touching()
        {
            return new SharedMemoryOptions { PreTouchPages = true };
        }

        #region Reading a view, and counting page faults

        /// <summary>
        /// Every byte of the view <paramref name="buffer"/> mapped, the shared header included.
        /// </summary>
        static byte[] View(SharedBuffer buffer)
        {
            object pointer = typeof(SharedBuffer).GetField("ViewPtr", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(buffer);
            var bytes = new byte[buffer.SharedMemorySize];
            Marshal.Copy(new IntPtr(Pointer.Unbox(pointer)), bytes, 0, bytes.Length);
            return bytes;
        }

        static void Same(byte[] expected, byte[] actual, string what)
        {
            Assert.AreEqual(expected.Length, actual.Length, what + ": length");
            for (int i = 0; i < expected.Length; i++)
            {
                if (expected[i] != actual[i])
                    Assert.Fail(what + ": byte " + i + " is " + actual[i].ToString("X2") + ", expected " + expected[i].ToString("X2"));
            }
        }

        /// <summary>
        /// Bytes with a different value in the first four of every 4,096, and no run of zeros.
        /// </summary>
        static byte[] Pattern(int length)
        {
            var bytes = new byte[length];
            for (int i = 0; i < length; i++)
                bytes[i] = (byte)(1 + (i * 31 + i / 251) % 255);
            return bytes;
        }

        /// <summary>
        /// The page faults this process has taken so far: all of them on Windows, and elsewhere the ones that needed no read
        /// from disk, which a first use of a page of shared memory is.
        /// </summary>
        static long PageFaults()
        {
#if NET
            if (OperatingSystem.IsLinux())
            {
                // The tenth field of /proc/self/stat, counted after the command in brackets, which may hold spaces
                string stat = File.ReadAllText("/proc/self/stat");
                string[] fields = stat.Substring(stat.LastIndexOf(')') + 2).Split(' ');
                return long.Parse(fields[7]);
            }
            if (OperatingSystem.IsMacOS())
            {
                var usage = new ResourceUsage();
                Assert.AreEqual(0, getrusage(0, ref usage), "getrusage");
                return usage.MinorFaults;
            }
#endif
            var counters = new ProcessMemoryCounters { Size = (uint)sizeof(ProcessMemoryCounters) };
            Assert.IsTrue(K32GetProcessMemoryInfo(Process.GetCurrentProcess().Handle, ref counters, counters.Size), "GetProcessMemoryInfo");
            return counters.PageFaultCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct ProcessMemoryCounters
        {
            public uint Size;
            public uint PageFaultCount;
            public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage;
        }

        [DllImport("kernel32.dll")]
        static extern bool K32GetProcessMemoryInfo(IntPtr process, ref ProcessMemoryCounters counters, uint size);

#if NET
        // macOS's struct rusage: two 16-byte times, then 14 longs, of which the fifth counts the faults that needed no disk read
        [StructLayout(LayoutKind.Sequential)]
        struct ResourceUsage
        {
            public long UserSeconds, UserMicroseconds, SystemSeconds, SystemMicroseconds;
            public long MaxResidentSize, SharedTextSize, UnsharedDataSize, UnsharedStackSize;
            public long MinorFaults, MajorFaults, Swaps, BlocksIn, BlocksOut, MessagesSent, MessagesReceived, Signals, VoluntarySwitches, InvoluntarySwitches;
        }

        [DllImport("libc")]
        static extern int getrusage(int who, ref ResourceUsage usage);
#endif

        /// <summary>
        /// The page faults this process takes writing one byte to every page of <paramref name="buffer"/>, which is
        /// <see cref="Large"/> bytes long.
        /// </summary>
        static long FaultsWritingEveryPage(BufferReadWrite buffer)
        {
            int pageSize = Environment.SystemPageSize;
            long before = PageFaults();
            buffer.Write(pointer =>
            {
                byte* first = (byte*)pointer;
                for (long offset = 0; offset < Large; offset += pageSize)
                    first[offset] = 1;
            });
            return PageFaults() - before;
        }

        static void FewFaults(long faults)
        {
            int pages = Large / Environment.SystemPageSize;
            Assert.IsTrue(faults < pages / 10, "Writing to each of " + pages + " pages took " + faults + " page faults after a pre-touch; fewer than a tenth of the pages should fault.");
        }

        static void ManyFaults(long faults)
        {
            int pages = Large / Environment.SystemPageSize;
            Assert.IsTrue(faults > pages / 2, "Writing to each of " + pages + " pages took " + faults + " page faults without a pre-touch; more than half the pages should fault, or the test shows nothing.");
        }

        #endregion

        [TestMethod]
        public void Default_IsFalse()
        {
            Assert.IsFalse(new SharedMemoryOptions().PreTouchPages);
            Assert.IsFalse(new CircularBufferOptions().PreTouchPages);

            var ring = new CircularBufferOptions { PreTouchPages = true };
            Assert.IsTrue(ring.PreTouchPages);
        }

        [TestMethod]
        [DataRow("BufferReadWrite")]
        [DataRow("SharedArray")]
        [DataRow("CircularBuffer")]
        public void Create_WithPreTouch_BufferReadsAsWithoutIt_AndWorks(string kind)
        {
            using (SharedBuffer touched = Create(kind, Guid.NewGuid().ToString(), true))
            using (SharedBuffer plain = Create(kind, Guid.NewGuid().ToString(), false))
            {
                byte[] view = View(touched);
                Same(View(plain), view, kind + " created with PreTouchPages, against one created without");
                if (kind != "CircularBuffer")
                {
                    // Nothing but the shared header is written at create
                    for (int i = 16; i < view.Length; i++)
                    {
                        if (view[i] != 0)
                            Assert.Fail(kind + ": byte " + i + " of a new buffer is " + view[i].ToString("X2"));
                    }
                }

                SharedBufferInfo info;
                Assert.IsTrue(SharedBuffer.TryGetInfo(touched.Name, out info));
                Assert.IsTrue(info.IsReady, "ready");
                Assert.AreEqual(touched.BufferSize, info.BufferSize);

                RoundTrip(touched);
            }
        }

        static SharedBuffer Create(string kind, string name, bool preTouch)
        {
            switch (kind)
            {
                case "BufferReadWrite":
                    return new BufferReadWrite(name, Pages * PageSize, new SharedMemoryOptions { PreTouchPages = preTouch });
                case "SharedArray":
                    return new SharedArray<int>(name, Pages * PageSize / sizeof(int), new SharedMemoryOptions { PreTouchPages = preTouch });
                default:
                    return new CircularBuffer(name, 8, 2 * PageSize, new CircularBufferOptions { PreTouchPages = preTouch });
            }
        }

        static void RoundTrip(SharedBuffer buffer)
        {
            byte[] written = Pattern(1000);
            var read = new byte[1000];
            var bytes = buffer as BufferReadWrite;
            var array = buffer as SharedArray<int>;
            var ring = buffer as CircularBuffer;
            if (bytes != null)
            {
                bytes.Write(written, 5000);
                bytes.Read(read, 5000);
                Same(written, read, "BufferReadWrite round trip");
            }
            else if (array != null)
            {
                array[array.Length - 1] = 0x12345678;
                Assert.AreEqual(0x12345678, array[array.Length - 1]);
            }
            else
            {
                Assert.AreEqual(1000, ring.Write(written, timeout: 1000));
                Assert.AreEqual(1000, ring.Read(read, timeout: 1000));
                Same(written, read, "CircularBuffer round trip");
            }
        }

        [TestMethod]
        public void Open_WithPreTouch_ChangesNoByte()
        {
            string name = Guid.NewGuid().ToString();
            // Not a whole number of pages, so the view's last page is partly the buffer's
            byte[] pattern = Pattern(Pages * PageSize + 100);

            using (var owner = new BufferReadWrite(name, pattern.Length))
            {
                owner.Write(pattern);
                byte[] before = View(owner);

                using (var opener = new BufferReadWrite(name, Touching()))
                {
                    Same(before, View(owner), "the owner's view after an opener's pre-touch");
                    Same(before, View(opener), "the opener's view after its pre-touch");

                    var read = new byte[pattern.Length];
                    opener.Read(read);
                    Same(pattern, read, "what the opener reads");
                }
            }
        }

        [TestMethod]
        public void Open_WithPreTouch_ChangesNoByteAnotherProcessWrote()
        {
            string name = Guid.NewGuid().ToString();
            byte[] pattern = Pattern(Pages * PageSize);
            string hex = PeerProtocol.ToHex(pattern);

            using (PeerProcess peer = PeerProcess.Start())
            {
                Assert.AreEqual("ok", peer.Send("create readwrite " + name + " " + pattern.Length));
                Assert.AreEqual("ok " + pattern.Length, peer.Send("write " + hex));

                using (var opener = new BufferReadWrite(name, Touching()))
                {
                    Assert.AreEqual("ok " + hex, peer.Send("read " + pattern.Length), "what the owner's process reads after this process's pre-touch");

                    var read = new byte[pattern.Length];
                    opener.Read(read);
                    Same(pattern, read, "what the opener reads");
                }
                Assert.AreEqual("ok", peer.Send("close"));
            }
        }

        /// <summary>
        /// A touch that read a page's first bytes and wrote them back in two steps would undo a write that landed between the
        /// two. One thread writes increasing numbers to the first four bytes of every page of the view, and before each write
        /// checks that the page still holds the number it wrote there last, while this one opens the buffer with a pre-touch
        /// over and over for two seconds. A touch in two steps loses a write about once in a few thousand opens.
        /// </summary>
        [TestMethod]
        public void Open_WithPreTouch_LosesNoConcurrentWrite()
        {
            const int minimumOpens = 300;
            const int minimumRounds = 1000;
            string name = Guid.NewGuid().ToString();

            using (var owner = new BufferReadWrite(name, Pages * PageSize))
            {
                string lost = null;
                long rounds = 0;
                bool stop = false;
                var writer = new Thread(() => owner.Write(pointer =>
                {
                    // The view starts 16 bytes before the buffer: page k of the view starts at buffer position k * 4096 - 16
                    byte* first = (byte*)pointer - 16;
                    int value = 0;
                    while (lost == null && !(Volatile.Read(ref stop) && rounds >= minimumRounds))
                    {
                        for (int page = 1; page < Pages; page++)
                        {
                            int* word = (int*)(first + page * PageSize);
                            int seen = Volatile.Read(ref *word);
                            if (seen != value)
                            {
                                lost = "Page " + page + " held " + seen + " where " + value + " was the last number written to it.";
                                break;
                            }
                            Volatile.Write(ref *word, value + 1);
                        }
                        value++;
                        rounds++;
                    }
                }));
                writer.IsBackground = true;
                writer.Start();
                try
                {
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    for (int i = 0; (i < minimumOpens || clock.ElapsedMilliseconds < 2000) && lost == null; i++)
                    {
                        using (new BufferReadWrite(name, Touching()))
                        {
                        }
                    }
                }
                finally
                {
                    Volatile.Write(ref stop, true);
                    Assert.IsTrue(writer.Join(30000), "The writer did not finish.");
                }

                Assert.IsNull(lost, lost);
                Assert.IsTrue(rounds >= minimumRounds, "The writer made " + rounds + " rounds.");
            }
        }

        [TestMethod]
        public void CreateOrOpen_WithPreTouch_ChangesNoByte()
        {
            string name = Guid.NewGuid().ToString();
            var options = new SharedMemoryOptions { OpenMode = SharedMemoryOpenMode.CreateOrOpen, PreTouchPages = true };
            byte[] pattern = Pattern(Pages * PageSize);

            using (var first = new BufferReadWrite(name, pattern.Length, options))
            {
                Assert.IsTrue(first.CreatedSharedMemory, "the first creates");
                first.Write(pattern);
                byte[] before = View(first);

                using (var second = new BufferReadWrite(name, pattern.Length, options))
                {
                    Assert.IsFalse(second.CreatedSharedMemory, "the second attaches");
                    Same(before, View(first), "the first's view after the second attached with a pre-touch");

                    var read = new byte[pattern.Length];
                    second.Read(read);
                    Same(pattern, read, "what the second reads");

                    second.Write(new byte[] { 9, 8, 7 }, 100);
                    var three = new byte[3];
                    first.Read(three, 100);
                    Same(new byte[] { 9, 8, 7 }, three, "what the first reads of the second's write");
                }
            }
        }

        [TestMethod]
        [DataRow(SharedMemoryOpenMode.CreateNew)]
        [DataRow(SharedMemoryOpenMode.CreateOrOpen)]
        public void Create_WithPreTouch_FirstWritesTakeFewPageFaults(SharedMemoryOpenMode mode)
        {
            long without;
            using (var plain = new BufferReadWrite(Guid.NewGuid().ToString(), Large, new SharedMemoryOptions { OpenMode = mode }))
                without = FaultsWritingEveryPage(plain);
            ManyFaults(without);

            long with;
            using (var touched = new BufferReadWrite(Guid.NewGuid().ToString(), Large, new SharedMemoryOptions { OpenMode = mode, PreTouchPages = true }))
                with = FaultsWritingEveryPage(touched);
            FewFaults(with);
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void Open_WithPreTouch_FirstWritesTakeFewPageFaults(bool createOrOpen)
        {
            string name = Guid.NewGuid().ToString();
            Func<bool, BufferReadWrite> open = touch => createOrOpen
                ? new BufferReadWrite(name, Large, new SharedMemoryOptions { OpenMode = SharedMemoryOpenMode.CreateOrOpen, PreTouchPages = touch })
                : new BufferReadWrite(name, new SharedMemoryOptions { PreTouchPages = touch });
            using (PeerProcess peer = PeerProcess.Start())
            {
                Assert.AreEqual("ok", peer.Send("create readwrite " + name + " " + Large));

                long without;
                using (BufferReadWrite plain = open(false))
                    without = FaultsWritingEveryPage(plain);
                ManyFaults(without);

                long with;
                using (BufferReadWrite touched = open(true))
                {
                    with = FaultsWritingEveryPage(touched);
                    Assert.IsFalse(touched.CreatedSharedMemory, "attached to the other process's buffer");
                }
                FewFaults(with);

                Assert.AreEqual("ok", peer.Send("close"));
            }
        }

        [TestMethod]
        public void Close_AfterPreTouch_ReleasesTheMapping()
        {
            var buffer = new BufferReadWrite(Guid.NewGuid().ToString(), Pages * PageSize, Touching());
            LeakTests.Mapping mapping;
            try
            {
                mapping = LeakTests.Mapping.Of(buffer);
                Assert.IsTrue(mapping.IsMapped, "mapped while open");
            }
            finally
            {
                buffer.Close();
            }
            Assert.IsFalse(mapping.IsMapped, "The view is still mapped after Close.");
        }

        #region Edges

        [TestMethod]
        public void OneByteBuffer_WithPreTouch_Works()
        {
            using (var buffer = new BufferReadWrite(Guid.NewGuid().ToString(), 1, Touching()))
            {
                var read = new byte[] { 0xFF };
                buffer.Read(read);
                Assert.AreEqual(0, read[0]);

                buffer.Write(new byte[] { 7 });
                buffer.Read(read);
                Assert.AreEqual(7, read[0]);
            }
        }

        [TestMethod]
        public void BufferOneByteOverAPage_WithPreTouch_TouchesInsideTheMapping()
        {
            // The view is the 16-byte shared header and the buffer: one byte over four pages
            int size = 4 * PageSize - 16 + 1;
            string name = Guid.NewGuid().ToString();
            using (var owner = new BufferReadWrite(name, size, Touching()))
            {
                Assert.AreEqual(4 * PageSize + 1, owner.SharedMemorySize);
                owner.Write(new byte[] { 0x5A }, size - 1);

                using (var opener = new BufferReadWrite(name, Touching()))
                {
                    var last = new byte[1];
                    opener.Read(last, size - 1);
                    Assert.AreEqual(0x5A, last[0]);
                }
            }
        }

#if NET
        /// <summary>
        /// The page that holds only the buffer's last byte is touched like the others. Linux says how much of a view the
        /// process has used; the touch is the same code on every OS.
        /// </summary>
        [TestMethod]
        [OSCondition(OperatingSystems.Linux)]
        public void BufferOneByteOverAPage_WithPreTouch_HasItsLastPage()
        {
            if (Environment.SystemPageSize != PageSize)
                Assert.Inconclusive("The count below is for pages of 4,096 bytes.");
            int size = 4 * PageSize - 16 + 1;
            using (var touched = new BufferReadWrite(Guid.NewGuid().ToString(), size, Touching()))
            using (var plain = new BufferReadWrite(Guid.NewGuid().ToString(), size))
            {
                Assert.AreEqual(5 * PageSize, UsedBytes(touched), "with a pre-touch");
                Assert.AreEqual(PageSize, UsedBytes(plain), "without one: the shared header's page");
            }
        }

        /// <summary>
        /// How much of the buffer's view this process has used, from /proc/self/smaps: the Rss line of the mapping that starts at the view.
        /// </summary>
        static long UsedBytes(SharedBuffer buffer)
        {
            object pointer = typeof(SharedBuffer).GetField("ViewPtr", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(buffer);
            string start = new IntPtr(Pointer.Unbox(pointer)).ToInt64().ToString("x") + "-";
            bool found = false;
            foreach (string line in File.ReadLines("/proc/self/smaps"))
            {
                found |= line.StartsWith(start, StringComparison.Ordinal);
                if (found && line.StartsWith("Rss:", StringComparison.Ordinal))
                    return 1024 * long.Parse(line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)[1]);
            }
            throw new InvalidOperationException("No mapping starts at " + start);
        }
#endif

        [TestMethod]
        public void MissingName_WithPreTouchAndNoWait_ThrowsAtOnce()
        {
            var options = new SharedMemoryOptions { PreTouchPages = true, OpenTimeout = TimeSpan.Zero };
            var clock = Stopwatch.StartNew();
            Assert.ThrowsExactly<FileNotFoundException>(() => new BufferReadWrite(Guid.NewGuid().ToString(), options).Dispose());
            Assert.IsTrue(clock.ElapsedMilliseconds < 1000, "It took " + clock.ElapsedMilliseconds + " ms.");
        }

        [TestMethod]
        public void CancelledToken_WithPreTouch_ThrowsBeforeAnythingIsMade()
        {
            string name = Guid.NewGuid().ToString();
            using (var source = new CancellationTokenSource())
            {
                source.Cancel();
                var options = new SharedMemoryOptions { PreTouchPages = true, OpenCancellationToken = source.Token };
                Assert.ThrowsExactly<OperationCanceledException>(() => new BufferReadWrite(name, Pages * PageSize, options).Dispose());
            }

            SharedBufferInfo info;
            Assert.IsFalse(SharedBuffer.TryGetInfo(name, out info), "Nothing was created.");
        }

        #endregion
    }
}
#endif

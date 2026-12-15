using System;
using System.Globalization;
using SharedMemory;

namespace SharedMemoryTests.Peer
{
    /// <summary>
    /// The second process in the two-process tests (PeerProcess in SharedMemory.Tests). It reads one
    /// command per line on stdin and answers each with one line on stdout: "ok", "ok {result}", or
    /// "error {exception type}: {message}". It holds at most one buffer at a time. Paths in commands hold no space.
    /// </summary>
    /// <remarks>
    /// <code>
    /// create eventfree|readwrite {name} {size}
    /// create circular {name} {node count} {node size}
    /// create array {name} {length}  a SharedArray&lt;int&gt;
    /// open eventfree|readwrite|circular|array {name}
    /// createoropen readwrite {name} {size} [after {path}]
    /// createoropen circular {name} {node count} {node size} [after {path}]
    /// createoropen array {name} {length} [after {path}]
    ///                              with SharedMemoryOpenMode.CreateOrOpen; with after, it first writes {path}.waiting.{pid},
    ///                              then waits for the file {path};
    ///                              replies created={CreatedSharedMemory} owner={IsOwnerOfSharedMemory}
    /// info {name}                  SharedBuffer.TryGetInfo: replies False, or the info's properties as name=value
    /// dir [{path}]                 the SharedMemoryOptions.UnixDirectory of the create, open, createoropen and info commands
    ///                              after it, through their overloads with options; with no path, none, and today's overloads
    /// write {hex}                  at offset 0 (an array's first elements, whole ints), or one circular node; replies with the
    ///                              bytes written
    /// read {count} [{timeout ms}]  at offset 0 (an array's first elements, whole ints), or one circular node; replies with the
    ///                              bytes as hex
    /// trywrite {hex} [{timeout ms}] CircularBuffer.TryWrite of the bytes, timeout 1000 by default; replies with the status.
    ///                              Not against the .NET Framework 3.5 build, which has no TryWrite
    /// tryread {capacity} [{timeout ms}]
    ///                              CircularBuffer.TryRead into a byte array of that capacity, timeout 1000 by default; replies
    ///                              with the status, the length, and the bytes read as hex. Not against the .NET Framework 3.5 build
    /// claimwrite {hex} [{timeout ms}]
    ///                              CircularBuffer.TryClaimForWriting, the bytes copied into the node and committed, timeout 1000
    ///                              by default; replies with the status. Not against the .NET Framework 3.5 build
    /// claimread [{timeout ms}]     CircularBuffer.TryClaimForReading, then Release, timeout 1000 by default; replies with the
    ///                              status, the item's length, and its bytes as hex. Not against the .NET Framework 3.5 build
    /// batchwrite {hex},{hex}... [{timeout ms}]
    ///                              CircularBuffer.TryClaimBatchForWriting for as many nodes as there are items, each item
    ///                              copied into its node, then committed, timeout 1000 by default; replies with the status and
    ///                              the items written. Not against the .NET Framework 3.5 build
    /// batchread {max} [{timeout ms}]
    ///                              CircularBuffer.TryClaimBatchForReading of up to max items, then Release, timeout 1000 by
    ///                              default; replies with the status, how many items, and each item's bytes as hex, with
    ///                              commas between. Not against the .NET Framework 3.5 build
    /// openring {name} {full mode} [{spin count}]
    ///                              opens a CircularBuffer with those options: Wait, Fail or DropOldest
    /// writenumbers {first} {count} [{timeout ms}]
    ///                              CircularBuffer.Write of count items, each a number as four bytes, from first on, timeout
    ///                              1000 by default; replies with how many were written and the ring's DroppedItemCount
    /// writestamped {count} {first} BufferReadWrite.Write of Stamped.Series(count, first) through a span, at offset 0. Against
    ///                              the builds with spans only
    /// readstamped {count}          BufferReadWrite.Read of count Stamped structures into a span, from offset 0; replies with
    ///                              Stamped.Describe of them. Against the builds with spans only
    /// lock read|write              BufferWithLocks.AcquireReadLock or AcquireWriteLock
    /// unlock read|write            BufferWithLocks.ReleaseReadLock or ReleaseWriteLock
    /// runtime                      replies with the runtime, its bitness, and whether it copies Stamped as a block or field by
    ///                              field
    /// shuttingdown                 replies True or False
    /// close                        disposes the buffer
    /// exit
    /// </code>
    /// </remarks>
    static class Program
    {
        static SharedBuffer buffer;
        // The dir command's folder, or null for none
        static string directory;

        static int Main()
        {
            Reply("ready " + PeerProtocol.LibraryHash());

            string line;
            while ((line = Console.In.ReadLine()) != null)
            {
                string[] args = line.Split(' ');
                if (args[0] == "exit")
                {
                    Reply("ok");
                    return 0;
                }

                try
                {
                    string result = Run(args);
                    Reply(result == null ? "ok" : "ok " + result);
                }
                catch (Exception e)
                {
                    Reply("error " + e.GetType().FullName + ": " + e.Message.Replace('\r', ' ').Replace('\n', ' '));
                }
            }
            return 0;
        }

        static void Reply(string line)
        {
            Console.Out.WriteLine(line);
            Console.Out.Flush();
        }

        static string Run(string[] args)
        {
            switch (args[0])
            {
                case "create":
                    if (buffer != null)
                        throw new InvalidOperationException("The peer already holds a buffer.");
                    buffer = Create(args[1], args[2], args);
                    return null;
                case "open":
                    if (buffer != null)
                        throw new InvalidOperationException("The peer already holds a buffer.");
                    buffer = Open(args[1], args[2]);
                    return null;
                case "createoropen":
                    if (buffer != null)
                        throw new InvalidOperationException("The peer already holds a buffer.");
                    buffer = CreateOrOpen(args[1], args[2], args);
                    return "created=" + buffer.CreatedSharedMemory + " owner=" + buffer.IsOwnerOfSharedMemory;
                case "info":
                    return Info(args[1]);
                case "dir":
                    directory = args.Length > 1 ? args[1] : null;
                    return null;
                case "write":
                    return Write(PeerProtocol.FromHex(args.Length > 1 ? args[1] : "")).ToString(CultureInfo.InvariantCulture);
                case "read":
                    return PeerProtocol.ToHex(Read(Number(args[1]), args.Length > 2 ? Number(args[2]) : 1000));
#if !LIBRARY_NET35
                case "trywrite":
                    return TryWrite(PeerProtocol.FromHex(args.Length > 1 ? args[1] : ""), args.Length > 2 ? Number(args[2]) : 1000);
                case "tryread":
                    return TryRead(Number(args[1]), args.Length > 2 ? Number(args[2]) : 1000);
                case "claimwrite":
                    return ClaimWrite(PeerProtocol.FromHex(args.Length > 1 ? args[1] : ""), args.Length > 2 ? Number(args[2]) : 1000);
                case "claimread":
                    return ClaimRead(args.Length > 1 ? Number(args[1]) : 1000);
                case "batchwrite":
                    return BatchWrite(args[1].Split(','), args.Length > 2 ? Number(args[2]) : 1000);
                case "batchread":
                    return BatchRead(Number(args[1]), args.Length > 2 ? Number(args[2]) : 1000);
#endif
                case "openring":
                    if (buffer != null)
                        throw new InvalidOperationException("The peer already holds a buffer.");
                    buffer = new CircularBuffer(args[1], InDirectory(new CircularBufferOptions
                    {
                        FullMode = (CircularBufferFullMode)Enum.Parse(typeof(CircularBufferFullMode), args[2]),
                        SpinCount = args.Length > 3 ? Number(args[3]) : 0,
                    }));
                    return null;
                case "writenumbers":
                    return WriteNumbers(Number(args[1]), Number(args[2]), args.Length > 3 ? Number(args[3]) : 1000);
#if LIBRARY_SPANS
                case "writestamped":
                    ReadWrite().Write<Stamped>(new ReadOnlySpan<Stamped>(Stamped.Series(Number(args[1]), Number(args[2]))));
                    return null;
                case "readstamped":
                    var stamped = new Stamped[Number(args[1])];
                    ReadWrite().Read<Stamped>(new Span<Stamped>(stamped));
                    return Stamped.Describe(stamped);
                case "arraywritestamped":
                    StampedArray().Write(new ReadOnlySpan<Stamped>(Stamped.Series(Number(args[1]), Number(args[2]))), Number(args[3]));
                    return null;
                case "arraycopystamped":
                    var copied = new Stamped[Number(args[1])];
                    StampedArray().CopyTo(new Span<Stamped>(copied), Number(args[2]));
                    return Stamped.Describe(copied);
#endif
                case "lock":
                    if (!(args[1] == "read" ? Locks().AcquireReadLock(5000) : Locks().AcquireWriteLock(5000)))
                        throw new TimeoutException("The lock was not acquired within 5 s.");
                    return null;
                case "unlock":
                    if (args[1] == "read")
                        Locks().ReleaseReadLock();
                    else
                        Locks().ReleaseWriteLock();
                    return null;
                case "runtime":
                    return Runtime();
                case "shuttingdown":
                    return Held().ShuttingDown.ToString();
                case "close":
                    Held().Dispose();
                    buffer = null;
                    return null;
                default:
                    throw new ArgumentException("Unknown command: " + args[0]);
            }
        }

        static SharedBuffer Create(string kind, string name, string[] args)
        {
            if (directory != null)
            {
                switch (kind)
                {
                    case "eventfree": return new EventFreeBuffer(name, Number(args[3]), InDirectory(new SharedMemoryOptions()));
                    case "readwrite": return new BufferReadWrite(name, Number(args[3]), InDirectory(new SharedMemoryOptions()));
                    case "circular": return new CircularBuffer(name, Number(args[3]), Number(args[4]), InDirectory(new CircularBufferOptions()));
                    case "array": return new SharedArray<int>(name, Number(args[3]), InDirectory(new SharedMemoryOptions()));
                    default: throw new ArgumentException("Unknown buffer kind: " + kind);
                }
            }
            switch (kind)
            {
                case "eventfree": return new EventFreeBuffer(name, Number(args[3]));
                case "readwrite": return new BufferReadWrite(name, Number(args[3]));
                case "circular": return new CircularBuffer(name, Number(args[3]), Number(args[4]));
                case "array": return new SharedArray<int>(name, Number(args[3]));
                default: throw new ArgumentException("Unknown buffer kind: " + kind);
            }
        }

        static SharedBuffer CreateOrOpen(string kind, string name, string[] args)
        {
            int sizes = kind == "circular" ? 2 : 1;
            if (args.Length == 3 + sizes + 2 && args[3 + sizes] == "after")
            {
                // The start barrier of a race: every peer says it is waiting, with a file of its own beside the start file, then
                // waits for the same start file, and creates or opens at once
                string path = args[4 + sizes];
                System.IO.File.WriteAllText(path + ".waiting." + System.Diagnostics.Process.GetCurrentProcess().Id, "");
                if (!System.Threading.SpinWait.SpinUntil(() => System.IO.File.Exists(path), 60000))
                    throw new TimeoutException("The start file did not appear within 60 s.");
            }
            else if (args.Length != 3 + sizes)
                throw new ArgumentException("Expected " + sizes + " sizes, and optionally after {path}.");

            var options = kind == "circular" ? new CircularBufferOptions() : new SharedMemoryOptions();
            options.OpenMode = SharedMemoryOpenMode.CreateOrOpen;
            options.UnixDirectory = directory;
            switch (kind)
            {
                case "readwrite": return new BufferReadWrite(name, Number(args[3]), options);
                case "circular": return new CircularBuffer(name, Number(args[3]), Number(args[4]), (CircularBufferOptions)options);
                case "array": return new SharedArray<int>(name, Number(args[3]), options);
                default: throw new ArgumentException("Unknown buffer kind: " + kind);
            }
        }

        static string Info(string name)
        {
            SharedBufferInfo info;
            bool found = directory != null
                ? SharedBuffer.TryGetInfo(name, InDirectory(new SharedMemoryOptions()), out info)
                : SharedBuffer.TryGetInfo(name, out info);
            if (!found)
                return "False";
            return "Kind=" + info.Kind + " LayoutVersion=" + info.LayoutVersion + " IsSupported=" + info.IsSupported + " IsReady=" + info.IsReady +
                " ShuttingDown=" + info.ShuttingDown + " BufferSize=" + info.BufferSize + " NodeCount=" + info.NodeCount + " NodeBufferSize=" + info.NodeBufferSize;
        }

        static SharedBuffer Open(string kind, string name)
        {
            if (directory != null)
            {
                switch (kind)
                {
                    case "eventfree": return new EventFreeBuffer(name, InDirectory(new SharedMemoryOptions()));
                    case "readwrite": return new BufferReadWrite(name, InDirectory(new SharedMemoryOptions()));
                    case "circular": return new CircularBuffer(name, InDirectory(new CircularBufferOptions()));
                    case "array": return new SharedArray<int>(name, InDirectory(new SharedMemoryOptions()));
                    default: throw new ArgumentException("Unknown buffer kind: " + kind);
                }
            }
            switch (kind)
            {
                case "eventfree": return new EventFreeBuffer(name);
                case "readwrite": return new BufferReadWrite(name);
                case "circular": return new CircularBuffer(name);
                case "array": return new SharedArray<int>(name);
                case "stampedarray": return new SharedArray<Stamped>(name);
                default: throw new ArgumentException("Unknown buffer kind: " + kind);
            }
        }

        /// <summary>
        /// <paramref name="options"/> with the dir command's folder.
        /// </summary>
        static T InDirectory<T>(T options) where T : SharedMemoryOptions
        {
            options.UnixDirectory = directory;
            return options;
        }

        static int Write(byte[] data)
        {
            SharedBuffer held = Held();
            if (held is CircularBuffer)
                return ((CircularBuffer)held).Write(data);
            if (held is BufferReadWrite)
                ((BufferReadWrite)held).Write(data);
            else if (held is SharedArray<int>)
            {
                var array = (SharedArray<int>)held;
                for (int i = 0; i < data.Length / sizeof(int); i++)
                    array[i] = BitConverter.ToInt32(data, i * sizeof(int));
            }
            else
                ((EventFreeBuffer)held).WriteBytes(data);
            return data.Length;
        }

        static byte[] Read(int count, int timeout)
        {
            SharedBuffer held = Held();
            var data = new byte[count];
            if (held is CircularBuffer)
            {
                int read = ((CircularBuffer)held).Read(data, 0, timeout);
                Array.Resize(ref data, read);
            }
            else if (held is BufferReadWrite)
                ((BufferReadWrite)held).Read(data);
            else if (held is SharedArray<int>)
            {
                var array = (SharedArray<int>)held;
                for (int i = 0; i < count / sizeof(int); i++)
                    BitConverter.GetBytes(array[i]).CopyTo(data, i * sizeof(int));
            }
            else
                data = ((EventFreeBuffer)held).ReadBytes(count);
            return data;
        }

#if !LIBRARY_NET35
        static string TryWrite(byte[] data, int timeout)
        {
            return Ring().TryWrite(data, TimeSpan.FromMilliseconds(timeout)).ToString();
        }

        static string TryRead(int capacity, int timeout)
        {
            var data = new byte[capacity];
            int length;
            CircularBufferStatus status = Ring().TryRead(data, out length, TimeSpan.FromMilliseconds(timeout));
            if (status == CircularBufferStatus.Ok)
                Array.Resize(ref data, length);
            else
                data = new byte[0];
            return status + " " + length.ToString(CultureInfo.InvariantCulture) + (data.Length > 0 ? " " + PeerProtocol.ToHex(data) : "");
        }

        static string ClaimWrite(byte[] data, int timeout)
        {
            CircularBufferWriteClaim claim;
            CircularBufferStatus status = Ring().TryClaimForWriting(out claim, TimeSpan.FromMilliseconds(timeout));
            if (status == CircularBufferStatus.Ok)
            {
                try
                {
                    System.Runtime.InteropServices.Marshal.Copy(data, 0, claim.Pointer, data.Length);
                    claim.Commit(data.Length);
                }
                finally
                {
                    claim.Dispose();
                }
            }
            return status.ToString();
        }

        static string ClaimRead(int timeout)
        {
            CircularBufferReadClaim claim;
            CircularBufferStatus status = Ring().TryClaimForReading(out claim, TimeSpan.FromMilliseconds(timeout));
            var data = new byte[claim.Length];
            if (status == CircularBufferStatus.Ok)
            {
                try
                {
                    System.Runtime.InteropServices.Marshal.Copy(claim.Pointer, data, 0, data.Length);
                }
                finally
                {
                    claim.Dispose();
                }
            }
            return status + " " + data.Length.ToString(CultureInfo.InvariantCulture) + (data.Length > 0 ? " " + PeerProtocol.ToHex(data) : "");
        }

        static string BatchWrite(string[] items, int timeout)
        {
            CircularBufferWriteBatch batch;
            CircularBufferStatus status = Ring().TryClaimBatchForWriting(items.Length, out batch, TimeSpan.FromMilliseconds(timeout));
            int written = 0;
            if (status == CircularBufferStatus.Ok)
            {
                try
                {
                    for (; written < batch.Count; written++)
                    {
                        byte[] data = PeerProtocol.FromHex(items[written]);
                        System.Runtime.InteropServices.Marshal.Copy(data, 0, batch.GetPointer(written), data.Length);
                        batch.SetLength(written, data.Length);
                    }
                    batch.Commit();
                }
                finally
                {
                    batch.Dispose();
                }
            }
            return status + " " + written.ToString(CultureInfo.InvariantCulture);
        }

        static string BatchRead(int max, int timeout)
        {
            CircularBufferReadBatch batch;
            CircularBufferStatus status = Ring().TryClaimBatchForReading(max, out batch, TimeSpan.FromMilliseconds(timeout));
            var items = new string[batch.Count];
            if (status == CircularBufferStatus.Ok)
            {
                try
                {
                    for (int i = 0; i < items.Length; i++)
                    {
                        var data = new byte[batch.GetLength(i)];
                        System.Runtime.InteropServices.Marshal.Copy(batch.GetPointer(i), data, 0, data.Length);
                        items[i] = PeerProtocol.ToHex(data);
                    }
                }
                finally
                {
                    batch.Dispose();
                }
            }
            return status + " " + items.Length.ToString(CultureInfo.InvariantCulture) + (items.Length > 0 ? " " + string.Join(",", items) : "");
        }
#endif

        static string WriteNumbers(int first, int count, int timeout)
        {
            CircularBuffer ring = Ring();
            int written = 0;
            for (int i = 0; i < count; i++)
            {
                if (ring.Write(BitConverter.GetBytes(first + i), timeout: timeout) == 4)
                    written++;
            }
            return written.ToString(CultureInfo.InvariantCulture) + " " + ring.DroppedItemCount.ToString(CultureInfo.InvariantCulture);
        }

        static CircularBuffer Ring()
        {
            var ring = Held() as CircularBuffer;
            if (ring == null)
                throw new InvalidOperationException("The buffer is not a circular buffer.");
            return ring;
        }

#if LIBRARY_SPANS
        static BufferReadWrite ReadWrite()
        {
            var readWrite = Held() as BufferReadWrite;
            if (readWrite == null)
                throw new InvalidOperationException("The buffer is not a BufferReadWrite.");
            return readWrite;
        }
#endif

        static string Runtime()
        {
            // FastStructure<T>.UsesNativeCopy is internal
            var native = typeof(FastStructure<Stamped>).GetField("UsesNativeCopy", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            string copy = native == null ? "unknown" : (bool)native.GetValue(null) ? "as a block" : "field by field";
            return System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription + ", " + (Environment.Is64BitProcess ? "64" : "32") + "-bit, copies Stamped " + copy;
        }

        static SharedArray<Stamped> StampedArray()
        {
            var array = Held() as SharedArray<Stamped>;
            if (array == null)
                throw new InvalidOperationException("The buffer is not a SharedArray<Stamped>.");
            return array;
        }

        static BufferWithLocks Locks()
        {
            var locks = Held() as BufferWithLocks;
            if (locks == null)
                throw new InvalidOperationException("The buffer has no locks.");
            return locks;
        }

        static SharedBuffer Held()
        {
            if (buffer == null)
                throw new InvalidOperationException("The peer holds no buffer.");
            return buffer;
        }

        static int Number(string text)
        {
            return int.Parse(text, CultureInfo.InvariantCulture);
        }
    }
}

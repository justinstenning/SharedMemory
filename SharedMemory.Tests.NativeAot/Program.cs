using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SharedMemory;

namespace SharedMemoryTests.NativeAot
{
    /// <summary>
    /// Uses every class of the library from an app published with Native AOT, where there is no JIT, no
    /// System.Reflection.Emit, and no reflection over a structure's fields.
    /// </summary>
    /// <remarks>
    /// <code>
    /// dotnet publish SharedMemory.Tests.NativeAot -c Release -o {aot}
    /// dotnet build SharedMemory.Tests.NativeAot -c Release -p:PublishAot=false -o {jit}
    /// {aot}/SharedMemory.Tests.NativeAot --peer {jit}/SharedMemory.Tests.NativeAot.dll
    ///
    /// -p:LibraryTargetFramework=netstandard2.1
    ///         on both commands, compiles the program with the library's .NET Standard 2.1 build, which an app on .NET 8 or 9
    ///         gets from the package. That build has buffers only on Windows, so on Linux and macOS the program runs the
    ///         checks that need none and names the ones it left out.
    /// --peer  this program built for the JIT. The checks then end with an exchange between the two processes, which shows
    ///         that both keep a structure in the same bytes.
    /// </code>
    /// Prints the build of the library it was compiled with, then a line for each check, and exits with 1 if any failed.
    /// </remarks>
    internal static unsafe class Program
    {
        private static int failures;
        private static string prefix;
        private static bool buffers;

        private static int Main(string[] args)
        {
            if (args.Length == 2 && args[0] == "peer")
                return Peer(args[1]);

            string peer = null;
            if (args.Length == 2 && args[0] == "--peer")
                peer = args[1];
            else if (args.Length != 0)
            {
                Console.Error.WriteLine("usage: SharedMemory.Tests.NativeAot [--peer {this program's JIT build, a .dll}]");
                return 2;
            }

            prefix = "aot" + Guid.NewGuid().ToString("N").Substring(0, 12);
            Console.WriteLine(Runtime());

            // The build of the library this program was compiled with, read from the library itself
            string library = typeof(FastStructure).Assembly.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName;
            Console.WriteLine("SharedMemory built for " + (library ?? "an unknown framework"));
            if (library == null)
            {
                failures++;
                Console.WriteLine("FAIL  The library does not say which framework it was built for");
            }
            // The .NET Standard builds have buffers only on Windows
            buffers = OperatingSystem.IsWindows() || library == null || !library.StartsWith(".NETStandard", StringComparison.Ordinal);

            RunWithBuffers("SharedArray of int", SharedArrayOfInt);
            RunWithBuffers("SharedArray of a structure", SharedArrayOfStructures);
            RunWithBuffers("BufferReadWrite", BufferReadWriteCopies);
            RunWithBuffers("CircularBuffer of bytes", CircularBufferOfBytes);
            RunWithBuffers("CircularBuffer of a structure", CircularBufferOfStructures);
            RunWithBuffers("CircularBuffer subclasses", CircularBufferSubclasses);
            RunWithBuffers("RpcBuffer", RpcBufferCalls);
            RunWithBuffers("RpcBuffer subclass", RpcBufferSubclass);
            Run("FastStructure", FastStructureCopies);
            Run("Element sizes", ElementSizes);
            Run("Refused element types", RefusedElementTypes);
            RunWithBuffers("Options and TryGetInfo", OptionsAndInfo);
            if (peer != null)
                RunWithBuffers("Exchange with a JIT process", () => Exchange(peer));

            Console.WriteLine(failures == 0 ? "All checks passed" : failures + " checks failed");
            return failures == 0 ? 0 : 1;
        }

        private static string Runtime()
        {
            return RuntimeInformation.FrameworkDescription + ", " + RuntimeInformation.RuntimeIdentifier + ", dynamic code "
                + (RuntimeFeature.IsDynamicCodeSupported ? "supported" : "not supported");
        }

        private static void Run(string name, Action check)
        {
            try
            {
                check();
                Console.WriteLine("PASS  " + name);
            }
            catch (Exception e)
            {
                failures++;
                Console.WriteLine("FAIL  " + name + ": " + Describe(e));
            }
        }

        /// <summary>
        /// A check that makes a buffer: left out, and named, where this build of the library has none.
        /// </summary>
        private static void RunWithBuffers(string name, Action check)
        {
            if (buffers)
                Run(name, check);
            else
                Console.WriteLine("SKIP  " + name + ": this build of the library has buffers only on Windows");
        }

        private static string Describe(Exception e)
        {
            var text = new StringBuilder();
            for (; e != null; e = e.InnerException)
            {
                if (text.Length > 0)
                    text.Append(" <- ");
                text.Append(e.GetType().Name).Append(": ").Append(e.Message);
            }
            return text.ToString();
        }

        private static void Expect(bool condition, string what)
        {
            if (!condition)
                throw new InvalidOperationException(what);
        }

        private static void Same<T>(T actual, T expected, string what)
        {
            if (!EqualityComparer<T>.Default.Equals(actual, expected))
                throw new InvalidOperationException(what + ": " + actual + ", expected " + expected);
        }

        #region The structure

        [StructLayout(LayoutKind.Sequential)]
        private struct Position
        {
            public short X;
            public long Y;
        }

        /// <summary>
        /// A structure with the fields that runtimes lay out differently. In shared memory it has the layout 64-bit .NET 10
        /// gives it, which <see cref="ReadingImage"/> spells out.
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct Reading
        {
            public int Sensor;
            public DateTime At;
            public decimal Value;
            public bool Valid;
            public char Unit;
            public Position Position;
            public fixed byte Tag[3];
        }

        private const int ReadingSize = 64;

        private static Reading MakeReading(int i)
        {
            var reading = new Reading
            {
                Sensor = 0x11111110 + i,
                At = new DateTime(0x0102030405060708, DateTimeKind.Utc),
                Value = new decimal(0x33333333, 0x44444444, 0x55555555, true, 7),
                Valid = true,
                Unit = 'A',
                Position = new Position { X = 0x0102, Y = 0x1122334455667788 },
            };
            reading.Tag[0] = 0xA1;
            reading.Tag[1] = 0xA2;
            reading.Tag[2] = (byte)i;
            return reading;
        }

        /// <summary>
        /// The bytes of <see cref="MakeReading"/>'s structure in shared memory, with ?? for padding.
        /// </summary>
        private static string ReadingImage(int i)
        {
            return (0x10 + i).ToString("X2") + "-11-11-11-??-??-??-??"         // Sensor at 0
                + "-08-07-06-05-04-03-02-41"                                    // At at 8
                + "-00-00-07-80-55-55-55-55-33-33-33-33-44-44-44-44"            // Value at 16
                + "-01-??-41-00-??-??-??-??"                                    // Valid at 32, Unit at 34
                + "-02-01-??-??-??-??-??-??-88-77-66-55-44-33-22-11"            // Position at 40
                + "-A1-A2-" + i.ToString("X2") + "-??-??-??-??-??";             // Tag at 56
        }

        private static string Show(Reading reading)
        {
            int[] bits = decimal.GetBits(reading.Value);
            return reading.Sensor.ToString("X8") + " " + reading.At.Ticks.ToString("X16") + "/" + reading.At.Kind
                + " " + bits[0].ToString("X8") + bits[1].ToString("X8") + bits[2].ToString("X8") + bits[3].ToString("X8")
                + " " + reading.Valid + " " + reading.Unit + " " + reading.Position.X.ToString("X4") + "/" + reading.Position.Y.ToString("X16")
                + " " + reading.Tag[0].ToString("X2") + reading.Tag[1].ToString("X2") + reading.Tag[2].ToString("X2");
        }

        private static void SameReading(Reading actual, int expected, string what)
        {
            Same(Show(actual), Show(MakeReading(expected)), what);
        }

        private static void SameImage(byte[] bytes, int at, string image, string what)
        {
            string[] expected = image.Split('-');
            for (int i = 0; i < expected.Length; i++)
            {
                if (expected[i] != "??" && bytes[at + i].ToString("X2") != expected[i])
                    throw new InvalidOperationException(what + ": byte " + i + " is " + bytes[at + i].ToString("X2") + ", expected " + image + ", got "
                        + BitConverter.ToString(bytes, at, expected.Length));
            }
        }

        #endregion

        #region The checks

        private static void SharedArrayOfInt()
        {
            string name = prefix + "-ints";
            using (var owner = new SharedArray<int>(name, 8))
            using (var opener = new SharedArray<int>(name))
            {
                owner[0] = 5;
                Same(opener[0], 5, "indexer");
                Same(opener.Length, 8, "Length");

                owner.Write(new[] { 1, 2, 3 }, 1);
                var copy = new int[8];
                opener.CopyTo(copy);
                Same(string.Join(",", copy), "5,1,2,3,0,0,0,0", "Write and CopyTo with arrays");

                owner.Write(new ReadOnlySpan<int>(new[] { 7, 8 }), 6);
                Span<int> last = stackalloc int[2];
                opener.CopyTo(last, 6);
                Same(last[0] + "," + last[1], "7,8", "Write and CopyTo with spans");
            }
        }

        private static void SharedArrayOfStructures()
        {
            string name = prefix + "-readings";
            using (var owner = new SharedArray<Reading>(name, 3))
            using (var opener = new SharedArray<Reading>(name))
            using (var bytes = new BufferReadWrite(name))
            {
                owner[0] = MakeReading(0);
                owner.Write(new[] { MakeReading(1), MakeReading(2) }, 1);
                for (int i = 0; i < 3; i++)
                    SameReading(opener[i], i, "element " + i);

                var copy = new Reading[3];
                opener.CopyTo(copy);
                SameReading(copy[2], 2, "CopyTo element 2");

                // The same memory as bytes: each element in the layout every process shares
                var raw = new byte[3 * ReadingSize];
                bytes.Read(raw);
                for (int i = 0; i < 3; i++)
                    SameImage(raw, i * ReadingSize, ReadingImage(i), "the bytes of element " + i);
            }
        }

        private static void BufferReadWriteCopies()
        {
            string name = prefix + "-buffer";
            using (var owner = new BufferReadWrite(name, 1024))
            using (var opener = new BufferReadWrite(name))
            {
                int number = 123456;
                owner.Write(ref number);
                opener.Read(out int read);
                Same(read, 123456, "an int");

                Reading reading = MakeReading(4);
                owner.Write(ref reading, 3);
                opener.Read(out Reading readingRead, 3);
                SameReading(readingRead, 4, "a structure at an odd position");
                var raw = new byte[ReadingSize];
                opener.Read(raw, 3);
                SameImage(raw, 0, ReadingImage(4), "the structure's bytes");

                owner.Write(new[] { MakeReading(5), MakeReading(6) }, 128);
                var readings = new Reading[2];
                opener.Read(readings, 128);
                SameReading(readings[1], 6, "an array of structures");

                owner.Write(new ReadOnlySpan<Reading>(new[] { MakeReading(7) }), 512);
                Span<Reading> span = new Reading[1];
                opener.Read(span, 512);
                SameReading(span[0], 7, "a span of structures");

                Expect(owner.AcquireWriteLock(1000), "AcquireWriteLock");
                owner.ReleaseWriteLock();
            }
        }

        private static void CircularBufferOfBytes()
        {
            string name = prefix + "-ring";
            using (var producer = new CircularBuffer(name, 4, 64))
            using (var consumer = new CircularBuffer(name))
            {
                Same(producer.Write(Encoding.UTF8.GetBytes("hello")), 5, "Write");
                var message = new byte[64];
                Same(consumer.Read(message), 5, "Read");
                Same(Encoding.UTF8.GetString(message, 0, 5), "hello", "the message");

                Same(producer.TryWrite(Encoding.UTF8.GetBytes("world"), TimeSpan.FromSeconds(1)), CircularBufferStatus.Ok, "TryWrite");
                Same(consumer.TryRead(message, out int length, TimeSpan.FromSeconds(1)), CircularBufferStatus.Ok, "TryRead");
                Same(Encoding.UTF8.GetString(message, 0, length), "world", "the second message");
                Same(consumer.TryRead(message, out length, TimeSpan.FromMilliseconds(20)), CircularBufferStatus.TimedOut, "TryRead of an empty buffer");

                Same(consumer.NodeCount, 4, "NodeCount");
                Same(consumer.NodeBufferSize, 64, "NodeBufferSize");
#pragma warning disable CS0618 // Obsolete, and still there for existing callers
                CircularBuffer.NodeHeader header = consumer.ReadNodeHeader();
#pragma warning restore CS0618
                Same(header.NodeCount, 4, "ReadNodeHeader's NodeCount");
                Same(header.NodeBufferSize, 64, "ReadNodeHeader's NodeBufferSize");
            }
        }

        private static void CircularBufferOfStructures()
        {
            string name = prefix + "-ring-readings";
            using (var producer = new CircularBuffer(name, 4, 256))
            using (var consumer = new CircularBuffer(name))
            {
                Reading reading = MakeReading(1);
                Same(producer.Write(ref reading), ReadingSize, "Write of a structure");
                var raw = new byte[256];
                Same(consumer.Read(raw), ReadingSize, "Read of its bytes");
                SameImage(raw, 0, ReadingImage(1), "the structure's bytes");

                producer.Write(ref reading);
                Same(consumer.Read(out Reading read), ReadingSize, "Read of a structure");
                SameReading(read, 1, "the structure");

                Same(producer.Write(new[] { MakeReading(2), MakeReading(3) }), 2, "Write of an array");
                var readings = new Reading[2];
                Same(consumer.Read(readings), 2, "Read of an array");
                SameReading(readings[1], 3, "the array's second element");

                reading = MakeReading(4);
                Same(producer.TryWrite(ref reading, TimeSpan.FromSeconds(1)), CircularBufferStatus.Ok, "TryWrite of a structure");
                Same(consumer.TryRead(out read, out int length, TimeSpan.FromSeconds(1)), CircularBufferStatus.Ok, "TryRead of a structure");
                SameReading(read, 4, "the structure from TryRead");
            }
        }

#pragma warning disable CS0618, CS0672 // Node and the members that use it are obsolete, and still there for existing subclasses
        /// <summary>
        /// A ring that reserves its nodes itself, as a subclass may: the library's reads and writes must go through its overrides.
        /// </summary>
        private sealed class CountingRing : CircularBuffer
        {
            public int Writes;
            public int Reads;

            public CountingRing(string name, int nodeCount, int nodeBufferSize) : base(name, nodeCount, nodeBufferSize)
            {
            }

            protected override Node* GetNodeForWriting(int timeout)
            {
                Writes++;
                return base.GetNodeForWriting(timeout);
            }

            protected override Node* GetNodeForReading(int timeout)
            {
                Reads++;
                return base.GetNodeForReading(timeout);
            }
        }
#pragma warning restore CS0618, CS0672

        /// <summary>
        /// A subclass that overrides nothing.
        /// </summary>
        private sealed class PlainRing : CircularBuffer
        {
            public PlainRing(string name, int nodeCount, int nodeBufferSize) : base(name, nodeCount, nodeBufferSize)
            {
            }
        }

        private static void CircularBufferSubclasses()
        {
            var message = new byte[16];
            using (var ring = new CountingRing(prefix + "-ring-counting", 4, 16))
            {
                Same(ring.Write(new byte[] { 1, 2, 3 }), 3, "Write through the override");
                Same(ring.Read(message), 3, "Read through the override");
                Same(ring.Writes + "," + ring.Reads, "1,1", "calls of the overrides");

                bool refused = false;
                try
                {
                    ring.TryWrite(new byte[] { 1 }, TimeSpan.FromSeconds(1));
                }
                catch (NotSupportedException)
                {
                    refused = true;
                }
                Expect(refused, "TryWrite did not refuse a subclass that reserves its own nodes");
                refused = false;
                try
                {
                    ring.TryRead(message, out int length, TimeSpan.FromSeconds(1));
                }
                catch (NotSupportedException)
                {
                    refused = true;
                }
                Expect(refused, "TryRead did not refuse a subclass that reserves its own nodes");
            }

            using (var ring = new PlainRing(prefix + "-ring-plain", 4, 16))
            {
                Same(ring.TryWrite(new byte[] { 1, 2 }, TimeSpan.FromSeconds(1)), CircularBufferStatus.Ok, "TryWrite on a subclass that overrides nothing");
                Same(ring.TryRead(message, out int length, TimeSpan.FromSeconds(1)), CircularBufferStatus.Ok, "TryRead on a subclass that overrides nothing");
                Same(length, 2, "its length");
            }
        }

        private static byte[] Sum(ulong messageId, byte[] payload)
        {
            return BitConverter.GetBytes(payload[0] + payload[1]);
        }

        private static void RpcBufferCalls()
        {
            string name = prefix + "-rpc";
            using (var owner = new RpcBuffer(name, Sum))
            using (var opener = new RpcBuffer(name, (id, payload) => payload))
            {
                Expect(owner.IsChannelOwner && !opener.IsChannelOwner, "the first RpcBuffer is the owner, the second the opener");

                RpcResponse response = opener.RemoteRequest(new byte[] { 123, 10 }, 5000);
                Expect(response.Success, "RemoteRequest got no answer");
                Same(BitConverter.ToInt32(response.Data, 0), 133, "RemoteRequest");

                response = opener.RemoteRequestAsync(new byte[] { 1, 2 }, 5000).GetAwaiter().GetResult();
                Expect(response.Success, "RemoteRequestAsync got no answer");
                Same(BitConverter.ToInt32(response.Data, 0), 3, "RemoteRequestAsync");

                // A message of several packets, from the owner to the opener, which echoes it
                var big = new byte[200000];
                for (int i = 0; i < big.Length; i++)
                    big[i] = (byte)(i * 7);
                response = owner.RemoteRequest(big, 5000);
                Expect(response.Success, "a request of several packets got no answer");
                Expect(response.Data.AsSpan().SequenceEqual(big), "a request of several packets came back changed");
            }
        }

        /// <summary>
        /// An RpcBuffer whose SendMessage runs code of its own, before the base call and after the response, as a subclass may.
        /// </summary>
        private sealed class CountingRpcBuffer : RpcBuffer
        {
            public int Sent;
            public bool ContinuedOnPool;
            public readonly ManualResetEventSlim Attached = new ManualResetEventSlim();

            public CountingRpcBuffer(string name) : base(name)
            {
            }

#pragma warning disable CS0618, CS0672 // RpcRequest and the members that take it are obsolete, and tested until 3.0 removes them
            protected override Task<RpcResponse> SendMessage(MessageType msgType, RpcRequest request, byte[] payload, ulong responseMsgId = 0, int timeout = 30000, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref Sent);
                Task<RpcResponse> continued = base.SendMessage(msgType, request, payload, responseMsgId, timeout, cancellationToken).ContinueWith(sent =>
                {
                    ContinuedOnPool = Thread.CurrentThread.IsThreadPoolThread;
                    return sent.Result;
                }, TaskContinuationOptions.ExecuteSynchronously);
                Attached.Set();
                return continued;
            }
#pragma warning restore CS0618, CS0672
        }

        private static void RpcBufferSubclass()
        {
            string name = prefix + "-rpc-counting";
            CountingRpcBuffer opener = null;
            // The answer waits until the subclass's code is attached to it
            using (var owner = new RpcBuffer(name, (id, payload) =>
            {
                opener.Attached.Wait(5000);
                return Sum(id, payload);
            }))
            using (opener = new CountingRpcBuffer(name))
            {
                RpcResponse response = opener.RemoteRequest(new byte[] { 20, 22 }, 5000);
                Expect(response.Success, "RemoteRequest got no answer");
                Same(BitConverter.ToInt32(response.Data, 0), 42, "RemoteRequest");
                Same(opener.Sent, 1, "calls of the override");
                // The read thread, which takes every response, is for the library's own code only
                Expect(opener.ContinuedOnPool, "the override's code after the response ran on the read thread");
            }
        }

        private static void FastStructureCopies()
        {
            byte* memory = stackalloc byte[3 + 2 * ReadingSize];
            var at = (IntPtr)(memory + 3);

            Reading reading = MakeReading(1);
            FastStructure.StructureToPtr(ref reading, at);
            SameImage(new ReadOnlySpan<byte>(memory + 3, ReadingSize).ToArray(), 0, ReadingImage(1), "StructureToPtr");
            SameReading(FastStructure.PtrToStructure<Reading>(at), 1, "PtrToStructure");
            SameReading(FastStructure<Reading>.PtrToStructure(at), 1, "FastStructure<T>.PtrToStructure");

            byte[] bytes = FastStructure.ToBytes(ref reading);
            SameImage(bytes, 0, ReadingImage(1), "ToBytes");
            SameReading(FastStructure.FromBytes<Reading>(bytes), 1, "FromBytes");
            var padded = new byte[ReadingSize + 5];
            FastStructure.CopyTo(ref reading, padded, 5);
            SameImage(padded, 5, ReadingImage(1), "CopyTo");

            FastStructure.WriteArray(at, new[] { MakeReading(8), MakeReading(2), MakeReading(3) }, 1, 2);
            SameImage(new ReadOnlySpan<byte>(memory + 3, 2 * ReadingSize).ToArray(), ReadingSize, ReadingImage(3), "WriteArray");
            var readings = new Reading[3];
            FastStructure.ReadArray(readings, at, 1, 2);
            SameReading(readings[1], 2, "ReadArray element 1");
            SameReading(readings[2], 3, "ReadArray element 2");

            int number = 7;
            Expect(FastStructure.GetPtr(ref number) == &number, "GetPtr");
            Expect(FastStructure<int>.GetPtr(ref number) == &number, "FastStructure<T>.GetPtr");
        }

        private static void ElementSizes()
        {
            Same(FastStructure.SizeOf<Reading>(), ReadingSize, "Reading");
            Same(FastStructure<Reading>.Size, ReadingSize, "FastStructure<Reading>.Size");
            Same(FastStructure.SizeOf<Position>(), 16, "Position");
            Same(FastStructure.SizeOf<bool>(), 1, "bool");
            Same(FastStructure.SizeOf<char>(), 2, "char");
            Same(FastStructure.SizeOf<int>(), 4, "int");
            Same(FastStructure.SizeOf<long>(), 8, "long");
            Same(FastStructure.SizeOf<decimal>(), 16, "decimal");
            Same(FastStructure.SizeOf<Guid>(), 16, "Guid");
            Same(FastStructure.SizeOf<TimeSpan>(), 8, "TimeSpan");
        }

#pragma warning disable CS0649 // Never assigned: only the types are used
        private struct HoldsAString
        {
            public int Number;
            public string Text;
        }

        private struct HoldsADateTimeOffset
        {
            public int Number;
            public DateTimeOffset At;
        }
#pragma warning restore CS0649

        private static void Refused<T>(string what) where T : struct
        {
            try
            {
                FastStructure.SizeOf<T>();
            }
            catch (TypeInitializationException e) when (e.InnerException is ArgumentException)
            {
                return;
            }
            throw new InvalidOperationException(what + " was not refused with a TypeInitializationException holding an ArgumentException");
        }

        private static void RefusedElementTypes()
        {
            Refused<HoldsAString>("a structure holding a reference");
            Refused<KeyValuePair<int, int>>("a generic structure");
            Refused<HoldsADateTimeOffset>("a structure holding a DateTimeOffset");
            Refused<DateTime>("DateTime");
            Refused<DayOfWeek>("an enum");
        }

        private static void OptionsAndInfo()
        {
            string name = prefix + "-options";
            var options = new SharedMemoryOptions { OpenMode = SharedMemoryOpenMode.CreateOrOpen, OpenTimeout = TimeSpan.FromSeconds(2) };
            using (var first = new BufferReadWrite(name, 256, options))
            using (var second = new BufferReadWrite(name, 256, options))
            {
                Expect(first.IsOwnerOfSharedMemory && !second.IsOwnerOfSharedMemory, "create-or-open: the first creates, the second opens");
                Expect(SharedBuffer.TryGetInfo(name, out SharedBufferInfo info), "TryGetInfo found nothing");
                Same(info.BufferSize, 256L, "TryGetInfo's BufferSize");
                Expect(info.IsReady && info.IsSupported, "TryGetInfo's IsReady and IsSupported");
            }
            Expect(!SharedBuffer.TryGetInfo(name, out _), "TryGetInfo found the buffer after it was closed");
        }

        #endregion

        #region The exchange with a JIT process

        /// <summary>
        /// This process creates an array, a ring and an RPC channel and starts the program's JIT build as the second process, which
        /// reads what this one wrote, writes its own, and calls this one.
        /// </summary>
        private static void Exchange(string peer)
        {
            string name = prefix + "-exchange";
            using (var array = new SharedArray<Reading>(name + "-array", 4))
            using (var ring = new CircularBuffer(name + "-ring", 4, 256))
            using (var rpc = new RpcBuffer(name + "-rpc", Sum))
            {
                array[0] = MakeReading(0);
                array[1] = MakeReading(1);
                Reading reading = MakeReading(2);
                ring.Write(ref reading);

                var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true };
                start.ArgumentList.Add(peer);
                start.ArgumentList.Add("peer");
                start.ArgumentList.Add(name);
                using (Process process = Process.Start(start))
                {
                    string output = process.StandardOutput.ReadToEnd();
                    if (!process.WaitForExit(60000))
                    {
                        process.Kill();
                        throw new InvalidOperationException("the second process did not end within 60 s");
                    }
                    foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                        Console.WriteLine("      " + line.TrimEnd());
                    Same(process.ExitCode, 0, "the second process's exit code");
                }

                SameReading(array[2], 3, "the element the second process wrote");
                Same(ring.Read(out reading), ReadingSize, "Read of the structure the second process wrote");
                SameReading(reading, 4, "the structure the second process wrote");
            }
        }

        private static int Peer(string name)
        {
            Console.WriteLine("second process: " + Runtime());
            Run("second process: the array", () =>
            {
                using (var array = new SharedArray<Reading>(name + "-array"))
                {
                    SameReading(array[0], 0, "element 0");
                    SameReading(array[1], 1, "element 1");
                    array[2] = MakeReading(3);
                }
            });
            Run("second process: the ring", () =>
            {
                using (var ring = new CircularBuffer(name + "-ring"))
                {
                    Same(ring.Read(out Reading reading), ReadingSize, "Read of a structure");
                    SameReading(reading, 2, "the structure");
                    reading = MakeReading(4);
                    ring.Write(ref reading);
                }
            });
            Run("second process: the RPC call", () =>
            {
                using (var rpc = new RpcBuffer(name + "-rpc"))
                {
                    RpcResponse response = rpc.RemoteRequest(new byte[] { 123, 10 }, 5000);
                    Expect(response.Success, "RemoteRequest got no answer");
                    Same(BitConverter.ToInt32(response.Data, 0), 133, "RemoteRequest");
                }
            });
            return failures == 0 ? 0 : 1;
        }

        #endregion
    }
}

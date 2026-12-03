#if HAS_RPC_BUFFER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;
using static SharedMemoryTests.CreateOrOpenTests;

namespace SharedMemoryTests
{
    /// <summary>
    /// <see cref="RpcBufferOptions"/> and the RpcBuffer constructors that take it, on every OS and every build that has RpcBuffer: the
    /// defaults; the checks each constructor makes before it makes anything; a call each way through each constructor, with an opener
    /// made either way; and the constructor each of today's call shapes binds to, which no new constructor may take. Where the files
    /// go is <see cref="RpcBufferDirectoryTests"/>'.
    /// </summary>
    [TestClass]
    public class RpcBufferOptionsTests
    {
        internal const string ActionHandler = "Action<ulong, byte[]>";
        internal const string AsyncHandler = "Func<ulong, byte[], Task>";
        internal const string ResultHandler = "Func<ulong, byte[], byte[]>";
        internal const string AsyncResultHandler = "Func<ulong, byte[], Task<byte[]>>";
        internal const string NoHandler = "no handler";

        const string ElectionMutex = "SharedMemory_OwnerMutex";
        const string OwnerReads = "_Owner_SharedMemory_MMF";
        const string OwnerWrites = "_Opener_SharedMemory_MMF";

        static readonly byte[] Payload = { 10, 20, 30, 250 };

        /// <summary>
        /// The five constructors with options, each called as a user would write it, with a lambda of its handler's type. The lambda
        /// tells <see cref="Calls"/> of each call, and where its type has a result, answers with each byte plus 2.
        /// </summary>
        internal static readonly Dictionary<string, Func<string, RpcBufferOptions, Calls, RpcBuffer>> WithOptions =
            new Dictionary<string, Func<string, RpcBufferOptions, Calls, RpcBuffer>>
            {
                { ActionHandler, (name, options, calls) => new RpcBuffer(name, (msgId, payload) => { calls.Took(payload); }, options) },
                { AsyncHandler, (name, options, calls) => new RpcBuffer(name, async (msgId, payload) => { await Task.Yield(); calls.Took(payload); }, options) },
                { ResultHandler, (name, options, calls) => new RpcBuffer(name, (msgId, payload) => { return calls.Answer(payload); }, options) },
                { AsyncResultHandler, (name, options, calls) => new RpcBuffer(name, async (msgId, payload) => { await Task.Yield(); return calls.Answer(payload); }, options) },
                { NoHandler, (name, options, calls) => new RpcBuffer(name, options) },
            };

        [TestMethod]
        public void Defaults()
        {
            var options = new RpcBufferOptions();
            Assert.AreEqual(50000, options.BufferCapacity, "BufferCapacity");
            Assert.AreEqual(10, options.BufferNodeCount, "BufferNodeCount");
            Assert.IsNull(options.UnixDirectory, "UnixDirectory");
        }

        /// <summary>
        /// Null options make each constructor throw ArgumentNullException naming them, before it makes anything: no election object,
        /// buffer or event is left under the channel's name.
        /// </summary>
        [TestMethod]
        [DataRow(ActionHandler)]
        [DataRow(AsyncHandler)]
        [DataRow(ResultHandler)]
        [DataRow(AsyncResultHandler)]
        [DataRow(NoHandler)]
        public void NullOptions_Throws(string handler)
        {
            string name = NewName();
            var e = Assert.ThrowsExactly<ArgumentNullException>(() => WithOptions[handler](name, null, new Calls()).Dispose(), handler);
            Assert.AreEqual("options", e.ParamName, handler);
            CollectionAssert.AreEqual(new string[0], LeftOfChannel(name), handler + ": what is left under the channel's name");
        }

        /// <summary>
        /// A BufferCapacity outside 256 bytes to 1 MB makes each constructor throw ArgumentOutOfRangeException naming the options, with a
        /// message that names BufferCapacity, before it makes anything.
        /// </summary>
        [TestMethod]
        [DataRow(255)]
        [DataRow(1024 * 1024 + 1)]
        public void Capacity_OutOfRange_Throws(int capacity)
        {
            foreach (string handler in WithOptions.Keys)
            {
                string name = NewName();
                var options = new RpcBufferOptions { BufferCapacity = capacity };
                var e = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => WithOptions[handler](name, options, new Calls()).Dispose(), handler);
                Console.WriteLine(handler + ": " + e.Message);
                Assert.AreEqual("options", e.ParamName, handler);
                Assert.AreEqual((object)capacity, e.ActualValue, handler);
                StringAssert.Contains(e.Message, "BufferCapacity", handler);
                CollectionAssert.AreEqual(new string[0], LeftOfChannel(name), handler + ": what is left under the channel's name");
            }
        }

        /// <summary>
        /// The bounds themselves are taken: an owner made with a BufferCapacity of 256 bytes or 1 MB, and 2 nodes, has rings of those
        /// sizes, which its opener takes.
        /// </summary>
        [TestMethod]
        [DataRow(256)]
        [DataRow(1024 * 1024)]
        public void Capacity_InRange_Accepted(int capacity)
        {
            string name = NewName();
            using (var owner = new RpcBuffer(name, new RpcBufferOptions { BufferCapacity = capacity, BufferNodeCount = 2 }))
            using (var opener = new Probe(name))
            {
                Assert.IsTrue(owner.IsChannelOwner, "The first RpcBuffer on the channel is its owner.");
                Assert.AreEqual("node size " + capacity + " and " + capacity + ", node count 2 and 2", opener.Sizes, "the sizes the opener took from its owner");
            }
        }

        /// <summary>
        /// A UnixDirectory that is not an absolute path makes each constructor throw ArgumentException naming the options, before it
        /// makes anything, on every OS and build: the rows of <see cref="UnixDirectoryTests.Malformed_Throws"/>.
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
            foreach (string handler in WithOptions.Keys)
            {
                string name = NewName();
                var options = new RpcBufferOptions { UnixDirectory = UnixDirectoryTests.Malformed(row) };
                var e = Assert.ThrowsExactly<ArgumentException>(() => WithOptions[handler](name, options, new Calls()).Dispose(), handler);
                Assert.AreEqual("options", e.ParamName, handler);
                StringAssert.Contains(e.Message, "UnixDirectory must be an absolute path", handler);
                CollectionAssert.AreEqual(new string[0], LeftOfChannel(name), handler + ": what is left under the channel's name");
            }
        }

        /// <summary>
        /// Each constructor with options binds to the one for its handler's type, an async lambda to a Task-returning one as with
        /// today's constructors, and makes an owner of the options' sizes. An opener made today's way, or with default options, takes
        /// those sizes; the owner's call is answered by the opener, and the opener's by the owner's handler, if it has one.
        /// </summary>
        [TestMethod]
        [DataRow(ActionHandler, "today's")]
        [DataRow(ActionHandler, "with options")]
        [DataRow(AsyncHandler, "today's")]
        [DataRow(AsyncHandler, "with options")]
        [DataRow(ResultHandler, "today's")]
        [DataRow(ResultHandler, "with options")]
        [DataRow(AsyncResultHandler, "today's")]
        [DataRow(AsyncResultHandler, "with options")]
        [DataRow(NoHandler, "today's")]
        [DataRow(NoHandler, "with options")]
        public void EachConstructor_RoundTrips(string handler, string opener)
        {
            Func<string, RpcBufferOptions, Calls, RpcBuffer> make = WithOptions[handler];
            string expected = handler == NoHandler ? "(string, RpcBufferOptions)" : "(string, " + handler + ", RpcBufferOptions)";
            Assert.AreEqual(expected, RpcBufferCallShapes.BoundSignature(make.Method), "the constructor the call binds to");

            string name = NewName();
            var calls = new Calls();
            using (RpcBuffer owner = make(name, new RpcBufferOptions { BufferCapacity = 1024, BufferNodeCount = 4 }, calls))
            using (Probe other = opener == "today's" ? new Probe(name) : new Probe(name, new RpcBufferOptions()))
            {
                Assert.IsTrue(owner.IsChannelOwner, "The first RpcBuffer on the channel is its owner.");
                Assert.IsFalse(other.IsChannelOwner, "The second RpcBuffer on the channel is its opener.");
                Assert.AreEqual("node size 1024 and 1024, node count 4 and 4", other.Sizes, "the sizes the opener took from its owner");

                RpcResponse answer = owner.RemoteRequest(Payload, 5000);
                Assert.IsTrue(answer.Success, "The opener answers the owner's call.");
                CollectionAssert.AreEqual(RpcEndpoint.Add(Payload, 1), answer.Data, "The opener's answer.");

                if (handler != NoHandler)
                {
                    RpcResponse back = other.RemoteRequest(Payload, 5000);
                    Assert.IsTrue(back.Success, "The owner answers the opener's call.");
                    Assert.IsTrue(calls.Wait(5000), "The owner's handler was called.");
                    CollectionAssert.AreEqual(Payload, calls.Payloads.Single(), "The payload the owner's handler was given.");
                    if (handler == ResultHandler || handler == AsyncResultHandler)
                        CollectionAssert.AreEqual(RpcEndpoint.Add(Payload, 2), back.Data, "The owner's answer.");
                    else
                        Assert.AreEqual(0, back.Data == null ? 0 : back.Data.Length, "The owner's answer, from a handler with no result.");
                }
            }
        }

        /// <summary>
        /// Every constructor call shape of the README and today's tests, a lambda, delegate or method of each handler type among them,
        /// binds to the constructor it bound to before the constructors with options came: none to a new one. Read from the IL of each
        /// call, through reflection on the constructor it names.
        /// </summary>
        [TestMethod]
        public void TodaysCallShapes_Compile()
        {
            var wrong = new List<string>();
            int count = 0;
            foreach (RpcBufferCallShapes.Shape shape in RpcBufferCallShapes.TodaysShapes())
            {
                string bound = RpcBufferCallShapes.BoundSignature(shape.Make.Method);
                Console.WriteLine(shape.Label + ": RpcBuffer" + bound);
                if (bound != shape.Expected || bound.Contains("RpcBufferOptions"))
                    wrong.Add(shape.Label + ": RpcBuffer" + bound + ", not RpcBuffer" + shape.Expected);
                count++;
            }
            Assert.AreEqual(32, count, "the call shapes");
            CollectionAssert.AreEqual(new string[0], wrong, "the call shapes that bind to another constructor: " + string.Join("; ", wrong));
        }

        internal static string NewName()
        {
            return "RpcOptions" + Guid.NewGuid().ToString("N");
        }

        /// <summary>
        /// What is left under the channel's name: the files or lock files of its election, buffers and events on Linux and macOS
        /// (<see cref="CreateOrOpenTests.Left"/>, whose match on the start of a name finds them all); on Windows its buffers, events and
        /// election mutex.
        /// </summary>
        static string[] LeftOfChannel(string name)
        {
            var left = new List<string>(Left(name));
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                left.AddRange(Left(name + OwnerReads));
                left.AddRange(Left(name + OwnerWrites));
                Mutex election;
                if (Mutex.TryOpenExisting(name + ElectionMutex, out election))
                {
                    election.Dispose();
                    left.Add(name + ElectionMutex);
                }
            }
            return left.ToArray();
        }

        /// <summary>
        /// What a handler was given.
        /// </summary>
        internal sealed class Calls
        {
            readonly List<byte[]> payloads = new List<byte[]>();
            readonly SemaphoreSlim taken = new SemaphoreSlim(0);

            public void Took(byte[] payload)
            {
                lock (payloads)
                    payloads.Add(payload);
                taken.Release();
            }

            public byte[] Answer(byte[] payload)
            {
                Took(payload);
                return RpcEndpoint.Add(payload, 2);
            }

            public bool Wait(int timeout)
            {
                return taken.Wait(timeout);
            }

            public byte[][] Payloads
            {
                get
                {
                    lock (payloads)
                        return payloads.ToArray();
                }
            }
        }

        /// <summary>
        /// An end that answers each call with each byte plus 1, and shows the sizes of its two rings.
        /// </summary>
        sealed class Probe : RpcBuffer
        {
            public Probe(string name) : base(name, Answer) { }

            public Probe(string name, RpcBufferOptions options) : base(name, Answer, options) { }

            static byte[] Answer(ulong msgId, byte[] payload)
            {
                return RpcEndpoint.Add(payload, 1);
            }

            public string Sizes
            {
                get
                {
                    return "node size " + ReadBuffer.NodeBufferSize + " and " + WriteBuffer.NodeBufferSize
                        + ", node count " + ReadBuffer.NodeCount + " and " + WriteBuffer.NodeCount;
                }
            }
        }
    }
}
#endif

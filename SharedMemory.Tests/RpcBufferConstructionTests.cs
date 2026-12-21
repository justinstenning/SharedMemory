// SharedMemory (File: SharedMemoryTests\RpcBufferConstructionTests.cs)
// Copyright (c) 2026 Justin Stenning
// http://spazzarama.com
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in
// all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN
// THE SOFTWARE.

#if HAS_RPC_BUFFER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;
using static SharedMemoryTests.RpcBufferOptionsTests;
using static SharedMemoryTests.RpcPackets;

namespace SharedMemoryTests
{
    /// <summary>
    /// What an RpcBuffer does while it is being constructed: its own constructor starts reading the channel, so a subclass's
    /// constructor can already use it, and a request that arrives from then on is handled.
    /// </summary>
    [TestClass]
    public class RpcBufferConstructionTests
    {
        static readonly byte[] Payload = { 10, 20, 30, 250 };

        /// <summary>
        /// Calls the other end from its own constructor.
        /// </summary>
        sealed class CallsFromItsConstructor : RpcBuffer
        {
            public readonly RpcResponse Answer;

            public CallsFromItsConstructor(string name) : base(name)
            {
                Answer = RemoteRequest(Payload, 5000);
            }
        }

        /// <summary>
        /// Runs <paramref name="whileConstructing"/> in its own constructor, after RpcBuffer's has taken the handler.
        /// </summary>
        sealed class WaitsInItsConstructor : RpcBuffer
        {
            public WaitsInItsConstructor(string name, Func<ulong, byte[], byte[]> handler, Action whileConstructing) : base(name, handler)
            {
                whileConstructing();
            }
        }

        /// <summary>
        /// The four constructors that take a handler and the channel's sizes, each called as a user would write it. The lambda
        /// tells <see cref="Calls"/> of each call, and where its type has a result, answers with each byte plus 2, as
        /// <see cref="WithOptions"/>' do.
        /// </summary>
        static readonly Dictionary<string, Func<string, Calls, RpcBuffer>> WithSizes =
            new Dictionary<string, Func<string, Calls, RpcBuffer>>
            {
                { ActionHandler, (name, calls) => new RpcBuffer(name, (msgId, payload) => { calls.Took(payload); }, bufferCapacity: Capacity) },
                { AsyncHandler, (name, calls) => new RpcBuffer(name, async (msgId, payload) => { await Task.Yield(); calls.Took(payload); }, bufferCapacity: Capacity) },
                { ResultHandler, (name, calls) => new RpcBuffer(name, (msgId, payload) => { return calls.Answer(payload); }, bufferCapacity: Capacity) },
                { AsyncResultHandler, (name, calls) => new RpcBuffer(name, async (msgId, payload) => { await Task.Yield(); return calls.Answer(payload); }, bufferCapacity: Capacity) },
            };

        /// <summary>
        /// The four constructors whose handler takes a cancellation token, keyed by the handler they match without one.
        /// </summary>
        static readonly Dictionary<string, Func<string, Calls, RpcBuffer>> WithToken =
            new Dictionary<string, Func<string, Calls, RpcBuffer>>
            {
                { ActionHandler, (name, calls) => new RpcBuffer(name, (Action<ulong, byte[], CancellationToken>)((msgId, payload, token) => { calls.Took(payload); }), new RpcBufferOptions { BufferCapacity = Capacity }) },
                { AsyncHandler, (name, calls) => new RpcBuffer(name, (Func<ulong, byte[], CancellationToken, Task>)(async (msgId, payload, token) => { await Task.Yield(); calls.Took(payload); }), new RpcBufferOptions { BufferCapacity = Capacity }) },
                { ResultHandler, (name, calls) => new RpcBuffer(name, (Func<ulong, byte[], CancellationToken, byte[]>)((msgId, payload, token) => { return calls.Answer(payload); }), new RpcBufferOptions { BufferCapacity = Capacity }) },
                { AsyncResultHandler, (name, calls) => new RpcBuffer(name, (Func<ulong, byte[], CancellationToken, Task<byte[]>>)(async (msgId, payload, token) => { await Task.Yield(); return calls.Answer(payload); }), new RpcBufferOptions { BufferCapacity = Capacity }) },
            };

        static RpcBuffer Make(string handler, bool withOptions, string name, Calls calls)
        {
            return withOptions ? WithOptions[handler](name, new RpcBufferOptions { BufferCapacity = Capacity }, calls) : WithSizes[handler](name, calls);
        }

        static string NewName()
        {
            return "RpcConstruction" + Guid.NewGuid().ToString("N");
        }

        /// <summary>
        /// A subclass can call the other end from its constructor and get the answer there: RpcBuffer's constructor has started
        /// reading the channel before the subclass's runs.
        /// </summary>
        [TestMethod]
        public void Subclass_CallsTheOtherEndFromItsConstructor()
        {
            string name = NewName();
            using (var owner = new RpcBuffer(name, (msgId, payload) => RpcEndpoint.Add(payload, 1), bufferCapacity: Capacity))
            using (var opener = new CallsFromItsConstructor(name))
            {
                Assert.IsTrue(owner.IsChannelOwner, "The first RpcBuffer on the channel is its owner.");
                Assert.IsTrue(opener.Answer.Success, "The owner answers the call the opener's constructor made.");
                CollectionAssert.AreEqual(RpcEndpoint.Add(Payload, 1), opener.Answer.Data, "The owner's answer.");
            }
        }

        /// <summary>
        /// A request that arrives while a subclass's constructor runs is handled by the handler the subclass gave RpcBuffer's
        /// constructor, without waiting for the subclass's constructor to end.
        /// </summary>
        [TestMethod]
        public void Subclass_AnswersARequestDuringItsConstructor()
        {
            string name = NewName();
            RpcResponse answer = null;
            using (var owner = new RpcBuffer(name, bufferCapacity: Capacity))
            using (var opener = new WaitsInItsConstructor(name, (msgId, payload) => RpcEndpoint.Add(payload, 2),
                () => answer = owner.RemoteRequest(Payload, 5000)))
            {
                Assert.IsFalse(opener.IsChannelOwner, "The second RpcBuffer on the channel is its opener.");
                Assert.IsNotNull(answer, "The owner's call returned inside the opener's constructor.");
                Assert.IsTrue(answer.Success, "The opener answers a call made while its subclass's constructor runs.");
                CollectionAssert.AreEqual(RpcEndpoint.Add(Payload, 2), answer.Data, "The opener's answer.");
            }
        }

        /// <summary>
        /// A request that reaches an opener while its constructor runs is handled, whichever constructor took the handler. The
        /// owner calls while the opener's constructor is held just after the opener started reading, and is answered there.
        /// </summary>
        [TestMethod]
        [DataRow(ActionHandler, false)]
        [DataRow(ActionHandler, true)]
        [DataRow(AsyncHandler, false)]
        [DataRow(AsyncHandler, true)]
        [DataRow(ResultHandler, false)]
        [DataRow(ResultHandler, true)]
        [DataRow(AsyncResultHandler, false)]
        [DataRow(AsyncResultHandler, true)]
        public void Request_ArrivingWhileTheOpenerIsConstructed_IsHandled(string handler, bool withOptions)
        {
            string name = NewName();
            var calls = new Calls();
            using (var owner = new RpcBuffer(name, bufferCapacity: Capacity))
            {
                Held held = HoldConstructor(false, () => owner.RemoteRequest(Payload, 2000));
                using (RpcBuffer opener = Construct(() => Make(handler, withOptions, name, calls)))
                {
                    Assert.IsFalse(opener.IsChannelOwner, "The second RpcBuffer on the channel is its opener.");
                    AssertHandled(handler, held, calls);
                }
            }
        }

        /// <summary>
        /// The same for an owner: an opener that joins and calls while the owner's constructor is held just after the owner
        /// started reading is answered there.
        /// </summary>
        [TestMethod]
        [DataRow(ActionHandler, false)]
        [DataRow(ActionHandler, true)]
        [DataRow(AsyncHandler, false)]
        [DataRow(AsyncHandler, true)]
        [DataRow(ResultHandler, false)]
        [DataRow(ResultHandler, true)]
        [DataRow(AsyncResultHandler, false)]
        [DataRow(AsyncResultHandler, true)]
        public void Request_ArrivingWhileTheOwnerIsConstructed_IsHandled(string handler, bool withOptions)
        {
            string name = NewName();
            var calls = new Calls();
            RpcBuffer opener = null;
            try
            {
                Held held = HoldConstructor(true, () =>
                {
                    opener = new RpcBuffer(name);
                    return opener.RemoteRequest(Payload, 2000);
                });
                using (RpcBuffer owner = Construct(() => Make(handler, withOptions, name, calls)))
                {
                    Assert.IsTrue(owner.IsChannelOwner, "The first RpcBuffer on the channel is its owner.");
                    AssertHandled(handler, held, calls);
                }
            }
            finally
            {
                if (opener != null)
                    opener.Dispose();
            }
        }

        /// <summary>
        /// The same for an opener whose handler takes a cancellation token.
        /// </summary>
        [TestMethod]
        [DataRow(ActionHandler)]
        [DataRow(AsyncHandler)]
        [DataRow(ResultHandler)]
        [DataRow(AsyncResultHandler)]
        public void Request_ArrivingWhileTheOpenerIsConstructed_IsHandledByAHandlerThatTakesAToken(string handler)
        {
            string name = NewName();
            var calls = new Calls();
            using (var owner = new RpcBuffer(name, bufferCapacity: Capacity))
            {
                Held held = HoldConstructor(false, () => owner.RemoteRequest(Payload, 2000));
                using (RpcBuffer opener = Construct(() => WithToken[handler](name, calls)))
                {
                    Assert.IsFalse(opener.IsChannelOwner, "The second RpcBuffer on the channel is its opener.");
                    AssertHandled(handler, held, calls);
                }
            }
        }

        /// <summary>
        /// The same for an owner whose handler takes a cancellation token.
        /// </summary>
        [TestMethod]
        [DataRow(ActionHandler)]
        [DataRow(AsyncHandler)]
        [DataRow(ResultHandler)]
        [DataRow(AsyncResultHandler)]
        public void Request_ArrivingWhileTheOwnerIsConstructed_IsHandledByAHandlerThatTakesAToken(string handler)
        {
            string name = NewName();
            var calls = new Calls();
            RpcBuffer opener = null;
            try
            {
                Held held = HoldConstructor(true, () =>
                {
                    opener = new RpcBuffer(name);
                    return opener.RemoteRequest(Payload, 2000);
                });
                using (RpcBuffer owner = Construct(() => WithToken[handler](name, calls)))
                {
                    Assert.IsTrue(owner.IsChannelOwner, "The first RpcBuffer on the channel is its owner.");
                    AssertHandled(handler, held, calls);
                }
            }
            finally
            {
                if (opener != null)
                    opener.Dispose();
            }
        }

        /// <summary>
        /// What happened while a constructor was held.
        /// </summary>
        sealed class Held
        {
            public int Times;
            public RpcResponse Answer;
            public ulong RequestsReceived;
        }

        /// <summary>
        /// Holds the constructor that this thread runs next, of an owner or of an opener, just after its instance has started
        /// reading the channel, while <paramref name="call"/> makes the other end's request. Another thread's constructors, and
        /// this thread's for the other role, go through.
        /// </summary>
        static Held HoldConstructor(bool ofOwner, Func<RpcResponse> call)
        {
            var held = new Held();
            int thread = Environment.CurrentManagedThreadId;
            RpcBuffer.ReadStarted = constructing =>
            {
                if (Environment.CurrentManagedThreadId != thread || constructing.IsChannelOwner != ofOwner)
                    return;
                held.Times++;
                held.Answer = call();
                held.RequestsReceived = constructing.Statistics.RequestsReceived;
            };
            return held;
        }

        static RpcBuffer Construct(Func<RpcBuffer> make)
        {
            try
            {
                return make();
            }
            finally
            {
                RpcBuffer.ReadStarted = null;
            }
        }

        static void AssertHandled(string handler, Held held, Calls calls)
        {
            Assert.AreEqual(1, held.Times, "The constructor was held once.");
            Assert.IsTrue(held.Answer.Success, "A request that arrived while the constructor ran is answered. The instance received "
                + held.RequestsReceived + " request, and its handler ran " + calls.Payloads.Length + " times.");
            CollectionAssert.AreEqual(Payload, calls.Payloads.Single(), "The payload the handler was given.");
            if (handler == ResultHandler || handler == AsyncResultHandler)
                CollectionAssert.AreEqual(RpcEndpoint.Add(Payload, 2), held.Answer.Data, "The handler's answer.");
            else
                Assert.AreEqual(0, held.Answer.Data == null ? 0 : held.Answer.Data.Length, "The answer, from a handler with no result.");
        }
    }
}
#endif

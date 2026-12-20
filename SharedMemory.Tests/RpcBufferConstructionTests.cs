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
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;
using static SharedMemoryTests.RpcPackets;

namespace SharedMemoryTests
{
    /// <summary>
    /// What an RpcBuffer does while it is being constructed: its own constructor starts reading the channel, so a subclass's
    /// constructor can already use it.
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
    }
}
#endif

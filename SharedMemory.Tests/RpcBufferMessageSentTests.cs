// SharedMemory (File: SharedMemoryTests\RpcBufferMessageSentTests.cs)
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
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;
using static SharedMemoryTests.RpcPackets;

namespace SharedMemoryTests
{
    /// <summary>
    /// <see cref="RpcBufferOptions.MessageSent"/>: what it is told of each message an RpcBuffer sends, and that nothing it does
    /// stops one.
    /// Several tests stand in for the peer at the ring level: the owner of channel "x" reads "x_Owner_SharedMemory_MMF" and
    /// writes "x_Opener_SharedMemory_MMF".
    /// </summary>
    [TestClass]
    public class RpcBufferMessageSentTests
    {
        string name;
        readonly List<IDisposable> owned = new List<IDisposable>();

        [TestInitialize]
        public void Initialise()
        {
            name = "RpcMessageSentTest" + Guid.NewGuid().ToString();
        }

        [TestCleanup]
        public void Cleanup()
        {
            for (int i = owned.Count - 1; i >= 0; i--)
            {
                owned[i].Dispose();
            }
            owned.Clear();
        }

        [TestMethod]
        public void MessageSent_DefaultsToNull()
        {
            Assert.IsNull(new RpcBufferOptions().MessageSent);
        }

        [TestMethod]
        public void MessageSent_SeesEachMessageOnce()
        {
            var seen = new MessageLog();
            var owner = Own(new RpcBuffer(name, (id, payload) =>
            {
                if (payload[0] == 0xEE)
                {
                    throw new InvalidOperationException("boom");
                }
                return new byte[] { 7, 8 };
            }, new RpcBufferOptions { BufferCapacity = Capacity, RemoteCancel = true, MessageSent = seen.Add }));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            // Each step's packets are read off the ring before the next, so the callback's calls come in the same order
            var packets = new List<byte[]>();
            Action<int> read = count =>
            {
                for (int i = 0; i < count; i++)
                {
                    packets.Add(ReadPacketBytes(fromOwner, 3000));
                }
                WaitUntil(() => seen.Count >= packets.Count, 3000);
            };
            WritePacket(toOwner, Packet(MessageType.RpcRequest, 0x1122, 0, new byte[] { 1 }, 1, 1));
            read(1);
            WritePacket(toOwner, Packet(MessageType.RpcRequest, 0x1123, 0, new byte[] { 0xEE }, 1, 1));
            read(1);
            WritePacket(toOwner, Packet((MessageType)9, 0x1124, 0, new byte[] { 1 }, 1, 1));
            read(1);
            owner.Post(new byte[] { 5 });
            read(1);
            owner.Post();
            read(1);
            owner.RemoteRequest(new byte[] { 6 }, timeoutMs: 50);
            read(2);
            Thread.Sleep(100); // for a call too many

            // What each packet says of its message, and what the callback was told
            Assert.AreEqual(
                "RpcResponse, answers 1122, 07-08, post False\n" +
                "ErrorInRpc, answers 1123, no payload, post False\n" +
                "ErrorInRpc, answers 1124, no payload, post False\n" +
                "RpcRequest, answers 0, 05, post True\n" +
                "RpcRequest, answers 0, no payload, post True\n" +
                "RpcRequest, answers 0, 06, post False\n" +
                "Cancel, answers the request before it, no payload, post False",
                string.Join("\n", packets.Select((packet, i) => Describe(packet, i == 0 ? null : packets[i - 1]))));
            Assert.AreEqual(
                string.Join("\n", packets.Select((packet, i) => $"{BitConverter.ToUInt64(packet, 8)} sent True: {Describe(packet, i == 0 ? null : packets[i - 1])}")),
                string.Join("\n", seen.All.Select((m, i) => $"{m.MessageId} sent {m.Sent}: {Describe(m, i == 0 ? 0 : seen.All[i - 1].MessageId)}")));
        }

        [TestMethod]
        public void MessageSent_SeesAnErrorsText()
        {
            var seen = new MessageLog();
            Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((id, payload) => { throw new InvalidOperationException("boom"); }),
                new RpcBufferOptions { BufferCapacity = Capacity, ErrorDetail = RpcErrorDetail.Message, MessageSent = seen.Add }));
            var opener = Own(new RpcBuffer(name));

            opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);
            WaitUntil(() => seen.Count >= 1, 3000);

            Assert.AreEqual(
                "ErrorInRpc: System.InvalidOperationException: boom, sent True",
                string.Join("\n", seen.All.Select(m => $"{m.Type}: {Encoding.UTF8.GetString(m.Payload)}, sent {m.Sent}")));
        }

        [TestMethod]
        public void MessageSent_OfSeveralPackets_IsCalledOnceWithTheSendersArray()
        {
            var seen = new MessageLog();
            RpcBuffer owner = null;
            ulong packetsWritten = 0, messagesSent = 0;
            int onThread = 0;
            owner = Own(new RpcBuffer(name, new RpcBufferOptions
            {
                BufferCapacity = Capacity,
                MessageSent = m =>
                {
                    packetsWritten = owner.Statistics.PacketsWritten;
                    messagesSent = owner.Statistics.MessagesSent;
                    onThread = Thread.CurrentThread.ManagedThreadId;
                    seen.Add(m);
                }
            }));
            var message = new byte[2 * PacketPayload + 1];

            owner.RemoteRequest(message, timeoutMs: 0);

            Assert.AreEqual(
                "calls 1, the sender's array True, on the sender's thread True, after 3 packets, 1 message counted",
                $"calls {seen.Count}, the sender's array {ReferenceEquals(message, seen.All[0].Payload)}, on the sender's thread {onThread == Thread.CurrentThread.ManagedThreadId}, " +
                $"after {packetsWritten} packets, {messagesSent} message counted");
        }

        [TestMethod]
        public void MessageSent_UnsentMessage_HasSentFalse()
        {
            var seen = new MessageLog();
            var owner = Own(new RpcBuffer(name, new RpcBufferOptions { BufferCapacity = Capacity, RemoteCancel = true, MessageSent = seen.Add }));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));
            Fill(fromOwner);

            // Nobody reads: a post, and a request that waits for room. Then there is room, and no cancel comes for the request,
            // which was not sent
            var posted = owner.Post(new byte[] { 1 }, timeoutMs: 0);
            var status = owner.RemoteRequest(new byte[] { 2 }, timeoutMs: 100).Status;
            var junk = new byte[Capacity];
            while (fromOwner.Read(junk, 0, 0) > 0)
            {
            }
            Thread.Sleep(100);

            Assert.AreEqual(
                "posted False, TimedOut: RpcRequest 01 post True sent False; RpcRequest 02 post False sent False; messages sent 0",
                $"posted {posted}, {status}: {string.Join("; ", seen.All.Select(m => $"{m.Type} {BitConverter.ToString(m.Payload)} post {m.IsPost} sent {m.Sent}"))}; " +
                $"messages sent {owner.Statistics.MessagesSent}");
        }

        [TestMethod]
        public void MessageSent_IsNotCalled_ForAReplyGivenUpBeforeItsWrite()
        {
            // The opener's handler ends after the opener is disposed, or after the owner closed the channel
            var outcomes = new List<string>();
            foreach (var closed in new[] { "opener disposed", "owner disposed" })
            foreach (var reply in new[] { "response", "error", "error with detail" })
            {
                var channel = name + "-" + closed.Replace(' ', '-') + "-" + reply.Replace(' ', '-');
                var seen = new MessageLog();
                using (var started = new ManualResetEventSlim())
                using (var release = new ManualResetEventSlim())
                {
                    var owner = Own(new RpcBuffer(channel, new RpcBufferOptions { BufferCapacity = Capacity }));
                    var opener = Own(new RpcBuffer(channel, (Func<ulong, byte[], byte[]>)((id, payload) =>
                    {
                        started.Set();
                        release.Wait(20000);
                        if (reply != "response")
                        {
                            throw new InvalidOperationException("boom");
                        }
                        return payload;
                    }), new RpcBufferOptions { ErrorDetail = reply == "error with detail" ? RpcErrorDetail.Message : RpcErrorDetail.None, MessageSent = seen.Add }));

                    owner.Post(new byte[] { 1 });
                    var request = owner.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 20000);
                    var running = WaitUntil(() => opener.Statistics.RunningHandlers == 2, 5000);
                    (closed == "opener disposed" ? opener : owner).Dispose();
                    release.Set();
                    WaitUntil(() => opener.Statistics.RunningHandlers == 0, 5000);
                    Thread.Sleep(100); // for a call that should not come
                    outcomes.Add($"{closed}, {reply}: running {running}, calls {seen.Count}");
                }
            }

            Assert.AreEqual(
                "opener disposed, response: running True, calls 0\n" +
                "opener disposed, error: running True, calls 0\n" +
                "opener disposed, error with detail: running True, calls 0\n" +
                "owner disposed, response: running True, calls 0\n" +
                "owner disposed, error: running True, calls 0\n" +
                "owner disposed, error with detail: running True, calls 0",
                string.Join("\n", outcomes));
        }

        [TestMethod]
        public void MessageSent_ThatThrows_BreaksNothing()
        {
            int calls = 0;
            Action<RpcMessageInfo> throws = m =>
            {
                Interlocked.Increment(ref calls);
                throw new InvalidOperationException("from the callback");
            };
            var options = new RpcBufferOptions { BufferCapacity = Capacity, Dispatch = RpcDispatch.Ordered, RemoteCancel = true, MessageSent = throws };
            int posts = 0;
            var timedOutCallReturned = Own(new ManualResetEventSlim());
            var owner = Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((id, payload) =>
            {
                switch (payload[0])
                {
                    case 1:
                        return payload;
                    case 2:
                        Interlocked.Increment(ref posts);
                        return null;
                    case 3:
                        timedOutCallReturned.Wait(20000);
                        return payload;
                    default:
                        throw new InvalidOperationException("boom");
                }
            }), options));
            var opener = Own(new RpcBuffer(name, options));

            var first = opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);
            var failed = opener.RemoteRequest(new byte[] { 4 }, timeoutMs: 5000);
            var posted = opener.Post(new byte[] { 2 });
            var timedOut = opener.RemoteRequest(new byte[] { 3 }, timeoutMs: 50);
            timedOutCallReturned.Set();
            var last = opener.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 5000).Result;
            WaitUntil(() => Volatile.Read(ref calls) >= 10, 3000);

            // Five requests and posts and a cancel from the opener, and the owner's four replies
            Assert.AreEqual(
                "Ok, RemoteError, posted True and handled 1, TimedOut, Ok; pending 0, calls 10",
                $"{first.Status}, {failed.Status}, posted {posted} and handled {Volatile.Read(ref posts)}, {timedOut.Status}, {last.Status}; " +
                $"pending {opener.Statistics.PendingRequests}, calls {Volatile.Read(ref calls)}");
        }

        [TestMethod]
        public void MessageSent_ThatBlocks_HoldsUpNoOtherSend()
        {
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var owner = Own(new RpcBuffer(name, new RpcBufferOptions
                {
                    BufferCapacity = Capacity,
                    MessageSent = m =>
                    {
                        if (m.Payload[0] == 1)
                        {
                            entered.Set();
                            release.Wait(20000);
                        }
                    }
                }));

                var blocked = Task.Factory.StartNew(() => owner.Post(new byte[] { 1 }), TaskCreationOptions.LongRunning);
                var inCallback = entered.Wait(5000);
                var other = owner.Post(new byte[] { 2 }, timeoutMs: 0);
                var stillBlocked = !blocked.IsCompleted;
                release.Set();

                Assert.AreEqual("in the callback True, the other sent True, while it blocked True, then sent True",
                    $"in the callback {inCallback}, the other sent {other}, while it blocked {stillBlocked}, then sent {blocked.Result}");
            }
        }

        [TestMethod]
        public void MessageSent_ThatBlocks_DoesNotHoldUpDispose()
        {
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var owner = Own(new RpcBuffer(name, new RpcBufferOptions
                {
                    BufferCapacity = Capacity,
                    MessageSent = m =>
                    {
                        entered.Set();
                        release.Wait(20000);
                    }
                }));

                var call = Task.Factory.StartNew(() => owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 20000), TaskCreationOptions.LongRunning);
                var inCallback = entered.Wait(5000);
                owner.Dispose();
                var finished = owner.DisposeFinished;
                var stillBlocked = !call.IsCompleted;
                release.Set();

                Assert.AreEqual("in the callback True, Dispose finished True, while it blocked True, the call Closed",
                    $"in the callback {inCallback}, Dispose finished {finished}, while it blocked {stillBlocked}, the call {call.Result.Status}");
            }
        }

        [TestMethod]
        public void MessageSent_WhenTheWriteThrows_HasSentFalseAndTheCallerGetsTheException()
        {
            // Rings that no RpcBuffer made, whose nodes have no room for a payload after the header
            var seen = new MessageLog();
            string thrown = "nothing";
            using (RpcBufferLifetimeTests.HoldOwnerRole(name + "SharedMemory_OwnerMutex"))
            using (new CircularBuffer(name + "_Opener_SharedMemory_MMF", 2, HeaderSize))
            using (new CircularBuffer(name + "_Owner_SharedMemory_MMF", 2, HeaderSize))
            using (var opener = new RpcBuffer(name, new RpcBufferOptions { MessageSent = m => { seen.Add(m); throw new InvalidOperationException("from the callback"); } }))
            {
                try
                {
                    opener.Post(new byte[] { 1 });
                }
                catch (Exception ex)
                {
                    thrown = ex.GetType().Name;
                }
            }

            Assert.AreEqual("threw ArgumentException; RpcRequest sent False", $"threw {thrown}; {string.Join("; ", seen.All.Select(m => $"{m.Type} sent {m.Sent}"))}");
        }

        [TestMethod]
        public void MessageSent_IsReadWhenTheRpcBufferIsMade()
        {
            int first = 0, second = 0;
            var options = new RpcBufferOptions { BufferCapacity = Capacity, MessageSent = m => first++ };
            var owner = Own(new RpcBuffer(name, options));
            options.MessageSent = m => second++;

            owner.Post();

            Assert.AreEqual("1, 0", $"{first}, {second}");
        }

        /// <summary>
        /// The messages a callback was told of, in order.
        /// </summary>
        class MessageLog
        {
            readonly List<RpcMessageInfo> messages = new List<RpcMessageInfo>();

            public void Add(RpcMessageInfo message)
            {
                lock (messages)
                {
                    messages.Add(message);
                }
            }

            public int Count { get { lock (messages) { return messages.Count; } } }

            public RpcMessageInfo[] All { get { lock (messages) { return messages.ToArray(); } } }
        }

        static string Describe(byte[] packet, byte[] before)
        {
            if (packet.Length < HeaderSize)
            {
                return "no packet";
            }
            return Describe((MessageType)packet[1], BitConverter.ToUInt64(packet, 16), packet.Skip(packet[0]).ToArray(),
                packet[0] == 36 && (packet[32] & 1) != 0, before == null || before.Length < HeaderSize ? 0 : BitConverter.ToUInt64(before, 8));
        }

        static string Describe(RpcMessageInfo message, ulong idBefore)
        {
            return Describe(message.Type, message.ResponseId, message.Payload, message.IsPost, idBefore);
        }

        static string Describe(MessageType type, ulong responseId, byte[] payload, bool post, ulong idBefore)
        {
            var answers = responseId != 0 && responseId == idBefore ? "the request before it" : responseId.ToString("X");
            return $"{type}, answers {answers}, {(payload == null || payload.Length == 0 ? "no payload" : BitConverter.ToString(payload))}, post {post}";
        }

        /// <summary>
        /// The next packet in the ring, header and payload, or an empty array if none comes within the timeout.
        /// </summary>
        static byte[] ReadPacketBytes(CircularBuffer ring, int timeoutMs)
        {
            var node = new byte[Capacity];
            if (ring.Read(node, 0, timeoutMs) < HeaderSize)
            {
                return new byte[0];
            }
            var packet = new byte[node[0] + BitConverter.ToInt32(node, 28)];
            Buffer.BlockCopy(node, 0, packet, 0, packet.Length);
            return packet;
        }

        /// <summary>
        /// Fills a ring, so that its writer finds no room.
        /// </summary>
        static void Fill(CircularBuffer ring)
        {
            var junk = new byte[Capacity];
            while (ring.Write(junk, 0, 0) > 0)
            {
            }
        }

        T Own<T>(T item) where T : IDisposable
        {
            owned.Add(item);
            return item;
        }

        static bool WaitUntil(Func<bool> condition, int timeoutMs)
        {
            var watch = Stopwatch.StartNew();
            while (!condition())
            {
                if (watch.ElapsedMilliseconds > timeoutMs)
                {
                    return false;
                }
                Thread.Sleep(10);
            }
            return true;
        }
    }
}
#endif

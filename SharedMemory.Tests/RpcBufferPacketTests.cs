// SharedMemory (File: SharedMemoryTests\RpcBufferPacketTests.cs)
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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;
using static SharedMemoryTests.RpcPackets;

namespace SharedMemoryTests
{
    /// <summary>
    /// RPC packet sizes (#78), sends that cannot finish, and the request bookkeeping (#52).
    /// Several tests stand in for the peer at the ring level: the owner of channel "x" reads
    /// "x_Owner_SharedMemory_MMF" and writes "x_Opener_SharedMemory_MMF".
    /// </summary>
    [TestClass]
    public class RpcBufferPacketTests
    {
        static readonly int[] BoundarySizes =
        {
            PacketPayload - 1, PacketPayload, PacketPayload + 1, 2 * PacketPayload, 2 * PacketPayload + 1
        };

        string name;
        readonly List<IDisposable> owned = new List<IDisposable>();

        [TestInitialize]
        public void Initialise()
        {
            name = "RpcPacketTest" + Guid.NewGuid().ToString();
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
        public void RPC_RequestOfBoundarySize_ArrivesIntact()
        {
            byte[] received = null;
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            Own(new RpcBuffer(name, (msgId, payload) =>
            {
                received = payload;
                return new byte[] { 1 };
            }));

            var corrupted = new List<int>();
            foreach (var size in BoundarySizes)
            {
                var request = Pattern(size, size);
                received = null;
                var response = owner.RemoteRequest(request, 5000);
                Assert.IsTrue(response.Success, "the request of " + size + " bytes failed");
                if (received == null || !received.SequenceEqual(request))
                {
                    corrupted.Add(size);
                }
            }

            Assert.AreEqual("", string.Join(", ", corrupted), "requests that arrived corrupted, in bytes, with " + PacketPayload + " payload bytes a packet");
        }

        [TestMethod]
        public void RPC_ResponseOfBoundarySize_ArrivesIntact()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            Own(new RpcBuffer(name, (msgId, payload) =>
            {
                return Pattern(BitConverter.ToInt32(payload, 0), 3);
            }));

            var corrupted = new List<int>();
            foreach (var size in BoundarySizes)
            {
                var response = owner.RemoteRequest(BitConverter.GetBytes(size), 5000);
                Assert.IsTrue(response.Success, "the request for " + size + " bytes failed");
                if (response.Data == null || !response.Data.SequenceEqual(Pattern(size, 3)))
                {
                    corrupted.Add(size);
                }
            }

            Assert.AreEqual("", string.Join(", ", corrupted), "responses that arrived corrupted, in bytes, with " + PacketPayload + " payload bytes a packet");
        }

        [TestMethod]
        public void RPC_RequestToStalledPeer_FailsWithinItsTimeout()
        {
            // Two nodes leave room for one packet, and no peer reads it, so the second of three packets gets no room
            var owner = Own(new RpcBufferProbe(name, Capacity, 2));

            var watch = Stopwatch.StartNew();
            var response = owner.RemoteRequest(Pattern(2 * PacketPayload + 1, 1), timeoutMs: 2000);
            watch.Stop();

            var statistics = owner.Statistics;
            Assert.AreEqual(
                "success False, within 2.5 s True, pending 0, packets written 1, bytes written " + PacketPayload + ", requests sent 0, timeouts 1",
                $"success {response.Success}, within 2.5 s {watch.ElapsedMilliseconds < 2500}, pending {owner.PendingRequests}, packets written {statistics.PacketsWritten}, bytes written {statistics.BytesWritten}, requests sent {statistics.RequestsSent}, timeouts {statistics.Timeouts}",
                $"the request returned after {watch.ElapsedMilliseconds} ms");

            // The peer resumes and finds the first packet, and nothing sent after the one that failed
            var toPeer = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));
            PacketHeader header;
            Assert.IsTrue(TryReadPacket(toPeer, 500, out header), "the first packet is missing");
            Assert.AreEqual("packet 1 of 3", $"packet {header.Packet} of {header.TotalPackets}");
            Assert.IsFalse(TryReadPacket(toPeer, 200, out header), "a packet was sent after the one that failed");
        }

        [TestMethod]
        public void RPC_RequestQueuedBehindStalledSend_FailsWithinItsTimeout()
        {
            // Two nodes leave room for one packet, and no peer reads it
            var owner = Own(new RpcBufferProbe(name, Capacity, 2));

            // The first request's second packet waits for room, holding up every other send
            var first = Task.Run(() => owner.RemoteRequest(Pattern(2 * PacketPayload + 1, 1), timeoutMs: 3000));
            Assert.IsTrue(WaitUntil(() => owner.Statistics.PacketsWritten > 0, 2000), "the first request did not start");

            var watch = Stopwatch.StartNew();
            var second = owner.RemoteRequest(new byte[] { 2 }, timeoutMs: 500);
            watch.Stop();
            first.Wait();

            Assert.AreEqual(
                "success False, within 1 s True",
                $"success {second.Success}, within 1 s {watch.ElapsedMilliseconds < 1000}",
                $"the second request returned after {watch.ElapsedMilliseconds} ms");
        }

        [TestMethod]
        public void RPC_RequestThatDoesNotWaitForItsResponse_StillWaitsForRoom()
        {
            // Two nodes leave room for one packet; the peer reads at its own pace
            var owner = Own(new RpcBufferProbe(name, Capacity, 2));
            var toPeer = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            // A timeout of 0 sends without waiting for the response
            Assert.IsFalse(owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 0).Success);
            var reader = Task.Run(() =>
            {
                Thread.Sleep(300);
                var ids = new List<ulong>();
                PacketHeader header;
                while (ids.Count < 2 && TryReadPacket(toPeer, 2000, out header))
                {
                    ids.Add(header.MsgId);
                }
                return ids.Count;
            });

            // The ring is full until the peer reads, so this one has to wait for room, as a reply does
            Assert.IsFalse(owner.RemoteRequest(new byte[] { 2 }, timeoutMs: 0).Success);

            Assert.AreEqual(
                "requests the peer read 2, requests sent 2, timeouts 0",
                $"requests the peer read {reader.Result}, requests sent {owner.Statistics.RequestsSent}, timeouts {owner.Statistics.Timeouts}");
        }

        [TestMethod]
        public void RPC_AbandonedRequest_IsDiscardedByTheReceiver()
        {
            var handled = new ConcurrentQueue<ulong>();
            var owner = Own(new RpcBufferProbe(name, (msgId, payload) =>
            {
                handled.Enqueue(msgId);
                return new byte[] { 1 };
            }, Capacity, 10));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));

            // The peer's send stops after the first of three packets, as a send to a stalled reader does
            WritePacket(toOwner, Packet(MessageType.RpcRequest, 7, 0, Pattern(2 * PacketPayload + 1, 7), 1, 3));
            Assert.IsTrue(WaitUntil(() => owner.HasPartialRequest(7), 2000), "the first packet was not read");

            // Its next message is complete
            WritePacket(toOwner, Packet(MessageType.RpcRequest, 8, 0, Pattern(10, 8), 1, 1));
            Assert.IsTrue(WaitUntil(() => handled.Contains(8UL), 2000), "the next message was not handled");

            Assert.AreEqual("partial messages 0, handled 8", $"partial messages {owner.PartialRequests}, handled {string.Join(",", handled)}");
        }

        [TestMethod]
        public void RPC_RequestWithMissingPacket_IsDiscarded()
        {
            var handled = new ConcurrentQueue<ulong>();
            var owner = Own(new RpcBufferProbe(name, (msgId, payload) =>
            {
                handled.Enqueue(msgId);
                return new byte[] { 1 };
            }, Capacity, 10));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));

            // An older sender drops a packet that gets no room and goes on with the next one
            var message = Pattern(2 * PacketPayload + 1, 9);
            WritePacket(toOwner, Packet(MessageType.RpcRequest, 9, 0, message, 1, 3));
            WritePacket(toOwner, Packet(MessageType.RpcRequest, 9, 0, message, 3, 3));
            WritePacket(toOwner, Packet(MessageType.RpcRequest, 10, 0, Pattern(10, 10), 1, 1));
            Assert.IsTrue(WaitUntil(() => owner.Statistics.PacketsRead >= 3 && handled.Contains(10UL), 2000), "the next message was not handled");
            Thread.Sleep(200); // time for any other handler to run

            Assert.AreEqual(
                "requests received 1, handled 10, partial messages 0",
                $"requests received {owner.Statistics.RequestsReceived}, handled {string.Join(",", handled.OrderBy(id => id))}, partial messages {owner.PartialRequests}");
        }

        [TestMethod]
        public void RPC_ResponseWithMissingPacket_FailsTheRequest()
        {
            var owner = Own(new RpcBufferProbe(name, Capacity, 10));
            var toPeer = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));

            var watch = Stopwatch.StartNew();
            var pending = owner.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 5000);
            PacketHeader request;
            Assert.IsTrue(TryReadPacket(toPeer, 1000, out request), "the request did not arrive");

            // An older sender drops the middle packet of its response
            var payload = Pattern(2 * PacketPayload + 1, 6);
            WritePacket(toOwner, Packet(MessageType.RpcResponse, 100, request.MsgId, payload, 1, 3));
            WritePacket(toOwner, Packet(MessageType.RpcResponse, 100, request.MsgId, payload, 3, 3));

            var response = pending.Result;
            watch.Stop();
            var intact = response.Data != null && response.Data.SequenceEqual(payload);
            Assert.AreEqual(
                "success False, before the timeout True, pending 0",
                $"success {response.Success}, before the timeout {watch.ElapsedMilliseconds < 4000}, pending {owner.PendingRequests}",
                $"returned after {watch.ElapsedMilliseconds} ms; data intact {intact}");
        }

        [TestMethod]
        public void RPC_ReplyWithNoRoom_FailsAfterOneSecond()
        {
            // The reply needs three packets, two nodes leave room for one, and the peer never reads it
            var owner = Own(new RpcBufferProbe(name, (msgId, payload) =>
            {
                return Pattern(2 * PacketPayload + 1, 5);
            }, Capacity, 2));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));

            var watch = Stopwatch.StartNew();
            WritePacket(toOwner, Packet(MessageType.RpcRequest, 5, 0, new byte[] { 1 }, 1, 1));
            var failed = WaitUntil(() => owner.Statistics.Timeouts > 0, 4000);
            var elapsed = watch.ElapsedMilliseconds;

            Assert.AreEqual(
                "failed True, after about 1 s True, responses sent 0, packets written 1",
                $"failed {failed}, after about 1 s {elapsed >= 900 && elapsed < 2500}, responses sent {owner.Statistics.ResponsesSent}, packets written {owner.Statistics.PacketsWritten}",
                $"checked after {elapsed} ms");
        }

        [TestMethod]
        public void RPC_TimedOutRequests_LeaveThePendingTableAndAreCounted()
        {
            var gate = new TaskCompletionSource<bool>();
            var owner = Own(new RpcBufferProbe(name, Capacity, 10));
            Own(new RpcBuffer(name, async (msgId, payload) =>
            {
                await gate.Task.ConfigureAwait(false);
                return new byte[] { 1 };
            }));

            try
            {
                for (int i = 0; i < 20; i++)
                {
                    Assert.IsFalse(owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 50).Success, "request " + i + " did not time out");
                }

                Assert.AreEqual("pending 0, timeouts 20", $"pending {owner.PendingRequests}, timeouts {owner.Statistics.Timeouts}");
            }
            finally
            {
                gate.TrySetResult(true);
            }
        }

        [TestMethod]
        public void RPC_CancelledRequest_LeavesThePendingTable()
        {
            var gate = new TaskCompletionSource<bool>();
            var owner = Own(new RpcBufferProbe(name, Capacity, 10));
            Own(new RpcBuffer(name, async (msgId, payload) =>
            {
                await gate.Task.ConfigureAwait(false);
                return new byte[] { 1 };
            }));

            try
            {
                using (var cancellation = new CancellationTokenSource())
                {
                    var pending = owner.RemoteRequestAsync(new byte[] { 1 }, 30000, cancellation.Token);
                    cancellation.Cancel();
                    Assert.IsTrue(pending.Wait(2000), "the cancelled request did not finish");

                    Assert.AreEqual(
                        "success False, pending 0, timeouts 0",
                        $"success {pending.Result.Success}, pending {owner.PendingRequests}, timeouts {owner.Statistics.Timeouts}");
                }
            }
            finally
            {
                gate.TrySetResult(true);
            }
        }

        [TestMethod]
        public void Opener_OnUnlikeRings_SizesPacketsByTheRingItWrites()
        {
            // Rings that no RpcBuffer made, with nodes of one size in the ring the opener reads and another in the one it writes
            var outcomes = new List<string>();
            foreach (var sizes in new[] { new { Reads = 256, Writes = 512 }, new { Reads = 512, Writes = 256 } })
            {
                var channel = name + "-" + sizes.Writes;
                using (RpcBufferLifetimeTests.HoldOwnerRole(channel + "SharedMemory_OwnerMutex"))
                using (var toOpener = new CircularBuffer(channel + "_Opener_SharedMemory_MMF", 10, sizes.Reads))
                using (var fromOpener = new CircularBuffer(channel + "_Owner_SharedMemory_MMF", 10, sizes.Writes))
                using (var opener = new RpcBuffer(channel, (Func<ulong, byte[], byte[]>)((id, payload) => { throw new InvalidOperationException(new string('x', 2000)); }),
                    new RpcBufferOptions { ErrorDetail = RpcErrorDetail.Message }))
                {
                    var message = Pattern(1000, 5);

                    // A request, a post, whose header is 4 bytes longer, and an error's text, which is cut to one packet
                    opener.RemoteRequest(message, timeoutMs: 0);
                    var request = ReadMessage(fromOpener, sizes.Writes, message);
                    opener.Post(message);
                    var post = ReadMessage(fromOpener, sizes.Writes, message);
                    WritePacket(toOpener, Packet(MessageType.RpcRequest, 1, 0, new byte[] { 1 }, 1, 1));
                    var error = ReadMessage(fromOpener, sizes.Writes, null);

                    outcomes.Add($"reads {sizes.Reads}, writes {sizes.Writes}: request {request}; post {post}; error {error}");
                }
            }

            Assert.AreEqual(
                "reads 256, writes 512: request 480 480 40, intact True; post 476 476 48, intact True; error 480\n" +
                "reads 512, writes 256: request 224 224 224 224 104, intact True; post 220 220 220 220 120, intact True; error 224",
                string.Join("\n", outcomes));
        }

        /// <summary>
        /// Reads a message's packets from the ring, up to the one that ends it: the payload bytes in each, and, if the message is
        /// given, whether they are its bytes. Stops at a packet whose offset, length or total is not what its place, its size and the packets before it say.
        /// </summary>
        static string ReadMessage(CircularBuffer ring, int nodeSize, byte[] message)
        {
            var sizes = new List<int>();
            var received = new List<byte>();
            int payloadSize = -1;
            do
            {
                var node = new byte[nodeSize];
                int read = ring.Read(node, 0, 3000);
                if (read < HeaderSize)
                {
                    return string.Join(" ", sizes) + ", then no packet";
                }
                int offset = BitConverter.ToInt32(node, 24), length = BitConverter.ToInt32(node, 28);
                int total = BitConverter.ToInt32(node, 4);
                if (offset != received.Count || read != node[0] + length || (total != payloadSize && payloadSize != -1))
                {
                    return string.Join(" ", sizes) + $", then {read} bytes that say offset {offset}, length {length} and {total} in all";
                }
                payloadSize = total;
                sizes.Add(length);
                received.AddRange(node.Skip(node[0]).Take(length));
            }
            while (received.Count < payloadSize);
            if (received.Count != payloadSize)
            {
                return string.Join(" ", sizes) + $", which is not the {payloadSize} bytes the packets say";
            }
            return string.Join(" ", sizes) + (message == null ? "" : $", intact {received.SequenceEqual(message)}");
        }

        [TestMethod]
        public void RPC_Statistics_AddUpWhenUpdatedFromSeveralThreads()
        {
            // RpcBuffer counts sent messages and timeouts on whichever thread sends or times out, outside any lock
            var statistics = new RpcStatistics();
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var messageSent = (Action<MessageType, int>)Delegate.CreateDelegate(
                typeof(Action<MessageType, int>), statistics, typeof(RpcStatistics).GetMethod("MessageSent", flags));
            var timedOut = (Action)Delegate.CreateDelegate(
                typeof(Action), statistics, typeof(RpcStatistics).GetMethod("Timeout", flags));

            const int threadCount = 8;
            const int each = 100000;
            using (var start = new ManualResetEventSlim())
            {
                var threads = Enumerable.Range(0, threadCount).Select(_ => new Thread(() =>
                {
                    start.Wait();
                    for (int i = 0; i < each; i++)
                    {
                        messageSent(MessageType.RpcRequest, 1);
                        timedOut();
                    }
                })).ToList();
                threads.ForEach(t => t.Start());
                start.Set();
                threads.ForEach(t => t.Join());
            }

            Assert.AreEqual(
                $"requests sent {threadCount * each}, timeouts {threadCount * each}",
                $"requests sent {statistics.RequestsSent}, timeouts {statistics.Timeouts}");
        }

        T Own<T>(T item) where T : IDisposable
        {
            owned.Add(item);
            return item;
        }

        static byte[] Pattern(int length, int seed)
        {
            // Never zero, so that a packet left unfilled shows
            var bytes = new byte[length];
            for (int i = 0; i < length; i++)
            {
                bytes[i] = (byte)(1 + (i * 7 + seed) % 251);
            }
            return bytes;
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

        /// <summary>
        /// Shows which requests are still arriving, from the table that RpcBuffer keeps protected.
        /// </summary>
        class RpcBufferProbe : RpcBuffer
        {
            public RpcBufferProbe(string name, int bufferCapacity, int bufferNodeCount)
                : base(name, bufferCapacity, bufferNodeCount: bufferNodeCount)
            {
            }

            public RpcBufferProbe(string name, Func<ulong, byte[], byte[]> handler, int bufferCapacity, int bufferNodeCount)
                : base(name, handler, bufferCapacity, bufferNodeCount: bufferNodeCount)
            {
            }

            public int PendingRequests { get { return Statistics.PendingRequests; } }

            public int PartialRequests { get { return Statistics.PartialRequests; } }

#pragma warning disable CS0618 // RpcRequest and the members that take it are obsolete, and tested until 3.0 removes them
            public bool HasPartialRequest(ulong msgId)
            {
                return IncomingRequests.ContainsKey(msgId);
            }
#pragma warning restore CS0618
        }
    }
}
#endif

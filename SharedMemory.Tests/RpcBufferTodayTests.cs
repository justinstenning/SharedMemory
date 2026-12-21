// SharedMemory (File: SharedMemoryTests\RpcBufferTodayTests.cs)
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
    /// What an RpcBuffer made without any of the later options does, as SharedMemory 2.4.0 does it: the bytes of its packets,
    /// handlers that run at the same time, how a call fails, and what a subclass sees. These tests stay as they are while
    /// options are added around them.
    /// Several stand in for the peer at the ring level: the owner of channel "x" reads "x_Owner_SharedMemory_MMF" and writes
    /// "x_Opener_SharedMemory_MMF".
    /// </summary>
    [TestClass]
    public class RpcBufferTodayTests
    {
        string name;
        readonly List<IDisposable> owned = new List<IDisposable>();

        [TestInitialize]
        public void Initialise()
        {
            name = "RpcTodayTest" + Guid.NewGuid().ToString();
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
        public void Today_RequestResponseAndError_HaveTheseBytes()
        {
            var owner = Own(new RpcBuffer(name, (msgId, payload) =>
            {
                if (payload[0] == 0xEE)
                {
                    throw new InvalidOperationException("boom");
                }
                return new byte[] { 7, 8 };
            }, bufferCapacity: Capacity));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            // A request the owner answers, and one whose handler throws
            WritePacket(toOwner, Packet(MessageType.RpcRequest, 0x1122, 0, new byte[] { 1, 2, 3 }, 1, 1));
            var response = ReadPacketBytes(fromOwner, 3000);
            WritePacket(toOwner, Packet(MessageType.RpcRequest, 0x1123, 0, new byte[] { 0xEE }, 1, 1));
            var error = ReadPacketBytes(fromOwner, 3000);

            // A request of the owner's own, answered by hand so that its call ends
            var pending = owner.RemoteRequestAsync(new byte[] { 9, 8, 7 }, timeoutMs: 5000);
            var request = ReadPacketBytes(fromOwner, 3000);
            WritePacket(toOwner, Packet(MessageType.RpcResponse, 77, BitConverter.ToUInt64(request, 8), new byte[] { 5 }, 1, 1));
            var answered = pending.Result;

            Assert.AreEqual(
                "response: 20 02 00 00 02 00 00 00 <MsgId> 22 11 00 00 00 00 00 00 00 00 00 00 02 00 00 00 07 08\n" +
                "error: 20 03 00 00 00 00 00 00 <MsgId> 23 11 00 00 00 00 00 00 00 00 00 00 00 00 00 00\n" +
                "request: 20 01 00 00 03 00 00 00 <MsgId> 00 00 00 00 00 00 00 00 00 00 00 00 03 00 00 00 09 08 07\n" +
                "the owner's call: success True, data 05",
                $"response: {Hex(response)}\nerror: {Hex(error)}\nrequest: {Hex(request)}\n" +
                $"the owner's call: success {answered.Success}, data {(answered.Data == null ? "null" : BitConverter.ToString(answered.Data))}");
        }

        [TestMethod]
        public void Today_TwoHandlers_RunAtTheSameTime()
        {
            // Each handler waits until the other has started
            int started = 0;
            var both = new ManualResetEventSlim();
            Own(both);
            Own(new RpcBuffer(name, (msgId, payload) =>
            {
                if (Interlocked.Increment(ref started) == 2)
                {
                    both.Set();
                }
                return new byte[] { both.Wait(5000) ? (byte)1 : (byte)0 };
            }, bufferCapacity: Capacity));
            var opener = Own(new RpcBuffer(name));

            var first = opener.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 10000);
            var second = opener.RemoteRequestAsync(new byte[] { 2 }, timeoutMs: 10000);
            Task.WaitAll(first, second);

            Assert.AreEqual(
                "first: success True, saw the other start 1; second: success True, saw the other start 1",
                $"first: success {first.Result.Success}, saw the other start {first.Result.Data?[0]}; " +
                $"second: success {second.Result.Success}, saw the other start {second.Result.Data?[0]}");
        }

        [TestMethod]
        public void Today_HandlerThatThrows_FailsTheCallWithNoData()
        {
            Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((msgId, payload) =>
            {
                throw new InvalidOperationException("boom");
            }), bufferCapacity: Capacity));
            var opener = Own(new RpcBuffer(name));

            var watch = Stopwatch.StartNew();
            var response = opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);
            watch.Stop();

            Assert.AreEqual(
                "success False, data null True, before the timeout True, errors received 1, timeouts 0",
                $"success {response.Success}, data null {response.Data == null}, before the timeout {watch.ElapsedMilliseconds < 4000}, " +
                $"errors received {opener.Statistics.ErrorsReceived}, timeouts {opener.Statistics.Timeouts}",
                $"returned after {watch.ElapsedMilliseconds} ms");
        }

        [TestMethod]
        public void Today_CancelledCall_WritesNothingMore()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            using (var cancel = new CancellationTokenSource())
            {
                var pending = owner.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 10000, cancellationToken: cancel.Token);
                PacketHeader request;
                Assert.IsTrue(TryReadPacket(fromOwner, 3000, out request), "the request did not arrive");

                cancel.Cancel();
                var response = pending.Result;

                // The stand-in reads nothing more for 300 ms
                PacketHeader more;
                var wroteMore = TryReadPacket(fromOwner, 300, out more);
                Assert.AreEqual(
                    "request RpcRequest; success False, data null True; wrote more False, packets written 1, timeouts 0",
                    $"request {request.Type}; success {response.Success}, data null {response.Data == null}; " +
                    $"wrote more {wroteMore}, packets written {owner.Statistics.PacketsWritten}, timeouts {owner.Statistics.Timeouts}");
            }
        }

        [TestMethod]
        public void Today_TimedOutCall_WritesNothingMore()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            var pending = owner.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 200);
            PacketHeader request;
            Assert.IsTrue(TryReadPacket(fromOwner, 3000, out request), "the request did not arrive");

            var response = pending.Result;

            // The stand-in reads nothing more for 300 ms
            PacketHeader more;
            var wroteMore = TryReadPacket(fromOwner, 300, out more);
            Assert.AreEqual(
                "request RpcRequest; success False, data null True; wrote more False, packets written 1, timeouts 1",
                $"request {request.Type}; success {response.Success}, data null {response.Data == null}; " +
                $"wrote more {wroteMore}, packets written {owner.Statistics.PacketsWritten}, timeouts {owner.Statistics.Timeouts}");
        }

        [TestMethod]
        public void Today_ReplyToNoRequest_IsCountedAsDiscarded()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            // A response and an error that answer requests the owner never sent
            WritePacket(toOwner, Packet(MessageType.RpcResponse, 81, 12345, new byte[] { 1 }, 1, 1));
            WritePacket(toOwner, Packet(MessageType.ErrorInRpc, 82, 12346, new byte[0], 1, 1));

            var counted = WaitUntil(() => owner.Statistics.DiscardedResponses >= 2, 5000);
            PacketHeader reply;
            var answered = TryReadPacket(fromOwner, 300, out reply);
            Assert.AreEqual(
                "counted True, discarded 2, last discarded 12346, responses received 0, errors received 0, answered False",
                $"counted {counted}, discarded {owner.Statistics.DiscardedResponses}, last discarded {owner.Statistics.LastDiscardedResponseId}, " +
                $"responses received {owner.Statistics.ResponsesReceived}, errors received {owner.Statistics.ErrorsReceived}, answered {answered}");
        }

        [TestMethod]
        public void Today_SubclassSendMessage_SeesRequestsResponsesAndErrors()
        {
            var owner = Own(new SendMessageCounter(name, (msgId, payload) =>
            {
                if (payload[0] == 0xEE)
                {
                    throw new InvalidOperationException("boom");
                }
                return new byte[] { 1 };
            }, Capacity));
            var opener = Own(new SendMessageCounter(name));

            // A round trip, then a call whose handler throws
            var answered = opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);
            var failed = opener.RemoteRequest(new byte[] { 0xEE }, timeoutMs: 5000);

            Assert.AreEqual(
                "answered True, failed True; the opener's override: RpcRequest 2, RpcResponse 0, ErrorInRpc 0; " +
                "the owner's override: RpcRequest 0, RpcResponse 1, ErrorInRpc 1",
                $"answered {answered.Success}, failed {!failed.Success}; the opener's override: {opener.Counts}; the owner's override: {owner.Counts}");
        }

        [TestMethod]
        public void Today_OpenersPackets_AreTheNodeSizeLess32()
        {
            byte[] received = null;
            var owner = Own(new RpcBuffer(name, (msgId, payload) =>
            {
                received = payload;
                return new byte[] { 1 };
            }, bufferCapacity: Capacity));
            var opener = Own(new RpcBuffer(name));

            // A message of two full packets and a byte
            var message = Pattern(2 * PacketPayload + 1, 3);
            var response = opener.RemoteRequest(message, timeoutMs: 5000);

            // The read thread counts the last packet just after it hands on the message
            WaitUntil(() => owner.Statistics.PacketsRead >= 3, 2000);
            Assert.AreEqual(
                $"success True, intact True; the opener wrote 3 packets, the largest of {Capacity - 32} bytes, {message.Length} bytes in all; " +
                $"the owner read 3 packets, the largest of {Capacity - 32} bytes, the last of 1",
                $"success {response.Success}, intact {received != null && received.SequenceEqual(message)}; " +
                $"the opener wrote {opener.Statistics.PacketsWritten} packets, the largest of {opener.Statistics.WritingMaxPacketSize} bytes, {opener.Statistics.BytesWritten} bytes in all; " +
                $"the owner read {owner.Statistics.PacketsRead} packets, the largest of {owner.Statistics.ReadingMaxPacketSize} bytes, the last of {owner.Statistics.ReadingLastPacketSize}");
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
        /// A packet's bytes in hex, with the eight bytes of its own id, which differ from run to run, shown as &lt;MsgId&gt;.
        /// </summary>
        static string Hex(byte[] packet)
        {
            var text = new StringBuilder();
            for (int i = 0; i < packet.Length; i++)
            {
                if (i == 8)
                {
                    text.Append(" <MsgId>");
                    i = 15;
                    continue;
                }
                if (i > 0)
                {
                    text.Append(' ');
                }
                text.Append(packet[i].ToString("X2"));
            }
            return text.ToString();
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
        /// Overrides SendMessage, and counts its calls by message type.
        /// </summary>
        class SendMessageCounter : RpcBuffer
        {
            int requests, responses, errors;

            public SendMessageCounter(string name)
                : base(name)
            {
            }

            public SendMessageCounter(string name, Func<ulong, byte[], byte[]> handler, int bufferCapacity)
                : base(name, handler, bufferCapacity)
            {
            }

            public string Counts
            {
                get { return $"RpcRequest {Volatile.Read(ref requests)}, RpcResponse {Volatile.Read(ref responses)}, ErrorInRpc {Volatile.Read(ref errors)}"; }
            }

#pragma warning disable CS0618, CS0672 // RpcRequest and the members that take it are obsolete, and tested until 3.0 removes them
            protected override Task<RpcResponse> SendMessage(MessageType msgType, RpcRequest request, byte[] payload, ulong responseMsgId = 0, int timeout = 30000, CancellationToken cancellationToken = default(CancellationToken))
            {
                switch (msgType)
                {
                    case MessageType.RpcRequest:
                        Interlocked.Increment(ref requests);
                        break;
                    case MessageType.RpcResponse:
                        Interlocked.Increment(ref responses);
                        break;
                    case MessageType.ErrorInRpc:
                        Interlocked.Increment(ref errors);
                        break;
                }
                return base.SendMessage(msgType, request, payload, responseMsgId, timeout, cancellationToken);
            }
#pragma warning restore CS0618, CS0672
        }
    }
}
#endif

// SharedMemory (File: SharedMemoryTests\RpcBufferErrorDetailTests.cs)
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
    /// Why a call failed: <see cref="RpcResponse.Status"/> for each way a call can end.
    /// Several tests stand in for the peer at the ring level: the owner of channel "x" reads "x_Owner_SharedMemory_MMF" and
    /// writes "x_Opener_SharedMemory_MMF".
    /// </summary>
    [TestClass]
    public class RpcBufferErrorDetailTests
    {
        string name;
        readonly List<IDisposable> owned = new List<IDisposable>();

        [TestInitialize]
        public void Initialise()
        {
            name = "RpcErrorDetailTest" + Guid.NewGuid().ToString();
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
        public void Status_ResponseArrived_IsOk()
        {
            Own(new RpcBuffer(name, (msgId, payload) => new byte[] { 2 }, bufferCapacity: Capacity));
            var opener = Own(new RpcBuffer(name));

            var response = opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);

            Assert.AreEqual("Ok, success True, data 02", Describe(response));
        }

        [TestMethod]
        public void Status_HandlerThrew_IsRemoteError()
        {
            Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((msgId, payload) =>
            {
                throw new InvalidOperationException("boom");
            }), bufferCapacity: Capacity));
            var opener = Own(new RpcBuffer(name));

            var response = opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);

            Assert.AreEqual("RemoteError, success False, data null", Describe(response));
        }

        [TestMethod]
        public void Status_NotUnderstoodReply_IsNotUnderstood()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));

            var pending = owner.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 5000);
            PacketHeader request;
            Assert.IsTrue(TryReadPacket(fromOwner, 3000, out request), "the request did not arrive");

            // What a peer that does not understand the request answers: an error with the not-understood flag and no payload
            WritePacket(toOwner, WithFlags(Packet(MessageType.ErrorInRpc, 61, request.MsgId, new byte[0], 1, 1), 1));

            Assert.AreEqual("NotUnderstood, success False, data null", Describe(pending.Result));
        }

        [TestMethod]
        public void Status_NoRoomWithinTheTimeout_IsTimedOut()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));
            Fill(fromOwner);

            var watch = Stopwatch.StartNew();
            var response = owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 200);
            watch.Stop();

            Assert.AreEqual(
                "TimedOut, success False, data null; packets written 0, timeouts 1, about its timeout True",
                $"{Describe(response)}; packets written {owner.Statistics.PacketsWritten}, timeouts {owner.Statistics.Timeouts}, " +
                $"about its timeout {watch.ElapsedMilliseconds >= 150 && watch.ElapsedMilliseconds < 3000}",
                $"returned after {watch.ElapsedMilliseconds} ms");
        }

        [TestMethod]
        public void Status_NoResponseWithinTheTimeout_IsTimedOut()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            var response = owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 200);

            Assert.AreEqual(
                "TimedOut, success False, data null; packets written 1, timeouts 1",
                $"{Describe(response)}; packets written {owner.Statistics.PacketsWritten}, timeouts {owner.Statistics.Timeouts}");
        }

        [TestMethod]
        public void Status_TokenCancelled_IsCancelled()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            using (var cancel = new CancellationTokenSource())
            using (var already = new CancellationTokenSource())
            {
                // Cancelled while it waits, and cancelled before it was sent
                var pending = owner.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 10000, cancellationToken: cancel.Token);
                PacketHeader request;
                Assert.IsTrue(TryReadPacket(fromOwner, 3000, out request), "the request did not arrive");
                cancel.Cancel();
                var whileWaiting = pending.Result;

                already.Cancel();
                var before = owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 10000, cancellationToken: already.Token);

                Assert.AreEqual(
                    "while it waited: Cancelled, success False, data null; before it was sent: Cancelled, success False, data null; timeouts 0",
                    $"while it waited: {Describe(whileWaiting)}; before it was sent: {Describe(before)}; timeouts {owner.Statistics.Timeouts}");
            }
        }

        [TestMethod]
        public void Status_CancelledAsItTimesOut_IsCancelledOrTimedOut_AndCountedToMatch()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            // The token is cancelled just as the request's time ends. Whichever ends the wait, a call that reports a cancel is
            // not counted as a timeout, and one that reports a timeout is
            var outcomes = new List<string>();
            for (int i = 0; i < 10; i++)
            {
                using (var cancel = new CancellationTokenSource(100))
                {
                    ulong before = owner.Statistics.Timeouts;
                    var response = owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 100, cancellationToken: cancel.Token);
                    ulong counted = owner.Statistics.Timeouts - before;
                    var consistent = (response.Status == RpcResponseStatus.Cancelled && counted == 0) ||
                        (response.Status == RpcResponseStatus.TimedOut && counted == 1);
                    outcomes.Add(consistent && !response.Success && response.Data == null ? "consistent" : $"{Describe(response)}, timeouts counted {counted}");
                }
            }

            Assert.AreEqual(string.Join("; ", Enumerable.Repeat("consistent", 10)), string.Join("; ", outcomes));
        }

        [TestMethod]
        public void Status_TimeoutOf0_IsNotAwaited()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            var response = owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 0);
            PacketHeader request;
            var sent = TryReadPacket(fromOwner, 3000, out request);

            Assert.AreEqual(
                "NotAwaited, success False, data null; sent True, timeouts 0",
                $"{Describe(response)}; sent {sent}, timeouts {owner.Statistics.Timeouts}");
        }

        [TestMethod]
        public void Status_TimeoutOf0WithNoRoom_IsTimedOut()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));
            Fill(fromOwner);

            // A request that does not wait for its response waits about 1 s for room
            var watch = Stopwatch.StartNew();
            var response = owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 0);
            watch.Stop();

            Assert.AreEqual(
                "TimedOut, success False, data null; packets written 0, timeouts 1, after about 1 s True",
                $"{Describe(response)}; packets written {owner.Statistics.PacketsWritten}, timeouts {owner.Statistics.Timeouts}, " +
                $"after about 1 s {watch.ElapsedMilliseconds >= 900 && watch.ElapsedMilliseconds < 5000}",
                $"returned after {watch.ElapsedMilliseconds} ms");
        }

        [TestMethod]
        public void Status_DisposedWhileTheCallWaited_IsClosed()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            var pending = owner.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 10000);
            PacketHeader request;
            Assert.IsTrue(TryReadPacket(fromOwner, 3000, out request), "the request did not arrive");
            owner.Dispose();

            Assert.AreEqual(
                "Closed, success False, data null; timeouts 0",
                $"{Describe(pending.Result)}; timeouts {owner.Statistics.Timeouts}");
        }

        [TestMethod]
        public void Status_DisposedWhileTheSendWaitedForRoom_IsClosed()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));
            Fill(fromOwner);

            // The send waits for room, which never comes, and finds the instance disposed
            var sending = new ManualResetEventSlim();
            Own(sending);
            var pending = Task.Run(() =>
            {
                sending.Set();
                return owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 10000);
            });
            sending.Wait(5000);
            Thread.Sleep(200);
            var watch = Stopwatch.StartNew();
            owner.Dispose();
            var response = pending.Result;
            watch.Stop();

            Assert.AreEqual(
                "Closed, success False, data null; packets written 0, timeouts 0, before its timeout True",
                $"{Describe(response)}; packets written {owner.Statistics.PacketsWritten}, timeouts {owner.Statistics.Timeouts}, " +
                $"before its timeout {watch.ElapsedMilliseconds < 5000}",
                $"returned {watch.ElapsedMilliseconds} ms after Dispose");
        }

        [TestMethod]
        public void Status_ReplyWithAnUnknownFlag_IsFailed()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));

            // A response with flag bit 15, which this version does not know, and a response whose second packet is missing
            var flagged = owner.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 5000);
            PacketHeader request;
            Assert.IsTrue(TryReadPacket(fromOwner, 3000, out request), "the request did not arrive");
            WritePacket(toOwner, WithFlags(Packet(MessageType.RpcResponse, 41, request.MsgId, new byte[] { 1, 2, 3 }, 1, 1), 0x8000));
            var flaggedResponse = flagged.Result;

            var damaged = owner.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 5000);
            Assert.IsTrue(TryReadPacket(fromOwner, 3000, out request), "the second request did not arrive");
            var three = new byte[2 * PacketPayload + 1];
            WritePacket(toOwner, Packet(MessageType.RpcResponse, 42, request.MsgId, three, 1, 3));
            WritePacket(toOwner, Packet(MessageType.RpcResponse, 42, request.MsgId, three, 3, 3));

            Assert.AreEqual(
                "flagged: Failed, success False, data null; damaged: Failed, success False, data null",
                $"flagged: {Describe(flaggedResponse)}; damaged: {Describe(damaged.Result)}");
        }

        [TestMethod]
        public void Status_PublicConstructor_IsOkOrFailed()
        {
            var data = new byte[] { 1 };
            Assert.AreEqual(
                "Ok, success True, data 01; Ok, success True, data null; Failed, success False, data 01; Failed, success False, data null",
                $"{Describe(new RpcResponse(true, data))}; {Describe(new RpcResponse(true, null))}; " +
                $"{Describe(new RpcResponse(false, data))}; {Describe(new RpcResponse(false, null))}");
        }

#pragma warning disable CS0618 // ResponseTaskHelper is obsolete, and still makes its own responses
        [TestMethod]
        public void Status_ObsoleteTimeoutOrCancel_IsFailed()
        {
            var never = new TaskCompletionSource<RpcResponse>();
            using (var cancel = new CancellationTokenSource())
            {
                cancel.Cancel();
                var timedOut = never.Task.TimeoutOrCancel(50).Result;
                var zero = never.Task.TimeoutOrCancel(0).Result;
                var cancelled = never.Task.TimeoutOrCancel(5000, cancel.Token).Result;

                Assert.AreEqual(
                    "timed out: Failed, success False, data null; a timeout of 0: Failed, success False, data null; cancelled: Failed, success False, data null",
                    $"timed out: {Describe(timedOut)}; a timeout of 0: {Describe(zero)}; cancelled: {Describe(cancelled)}");
            }
        }
#pragma warning restore CS0618

        [TestMethod]
        public void Status_SendMessageOfAReply_IsOk()
        {
            // What a subclass's SendMessage gets back from the library's for a response and for an error it has sent
            var owner = Own(new ReplyStatusProbe(name, (msgId, payload) =>
            {
                if (payload[0] == 0xEE)
                {
                    throw new InvalidOperationException("boom");
                }
                return new byte[] { 1 };
            }, Capacity));
            var opener = Own(new RpcBuffer(name));

            opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);
            opener.RemoteRequest(new byte[] { 0xEE }, timeoutMs: 5000);

            // The owner notes each reply just after it is written
            WaitUntil(() => { lock (owner.Replies) { return owner.Replies.Count >= 2; } }, 5000);
            Assert.AreEqual("RpcResponse: Ok, success True, data null; ErrorInRpc: Ok, success True, data null", string.Join("; ", owner.Replies));
        }

        static string Describe(RpcResponse response)
        {
            return $"{response.Status}, success {response.Success}, data {(response.Data == null ? "null" : BitConverter.ToString(response.Data))}";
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

        /// <summary>
        /// Overrides SendMessage, and records what the library's returns for each response and error it sends.
        /// </summary>
        class ReplyStatusProbe : RpcBuffer
        {
            public ReplyStatusProbe(string name, Func<ulong, byte[], byte[]> handler, int bufferCapacity)
                : base(name, handler, bufferCapacity)
            {
            }

            public List<string> Replies { get; } = new List<string>();

            protected override Task<RpcResponse> SendMessage(MessageType msgType, RpcRequest request, byte[] payload, ulong responseMsgId = 0, int timeout = 30000, CancellationToken cancellationToken = default(CancellationToken))
            {
                var sent = base.SendMessage(msgType, request, payload, responseMsgId, timeout, cancellationToken);
                if (msgType != MessageType.RpcRequest)
                {
                    lock (Replies)
                    {
                        Replies.Add($"{msgType}: {Describe(sent.Result)}");
                    }
                }
                return sent;
            }
        }
    }
}
#endif

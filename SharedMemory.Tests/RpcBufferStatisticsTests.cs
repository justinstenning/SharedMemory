// SharedMemory (File: SharedMemoryTests\RpcBufferStatisticsTests.cs)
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
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;
using static SharedMemoryTests.RpcPackets;

namespace SharedMemoryTests
{
    /// <summary>
    /// What <see cref="RpcStatistics"/> says is under way now, requests waiting and handlers running, and its totals of messages.
    /// Several tests stand in for the peer at the ring level: the owner of channel "x" reads "x_Owner_SharedMemory_MMF" and
    /// writes "x_Opener_SharedMemory_MMF".
    /// </summary>
    [TestClass]
    public class RpcBufferStatisticsTests
    {
        string name;
        readonly List<IDisposable> owned = new List<IDisposable>();

        [TestInitialize]
        public void Initialise()
        {
            name = "RpcStatisticsTest" + Guid.NewGuid().ToString();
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
        public void Gauges_ReadTheTables()
        {
            var outcomes = new List<string>();
            foreach (var dispatch in new[] { RpcDispatch.Ordered, RpcDispatch.Concurrent })
            {
                var channel = name + "-" + dispatch;
                var release = new ManualResetEventSlim();
                int handled = 0;
                var owner = Own(new RpcBuffer(channel, (id, payload) =>
                {
                    release.Wait(20000);
                    Interlocked.Increment(ref handled);
                }, Options(dispatch)));
                var toOwner = Own(new CircularBuffer(channel + "_Owner_SharedMemory_MMF"));
                var fromOwner = Own(new CircularBuffer(channel + "_Opener_SharedMemory_MMF"));
                var before = Gauges(owner);

                try
                {
                    // A call of the owner's that gets no answer yet, four requests whose handlers do not return yet, and the first of
                    // another request's two packets
                    var call = owner.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 20000);
                    PacketHeader request;
                    Assert.IsTrue(TryReadPacket(fromOwner, 3000, out request), "the call's request did not arrive");
                    for (ulong id = 1; id <= 4; id++)
                    {
                        WritePacket(toOwner, Packet(MessageType.RpcRequest, id, 0, new byte[] { 1 }, 1, 1));
                    }
                    var twoPackets = new byte[PacketPayload + 1];
                    WritePacket(toOwner, Packet(MessageType.RpcRequest, 5, 0, twoPackets, 1, 2));

                    var ordered = dispatch == RpcDispatch.Ordered;
                    // All the packets read first: a request of one packet is in the partial table for a moment too
                    WaitUntil(() => owner.Statistics.PacketsRead == 5 && owner.Statistics.RunningHandlers == (ordered ? 1 : 4) &&
                        owner.Statistics.QueuedRequests == (ordered ? 3 : 0) && owner.Statistics.PartialRequests == 1, 10000);
                    var held = Gauges(owner);

                    // The request's other packet, the call's answer, and the handlers return
                    WritePacket(toOwner, Packet(MessageType.RpcRequest, 5, 0, twoPackets, 2, 2));
                    WritePacket(toOwner, Packet(MessageType.RpcResponse, 6, request.MsgId, new byte[] { 2 }, 1, 1));
                    var answered = call.Result.Success;
                    release.Set();
                    WaitUntil(() => Volatile.Read(ref handled) == 5 && owner.Statistics.RunningHandlers == 0, 5000);

                    outcomes.Add($"{dispatch}: {before}; {held}; answered {answered}, handled {Volatile.Read(ref handled)}, {Gauges(owner)}");
                }
                finally
                {
                    release.Set();
                }
            }

            const string none = "pending 0, partial 0, queued 0, running 0";
            Assert.AreEqual(
                $"Ordered: {none}; pending 1, partial 1, queued 3, running 1; answered True, handled 5, {none}\n" +
                $"Concurrent: {none}; pending 1, partial 1, queued 0, running 4; answered True, handled 5, {none}",
                string.Join("\n", outcomes));
        }

        [TestMethod]
        public void PendingRequests_CountsARequestBeingSent_AndNoPost()
        {
            var owner = Own(new RpcBuffer(name, Options(RpcDispatch.Concurrent)));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));
            Fill(fromOwner);
            var junk = new byte[Capacity];

            // A post waits for room, and gets it. Then a request does, and is read and not answered
            var posting = Task.Factory.StartNew(() => owner.Post(new byte[] { 1 }, 20000), TaskCreationOptions.LongRunning);
            var postWaits = WaitUntil(() => HasTriedToWrite(owner), 5000);
            var whilePosting = owner.Statistics.PendingRequests;
            fromOwner.Read(junk, 0, 1000);
            var posted = posting.Result;
            var afterPost = owner.Statistics.PendingRequests;

            var before = LastWriteStarted(owner);
            var calling = Task.Factory.StartNew(() => owner.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 20000), TaskCreationOptions.LongRunning);
            var requestWaits = WaitUntil(() => HasTriedToWrite(owner, before), 5000) && !calling.IsCompleted;
            var whileSending = owner.Statistics.PendingRequests;
            fromOwner.Read(junk, 0, 1000);
            calling.Wait(5000);
            var afterSending = owner.Statistics.PendingRequests;

            // Another waits for a post that has the channel: its thread is blocked
            before = LastWriteStarted(owner);
            posting = Task.Factory.StartNew(() => owner.Post(new byte[] { 1 }, 20000), TaskCreationOptions.LongRunning);
            WaitUntil(() => HasTriedToWrite(owner, before), 5000);
            before = LastWriteStarted(owner);
            var second = new Thread(() => owner.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 20000));
            second.Start();
            var secondWaits = WaitUntil(() => owner.Statistics.PendingRequests == 2 && (second.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, 5000) &&
                !HasTriedToWrite(owner, before);
            fromOwner.Read(junk, 0, 1000);
            fromOwner.Read(junk, 0, 1000);
            second.Join(5000);

            Assert.AreEqual(
                "a post waits for room True: pending 0, then posted True: pending 0; a request waits for room True: pending 1, then sent: pending 1; another waits for a post, counted too, True; pending 2",
                $"a post waits for room {postWaits}: pending {whilePosting}, then posted {posted}: pending {afterPost}; " +
                $"a request waits for room {requestWaits}: pending {whileSending}, then sent: pending {afterSending}; another waits for a post, counted too, {secondWaits}; pending {owner.Statistics.PendingRequests}");
        }

        [TestMethod]
        public void Gauges_AfterDispose_CountOnlyTheHandlersStillRunning()
        {
            using (var release = new ManualResetEventSlim())
            {
                var owner = Own(new RpcBuffer(name, (id, payload) => { release.Wait(20000); }, Options(RpcDispatch.Ordered)));
                var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));

                try
                {
                    // One request being handled, one queued and one half received, and a call of the owner's that gets no answer
                    var call = owner.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 20000);
                    WritePacket(toOwner, Packet(MessageType.RpcRequest, 1, 0, new byte[] { 1 }, 1, 1));
                    WritePacket(toOwner, Packet(MessageType.RpcRequest, 2, 0, new byte[] { 1 }, 1, 1));
                    WritePacket(toOwner, Packet(MessageType.RpcRequest, 3, 0, new byte[PacketPayload + 1], 1, 2));
                    WaitUntil(() => owner.Statistics.PacketsRead == 3 && owner.Statistics.RunningHandlers == 1 &&
                        owner.Statistics.QueuedRequests == 1 && owner.Statistics.PartialRequests == 1, 10000);
                    var before = Gauges(owner);

                    owner.Dispose();
                    var after = Gauges(owner);
                    release.Set();
                    WaitUntil(() => owner.Statistics.RunningHandlers == 0, 5000);

                    Assert.AreEqual(
                        "pending 1, partial 1, queued 1, running 1; disposed: pending 0, partial 0, queued 0, running 1; " +
                        "the handler returned: pending 0, partial 0, queued 0, running 0; the call Closed",
                        $"{before}; disposed: {after}; the handler returned: {Gauges(owner)}; the call {call.Result.Status}");
                }
                finally
                {
                    release.Set();
                }
            }
        }

        [TestMethod]
        public void Gauges_OfStatisticsWithNoRpcBuffer_AreZero()
        {
            var statistics = new RpcStatistics();

            Assert.AreEqual("0, 0, 0, 0", $"{statistics.PendingRequests}, {statistics.PartialRequests}, {statistics.QueuedRequests}, {statistics.RunningHandlers}");
        }

        [TestMethod]
        public void StatisticsKeptAfterDispose_DoNotKeepTheRpcBuffer()
        {
            var rpc = MakeAndDispose(name, out RpcStatistics statistics);

            var freed = WaitUntil(() =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                return !rpc.IsAlive;
            }, 5000);

            Assert.AreEqual("freed True; posts sent 1, pending 0, partial 0, queued 0, running 0",
                $"freed {freed}; posts sent {statistics.PostsSent}, pending {statistics.PendingRequests}, partial {statistics.PartialRequests}, " +
                $"queued {statistics.QueuedRequests}, running {statistics.RunningHandlers}");
        }

        // A method of its own, so that no local of the test's keeps the RpcBuffer
        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference MakeAndDispose(string name, out RpcStatistics statistics)
        {
            var rpc = new RpcBuffer(name, Options(RpcDispatch.Ordered));
            rpc.Post(new byte[] { 1 });
            statistics = rpc.Statistics;
            rpc.Dispose();
            return new WeakReference(rpc);
        }

        [TestMethod]
        public void Reset_ZeroesTheNewCounters_AndLeavesTheGauges()
        {
            using (var release = new ManualResetEventSlim())
            {
                var owner = Own(new RpcBuffer(name, (id, payload) => { release.Wait(20000); },
                    new RpcBufferOptions { BufferCapacity = Capacity, Dispatch = RpcDispatch.Ordered, RemoteCancel = true }));
                var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
                var statistics = owner.Statistics;

                try
                {
                    // A post and a call that times out, which sends a cancel. Then a reply to the post, a cancel, two posts and the
                    // first packet of a request, and a call that waits
                    owner.Post(new byte[] { 1 });
                    owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 50);
                    WritePacket(toOwner, Packet(MessageType.RpcResponse, 1, 1UL << 63 | 5, new byte[] { 1 }, 1, 1));
                    WritePacket(toOwner, Packet(MessageType.Cancel, 2, 99, new byte[0], 1, 1));
                    WritePacket(toOwner, PostPacket(3, 1, new byte[] { 7 }));
                    WritePacket(toOwner, PostPacket(4, 1, new byte[] { 7 }));
                    WritePacket(toOwner, Packet(MessageType.RpcRequest, 5, 0, new byte[PacketPayload + 1], 1, 2));
                    var call = owner.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 20000);
                    WaitUntil(() => statistics.PacketsRead == 5 && statistics.RunningHandlers == 1 && statistics.CancelsSent == 1 &&
                        statistics.QueuedRequests == 1 && statistics.PartialRequests == 1, 10000);

                    Func<string> counters = () => $"posts {statistics.PostsSent} and {statistics.PostsReceived}, cancels {statistics.CancelsSent} and {statistics.CancelsReceived}, " +
                        $"ignored {statistics.IgnoredReplies}, messages {statistics.MessagesSent} and {statistics.MessagesReceived}";
                    var before = $"{counters()}; {Gauges(owner)}";
                    statistics.Reset();

                    Assert.AreEqual(
                        "posts 1 and 2, cancels 1 and 1, ignored 1, messages 4 and 3; pending 1, partial 1, queued 1, running 1\n" +
                        "posts 0 and 0, cancels 0 and 0, ignored 0, messages 0 and 0; pending 1, partial 1, queued 1, running 1",
                        $"{before}\n{counters()}; {Gauges(owner)}");
                }
                finally
                {
                    release.Set();
                }
            }
        }

        [TestMethod]
        public void MessagesSentAndReceived_IncludeCancels()
        {
            // Each end calls the other, whose handler waits for its token: the call times out, and a cancel follows it
            var options = new RpcBufferOptions { BufferCapacity = Capacity, RemoteCancel = true };
            Action<ulong, byte[], CancellationToken> handler = (id, payload, token) => { token.WaitHandle.WaitOne(20000); };
            var owner = Own(new RpcBuffer(name, handler, options));
            var opener = Own(new RpcBuffer(name, handler, options));

            owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 100);
            opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 100);
            WaitUntil(() => owner.Statistics.CancelsSent == 1 && owner.Statistics.CancelsReceived == 1 &&
                opener.Statistics.CancelsSent == 1 && opener.Statistics.CancelsReceived == 1, 5000);

            const string each = "sent 2: requests 1, cancels 1; received 2: requests 1, cancels 1";
            Assert.AreEqual($"{each}\n{each}", $"{Messages(owner.Statistics)}\n{Messages(opener.Statistics)}");
        }

        static string Messages(RpcStatistics statistics)
        {
            return $"sent {statistics.MessagesSent}: requests {statistics.RequestsSent}, cancels {statistics.CancelsSent}; " +
                $"received {statistics.MessagesReceived}: requests {statistics.RequestsReceived}, cancels {statistics.CancelsReceived}";
        }

        static string Gauges(RpcBuffer rpc)
        {
            var statistics = rpc.Statistics;
            return $"pending {statistics.PendingRequests}, partial {statistics.PartialRequests}, queued {statistics.QueuedRequests}, running {statistics.RunningHandlers}";
        }

        static RpcBufferOptions Options(RpcDispatch dispatch)
        {
            return new RpcBufferOptions { BufferCapacity = Capacity, Dispatch = dispatch };
        }

        T Own<T>(T item) where T : IDisposable
        {
            owned.Add(item);
            return item;
        }
    }
}
#endif

// SharedMemory (File: SharedMemoryTests\RpcBufferDispatchTests.cs)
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
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;
using static SharedMemoryTests.RpcPackets;

namespace SharedMemoryTests
{
    /// <summary>
    /// <see cref="RpcBufferOptions.Dispatch"/>: with <see cref="RpcDispatch.Ordered"/> an RpcBuffer runs one handler at a time,
    /// in the order its requests arrived, and writes each reply before it starts the next handler.
    /// Several tests stand in for the peer at the ring level: the owner of channel "x" reads "x_Owner_SharedMemory_MMF" and
    /// writes "x_Opener_SharedMemory_MMF".
    /// </summary>
    [TestClass]
    public class RpcBufferDispatchTests
    {
        string name;
        readonly List<IDisposable> owned = new List<IDisposable>();

        [TestInitialize]
        public void Initialise()
        {
            name = "RpcDispatchTest" + Guid.NewGuid().ToString();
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

        static RpcBufferOptions Ordered(int nodeCount = 10)
        {
            return new RpcBufferOptions { BufferCapacity = Capacity, BufferNodeCount = nodeCount, Dispatch = RpcDispatch.Ordered };
        }

        [TestMethod]
        public void Dispatch_DefaultsToConcurrent()
        {
            Assert.AreEqual(RpcDispatch.Concurrent, new RpcBufferOptions().Dispatch);
        }

        [TestMethod]
        public void Ordered_Requests_AreHandledInArrivalOrder()
        {
            const int count = 200;
            var outcomes = new List<string>();
            var expected = new List<string>();
            foreach (var shape in new[] { "action", "async action", "function", "async function", "function on the opener" })
            {
                var channel = name + "-" + shape.Replace(' ', '-');
                var started = new List<int>();
                var finished = new List<int>();
                int inside = 0, most = 0;

                // Each handler notes that it started, waits unevenly, and notes that it finished
                Action<byte[]> enter = payload =>
                {
                    int now = Interlocked.Increment(ref inside);
                    lock (started)
                    {
                        most = Math.Max(most, now);
                        started.Add(BitConverter.ToInt32(payload, 0));
                    }
                };
                Action<byte[]> leave = payload =>
                {
                    lock (started)
                    {
                        finished.Add(BitConverter.ToInt32(payload, 0));
                    }
                    Interlocked.Decrement(ref inside);
                };
                Action<byte[]> wait = payload =>
                {
                    int i = BitConverter.ToInt32(payload, 0);
                    if (i % 20 == 0)
                    {
                        Thread.Sleep(3);
                    }
                    else if (i % 3 == 0)
                    {
                        Thread.Yield();
                    }
                };
                Func<byte[], Task> waitAsync = async payload =>
                {
                    int i = BitConverter.ToInt32(payload, 0);
                    if (i % 20 == 0)
                    {
                        await Task.Delay(3).ConfigureAwait(false);
                    }
                    else if (i % 3 == 0)
                    {
                        await Task.Yield();
                    }
                };

                RpcBuffer caller;
                switch (shape)
                {
                    case "action":
                        Own(new RpcBuffer(channel, (Action<ulong, byte[]>)((id, payload) => { enter(payload); wait(payload); leave(payload); }), Ordered()));
                        caller = Own(new RpcBuffer(channel));
                        break;
                    case "async action":
                        Own(new RpcBuffer(channel, (Func<ulong, byte[], Task>)(async (id, payload) => { enter(payload); await waitAsync(payload).ConfigureAwait(false); leave(payload); }), Ordered()));
                        caller = Own(new RpcBuffer(channel));
                        break;
                    case "function":
                        Own(new RpcBuffer(channel, (Func<ulong, byte[], byte[]>)((id, payload) => { enter(payload); wait(payload); leave(payload); return payload; }), Ordered()));
                        caller = Own(new RpcBuffer(channel));
                        break;
                    case "async function":
                        Own(new RpcBuffer(channel, (Func<ulong, byte[], Task<byte[]>>)(async (id, payload) => { enter(payload); await waitAsync(payload).ConfigureAwait(false); leave(payload); return payload; }), Ordered()));
                        caller = Own(new RpcBuffer(channel));
                        break;
                    default:
                        // The opener asks for ordered dispatch, and its owner does not
                        caller = Own(new RpcBuffer(channel, bufferCapacity: Capacity));
                        Own(new RpcBuffer(channel, (Func<ulong, byte[], byte[]>)((id, payload) => { enter(payload); wait(payload); leave(payload); return payload; }), Ordered()));
                        break;
                }

                // Each request is in the channel before the next is sent, so they arrive in this order
                var calls = new Task<RpcResponse>[count];
                for (int i = 0; i < count; i++)
                {
                    calls[i] = caller.RemoteRequestAsync(BitConverter.GetBytes(i + 1), timeoutMs: 60000);
                }
                Task.WaitAll(calls);

                var inOrder = Enumerable.Range(1, count);
                outcomes.Add($"{shape}: answered {calls.Count(c => c.Result.Success)}, started in order {started.SequenceEqual(inOrder)}, " +
                    $"finished in order {finished.SequenceEqual(inOrder)}, most at once {most}");
                expected.Add($"{shape}: answered {count}, started in order True, finished in order True, most at once 1");
            }

            Assert.AreEqual(string.Join("\n", expected), string.Join("\n", outcomes));
        }

        [TestMethod]
        public void Ordered_NextHandlerStartsAfterTheReplyIsWritten()
        {
            const int count = 12;
            var started = new List<ulong>();
            var owner = Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((id, payload) =>
            {
                lock (started)
                {
                    started.Add(id);
                }
                return new byte[] { 1 };
            }), Ordered(nodeCount: 4)));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));
            Func<int> startedCount = () => { lock (started) { return started.Count; } };

            // The stand-in sends twelve requests and reads no reply, so the replies fill the owner's write ring. The handler whose
            // reply found no room has started; the one after it has not
            for (ulong id = 1; id <= count; id++)
            {
                WritePacket(toOwner, Packet(MessageType.RpcRequest, id, 0, new byte[] { 1 }, 1, 1));
            }
            WaitUntil(() => owner.Statistics.RequestsReceived >= count, 5000);
            int stalled = 0;
            WaitUntil(() =>
            {
                int before = startedCount();
                Thread.Sleep(100);
                stalled = startedCount();
                return stalled == before && stalled > 0;
            }, 5000);
            int queued = Volatile.Read(ref owner.queuedRequests);

            // Reading one reply makes room for the one that waited, and one more handler starts
            PacketHeader reply;
            var read = TryReadPacket(fromOwner, 1000, out reply);
            var oneMore = WaitUntil(() => startedCount() == stalled + 1, 800);
            Thread.Sleep(100);
            int afterOneRead = startedCount();

            // Reading the rest lets every handler run
            var replies = new List<ulong> { reply.ResponseId };
            while (replies.Count < count && TryReadPacket(fromOwner, 3000, out reply))
            {
                replies.Add(reply.ResponseId);
            }

            var inOrder = Enumerable.Range(1, count).Select(i => (ulong)i).ToList();
            Assert.AreEqual(
                $"stalled before the last True, with {count - stalled} still queued; read a reply True, then one more handler started True and no other True; " +
                "handled in order True, replies in order True",
                $"stalled before the last {stalled < count}, with {queued} still queued; read a reply {read}, then one more handler started {oneMore} and no other {afterOneRead == stalled + 1}; " +
                $"handled in order {started.SequenceEqual(inOrder)}, replies in order {replies.SequenceEqual(inOrder)}",
                $"stalled at {stalled}, after one read {afterOneRead}, replies {string.Join(",", replies)}");
        }

        [TestMethod]
        public void Ordered_QueueGoesOn_AfterAHandlerThrowsAndAReplyIsNotSent()
        {
            var started = new List<ulong>();
            var owner = Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((id, payload) =>
            {
                lock (started)
                {
                    started.Add(id);
                }
                if (id == 2)
                {
                    throw new InvalidOperationException("boom");
                }
                return new byte[] { 1 };
            }), Ordered(nodeCount: 2)));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            Func<int> startedCount = () => { lock (started) { return started.Count; } };

            // Nobody reads the owner's replies, and its write ring holds one. So the first reply fills it, and the second
            // handler's error finds no room for about 1 s and is not sent. The third handler still runs
            for (ulong id = 1; id <= 3; id++)
            {
                WritePacket(toOwner, Packet(MessageType.RpcRequest, id, 0, new byte[] { 1 }, 1, 1));
            }
            var all = WaitUntil(() => startedCount() == 3, 10000);

            Assert.AreEqual(
                "all three started True, in order 1,2,3; replies not sent for want of room at least 1 True",
                $"all three started {all}, in order {string.Join(",", started)}; replies not sent for want of room at least 1 {owner.Statistics.Timeouts >= 1}",
                $"timeouts {owner.Statistics.Timeouts}, packets written {owner.Statistics.PacketsWritten}");
        }

        [TestMethod]
        public void Ordered_QueueGoesOn_AfterSendingAReplyThrows()
        {
            var started = new List<ulong>();
            var owner = Own(new ThrowingSender(name, (id, payload) =>
            {
                lock (started)
                {
                    started.Add(id);
                }
                return new byte[] { 1 };
            }, Ordered()));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));

            // The subclass throws from every send that answers request 1: its response, and then the error for that failure
            for (ulong id = 1; id <= 3; id++)
            {
                WritePacket(toOwner, Packet(MessageType.RpcRequest, id, 0, new byte[] { 1 }, 1, 1));
            }
            var answered = WaitUntil(() => owner.Statistics.ResponsesSent == 2, 5000);

            Assert.AreEqual(
                "handlers started 1,2,3; sends that threw 2; responses sent 2, the other two answered True",
                $"handlers started {string.Join(",", started)}; sends that threw {owner.Thrown}; responses sent {owner.Statistics.ResponsesSent}, the other two answered {answered}");
        }

        [TestMethod]
        public void Ordered_QueueLeavesAThreadThatCompletedAnAsyncHandler()
        {
            // The first handler awaits a task that the test completes on a thread of its own. The second handler waits for
            // that thread to come back from SetResult, which it cannot do if the queue goes on inside that call
            var first = new TaskCompletionSource<byte[]>();
            var setResultReturned = Own(new ManualResetEventSlim());
            var second = new string[1];
            var owner = Own(new RpcBuffer(name, (Func<ulong, byte[], Task<byte[]>>)(async (id, payload) =>
            {
                if (id == 1)
                {
                    return await first.Task.ConfigureAwait(false);
                }
                var returned = setResultReturned.Wait(3000);
                Volatile.Write(ref second[0], $"on a thread-pool thread {Thread.CurrentThread.IsThreadPoolThread}, SetResult had returned {returned}");
                return new byte[] { 2 };
            }), Ordered()));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));

            WritePacket(toOwner, Packet(MessageType.RpcRequest, 1, 0, new byte[] { 1 }, 1, 1));
            WritePacket(toOwner, Packet(MessageType.RpcRequest, 2, 0, new byte[] { 1 }, 1, 1));
            var waiting = WaitUntil(() => Volatile.Read(ref owner.runningHandlers) == 1 && Volatile.Read(ref owner.queuedRequests) == 1, 5000);
            var completer = new Thread(() =>
            {
                first.SetResult(new byte[] { 1 });
                setResultReturned.Set();
            });
            completer.Start();
            var answered = WaitUntil(() => owner.Statistics.ResponsesSent == 2, 10000);
            completer.Join(10000);

            Assert.AreEqual(
                "the first handler waiting and the second queued True; the second handler ran on a thread-pool thread True, SetResult had returned True; both answered True",
                $"the first handler waiting and the second queued {waiting}; the second handler ran {Volatile.Read(ref second[0]) ?? "never"}; both answered {answered}");
        }

        /// <summary>
        /// Throws from every send that answers request 1.
        /// </summary>
        class ThrowingSender : RpcBuffer
        {
            int thrown;

            public ThrowingSender(string name, Func<ulong, byte[], byte[]> handler, RpcBufferOptions options)
                : base(name, handler, options)
            {
            }

            public int Thrown { get { return Volatile.Read(ref thrown); } }

#pragma warning disable CS0618, CS0672 // RpcRequest and the members that take it are obsolete, and tested until 3.0 removes them
            protected override Task<RpcResponse> SendMessage(MessageType msgType, RpcRequest request, byte[] payload, ulong responseMsgId = 0, int timeout = 30000, CancellationToken cancellationToken = default(CancellationToken))
            {
                if (responseMsgId == 1)
                {
                    Interlocked.Increment(ref thrown);
                    throw new InvalidOperationException("no reply to request 1");
                }
                return base.SendMessage(msgType, request, payload, responseMsgId, timeout, cancellationToken);
            }
#pragma warning restore CS0618, CS0672
        }

        [TestMethod]
        public void Ordered_OwnCallsStillComplete()
        {
            // The owner's handler calls the opener, whose handler answers without calling back. The owner's read thread reads
            // that answer while the owner's handler waits for it
            RpcBuffer owner = null;
            owner = Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((id, payload) =>
            {
                var inner = owner.RemoteRequest(new byte[] { (byte)(payload[0] + 1) }, timeoutMs: 5000);
                return inner.Success ? inner.Data : new byte[] { 255 };
            }), Ordered()));
            var opener = Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((id, payload) => new byte[] { (byte)(payload[0] + 10) })));

            var watch = Stopwatch.StartNew();
            var first = opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 10000);
            var second = opener.RemoteRequest(new byte[] { 2 }, timeoutMs: 10000);
            watch.Stop();

            Assert.AreEqual(
                "first: success True, data 12; second: success True, data 13; before any timeout True",
                $"first: success {first.Success}, data {first.Data?[0]}; second: success {second.Success}, data {second.Data?[0]}; before any timeout {watch.ElapsedMilliseconds < 4000}",
                $"took {watch.ElapsedMilliseconds} ms");
        }

        [TestMethod]
        public void Ordered_NestedCallBack_TimesOut()
        {
            // The opener calls the owner, whose handler calls the opener, whose handler calls the owner back. With ordered
            // dispatch the call back waits behind the owner's handler, which is waiting for it, and times out. With concurrent
            // dispatch it is answered
            var outcomes = new List<string>();
            foreach (var dispatch in new[] { RpcDispatch.Ordered, RpcDispatch.Concurrent })
            {
                var channel = name + "-" + dispatch;
                RpcBuffer owner = null, opener = null;
                owner = Own(new RpcBuffer(channel, (Func<ulong, byte[], byte[]>)((id, payload) =>
                {
                    if (payload[0] == 99)
                    {
                        return new byte[] { 1 }; // the call back
                    }
                    var inner = owner.RemoteRequest(new byte[] { 2 }, timeoutMs: 5000);
                    return inner.Success ? inner.Data : new byte[] { 255 };
                }), new RpcBufferOptions { BufferCapacity = Capacity, Dispatch = dispatch }));
                opener = Own(new RpcBuffer(channel, (Func<ulong, byte[], byte[]>)((id, payload) =>
                {
                    var back = opener.RemoteRequest(new byte[] { 99 }, timeoutMs: 400);
                    return new byte[] { back.Success ? (byte)1 : (byte)0 };
                })));

                var outer = opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 10000);
                outcomes.Add($"{dispatch}: outer call success {outer.Success}, the call back answered {outer.Data?[0]}");
            }

            Assert.AreEqual(
                "Ordered: outer call success True, the call back answered 0; Concurrent: outer call success True, the call back answered 1",
                string.Join("; ", outcomes));
        }

        [TestMethod]
        public void Ordered_Dispose_DropsTheQueue()
        {
            var started = new List<ulong>();
            var release = Own(new ManualResetEventSlim());
            var owner = new RpcBuffer(name, (Action<ulong, byte[]>)((id, payload) =>
            {
                lock (started)
                {
                    started.Add(id);
                }
                release.Wait(10000);
            }), Ordered(nodeCount: 16));
            Own(owner);
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            Func<int> startedCount = () => { lock (started) { return started.Count; } };

            // The first handler holds the queue, with ten requests behind it
            for (ulong id = 1; id <= 11; id++)
            {
                WritePacket(toOwner, Packet(MessageType.RpcRequest, id, 0, new byte[] { 1 }, 1, 1));
            }
            var arrived = WaitUntil(() => owner.Statistics.RequestsReceived >= 11 && startedCount() == 1, 5000);
            int queuedBefore = Volatile.Read(ref owner.queuedRequests), runningBefore = Volatile.Read(ref owner.runningHandlers);

            owner.Dispose();
            int queuedAfter = Volatile.Read(ref owner.queuedRequests);
            release.Set();
            var ended = WaitUntil(() => Volatile.Read(ref owner.runningHandlers) == 0, 5000);
            Thread.Sleep(300); // time for another handler to start, if one were going to

            Assert.AreEqual(
                "arrived True, queued 10, running 1; after Dispose: queued 0, the running handler ended True, handlers started 1",
                $"arrived {arrived}, queued {queuedBefore}, running {runningBefore}; after Dispose: queued {queuedAfter}, the running handler ended {ended}, handlers started {startedCount()}");
        }

        [TestMethod]
        public void Dispatch_UndefinedValue_Throws()
        {
            var outcomes = new List<string>();
            foreach (var value in new[] { -1, 2, 7 })
            {
                var channel = name + "-" + value;
                string threw;
                try
                {
                    Own(new RpcBuffer(channel, (Func<ulong, byte[], byte[]>)((id, payload) => payload),
                        new RpcBufferOptions { BufferCapacity = Capacity, Dispatch = (RpcDispatch)value }));
                    threw = "nothing";
                }
                catch (ArgumentOutOfRangeException ex)
                {
                    threw = ex.GetType().Name + " for " + ex.ParamName;
                }
                catch (Exception ex)
                {
                    threw = ex.GetType().Name;
                }

                // Nothing was created, so the name is free for a new owner
                outcomes.Add($"{value}: threw {threw}, next {RoundTrip(channel)}");
            }

            Assert.AreEqual(
                "-1: threw ArgumentOutOfRangeException for options, next owner's reply 2; 2: threw ArgumentOutOfRangeException for options, next owner's reply 2; " +
                "7: threw ArgumentOutOfRangeException for options, next owner's reply 2",
                string.Join("; ", outcomes));
        }

        /// <summary>
        /// A new owner and opener on the channel, and one request from the opener, answered by the first of the two if it is
        /// the channel's owner.
        /// </summary>
        string RoundTrip(string channel)
        {
            try
            {
                var first = Own(new RpcBuffer(channel, (msgId, payload) => new byte[] { 2 }, bufferCapacity: Capacity));
                var opener = Own(new RpcBuffer(channel));
                var response = opener.RemoteRequest(new byte[] { 1 }, 2000);
                return response.Success && response.Data != null ? (first.IsChannelOwner ? "owner's" : "opener's") + " reply " + response.Data[0] : "no reply";
            }
            catch (Exception ex)
            {
                return "threw " + ex.GetType().Name;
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

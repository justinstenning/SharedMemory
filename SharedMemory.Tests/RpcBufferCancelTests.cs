// SharedMemory (File: SharedMemoryTests\RpcBufferCancelTests.cs)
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
    /// Handlers that take a cancellation token, and what cancels it: Dispose, and the other end's calls that stop waiting when it
    /// sets <see cref="RpcBufferOptions.RemoteCancel"/>.
    /// Several tests stand in for the peer at the ring level: the owner of channel "x" reads "x_Owner_SharedMemory_MMF" and
    /// writes "x_Opener_SharedMemory_MMF".
    /// </summary>
    [TestClass]
    public class RpcBufferCancelTests
    {
        static readonly string[] Shapes = { "action", "async action", "function", "async function" };

        const ulong TopBit = 0x8000000000000000;

        string name;
        readonly List<IDisposable> owned = new List<IDisposable>();

        [TestInitialize]
        public void Initialise()
        {
            name = "RpcCancelTest" + Guid.NewGuid().ToString();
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

        static RpcBufferOptions Options(RpcDispatch dispatch = RpcDispatch.Concurrent, RpcErrorDetail errorDetail = RpcErrorDetail.None)
        {
            return new RpcBufferOptions { BufferCapacity = Capacity, Dispatch = dispatch, ErrorDetail = errorDetail };
        }

        [TestMethod]
        public void TokenHandlers_AnswerAsTheOthersDo()
        {
            var outcomes = new List<string>();
            var expected = new List<string>();
            foreach (var shape in Shapes)
            {
                var channel = name + "-" + shape.Replace(' ', '-');
                var seen = new List<string>();
                var owner = Own(WithHandler(channel, shape, Options(), (id, payload, token) =>
                {
                    lock (seen)
                    {
                        seen.Add($"{BitConverter.ToString(payload)}, can be cancelled {token.CanBeCanceled}, cancelled {token.IsCancellationRequested}");
                    }
                }));
                var opener = Own(new RpcBuffer(channel));

                var first = opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);
                var second = opener.RemoteRequest(new byte[] { 2 }, timeoutMs: 5000);

                outcomes.Add($"{shape}: {first.Status} {first.Data?[0]}, {second.Status} {second.Data?[0]}; the handler got {string.Join("; ", seen)}");
                var results = shape.Contains("function") ? "Ok 9, Ok 9" : "Ok , Ok ";
                expected.Add($"{shape}: {results}; the handler got 01, can be cancelled True, cancelled False; 02, can be cancelled True, cancelled False");
            }

            Assert.AreEqual(string.Join("\n", expected), string.Join("\n", outcomes));
        }

        [TestMethod]
        public void Dispose_CancelsRunningHandlersTokens()
        {
            var outcomes = new List<string>();
            var expected = new List<string>();
            foreach (var shape in Shapes)
            {
                var channel = name + "-" + shape.Replace(' ', '-');
                int started = 0, cancelled = 0;
                var owner = Own(WithHandler(channel, shape, Options(), (id, payload, token) =>
                {
                    Interlocked.Increment(ref started);
                    if (token.WaitHandle.WaitOne(20000))
                    {
                        Interlocked.Increment(ref cancelled);
                    }
                }));
                var opener = Own(new RpcBuffer(channel));

                // A request and a post
                var call = opener.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 60000);
                opener.Post(new byte[] { 2 });
                var both = WaitUntil(() => Volatile.Read(ref started) == 2, 5000);
                int before = Volatile.Read(ref cancelled);

                var watch = Stopwatch.StartNew();
                owner.Dispose();
                var disposeMs = watch.ElapsedMilliseconds;
                var ended = WaitUntil(() => Volatile.Read(ref cancelled) == 2, 10000);

                outcomes.Add($"{shape}: started {both}, cancelled before Dispose {before}, after it {ended}, Dispose did not wait for them {disposeMs < 5000}");
                expected.Add($"{shape}: started True, cancelled before Dispose 0, after it True, Dispose did not wait for them True");
            }

            Assert.AreEqual(string.Join("\n", expected), string.Join("\n", outcomes));
        }

        [TestMethod]
        public void Dispose_RunsWhatWaitsOnTheTokenOnTheThreadPool()
        {
            // What the handler registered on its token blocks, throws, and notes its thread. Dispose neither waits for it nor
            // sees what it throws
            var started = Own(new ManualResetEventSlim());
            var release = Own(new ManualResetEventSlim());
            string ranOn = null;
            var owner = Own(new RpcBuffer(name, (Action<ulong, byte[], CancellationToken>)((id, payload, token) =>
            {
                token.Register(() =>
                {
                    var thread = Thread.CurrentThread;
                    release.Wait(10000);
                    Volatile.Write(ref ranOn, $"on the thread pool {thread.IsThreadPoolThread}");
                    throw new InvalidOperationException("boom");
                });
                started.Set();
                release.Wait(10000);
            }), Options()));
            var opener = Own(new RpcBuffer(name));
            opener.Post(new byte[] { 1 });
            started.Wait(5000);

            var watch = Stopwatch.StartNew();
            owner.Dispose();
            var disposeMs = watch.ElapsedMilliseconds;
            release.Set();
            WaitUntil(() => Volatile.Read(ref ranOn) != null, 5000);

            Assert.AreEqual("Dispose returned first True; ran on the thread pool True", $"Dispose returned first {disposeMs < 5000}; ran {ranOn ?? "never"}");
        }

        [TestMethod]
        public void TokenHandler_ThatThrowsOperationCanceledWithNoCancel_GetsAnErrorReply()
        {
            // The handler gives up on its own account: the caller is waiting, and is told
            Own(new RpcBuffer(name, (Func<ulong, byte[], CancellationToken, byte[]>)((id, payload, token) =>
            {
                throw new OperationCanceledException("gave up");
            }), Options(errorDetail: RpcErrorDetail.Message)));
            var opener = Own(new RpcBuffer(name));

            var response = opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);

            Assert.AreEqual("RemoteError: System.OperationCanceledException: gave up", $"{response.Status}: {response.ErrorMessage}");
        }

        [TestMethod]
        public void TokenHandlers_AreForgottenOnceTheyFinish()
        {
            var tokens = new List<CancellationToken>();
            var owner = Own(new RpcBuffer(name, (Func<ulong, byte[], CancellationToken, byte[]>)((id, payload, token) =>
            {
                lock (tokens)
                {
                    tokens.Add(token);
                }
                if (payload[0] == 2)
                {
                    throw new InvalidOperationException("boom");
                }
                return payload;
            }), Options()));
            var other = Own(new RpcBuffer(name + "-other", (Func<ulong, byte[], byte[]>)((id, payload) => payload), Options()));
            var opener = Own(new RpcBuffer(name));

            for (int i = 0; i < 20; i++)
            {
                opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);
                opener.RemoteRequest(new byte[] { 2 }, timeoutMs: 5000);
                opener.Post(new byte[] { 1 });
                opener.Post(new byte[] { 2 });
            }
            var empty = WaitUntil(() => owner.Statistics.PacketsRead == 80 && owner.Statistics.RequestsReceived == 80 && owner.CancellableHandlers == 0, 5000);
            var left = owner.CancellableHandlers;

            // The end of a handler does not cancel its token, nor does a Dispose after it
            owner.Dispose();
            Thread.Sleep(100);
            Assert.AreEqual("80 tokens, cancelled 0", $"{tokens.Count} tokens, cancelled {tokens.Count(t => t.IsCancellationRequested)}");

            Assert.AreEqual(
                "after 80 requests, none left True; an instance whose handler takes no token keeps no table True",
                $"after 80 requests, none left {empty}; an instance whose handler takes no token keeps no table {other.CancellableHandlers == null}",
                $"left {left}");
        }

        [TestMethod]
        public void Dispose_ForgetsTheRequestsItDrops()
        {
            // Two requests wait behind a handler that outlasts Dispose
            var release = Own(new ManualResetEventSlim());
            var owner = Own(new RpcBuffer(name, (Action<ulong, byte[], CancellationToken>)((id, payload, token) => release.Wait(10000)), Options(RpcDispatch.Ordered)));
            var opener = Own(new RpcBuffer(name));
            for (int i = 0; i < 3; i++)
            {
                opener.Post(new byte[] { 1 });
            }
            var queued = WaitUntil(() => Volatile.Read(ref owner.queuedRequests) == 2 && owner.CancellableHandlers == 3, 5000);

            owner.Dispose();
            var left = owner.CancellableHandlers;
            release.Set();

            Assert.AreEqual("queued True; left 0", $"queued {queued}; left {left}");
        }

        [TestMethod]
        public void RequestsWithOneId_ShareACancel()
        {
            // As a subclass sends them that passes one request to base.SendMessage twice
            int started = 0, cancelled = 0;
            var owner = Own(new RpcBuffer(name, (Action<ulong, byte[], CancellationToken>)((id, payload, token) =>
            {
                Interlocked.Increment(ref started);
                if (token.WaitHandle.WaitOne(10000))
                {
                    Interlocked.Increment(ref cancelled);
                }
            }), Options()));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            WritePacket(toOwner, Packet(MessageType.RpcRequest, 5, 0, new byte[] { 1 }, 1, 1));
            WaitUntil(() => Volatile.Read(ref started) == 1, 5000);
            WritePacket(toOwner, Packet(MessageType.RpcRequest, 5, 0, new byte[] { 1 }, 1, 1));
            var both = WaitUntil(() => Volatile.Read(ref started) == 2, 5000);
            WritePacket(toOwner, CancelPacket(6, 5));
            var ended = WaitUntil(() => Volatile.Read(ref cancelled) == 2 && owner.CancellableHandlers == 0, 3000);

            Assert.AreEqual("both started True, both cancelled True; packets written 0", $"both started {both}, both cancelled {ended}; packets written {CountPackets(fromOwner)}");
        }

        [TestMethod]
        public void RequestsWithOneId_EachHaveAToken()
        {
            // The first has finished by the time the second's handler starts
            var tokens = new List<bool>();
            var gate = Own(new ManualResetEventSlim());
            var owner = Own(new RpcBuffer(name, (Action<ulong, byte[], CancellationToken>)((id, payload, token) =>
            {
                gate.Wait(10000);
                lock (tokens)
                {
                    tokens.Add(token.CanBeCanceled);
                }
            }), Options(RpcDispatch.Ordered)));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));

            WritePacket(toOwner, Packet(MessageType.RpcRequest, 5, 0, new byte[] { 1 }, 1, 1));
            WritePacket(toOwner, Packet(MessageType.RpcRequest, 5, 0, new byte[] { 1 }, 1, 1));
            var queued = WaitUntil(() => Volatile.Read(ref owner.queuedRequests) == 1, 5000);
            gate.Set();
            WaitUntil(() => owner.Statistics.ResponsesSent == 2 && owner.CancellableHandlers == 0, 5000);

            Assert.AreEqual("queued True; tokens that can be cancelled True, True; left 0", $"queued {queued}; tokens that can be cancelled {string.Join(", ", tokens)}; left {owner.CancellableHandlers}");
        }

        [TestMethod]
        public void RemoteCancel_DefaultsToFalse()
        {
            Assert.IsFalse(new RpcBufferOptions().RemoteCancel);
        }

        [TestMethod]
        public void Cancel_IsSentWhenTheTokenIsCancelled()
        {
            var owner = Own(new RpcBuffer(name, Cancelling()));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            var outcomes = new List<string>();
            foreach (var blocking in new[] { false, true })
            {
                using (var cancel = new CancellationTokenSource())
                {
                    var pending = blocking
                        ? Task.Run(() => owner.RemoteRequest(new byte[] { 1 }, 10000, cancel.Token))
                        : owner.RemoteRequestAsync(new byte[] { 1 }, 10000, cancel.Token);
                    var request = ReadPacketBytes(fromOwner, 3000);
                    cancel.Cancel();
                    var packet = ReadPacketBytes(fromOwner, 3000);
                    outcomes.Add($"{pending.Result.Status}; {Hex(packet, request)}; its own id's top bit {(BitConverter.ToUInt64(packet, 8) & TopBit) != 0}, the request's {(BitConverter.ToUInt64(request, 8) & TopBit) != 0}");
                }
            }
            WaitUntil(() => owner.Statistics.CancelsSent == 2, 2000);

            var each = "Cancelled; 20 04 00 00 00 00 00 00 <MsgId> <the request's id> 00 00 00 00 00 00 00 00; its own id's top bit True, the request's False";
            Assert.AreEqual(
                $"{each}\n{each}\ncancels sent 2, requests sent 2, timeouts 0",
                $"{string.Join("\n", outcomes)}\ncancels sent {owner.Statistics.CancelsSent}, requests sent {owner.Statistics.RequestsSent}, timeouts {owner.Statistics.Timeouts}");
        }

        [TestMethod]
        public void Cancel_IsSentWhenTheCallTimesOut()
        {
            var owner = Own(new RpcBuffer(name, Cancelling()));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            var response = owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 100);
            var request = ReadPacketBytes(fromOwner, 3000);
            var packet = ReadPacketBytes(fromOwner, 3000);
            WaitUntil(() => owner.Statistics.CancelsSent == 1, 2000);

            Assert.AreEqual(
                "TimedOut; 20 04 00 00 00 00 00 00 <MsgId> <the request's id> 00 00 00 00 00 00 00 00; cancels sent 1, timeouts 1",
                $"{response.Status}; {Hex(packet, request)}; cancels sent {owner.Statistics.CancelsSent}, timeouts {owner.Statistics.Timeouts}");
        }

        [TestMethod]
        public void Cancel_IsSent_ForATokenCancelledBeforeTheCall()
        {
            // The request is sent even so, and the call does not wait
            var owner = Own(new RpcBuffer(name, Cancelling()));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            var response = owner.RemoteRequest(new byte[] { 1 }, 5000, new CancellationToken(true));
            var request = ReadPacketBytes(fromOwner, 3000);
            var packet = ReadPacketBytes(fromOwner, 3000);

            Assert.AreEqual("Cancelled; 20 04 00 00 00 00 00 00 <MsgId> <the request's id> 00 00 00 00 00 00 00 00", $"{response.Status}; {Hex(packet, request)}");
        }

        [TestMethod]
        public void Cancel_IsNotSent_WhenOff()
        {
            var owner = Own(new RpcBuffer(name, Options()));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            var timedOut = owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 100);
            var cancelled = owner.RemoteRequest(new byte[] { 1 }, 5000, new CancellationToken(true));

            Assert.AreEqual("TimedOut, Cancelled; packets read 2, cancels sent 0", $"{timedOut.Status}, {cancelled.Status}; packets read {CountPackets(fromOwner)}, cancels sent {owner.Statistics.CancelsSent}");
        }

        [TestMethod]
        public void Cancel_IsNotSent_WhenTimeoutIs0()
        {
            var owner = Own(new RpcBuffer(name, Cancelling()));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            var first = owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 0);
            var second = owner.RemoteRequest(new byte[] { 1 }, 0, new CancellationToken(true));

            Assert.AreEqual("NotAwaited, NotAwaited; packets read 2, cancels sent 0", $"{first.Status}, {second.Status}; packets read {CountPackets(fromOwner)}, cancels sent {owner.Statistics.CancelsSent}");
        }

        [TestMethod]
        public void Cancel_IsNotSent_WhenTheRequestWasNotWritten()
        {
            var owner = Own(new RpcBuffer(name, Cancelling()));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));
            int filled = Fill(fromOwner);

            var response = owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 200);

            Assert.AreEqual($"TimedOut; packets read {filled}, cancels sent 0", $"{response.Status}; packets read {CountPackets(fromOwner)}, cancels sent {owner.Statistics.CancelsSent}");
        }

        [TestMethod]
        public void Cancel_IsNotSent_WhenTheResponseCame()
        {
            var owner = Own(new RpcBuffer(name, Cancelling()));
            var opener = Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((id, payload) => payload)));

            using (var cancel = new CancellationTokenSource())
            {
                var response = owner.RemoteRequest(new byte[] { 1 }, 5000, cancel.Token);
                cancel.Cancel();
                Thread.Sleep(200);

                Assert.AreEqual("Ok; cancels sent 0, received 0", $"{response.Status}; cancels sent {owner.Statistics.CancelsSent}, received {opener.Statistics.CancelsReceived}");
            }
        }

        [TestMethod]
        public void Cancel_WithNoRoom_IsDroppedWithThoseBehindIt()
        {
            const int count = 20;
            var owner = Own(new RpcBuffer(name, Cancelling()));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            using (var cancel = new CancellationTokenSource())
            {
                // Twenty requests are read and not answered, and then the ring is full
                var calls = new List<Task<RpcResponse>>();
                for (int i = 0; i < count; i++)
                {
                    calls.Add(owner.RemoteRequestAsync(new byte[] { 1 }, 60000, cancel.Token));
                    ReadPacketBytes(fromOwner, 3000);
                }
                int filled = Fill(fromOwner);

                var watch = Stopwatch.StartNew();
                cancel.Cancel();
                var returned = Task.WaitAll(calls.ToArray(), 5000);
                var returnedMs = watch.ElapsedMilliseconds;

                // The first cancel waits about 1 s for room. If the others waited in turn, each would count a timeout
                var dropped = WaitUntil(() => owner.Statistics.Timeouts >= 1, 5000);
                Thread.Sleep(1500);
                var timeouts = owner.Statistics.Timeouts;
                int read = CountPackets(fromOwner);

                // With room again, the next cancel is sent
                var next = owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 100);
                var sent = WaitUntil(() => owner.Statistics.CancelsSent == 1, 3000);

                Assert.AreEqual(
                    $"calls returned at once True, all Cancelled True; a cancel dropped True, waits for room 1, packets read {filled}; next call TimedOut, its cancel sent True",
                    $"calls returned at once {returned && returnedMs < 900}, all Cancelled {calls.All(c => c.Result.Status == RpcResponseStatus.Cancelled)}; " +
                    $"a cancel dropped {dropped}, waits for room {timeouts}, packets read {read}; next call {next.Status}, its cancel sent {sent}",
                    $"returned after {returnedMs} ms");
            }
        }

        [TestMethod]
        public void Cancel_ReachesTheHandlersToken()
        {
            var outcomes = new List<string>();
            var expected = new List<string>();
            foreach (var shape in Shapes)
            {
                var channel = name + "-" + shape.Replace(' ', '-');
                int started = 0, cancelled = 0;
                var owner = Own(WithHandler(channel, shape, Options(), (id, payload, token) =>
                {
                    Interlocked.Increment(ref started);
                    if (token.WaitHandle.WaitOne(20000))
                    {
                        Interlocked.Increment(ref cancelled);
                    }
                }));
                var opener = Own(new RpcBuffer(channel, new RpcBufferOptions { RemoteCancel = true }));

                using (var cancel = new CancellationTokenSource())
                {
                    var call = opener.RemoteRequestAsync(new byte[] { 1 }, 60000, cancel.Token);
                    WaitUntil(() => Volatile.Read(ref started) == 1, 5000);
                    cancel.Cancel();
                    var ended = WaitUntil(() => Volatile.Read(ref cancelled) == 1 && owner.CancellableHandlers == 0, 5000);
                    WaitUntil(() => opener.Statistics.CancelsSent == 1, 2000);

                    outcomes.Add($"{shape}: {call.Result.Status}, the handler's token cancelled {ended}; cancels sent {opener.Statistics.CancelsSent}, received {owner.Statistics.CancelsReceived}; " +
                        $"replies sent {owner.Statistics.ResponsesSent + owner.Statistics.ErrorsSent}, ignored {opener.Statistics.IgnoredReplies}, discarded {opener.Statistics.DiscardedResponses}");
                    expected.Add($"{shape}: Cancelled, the handler's token cancelled True; cancels sent 1, received 1; replies sent 0, ignored 0, discarded 0");
                }
            }

            Assert.AreEqual(string.Join("\n", expected), string.Join("\n", outcomes));
        }

        [TestMethod]
        public void Cancel_NoReplyAfterIt()
        {
            // By what the handler does once its token is cancelled
            var outcomes = new List<string>();
            foreach (var then in new[] { "returns", "throws OperationCanceledException", "throws another exception" })
            {
                var channel = name + "-" + then.Replace(' ', '-');
                int started = 0, ended = 0;
                var owner = Own(new RpcBuffer(channel, (Func<ulong, byte[], CancellationToken, byte[]>)((id, payload, token) =>
                {
                    Volatile.Write(ref started, 1);
                    token.WaitHandle.WaitOne(20000);
                    Interlocked.Increment(ref ended);
                    if (then == "throws OperationCanceledException")
                    {
                        token.ThrowIfCancellationRequested();
                    }
                    if (then == "throws another exception")
                    {
                        throw new InvalidOperationException("boom");
                    }
                    return new byte[] { 1 };
                }), Options(errorDetail: RpcErrorDetail.Message)));
                var toOwner = Own(new CircularBuffer(channel + "_Owner_SharedMemory_MMF"));
                var fromOwner = Own(new CircularBuffer(channel + "_Opener_SharedMemory_MMF"));

                // The handler has started before the cancel arrives: one that has not is skipped
                WritePacket(toOwner, Packet(MessageType.RpcRequest, 5, 0, new byte[] { 1 }, 1, 1));
                WaitUntil(() => Volatile.Read(ref started) == 1, 5000);
                WritePacket(toOwner, CancelPacket(6, 5));
                var done = WaitUntil(() => owner.Statistics.CancelsReceived == 1 && owner.CancellableHandlers == 0, 5000);
                outcomes.Add($"{then}: finished {done}, handlers run {ended}, packets written {CountPackets(fromOwner)}");
            }

            Assert.AreEqual(
                "returns: finished True, handlers run 1, packets written 0\n" +
                "throws OperationCanceledException: finished True, handlers run 1, packets written 0\n" +
                "throws another exception: finished True, handlers run 1, packets written 0",
                string.Join("\n", outcomes));
        }

        [TestMethod]
        public void Cancel_WhileTheReplyWaits_HoldsTheReplyBack()
        {
            // By what the reply waits for when the cancel arrives, and what the reply is
            var outcomes = new List<string>();
            foreach (var waitsFor in new[] { "room", "another send" })
            foreach (var reply in new[] { "response", "error", "error with detail" })
            {
                var channel = name + "-" + waitsFor.Replace(' ', '-') + "-" + reply.Replace(' ', '-');
                var token = CancellationToken.None;
                var replier = new Thread[1];
                var told = new List<string>();
                var options = Options(errorDetail: reply == "error with detail" ? RpcErrorDetail.Message : RpcErrorDetail.None);
                options.MessageSent = m =>
                {
                    lock (told)
                    {
                        told.Add($"{m.Type} to {m.ResponseId} sent {m.Sent}");
                    }
                };
                var owner = Own(new ReplyProbe(channel, (id, payload, t) =>
                {
                    token = t;
                    if (reply != "response")
                    {
                        throw new ReplyProbe.Failure(replier);
                    }
                    return new byte[] { 1 };
                }, replier, options));
                var toOwner = Own(new CircularBuffer(channel + "_Owner_SharedMemory_MMF"));
                var fromOwner = Own(new CircularBuffer(channel + "_Opener_SharedMemory_MMF"));

                // The ring is full, and in half of the rows a post that waits for room has the send lock
                Fill(fromOwner);
                Task<bool> post = null;
                if (waitsFor == "another send")
                {
                    post = Task.Factory.StartNew(() => owner.Post(new byte[] { 2 }, 20000), TaskCreationOptions.LongRunning);
                    WaitUntil(() => HasTriedToWrite(owner), 5000);
                }
                WritePacket(toOwner, Packet(MessageType.RpcRequest, 5, 0, new byte[] { 1 }, 1, 1));

                // Past the check that a finished handler makes, so that only the send itself can hold the reply back: waiting for
                // room, or, blocked, for the send lock
                var waiting = WaitUntil(() => Volatile.Read(ref replier[0]) != null && (post == null
                    ? HasTriedToWrite(owner)
                    : (replier[0].ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0), 5000);

                WritePacket(toOwner, CancelPacket(6, 5));
                var cancelled = WaitUntil(() => token.IsCancellationRequested, 5000);

                // Room comes at once, while the reply is still in the wait that it was in when the cancel arrived
                int replies = 0;
                while (TryReadPacket(fromOwner, 300, out PacketHeader packet))
                {
                    replies += packet.ResponseId == 5 ? 1 : 0;
                }
                WaitUntil(() => owner.CancellableHandlers == 0, 5000);
                var posted = post == null || (post.Wait(5000) && post.Result);
                lock (told)
                {
                    outcomes.Add($"{waitsFor}, {reply}: waiting {waiting}, cancelled {cancelled}, replies {replies}; told {string.Join(", ", told.Where(t => !t.StartsWith("RpcRequest")))}; the post sent {posted}");
                }
            }

            Assert.AreEqual(
                "room, response: waiting True, cancelled True, replies 0; told RpcResponse to 5 sent False; the post sent True\n" +
                "room, error: waiting True, cancelled True, replies 0; told ErrorInRpc to 5 sent False; the post sent True\n" +
                "room, error with detail: waiting True, cancelled True, replies 0; told ErrorInRpc to 5 sent False; the post sent True\n" +
                "another send, response: waiting True, cancelled True, replies 0; told RpcResponse to 5 sent False; the post sent True\n" +
                "another send, error: waiting True, cancelled True, replies 0; told ErrorInRpc to 5 sent False; the post sent True\n" +
                "another send, error with detail: waiting True, cancelled True, replies 0; told ErrorInRpc to 5 sent False; the post sent True",
                string.Join("\n", outcomes));
        }

        [TestMethod]
        public void Cancel_OfAQueuedRequest_SkipsItsHandler()
        {
            var handled = new List<byte>();
            var release = Own(new ManualResetEventSlim());
            var owner = Own(new RpcBuffer(name, (Func<ulong, byte[], CancellationToken, byte[]>)((id, payload, token) =>
            {
                lock (handled)
                {
                    handled.Add(payload[0]);
                }
                if (payload[0] == 1)
                {
                    release.Wait(10000);
                }
                return payload;
            }), Options(RpcDispatch.Ordered)));
            var opener = Own(new RpcBuffer(name, new RpcBufferOptions { RemoteCancel = true }));

            using (var cancel = new CancellationTokenSource())
            {
                // The second waits behind the first, and is cancelled there
                var first = opener.RemoteRequestAsync(new byte[] { 1 }, 20000);
                var second = opener.RemoteRequestAsync(new byte[] { 2 }, 20000, cancel.Token);
                var third = opener.RemoteRequestAsync(new byte[] { 3 }, 20000);
                var queued = WaitUntil(() => Volatile.Read(ref owner.queuedRequests) == 2, 5000);
                cancel.Cancel();
                var arrived = WaitUntil(() => owner.Statistics.CancelsReceived == 1, 5000);
                release.Set();
                Task.WaitAll(first, second, third);
                WaitUntil(() => owner.Statistics.ResponsesSent == 2, 2000);

                Assert.AreEqual(
                    "queued True, cancel arrived True; Ok, Cancelled, Ok; handled 1, 3; responses sent 2, left 0",
                    $"queued {queued}, cancel arrived {arrived}; {first.Result.Status}, {second.Result.Status}, {third.Result.Status}; handled {string.Join(", ", handled)}; " +
                    $"responses sent {owner.Statistics.ResponsesSent}, left {(WaitUntil(() => owner.CancellableHandlers == 0, 2000) ? 0 : owner.CancellableHandlers)}");
            }
        }

        [TestMethod]
        public void Cancel_BeforeAConcurrentHandlerStarts_SkipsIt()
        {
            var handled = new List<ulong>();
            var release = Own(new ManualResetEventSlim());
            var owner = Own(new RpcBuffer(name, (Func<ulong, byte[], CancellationToken, byte[]>)((id, payload, token) =>
            {
                lock (handled)
                {
                    handled.Add(id);
                }
                return payload;
            }), Options()));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            // More work than the thread pool has threads, and it adds one or two a second, so the handler waits its turn behind it
            ThreadPool.GetMinThreads(out int threads, out _);
            for (int i = 0; i < threads * 2 + 50; i++)
            {
                ThreadPool.QueueUserWorkItem(_ => release.Wait(20000));
            }
            WritePacket(toOwner, Packet(MessageType.RpcRequest, 5, 0, new byte[] { 1 }, 1, 1));
            WritePacket(toOwner, CancelPacket(6, 5));
            // The second packet counts as read once the cancel has been acted on
            var arrived = WaitUntil(() => owner.Statistics.PacketsRead == 2 && owner.Statistics.CancelsReceived == 1, 5000);
            int early;
            lock (handled)
            {
                early = handled.Count;
            }
            release.Set();
            WritePacket(toOwner, Packet(MessageType.RpcRequest, 7, 0, new byte[] { 1 }, 1, 1));
            PacketHeader reply, more;
            TryReadPacket(fromOwner, 10000, out reply);
            var another = TryReadPacket(fromOwner, 300, out more);

            Assert.AreEqual(
                "cancel arrived True, handlers started before it 0; handled 7, answered 7, another reply False, left 0",
                $"cancel arrived {arrived}, handlers started before it {early}; handled {string.Join(", ", handled)}, answered {reply.ResponseId}, another reply {another}, left {owner.CancellableHandlers}");
        }

        [TestMethod]
        public void Cancel_OfOneRequest_LeavesTheOthers()
        {
            var release = Own(new ManualResetEventSlim());
            int started = 0;
            var owner = Own(new RpcBuffer(name, (Func<ulong, byte[], CancellationToken, byte[]>)((id, payload, token) =>
            {
                Interlocked.Increment(ref started);
                WaitHandle.WaitAny(new[] { release.WaitHandle, token.WaitHandle }, 10000);
                return new byte[] { token.IsCancellationRequested ? (byte)1 : (byte)0 };
            }), Options()));
            var opener = Own(new RpcBuffer(name, new RpcBufferOptions { RemoteCancel = true }));

            using (var cancel = new CancellationTokenSource())
            {
                var kept = opener.RemoteRequestAsync(new byte[] { 1 }, 20000);
                var dropped = opener.RemoteRequestAsync(new byte[] { 2 }, 20000, cancel.Token);
                WaitUntil(() => Volatile.Read(ref started) == 2, 5000);
                cancel.Cancel();
                var oneLeft = WaitUntil(() => owner.CancellableHandlers == 1, 5000);
                release.Set();

                Assert.AreEqual(
                    "one handler left True; the other call Ok, its token cancelled 0; the cancelled call Cancelled",
                    $"one handler left {oneLeft}; the other call {kept.Result.Status}, its token cancelled {kept.Result.Data?[0]}; the cancelled call {dropped.Result.Status}");
            }
        }

        [TestMethod]
        public void Cancel_RunsWhatWaitsOnTheTokenOffTheReadThread()
        {
            // What the first handler registered on its token blocks until a later request has been handled, which takes the read
            // thread
            var later = Own(new ManualResetEventSlim());
            var started = Own(new ManualResetEventSlim());
            int sawLater = -1;
            Own(new RpcBuffer(name, (Action<ulong, byte[], CancellationToken>)((id, payload, token) =>
            {
                if (payload[0] == 2)
                {
                    later.Set();
                    return;
                }
                token.Register(() => Volatile.Write(ref sawLater, later.Wait(5000) ? 1 : 0));
                started.Set();
                token.WaitHandle.WaitOne(10000);
            }), Options()));
            var opener = Own(new RpcBuffer(name, new RpcBufferOptions { RemoteCancel = true }));

            using (var cancel = new CancellationTokenSource())
            {
                var first = opener.RemoteRequestAsync(new byte[] { 1 }, 20000, cancel.Token);
                started.Wait(5000);
                cancel.Cancel();
                WaitUntil(() => opener.Statistics.CancelsSent == 1, 5000);
                var second = opener.RemoteRequest(new byte[] { 2 }, 10000);
                WaitUntil(() => Volatile.Read(ref sawLater) != -1, 10000);

                Assert.AreEqual("Cancelled, Ok; the later request was handled meanwhile 1", $"{first.Result.Status}, {second.Status}; the later request was handled meanwhile {Volatile.Read(ref sawLater)}");
            }
        }

#if LIBRARY_NET10
        // The library's other builds cancel the token from the thread pool, so there it waits for a free thread
        [TestMethod]
        public void Cancel_ReachesTheToken_WhenTheThreadPoolIsBusy()
        {
            // The first handler waits for its token, and more handlers than the pool has threads wait behind it for the end of the
            // test. The pool adds a thread or two a second
            int started = 0, cancelled = 0;
            var release = Own(new ManualResetEventSlim());
            var owner = Own(new RpcBuffer(name, (Action<ulong, byte[], CancellationToken>)((id, payload, token) =>
            {
                if (payload[0] == 2)
                {
                    release.Wait(20000);
                    return;
                }
                Volatile.Write(ref started, 1);
                if (token.WaitHandle.WaitOne(20000))
                {
                    Volatile.Write(ref cancelled, 1);
                }
            }), Options()));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));

            WritePacket(toOwner, Packet(MessageType.RpcRequest, 5, 0, new byte[] { 1 }, 1, 1));
            var first = WaitUntil(() => Volatile.Read(ref started) == 1, 5000);
            int others = Math.Max(ThreadPool.ThreadCount, Environment.ProcessorCount) + 20;
            for (int i = 0; i < others; i++)
            {
                WritePacket(toOwner, Packet(MessageType.RpcRequest, (ulong)(100 + i), 0, new byte[] { 2 }, 1, 1));
            }
            WritePacket(toOwner, CancelPacket(6, 5));
            var reached = WaitUntil(() => Volatile.Read(ref cancelled) == 1, 3000);
            var waiting = owner.CancellableHandlers > owner.runningHandlers;
            release.Set();

            Assert.AreEqual("the first started True, its token cancelled True, with handlers still waiting for a thread True",
                $"the first started {first}, its token cancelled {reached}, with handlers still waiting for a thread {waiting}");
        }
#endif

        [TestMethod]
        public void Cancel_ForAHandlerWithoutAToken_IsIgnored()
        {
            var release = Own(new ManualResetEventSlim());
            var owner = Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((id, payload) =>
            {
                release.Wait(10000);
                return new byte[] { 7 };
            }), Options()));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            WritePacket(toOwner, Packet(MessageType.RpcRequest, 5, 0, new byte[] { 1 }, 1, 1));
            WritePacket(toOwner, CancelPacket(6, 5));
            var arrived = WaitUntil(() => owner.Statistics.CancelsReceived == 1, 5000);
            int before = CountPackets(fromOwner);
            release.Set();
            var reply = ReadPacketBytes(fromOwner, 3000);

            // The handler runs on, and its response is sent as it always was
            Assert.AreEqual(
                "cancel arrived True, answered with 0 packets; then 20 02 00 00 01 00 00 00 <MsgId> 05 00 00 00 00 00 00 00 00 00 00 00 01 00 00 00 07",
                $"cancel arrived {arrived}, answered with {before} packets; then {Hex(reply)}");
        }

        [TestMethod]
        public void Cancel_ForAnUnknownRequest_IsIgnored()
        {
            var owner = Own(new RpcBuffer(name, (Func<ulong, byte[], CancellationToken, byte[]>)((id, payload, token) => payload), Options()));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            WritePacket(toOwner, CancelPacket(6, 12345));
            var arrived = WaitUntil(() => owner.Statistics.CancelsReceived == 1, 5000);
            int answered = CountPackets(fromOwner);
            WritePacket(toOwner, Packet(MessageType.RpcRequest, 7, 0, new byte[] { 4 }, 1, 1));
            var reply = ReadPacketBytes(fromOwner, 3000);

            Assert.AreEqual(
                "cancel arrived True, answered with 0 packets; the next request: 20 02 00 00 01 00 00 00 <MsgId> 07 00 00 00 00 00 00 00 00 00 00 00 01 00 00 00 04",
                $"cancel arrived {arrived}, answered with {answered} packets; the next request: {Hex(reply)}");
        }

        [TestMethod]
        public void Cancel_NotUnderstoodReply_IsIgnoredAndCounted()
        {
            var owner = Own(new RpcBuffer(name, Cancelling()));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            var response = owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 100);
            ReadPacketBytes(fromOwner, 3000);
            var cancel = ReadPacketBytes(fromOwner, 3000);

            // What SharedMemory 2.4.0 answers a message of a type it does not know, and then the late response to the request
            WritePacket(toOwner, WithFlags(Packet(MessageType.ErrorInRpc, 91, BitConverter.ToUInt64(cancel, 8), new byte[0], 1, 1), 1));
            WritePacket(toOwner, Packet(MessageType.RpcResponse, 92, BitConverter.ToUInt64(cancel, 16), new byte[] { 2 }, 1, 1));
            WaitUntil(() => owner.Statistics.DiscardedResponses == 1, 5000);

            Assert.AreEqual(
                "TimedOut; ignored 1, discarded 1, errors received 0; packets written after them 0",
                $"{response.Status}; ignored {owner.Statistics.IgnoredReplies}, discarded {owner.Statistics.DiscardedResponses}, errors received {owner.Statistics.ErrorsReceived}; " +
                $"packets written after them {CountPackets(fromOwner)}");
        }

        [TestMethod]
        public void CancelWithAFlag_GetsNotUnderstood()
        {
            int started = 0, cancelled = 0;
            var release = Own(new ManualResetEventSlim());
            var owner = Own(new RpcBuffer(name, (Action<ulong, byte[], CancellationToken>)((id, payload, token) =>
            {
                Interlocked.Increment(ref started);
                release.Wait(10000);
                Interlocked.Add(ref cancelled, token.IsCancellationRequested ? 1 : 0);
            }), Options()));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            WritePacket(toOwner, Packet(MessageType.RpcRequest, 5, 0, new byte[] { 1 }, 1, 1));
            WaitUntil(() => Volatile.Read(ref started) == 1, 5000);
            WritePacket(toOwner, WithFlags(CancelPacket(6, 5), 0x8000));
            var reply = ReadPacketBytes(fromOwner, 3000);
            release.Set();
            WaitUntil(() => owner.CancellableHandlers == 0, 5000);

            Assert.AreEqual(
                "20 03 01 00 00 00 00 00 <MsgId> 06 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00; cancels received 0, the handler's token cancelled 0",
                $"{Hex(reply)}; cancels received {owner.Statistics.CancelsReceived}, the handler's token cancelled {cancelled}");
        }

        /// <summary>
        /// Handlers with a token bind to the constructors that take them, however they are written, and handlers without one, given
        /// options, to the constructors they bound to before. None is run: what is read is the constructor each call binds to.
        /// </summary>
        [TestMethod]
        public void TokenHandlers_BindToTheNewConstructors()
        {
            const string action = "(string, Action<ulong, byte[], CancellationToken>, RpcBufferOptions)";
            const string asyncAction = "(string, Func<ulong, byte[], CancellationToken, Task>, RpcBufferOptions)";
            const string function = "(string, Func<ulong, byte[], CancellationToken, byte[]>, RpcBufferOptions)";
            const string asyncFunction = "(string, Func<ulong, byte[], CancellationToken, Task<byte[]>>, RpcBufferOptions)";
            Action<ulong, byte[], CancellationToken> someDelegate = Take;
            var options = new RpcBufferOptions();

            var shapes = new[]
            {
                S("a block that returns nothing", n => new RpcBuffer(n, (id, payload, token) => { Take(id, payload, token); }, options), action),
                S("an expression of no value", n => new RpcBuffer(n, (id, payload, token) => Take(id, payload, token), options), action),
                S("a method that returns nothing", n => new RpcBuffer(n, Take, options), action),
                S("a delegate", n => new RpcBuffer(n, someDelegate, options), action),
                S("an async block that returns nothing", n => new RpcBuffer(n, async (id, payload, token) => { await Task.Delay(1, token); }, options), asyncAction),
                S("an expression that is a Task", n => new RpcBuffer(n, (id, payload, token) => Task.Delay(1, token), options), asyncAction),
                S("a method that returns a Task", n => new RpcBuffer(n, TakeAsync, options), asyncAction),
                S("a block that returns", n => new RpcBuffer(n, (id, payload, token) => { return payload; }, options), function),
                S("an expression", n => new RpcBuffer(n, (id, payload, token) => payload, options), function),
                S("a method that returns", n => new RpcBuffer(n, Answer, options), function),
                S("an async block that returns", n => new RpcBuffer(n, async (id, payload, token) => { await Task.Delay(1, token); return payload; }, options), asyncFunction),
                S("an expression that is a Task<byte[]>", n => new RpcBuffer(n, (id, payload, token) => AnswerAsync(id, payload, token), options), asyncFunction),
                S("a method that returns a Task<byte[]>", n => new RpcBuffer(n, AnswerAsync, options), asyncFunction),
                S("inline options", n => new RpcBuffer(n, async (id, payload, token) => await AnswerAsync(id, payload, token), new RpcBufferOptions()), asyncFunction),

                // Without a token
                S("no token, a block that returns nothing", n => new RpcBuffer(n, (id, payload) => { }, options), "(string, Action<ulong, byte[]>, RpcBufferOptions)"),
                S("no token, an async block that returns nothing", n => new RpcBuffer(n, async (id, payload) => { await Task.Yield(); }, options), "(string, Func<ulong, byte[], Task>, RpcBufferOptions)"),
                S("no token, an expression", n => new RpcBuffer(n, (id, payload) => payload, options), "(string, Func<ulong, byte[], byte[]>, RpcBufferOptions)"),
                S("no token, a method that returns", n => new RpcBuffer(n, AnswerWithoutToken, options), "(string, Func<ulong, byte[], byte[]>, RpcBufferOptions)"),
                S("no token, an async block that returns", n => new RpcBuffer(n, async (id, payload) => { await Task.Yield(); return payload; }, options), "(string, Func<ulong, byte[], Task<byte[]>>, RpcBufferOptions)"),
                S("no handler", n => new RpcBuffer(n, options), "(string, RpcBufferOptions)"),

                // A method with an overload of each kind, which a cast tells apart
                S("a cast of a method with both overloads, with the token", n => new RpcBuffer(n, (Func<ulong, byte[], CancellationToken, byte[]>)Both, options), function),
                S("a cast of a method with both overloads, without it", n => new RpcBuffer(n, (Func<ulong, byte[], byte[]>)Both, options), "(string, Func<ulong, byte[], byte[]>, RpcBufferOptions)"),
                S("a method with both overloads and no options", n => new RpcBuffer(n, Both), "(string, Func<ulong, byte[], byte[]>, int, RpcProtocol, int)"),
            };

            Assert.AreEqual(
                string.Join("\n", shapes.Select(s => s.Label + ": " + s.Expected)),
                string.Join("\n", shapes.Select(s => s.Label + ": " + RpcBufferCallShapes.BoundSignature(s.Make.Method))));
        }

        static RpcBufferCallShapes.Shape S(string label, Func<string, RpcBuffer> make, string expected)
        {
            return new RpcBufferCallShapes.Shape(label, make, expected);
        }

        static void Take(ulong msgId, byte[] payload, CancellationToken token)
        {
        }

        static Task TakeAsync(ulong msgId, byte[] payload, CancellationToken token)
        {
            return Task.FromResult(0);
        }

        static byte[] Answer(ulong msgId, byte[] payload, CancellationToken token)
        {
            return payload;
        }

        static Task<byte[]> AnswerAsync(ulong msgId, byte[] payload, CancellationToken token)
        {
            return Task.FromResult(payload);
        }

        static byte[] AnswerWithoutToken(ulong msgId, byte[] payload)
        {
            return payload;
        }

        static byte[] Both(ulong msgId, byte[] payload)
        {
            return payload;
        }

        static byte[] Both(ulong msgId, byte[] payload, CancellationToken token)
        {
            return payload;
        }

        /// <summary>
        /// An RpcBuffer whose handler, of one of the four <see cref="Shapes"/>, runs <paramref name="body"/>, and answers with a 9
        /// if its shape has a result.
        /// </summary>
        static RpcBuffer WithHandler(string channel, string shape, RpcBufferOptions options, Action<ulong, byte[], CancellationToken> body)
        {
            switch (shape)
            {
                case "action":
                    return new RpcBuffer(channel, body, options);
                case "async action":
                    return new RpcBuffer(channel, async (id, payload, token) => { await Task.Yield(); body(id, payload, token); }, options);
                case "function":
                    return new RpcBuffer(channel, (id, payload, token) => { body(id, payload, token); return new byte[] { 9 }; }, options);
                default:
                    return new RpcBuffer(channel, async (id, payload, token) => { await Task.Yield(); body(id, payload, token); return new byte[] { 9 }; }, options);
            }
        }

        /// <summary>
        /// Notes its thread once it has decided to send a reply: when its SendMessage is called, or, for an error with detail, which
        /// does not pass through that, when the text of a <see cref="Failure"/> is read.
        /// </summary>
        class ReplyProbe : RpcBuffer
        {
            readonly Thread[] replier;

            public ReplyProbe(string name, Func<ulong, byte[], CancellationToken, byte[]> handler, Thread[] replier, RpcBufferOptions options)
                : base(name, handler, options)
            {
                this.replier = replier;
            }

#pragma warning disable CS0618, CS0672 // RpcRequest and the members that take it are obsolete, and tested until 3.0 removes them
            protected override Task<RpcResponse> SendMessage(MessageType msgType, RpcRequest request, byte[] payload, ulong responseMsgId = 0, int timeout = 30000, CancellationToken cancellationToken = default(CancellationToken))
            {
                Volatile.Write(ref replier[0], Thread.CurrentThread);
                return base.SendMessage(msgType, request, payload, responseMsgId, timeout, cancellationToken);
            }
#pragma warning restore CS0618, CS0672

            public class Failure : Exception
            {
                readonly Thread[] replier;

                public Failure(Thread[] replier)
                {
                    this.replier = replier;
                }

                public override string Message { get { Volatile.Write(ref replier[0], Thread.CurrentThread); return "boom"; } }
            }
        }

        static RpcBufferOptions Cancelling()
        {
            return new RpcBufferOptions { BufferCapacity = Capacity, RemoteCancel = true };
        }

        static byte[] CancelPacket(ulong msgId, ulong requestId)
        {
            return Packet(MessageType.Cancel, msgId, requestId, new byte[0], 1, 1);
        }

        /// <summary>
        /// How many packets the ring holds, and gets in the 300 ms after the last.
        /// </summary>
        static int CountPackets(CircularBuffer ring)
        {
            var node = new byte[Capacity];
            int count = 0;
            while (ring.Read(node, 0, 300) > 0)
            {
                count++;
            }
            return count;
        }

        /// <summary>
        /// A packet's bytes in hex, with the eight bytes of its own id shown as &lt;MsgId&gt;, and those that name
        /// <paramref name="request"/>, if it is given, as &lt;the request's id&gt;.
        /// </summary>
        static string Hex(byte[] packet, byte[] request = null)
        {
            var parts = packet.Select(b => b.ToString("X2")).ToList();
            if (parts.Count >= 32)
            {
                if (request != null && BitConverter.ToUInt64(packet, 16) == BitConverter.ToUInt64(request, 8))
                {
                    parts.RemoveRange(16, 8);
                    parts.Insert(16, "<the request's id>");
                }
                parts.RemoveRange(8, 8);
                parts.Insert(8, "<MsgId>");
            }
            return string.Join(" ", parts);
        }

        T Own<T>(T item) where T : IDisposable
        {
            owned.Add(item);
            return item;
        }
    }
}
#endif

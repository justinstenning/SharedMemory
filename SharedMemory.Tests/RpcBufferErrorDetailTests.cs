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
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;
using static SharedMemoryTests.RpcPackets;

namespace SharedMemoryTests
{
    /// <summary>
    /// Why a call failed: <see cref="RpcResponse.Status"/> for each way a call can end, and the text of a handler's exception,
    /// which <see cref="RpcBufferOptions.ErrorDetail"/> sends and <see cref="RpcResponse.ErrorMessage"/> holds.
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
            // That can be after the next request has come, so in either order
            Assert.AreEqual("ErrorInRpc: Ok, success True, data null; RpcResponse: Ok, success True, data null",
                string.Join("; ", owner.Replies.OrderBy(reply => reply, StringComparer.Ordinal)));
        }

        [TestMethod]
        public void Status_SendMessageOfAReplyThatIsNotSent_SaysWhy()
        {
            // What a subclass's SendMessage gets back for a response and for an error that wait for room which does not come in
            // about 1 s, or until the instance is disposed, or until the channel's owner closes it
            var outcomes = new List<string>();
            foreach (var ends in new[] { "no room", "disposed", "channel closed" })
            foreach (var payload in new byte[] { 1, 0xEE })
            {
                var channel = name + "-" + ends.Replace(' ', '-') + "-" + payload;
                using (RpcBufferLifetimeTests.HoldOwnerRole(channel + "SharedMemory_OwnerMutex"))
                using (var toOpener = new CircularBuffer(channel + "_Opener_SharedMemory_MMF", 10, Capacity))
                using (var fromOpener = new CircularBuffer(channel + "_Owner_SharedMemory_MMF", 10, Capacity))
                using (var opener = new ReplyStatusProbe(channel, (msgId, data) =>
                {
                    if (data[0] == 0xEE)
                    {
                        throw new InvalidOperationException("boom");
                    }
                    return new byte[] { 1 };
                }, Capacity))
                {
                    Fill(fromOpener);
                    WritePacket(toOpener, Packet(MessageType.RpcRequest, 5, 0, new[] { payload }, 1, 1));
                    var replying = ends == "no room" || WaitUntil(() => opener.IsSending, 5000);
                    if (ends == "disposed")
                    {
                        opener.Dispose();
                    }
                    else if (ends == "channel closed")
                    {
                        fromOpener.Dispose();
                        toOpener.Dispose();
                    }
                    WaitUntil(() => { lock (opener.Replies) { return opener.Replies.Count >= 1; } }, 5000);
                    lock (opener.Replies)
                    {
                        outcomes.Add($"{ends}: replying {replying}, {string.Join("; ", opener.Replies)}");
                    }
                }
            }

            Assert.AreEqual(
                "no room: replying True, RpcResponse: TimedOut, success False, data null\n" +
                "no room: replying True, ErrorInRpc: TimedOut, success False, data null\n" +
                "disposed: replying True, RpcResponse: Closed, success False, data null\n" +
                "disposed: replying True, ErrorInRpc: Closed, success False, data null\n" +
                "channel closed: replying True, RpcResponse: Closed, success False, data null\n" +
                "channel closed: replying True, ErrorInRpc: Closed, success False, data null",
                string.Join("\n", outcomes));
        }

        [TestMethod]
        public void Status_OwnerClosesTheChannelWhileACallWaits_IsTimedOut()
        {
            using (var release = new ManualResetEventSlim())
            {
                var owner = Own(new RpcBuffer(name, (msgId, payload) => { release.Wait(20000); }, bufferCapacity: Capacity));
                var opener = Own(new RpcBuffer(name));

                try
                {
                    // Nothing completes the call when the channel closes: it waits out its timeout
                    var pending = opener.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 2000);
                    var handling = WaitUntil(() => owner.Statistics.RunningHandlers == 1, 1500);
                    owner.Dispose();
                    var waits = !pending.Wait(100);

                    Assert.AreEqual(
                        "handling True, still waiting after the close True, then TimedOut, success False, data null; timeouts 1",
                        $"handling {handling}, still waiting after the close {waits}, then {Describe(pending.Result)}; timeouts {opener.Statistics.Timeouts}");
                }
                finally
                {
                    release.Set();
                }
            }
        }

        [TestMethod]
        public void Status_OfResponseReady_IsFailed_WhateverEndedTheCall()
        {
            // The request's own task, which a subclass can see, completes with one shared response
            var owner = Own(new RequestProbe(name, Capacity));

            using (var cancel = new CancellationTokenSource())
            {
                var timedOut = owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 50);
                var notAwaited = owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 0);
                var pending = owner.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 10000, cancellationToken: cancel.Token);
                var waits = !pending.IsCompleted;
                cancel.Cancel();
                var cancelled = pending.Result;
                var ready = owner.Ready.Select(task => task.Wait(1000) ? task.Result : null).ToList();

                Assert.AreEqual(
                    "the calls: TimedOut, NotAwaited, Cancelled while it waited True; the tasks: Failed, success False, data null, one response True",
                    $"the calls: {timedOut.Status}, {notAwaited.Status}, {cancelled.Status} while it waited {waits}; " +
                    $"the tasks: {Describe(ready[0])}, one response {ready.Count == 3 && ready.All(response => ReferenceEquals(response, ready[0]))}");
            }
        }

        static RpcBufferOptions Detail(RpcErrorDetail detail)
        {
            return new RpcBufferOptions { BufferCapacity = Capacity, ErrorDetail = detail };
        }

        const string Boom = "System.InvalidOperationException: boom";

        [TestMethod]
        public void ErrorDetail_DefaultsToNone()
        {
            Assert.AreEqual(RpcErrorDetail.None, new RpcBufferOptions().ErrorDetail);
        }

        [TestMethod]
        public void ErrorDetail_Message_ArrivesAsTypeAndMessage()
        {
            // A handler that throws, and an asynchronous one whose task fails; the second on the opener, called by its owner
            Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((msgId, payload) =>
            {
                throw new InvalidOperationException("boom");
            }), Detail(RpcErrorDetail.Message)));
            var opener = Own(new RpcBuffer(name));
            var owner2 = Own(new RpcBuffer(name + "-async", bufferCapacity: Capacity));
            Own(new RpcBuffer(name + "-async", (Func<ulong, byte[], Task<byte[]>>)(async (msgId, payload) =>
            {
                await Task.Yield();
                throw new InvalidOperationException("boom");
            }), Detail(RpcErrorDetail.Message)));

            var response = opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);
            var async = owner2.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);

            Assert.AreEqual(
                $"RemoteError, success False, data null, error \"{Boom}\"; asynchronous: RemoteError, success False, data null, error \"{Boom}\"",
                $"{DescribeError(response)}; asynchronous: {DescribeError(async)}");
        }

        [TestMethod]
        public void ErrorDetail_Full_ArrivesAsToString()
        {
            // An exception with an inner one, on a channel whose packets hold all its text
            Exception thrown = null;
            Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((msgId, payload) =>
            {
                thrown = new InvalidOperationException("boom", new FormatException("the cause"));
                throw thrown;
            }), new RpcBufferOptions { BufferCapacity = 16384, ErrorDetail = RpcErrorDetail.Full }));
            var opener = Own(new RpcBuffer(name));

            var response = opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);

            var text = response.ErrorMessage ?? "";
            Assert.AreEqual(
                "RemoteError, success False, data null; has the inner exception True, has a stack trace True",
                $"{Describe(response)}; has the inner exception {text.Contains("System.FormatException: the cause")}, has a stack trace {text.Contains("   at ")}",
                text);
            Assert.AreEqual(thrown.ToString(), text);
        }

        [TestMethod]
        public void ErrorDetail_PacketHasFlag2AndTheText()
        {
            Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((msgId, payload) =>
            {
                throw new InvalidOperationException("boom");
            }), Detail(RpcErrorDetail.Message)));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            WritePacket(toOwner, Packet(MessageType.RpcRequest, 0x1122, 0, new byte[] { 1 }, 1, 1));
            var error = ReadPacketBytes(fromOwner, 3000);
            PacketHeader more;
            var wroteMore = TryReadPacket(fromOwner, 300, out more);

            // A 32-byte header: an error, flags 2, 38 bytes in all and in this packet, answering 0x1122. Then the text
            Assert.AreEqual(
                "20 03 02 00 26 00 00 00 <MsgId> 22 11 00 00 00 00 00 00 00 00 00 00 26 00 00 00 " +
                "53 79 73 74 65 6D 2E 49 6E 76 61 6C 69 64 4F 70 65 72 61 74 69 6F 6E 45 78 63 65 70 74 69 6F 6E 3A 20 62 6F 6F 6D; " +
                $"the text \"{Boom}\"; wrote more False",
                $"{Hex(error)}; the text \"{(error.Length > HeaderSize ? Encoding.UTF8.GetString(error, HeaderSize, error.Length - HeaderSize) : "")}\"; wrote more {wroteMore}");
        }

        [TestMethod]
        public void ErrorDetail_LongText_IsCutToOnePacketAtACharacter()
        {
            // Messages of 1,000 characters that take one, two, three and four bytes each in UTF-8, the last as two chars.
            // A packet holds 224 bytes here, 34 of them the exception's type, the colon and the space
            const string prefix = "System.InvalidOperationException: ";
            var cases = new[]
            {
                Tuple.Create("one byte", "a", 190),
                Tuple.Create("two bytes", "é", 95),
                Tuple.Create("three bytes", "€", 63),
                Tuple.Create("four bytes", "\U0001F600", 47),
            };
            var outcomes = new List<string>();
            var expected = new List<string>();
            foreach (var c in cases)
            {
                var message = string.Concat(Enumerable.Repeat(c.Item2, 1000));
                var channel = name + "-" + c.Item1.Replace(' ', '-');
                var owner = Own(new RpcBuffer(channel, (Func<ulong, byte[], byte[]>)((msgId, payload) =>
                {
                    throw new InvalidOperationException(message);
                }), Detail(RpcErrorDetail.Message)));
                var opener = Own(new RpcBuffer(channel));

                var response = opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);

                var kept = prefix + string.Concat(Enumerable.Repeat(c.Item2, c.Item3));
                int bytes = Encoding.UTF8.GetByteCount(kept);
                outcomes.Add($"{c.Item1}: {response.Status}, the first {c.Item3} characters {response.ErrorMessage == kept}, " +
                    $"error packets {owner.Statistics.PacketsWritten} of {owner.Statistics.WritingLastPacketSize} bytes, fits {bytes <= PacketPayload}");
                expected.Add($"{c.Item1}: RemoteError, the first {c.Item3} characters True, error packets 1 of {bytes} bytes, fits True");
            }

            Assert.AreEqual(string.Join("\n", expected), string.Join("\n", outcomes));
        }

        [TestMethod]
        public void ErrorText_IsCutAtACharacterAndNeverPastTheLimit()
        {
            // Every limit from 1 to 60 bytes, for a text that mixes characters of one to four bytes and a lone surrogate
            var exception = new InvalidOperationException("aé€\U0001F600b\uD83D \U0001F600€é");
            var whole = Encoding.UTF8.GetString(RpcBuffer.ErrorText(exception, false, 10000));
            var failures = new List<string>();
            for (int limit = 1; limit <= 60; limit++)
            {
                var bytes = RpcBuffer.ErrorText(exception, false, limit);
                var text = new UTF8Encoding(false, true).GetString(bytes); // throws on a character cut short
                // The cut loses less than one character: at most three bytes, where the whole text is longer than the limit
                if (bytes.Length > limit || !whole.StartsWith(text, StringComparison.Ordinal) ||
                    bytes.Length < Math.Min(limit, Encoding.UTF8.GetByteCount(whole)) - 3)
                {
                    failures.Add($"limit {limit}: {bytes.Length} bytes, \"{text}\"");
                }
            }

            Assert.AreEqual("", string.Join("; ", failures), whole);
        }

        [TestMethod]
        public void ErrorText_WithNoTextOrNoRoom_IsStillBuilt()
        {
            var type = typeof(NoTextException).FullName;
            var outcomes = new List<string>();
            foreach (var c in new[]
            {
                Tuple.Create("ToString returns null", (Exception)new NoTextException(), true, 100),
                Tuple.Create("no room", (Exception)new InvalidOperationException("boom"), false, 0),
                Tuple.Create("less than no room", (Exception)new InvalidOperationException("boom"), true, -1),
            })
            {
                string text;
                try
                {
                    text = "\"" + Encoding.UTF8.GetString(RpcBuffer.ErrorText(c.Item2, c.Item3, c.Item4)) + "\"";
                }
                catch (Exception ex)
                {
                    text = "threw " + ex.GetType().Name;
                }
                outcomes.Add($"{c.Item1}: {text}");
            }

            Assert.AreEqual(
                $"ToString returns null: \"{type}\"; no room: \"\"; less than no room: \"\"",
                string.Join("; ", outcomes));
        }

        [TestMethod]
        public void ErrorDetail_Full_ExceptionWithNoText_StillAnswers()
        {
            Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((msgId, payload) =>
            {
                throw new NoTextException();
            }), Detail(RpcErrorDetail.Full)));
            var opener = Own(new RpcBuffer(name));

            var watch = Stopwatch.StartNew();
            var response = opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);

            Assert.AreEqual(
                $"RemoteError, success False, data null, error \"{typeof(NoTextException).FullName}\"; before the timeout True",
                $"{DescribeError(response)}; before the timeout {watch.ElapsedMilliseconds < 4000}");
        }

        /// <summary>
        /// An exception whose ToString returns null.
        /// </summary>
        class NoTextException : Exception
        {
            public override string ToString()
            {
                return null;
            }
        }

        [TestMethod]
        public void ErrorDetail_None_SendsTodaysError()
        {
            Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((msgId, payload) =>
            {
                throw new InvalidOperationException("boom");
            }), Detail(RpcErrorDetail.None)));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));
            Own(new RpcBuffer(name + "-pair", (Func<ulong, byte[], byte[]>)((msgId, payload) =>
            {
                throw new InvalidOperationException("boom");
            }), Detail(RpcErrorDetail.None)));
            var opener = Own(new RpcBuffer(name + "-pair"));

            // By hand, the bytes of an error from an RpcBuffer made without options. Then what a caller reads
            WritePacket(toOwner, Packet(MessageType.RpcRequest, 0x1123, 0, new byte[] { 1 }, 1, 1));
            var error = ReadPacketBytes(fromOwner, 3000);
            var response = opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);

            Assert.AreEqual(
                "20 03 00 00 00 00 00 00 <MsgId> 23 11 00 00 00 00 00 00 00 00 00 00 00 00 00 00; " +
                "a caller reads: RemoteError, success False, data null, error null",
                $"{Hex(error)}; a caller reads: {DescribeError(response)}");
        }

        [TestMethod]
        public void ErrorWithPayloadAndNoFlag_KeepsItInData()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));

            // An error with a payload and no flag, which only a subclass that sends its own messages makes
            var pending = owner.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 5000);
            PacketHeader request;
            Assert.IsTrue(TryReadPacket(fromOwner, 3000, out request), "the request did not arrive");
            WritePacket(toOwner, Packet(MessageType.ErrorInRpc, 71, request.MsgId, Encoding.UTF8.GetBytes("boom"), 1, 1));

            Assert.AreEqual("RemoteError, success False, data 62-6F-6F-6D, error null", DescribeError(pending.Result));
        }

        [TestMethod]
        public void ErrorWithTheDetailFlag_GivesItsTextAndNoData()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));

            // Errors flagged as carrying their text: one whose bytes are not UTF-8, one with no payload, one in three packets,
            // and one that also has the not-understood flag
            var threeText = new string('x', PacketPayload - 1) + "\u00E9" + new string('y', PacketPayload); // one character across two packets
            var three = Encoding.UTF8.GetBytes(threeText);
            var cases = new[]
            {
                Tuple.Create("not UTF-8", new byte[] { (byte)'a', 0xFF, (byte)'b' }, (ushort)2),
                Tuple.Create("empty", new byte[0], (ushort)2),
                Tuple.Create("three packets", three, (ushort)2),
                Tuple.Create("with not-understood", Encoding.UTF8.GetBytes("why"), (ushort)3),
            };
            var outcomes = new List<string>();
            foreach (var c in cases)
            {
                var pending = owner.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 5000);
                PacketHeader request;
                Assert.IsTrue(TryReadPacket(fromOwner, 3000, out request), "the request did not arrive");
                int packets = c.Item2.Length == 0 ? 1 : (c.Item2.Length + PacketPayload - 1) / PacketPayload;
                for (int packet = 1; packet <= packets; packet++)
                {
                    WritePacket(toOwner, WithFlags(Packet(MessageType.ErrorInRpc, 72, request.MsgId, c.Item2, packet, packets), c.Item3));
                }
                var response = pending.Result;
                var text = response.ErrorMessage == null ? "null" : response.ErrorMessage == threeText ? "the three packets' text" : "\"" + response.ErrorMessage + "\"";
                outcomes.Add($"{c.Item1}: {Describe(response)}, error {text}");
            }

            Assert.AreEqual(
                "not UTF-8: RemoteError, success False, data null, error \"a�b\"\n" +
                "empty: RemoteError, success False, data null, error \"\"\n" +
                $"three packets: RemoteError, success False, data null, error the three packets' text\n" +
                "with not-understood: NotUnderstood, success False, data null, error \"why\"",
                string.Join("\n", outcomes));
        }

        [TestMethod]
        public void ErrorDetail_UndefinedValue_Throws()
        {
            var outcomes = new List<string>();
            foreach (var value in new[] { -1, 3, 7 })
            {
                var channel = name + "-" + value;
                string threw;
                try
                {
                    Own(new RpcBuffer(channel, (Func<ulong, byte[], byte[]>)((id, payload) => payload),
                        new RpcBufferOptions { BufferCapacity = Capacity, ErrorDetail = (RpcErrorDetail)value }));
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
                string next;
                try
                {
                    var first = Own(new RpcBuffer(channel, (msgId, payload) => new byte[] { 2 }, bufferCapacity: Capacity));
                    var opener = Own(new RpcBuffer(channel));
                    var response = opener.RemoteRequest(new byte[] { 1 }, 2000);
                    next = response.Success && first.IsChannelOwner ? "owner's reply " + response.Data[0] : "no owner's reply";
                }
                catch (Exception ex)
                {
                    next = "threw " + ex.GetType().Name;
                }
                outcomes.Add($"{value}: threw {threw}, next {next}");
            }

            Assert.AreEqual(
                "-1: threw ArgumentOutOfRangeException for options, next owner's reply 2; 3: threw ArgumentOutOfRangeException for options, next owner's reply 2; " +
                "7: threw ArgumentOutOfRangeException for options, next owner's reply 2",
                string.Join("; ", outcomes));
        }

        [TestMethod]
        public void ErrorWithDetail_DoesNotPassThroughASubclassSendMessage()
        {
            var outcomes = new List<string>();
            foreach (var detail in new[] { RpcErrorDetail.Message, RpcErrorDetail.None })
            {
                var channel = name + "-" + detail;
                var owner = Own(new SendMessageErrorCounter(channel, (msgId, payload) =>
                {
                    throw new InvalidOperationException("boom");
                }, Detail(detail)));
                var opener = Own(new RpcBuffer(channel));

                var response = opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);
                outcomes.Add($"{detail}: the override saw {owner.Errors} errors, errors sent {owner.Statistics.ErrorsSent}; the caller: {DescribeError(response)}");
            }

            Assert.AreEqual(
                $"Message: the override saw 0 errors, errors sent 1; the caller: RemoteError, success False, data null, error \"{Boom}\"\n" +
                "None: the override saw 1 errors, errors sent 1; the caller: RemoteError, success False, data null, error null",
                string.Join("\n", outcomes));
        }

        static string DescribeError(RpcResponse response)
        {
            return $"{Describe(response)}, error {(response.ErrorMessage == null ? "null" : "\"" + response.ErrorMessage + "\"")}";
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

        static string Describe(RpcResponse response)
        {
            return $"{response.Status}, success {response.Success}, data {(response.Data == null ? "null" : BitConverter.ToString(response.Data))}";
        }

        T Own<T>(T item) where T : IDisposable
        {
            owned.Add(item);
            return item;
        }

        /// <summary>
        /// Overrides SendMessage, and counts the errors that pass through it.
        /// </summary>
        class SendMessageErrorCounter : RpcBuffer
        {
            int errors;

            public SendMessageErrorCounter(string name, Func<ulong, byte[], byte[]> handler, RpcBufferOptions options)
                : base(name, handler, options)
            {
            }

            public int Errors { get { return Volatile.Read(ref errors); } }

#pragma warning disable CS0618, CS0672 // RpcRequest and the members that take it are obsolete, and tested until 3.0 removes them
            protected override Task<RpcResponse> SendMessage(MessageType msgType, RpcRequest request, byte[] payload, ulong responseMsgId = 0, int timeout = 30000, CancellationToken cancellationToken = default(CancellationToken))
            {
                if (msgType == MessageType.ErrorInRpc)
                {
                    Interlocked.Increment(ref errors);
                }
                return base.SendMessage(msgType, request, payload, responseMsgId, timeout, cancellationToken);
            }
#pragma warning restore CS0618, CS0672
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

            // Whether a send is under way, past its first look at whether the channel is open: it has the send lock
            public bool IsSending
            {
                get
                {
                    var sendLock = typeof(RpcBuffer).GetField("lock_sendQ", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(this);
                    if (!Monitor.TryEnter(sendLock))
                    {
                        return true;
                    }
                    Monitor.Exit(sendLock);
                    return false;
                }
            }

#pragma warning disable CS0618, CS0672 // RpcRequest and the members that take it are obsolete, and tested until 3.0 removes them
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
#pragma warning restore CS0618, CS0672
        }

        /// <summary>
        /// Overrides SendMessage, and keeps the task of each request it sends.
        /// </summary>
        class RequestProbe : RpcBuffer
        {
            public RequestProbe(string name, int bufferCapacity)
                : base(name, bufferCapacity: bufferCapacity)
            {
            }

            public List<Task<RpcResponse>> Ready { get; } = new List<Task<RpcResponse>>();

#pragma warning disable CS0618, CS0672 // RpcRequest and the members that take it are obsolete, and tested until 3.0 removes them
            protected override Task<RpcResponse> SendMessage(MessageType msgType, RpcRequest request, byte[] payload, ulong responseMsgId = 0, int timeout = 30000, CancellationToken cancellationToken = default(CancellationToken))
            {
                Ready.Add(request.ResponseReady.Task);
                return base.SendMessage(msgType, request, payload, responseMsgId, timeout, cancellationToken);
            }
#pragma warning restore CS0618, CS0672
        }
    }
}
#endif

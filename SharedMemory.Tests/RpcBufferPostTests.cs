// SharedMemory (File: SharedMemoryTests\RpcBufferPostTests.cs)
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
    /// <see cref="RpcBuffer.Post"/>: a message for the other end's handler that wants no reply.
    /// Several tests stand in for the peer at the ring level: the owner of channel "x" reads "x_Owner_SharedMemory_MMF" and
    /// writes "x_Opener_SharedMemory_MMF".
    /// </summary>
    [TestClass]
    public class RpcBufferPostTests
    {
        const ulong TopBit = 0x8000000000000000;

        string name;
        readonly List<IDisposable> owned = new List<IDisposable>();

        [TestInitialize]
        public void Initialise()
        {
            name = "RpcPostTest" + Guid.NewGuid().ToString();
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
        public void Post_RunsTheHandler_AndKeepsNothing()
        {
            var outcomes = new List<string>();
            var expected = new List<string>();
            foreach (var shape in new[] { "action", "async action", "function", "async function" })
            {
                var channel = name + "-" + shape.Replace(' ', '-');
                var options = new RpcBufferOptions { BufferCapacity = Capacity };
                byte[] received = null;
                RpcBuffer owner;
                switch (shape)
                {
                    case "action":
                        owner = Own(new RpcBuffer(channel, (Action<ulong, byte[]>)((id, payload) => Volatile.Write(ref received, payload)), options));
                        break;
                    case "async action":
                        owner = Own(new RpcBuffer(channel, (Func<ulong, byte[], Task>)(async (id, payload) => { await Task.Yield(); Volatile.Write(ref received, payload); }), options));
                        break;
                    case "function":
                        owner = Own(new RpcBuffer(channel, (Func<ulong, byte[], byte[]>)((id, payload) => { Volatile.Write(ref received, payload); return payload; }), options));
                        break;
                    default:
                        owner = Own(new RpcBuffer(channel, (Func<ulong, byte[], Task<byte[]>>)(async (id, payload) => { await Task.Yield(); Volatile.Write(ref received, payload); return payload; }), options));
                        break;
                }
                var opener = Own(new RpcBuffer(channel));

                // Three packets
                var message = Pattern(2 * PacketPayload + 5, 3);
                var posted = opener.Post(message);
                var handled = WaitUntil(() => Volatile.Read(ref received) != null, 5000);

                outcomes.Add($"{shape}: posted {posted}, handled {handled}, intact {received != null && received.SequenceEqual(message)}; " +
                    $"pending {opener.Statistics.PendingRequests}, posts sent {opener.Statistics.PostsSent}, requests sent {opener.Statistics.RequestsSent}; " +
                    $"posts received {owner.Statistics.PostsReceived}, requests received {owner.Statistics.RequestsReceived}");
                expected.Add($"{shape}: posted True, handled True, intact True; pending 0, posts sent 1, requests sent 1; posts received 1, requests received 1");
            }

            Assert.AreEqual(string.Join("\n", expected), string.Join("\n", outcomes));
        }

        [TestMethod]
        public void Post_PacketHasA36ByteHeaderAndTheHint()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            var posted = owner.Post(Encoding.ASCII.GetBytes("hi"));
            var packet = ReadPacketBytes(fromOwner, 3000);
            var id = BitConverter.ToUInt64(packet, 8);

            Assert.AreEqual(
                "posted True: 24 01 00 00 02 00 00 00 <MsgId> 00 00 00 00 00 00 00 00 00 00 00 00 02 00 00 00 01 00 00 00 68 69; " +
                "the id's top bit set True; bytes written 2, packet overhead 32",
                $"posted {posted}: {Hex(packet)}; the id's top bit set {(id & TopBit) != 0}; " +
                $"bytes written {owner.Statistics.BytesWritten}, packet overhead {owner.Statistics.ProtocolOverheadPerPacket}");
        }

        [TestMethod]
        public void Post_OfSeveralPackets_HasTheHintInEach()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            // Two full packets, of the node's size less 36, and a byte
            int room = Capacity - 36;
            var message = Pattern(2 * room + 1, 5);
            var posted = owner.Post(message);

            var shapes = new List<string>();
            var ids = new HashSet<ulong>();
            var joined = new List<byte>();
            for (int i = 0; i < 3; i++)
            {
                var packet = ReadPacketBytes(fromOwner, 3000);
                shapes.Add($"header {packet[0]}, hints {BitConverter.ToInt32(packet, 32)}, offset {BitConverter.ToInt32(packet, 24)}, length {BitConverter.ToInt32(packet, 28)}");
                ids.Add(BitConverter.ToUInt64(packet, 8));
                joined.AddRange(packet.Skip(36));
            }

            Assert.AreEqual(
                $"posted True; header 36, hints 1, offset 0, length {room}; header 36, hints 1, offset {room}, length {room}; header 36, hints 1, offset {2 * room}, length 1; " +
                $"one id True, intact True; packets written 3, bytes written {message.Length}, the largest {room}",
                $"posted {posted}; {string.Join("; ", shapes)}; one id {ids.Count == 1}, intact {joined.SequenceEqual(message)}; " +
                $"packets written {owner.Statistics.PacketsWritten}, bytes written {owner.Statistics.BytesWritten}, the largest {owner.Statistics.WritingMaxPacketSize}");
        }

        [TestMethod]
        public void Post_ReceiverWritesNoReply()
        {
            int handled = 0;
            var owner = Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((id, payload) =>
            {
                Interlocked.Increment(ref handled);
                if (payload[0] == 0xEE)
                {
                    throw new InvalidOperationException("boom");
                }
                return new byte[] { 7 };
            }), new RpcBufferOptions { BufferCapacity = Capacity, ErrorDetail = RpcErrorDetail.Message }));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            // One post whose handler returns a result, and one whose handler throws
            WritePacket(toOwner, PostPacket(TopBit | 1, 1, new byte[] { 1 }));
            WritePacket(toOwner, PostPacket(TopBit | 2, 1, new byte[] { 0xEE }));
            var both = WaitUntil(() => Volatile.Read(ref handled) == 2, 5000);

            PacketHeader reply;
            var answered = TryReadPacket(fromOwner, 300, out reply);
            Assert.AreEqual(
                "both handled True, answered False; posts received 2, requests received 2, responses sent 0, errors sent 0",
                $"both handled {both}, answered {answered}; posts received {owner.Statistics.PostsReceived}, requests received {owner.Statistics.RequestsReceived}, " +
                $"responses sent {owner.Statistics.ResponsesSent}, errors sent {owner.Statistics.ErrorsSent}");
        }

        [TestMethod]
        public void Post_ReceiverWritesNoReply_WhateverItsOptions()
        {
            var answered = new List<string>();
            foreach (var dispatch in new[] { RpcDispatch.Concurrent, RpcDispatch.Ordered })
            {
                foreach (var detail in new[] { RpcErrorDetail.None, RpcErrorDetail.Message, RpcErrorDetail.Full })
                {
                    var channel = $"{name}-{dispatch}-{detail}";
                    Own(new RpcBuffer(channel, (Func<ulong, byte[], byte[]>)((id, payload) =>
                    {
                        if (payload[0] == 0xEE)
                        {
                            throw new InvalidOperationException("boom");
                        }
                        return payload;
                    }), new RpcBufferOptions { BufferCapacity = Capacity, Dispatch = dispatch, ErrorDetail = detail }));
                    var toOwner = Own(new CircularBuffer(channel + "_Owner_SharedMemory_MMF"));
                    var fromOwner = Own(new CircularBuffer(channel + "_Opener_SharedMemory_MMF"));

                    // A post whose handler throws, one whose handler returns a result, and a request, whose reply is the only one
                    WritePacket(toOwner, PostPacket(TopBit | 1, 1, new byte[] { 0xEE }));
                    WritePacket(toOwner, PostPacket(TopBit | 2, 1, new byte[] { 1 }));
                    WritePacket(toOwner, Packet(MessageType.RpcRequest, 3, 0, new byte[] { 2 }, 1, 1));
                    PacketHeader reply;
                    var ids = new List<ulong>();
                    while (TryReadPacket(fromOwner, ids.Count == 0 ? 5000 : 200, out reply))
                    {
                        ids.Add(reply.ResponseId);
                    }
                    answered.Add($"{dispatch}, {detail}: {string.Join(", ", ids)}");
                }
            }

            Assert.AreEqual(
                "Concurrent, None: 3; Concurrent, Message: 3; Concurrent, Full: 3; Ordered, None: 3; Ordered, Message: 3; Ordered, Full: 3",
                string.Join("; ", answered));
        }

        [TestMethod]
        public void Post_ReplyFromAnOlderPeer_IsIgnoredAndCounted()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            // SharedMemory 2.4.0 takes a post for an ordinary request and answers it: here with a response of one packet, with
            // one of three, and with an error
            var outcomes = new List<string>();
            foreach (var reply in new[] { "one packet", "three packets", "an error" })
            {
                owner.Statistics.Reset();
                owner.Post(new byte[] { 1 });
                var id = BitConverter.ToUInt64(ReadPacketBytes(fromOwner, 3000), 8);
                var payload = reply == "one packet" ? new byte[] { 2 } : reply == "an error" ? new byte[0] : Pattern(2 * PacketPayload + 1, 9);
                int packets = reply == "three packets" ? 3 : 1;
                for (int p = 1; p <= packets; p++)
                {
                    WritePacket(toOwner, Packet(reply == "an error" ? MessageType.ErrorInRpc : MessageType.RpcResponse, 91, id, payload, p, packets));
                }

                // A reply to nothing at all, which is counted as it always was, shows that the read thread is past the rest
                WritePacket(toOwner, Packet(MessageType.RpcResponse, 92, 12345, new byte[] { 1 }, 1, 1));
                WaitUntil(() => owner.Statistics.DiscardedResponses >= 1, 5000);
                outcomes.Add($"{reply}: ignored {owner.Statistics.IgnoredReplies}, discarded {owner.Statistics.DiscardedResponses}, last discarded {owner.Statistics.LastDiscardedResponseId}");
            }

            Assert.AreEqual(
                "one packet: ignored 1, discarded 1, last discarded 12345\n" +
                "three packets: ignored 1, discarded 1, last discarded 12345\n" +
                "an error: ignored 1, discarded 1, last discarded 12345",
                string.Join("\n", outcomes));
        }

        [TestMethod]
        public void Post_FullRing_ReturnsFalseWithinItsTimeout()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));
            Fill(fromOwner);

            var watch = Stopwatch.StartNew();
            var waited = owner.Post(new byte[] { 1 }, 300);
            var waitedMs = watch.ElapsedMilliseconds;
            var timeouts = owner.Statistics.Timeouts;
            watch.Restart();
            var atOnce = owner.Post(new byte[] { 1 }, 0);
            var atOnceMs = watch.ElapsedMilliseconds;

            Assert.AreEqual(
                "300 ms: posted False, waited True, timeouts 1; 0: posted False, at once True, timeouts 2; posts sent 0, requests sent 0, packets written 0",
                $"300 ms: posted {waited}, waited {waitedMs >= 250 && waitedMs < 3000}, timeouts {timeouts}; " +
                $"0: posted {atOnce}, at once {atOnceMs < 200}, timeouts {owner.Statistics.Timeouts}; " +
                $"posts sent {owner.Statistics.PostsSent}, requests sent {owner.Statistics.RequestsSent}, packets written {owner.Statistics.PacketsWritten}",
                $"took {waitedMs} ms and {atOnceMs} ms");
        }

        [TestMethod]
        public void Post_WithATimeoutOf0_DoesNotWaitForAnotherSend()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            // With room, a timeout of 0 sends
            var withRoom = owner.Post(new byte[] { 1 }, 0);
            Fill(fromOwner);

            // Another send holds the channel while it waits for room
            var before = LastWriteStarted(owner);
            var sending = Task.Factory.StartNew(() => owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 2000), TaskCreationOptions.LongRunning);
            WaitUntil(() => HasTriedToWrite(owner, before), 1500);
            var watch = Stopwatch.StartNew();
            var posted = owner.Post(new byte[] { 1 }, 0);
            var took = watch.ElapsedMilliseconds;
            var stillSending = !sending.IsCompleted;
            sending.Wait(5000);

            Assert.AreEqual(
                "with room: posted True; while another send waits: posted False, at once True, the other still waiting True",
                $"with room: posted {withRoom}; while another send waits: posted {posted}, at once {took < 500}, the other still waiting {stillSending}",
                $"took {took} ms");
        }

        [TestMethod]
        public void Post_SharesItsTimeoutBetweenTheWaitsForAnotherSendAndForRoom()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));
            Fill(fromOwner);

            // Another send holds the channel for 2.5 s. One post's time ends meanwhile. The next has the channel for the end of
            // its time, and there is no room: were each wait given the whole timeout, it would take about 4.5 s
            var sending = Task.Factory.StartNew(() => owner.Post(new byte[] { 1 }, 2500), TaskCreationOptions.LongRunning);
            var holds = WaitUntil(() => HasTriedToWrite(owner), 1000);
            var first = LastWriteStarted(owner);
            var outcomes = new List<string>();
            var times = new List<long>();
            foreach (var timeout in new[] { 400, 2500 })
            {
                var watch = Stopwatch.StartNew();
                var posted = owner.Post(new byte[] { 1 }, timeout);
                times.Add(watch.ElapsedMilliseconds);
                outcomes.Add($"posted {posted}, had the channel {HasTriedToWrite(owner, first)}, the other still sending {!sending.IsCompleted}, within its timeout {times.Last() >= timeout - 50 && times.Last() < timeout + 1000}");
            }

            Assert.AreEqual(
                "another send waits True; posted False, had the channel False, the other still sending True, within its timeout True; " +
                "posted False, had the channel True, the other still sending False, within its timeout True",
                $"another send waits {holds}; {string.Join("; ", outcomes)}",
                $"took {string.Join(" and ", times)} ms");
        }

        [TestMethod]
        public void Post_WaitsForRoom()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));
            Fill(fromOwner);

            var outcomes = new List<string>();
            foreach (var timeout in new[] { 10000, Timeout.Infinite })
            {
                var posting = Task.Run(() => owner.Post(new byte[] { 1 }, timeout));
                var early = posting.Wait(200);

                // One node is read, and the post takes it
                fromOwner.Read(new byte[Capacity], 0, 1000);
                var done = posting.Wait(5000);
                outcomes.Add($"{timeout}: before there was room {early}, then {done && posting.Result}");
            }

            Assert.AreEqual("10000: before there was room False, then True; -1: before there was room False, then True", string.Join("; ", outcomes));
        }

        [TestMethod]
        public void Post_TimeoutBelowInfinite_Throws()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));

            var e = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => owner.Post(new byte[] { 1 }, -2));

            Assert.AreEqual("timeoutMs, packets written 0", $"{e.ParamName}, packets written {owner.Statistics.PacketsWritten}");
        }

        [TestMethod]
        public void Post_Disposed_Throws()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            owner.Dispose();

            Assert.ThrowsExactly<ObjectDisposedException>(() => owner.Post(new byte[] { 1 }));
        }

        [TestMethod]
        public void Post_ClosedChannel_Throws()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var opener = Own(new RpcBuffer(name));
            owner.Dispose();

            Assert.ThrowsExactly<InvalidOperationException>(() => opener.Post(new byte[] { 1 }));
        }

        [TestMethod]
        public void Post_DisposedWhileItWaitsForRoom_ReturnsFalse()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));
            Fill(fromOwner);

            var posting = Task.Run(() => owner.Post(new byte[] { 1 }, 20000));
            var early = posting.Wait(300);
            owner.Dispose();
            var ended = posting.Wait(5000);

            Assert.AreEqual(
                "before Dispose False; ended True, posted False, timeouts 0",
                $"before Dispose {early}; ended {ended}, posted {ended && posting.Result}, timeouts {owner.Statistics.Timeouts}");
        }

        [TestMethod]
        public void Post_ChannelClosedWhileItWaitsForRoom_ReturnsFalse()
        {
            // Rings that the test owns, so that nobody reads what the opener writes
            using (RpcBufferLifetimeTests.HoldOwnerRole(name + "SharedMemory_OwnerMutex"))
            using (var toOpener = new CircularBuffer(name + "_Opener_SharedMemory_MMF", 10, Capacity))
            using (var fromOpener = new CircularBuffer(name + "_Owner_SharedMemory_MMF", 10, Capacity))
            using (var opener = new RpcBuffer(name))
            {
                Fill(fromOpener);
                var posting = Task.Factory.StartNew(() => opener.Post(new byte[] { 1 }, 20000), TaskCreationOptions.LongRunning);
                var waiting = WaitUntil(() => HasTriedToWrite(opener), 5000) && !posting.IsCompleted;
                fromOpener.Dispose();
                toOpener.Dispose();
                var ended = posting.Wait(5000);

                Assert.AreEqual(
                    "waiting True; ended True, posted False, timeouts 0",
                    $"waiting {waiting}; ended {ended}, posted {ended && posting.Result}, timeouts {opener.Statistics.Timeouts}");
            }
        }

        [TestMethod]
        public void Post_BindsWithNullDefaultAndACollectionExpression()
        {
            var received = new List<string>();
            Own(new RpcBuffer(name, (Action<ulong, byte[]>)((id, payload) =>
            {
                lock (received)
                {
                    received.Add(payload == null ? "null" : BitConverter.ToString(payload));
                }
            }), new RpcBufferOptions { BufferCapacity = Capacity, Dispatch = RpcDispatch.Ordered }));
            var opener = Own(new RpcBuffer(name));

            var posted = new List<bool>
            {
                opener.Post(),
                opener.Post(null),
                opener.Post(default),
                opener.Post(new byte[0]),
                opener.Post(new byte[] { 1 }),
                opener.Post(timeoutMs: 1000),
                opener.Post(null, 1000),
#if NET
                opener.Post([1, 2]),
                opener.Post([]),
#endif
            };
            var expected = new List<string>
            {
                "null", "null", "null", "null", "01", "null", "null",
#if NET
                "01-02", "null",
#endif
            };
            WaitUntil(() => { lock (received) { return received.Count >= expected.Count; } }, 5000);

            Assert.IsTrue(posted.All(p => p), "each was posted");
            Assert.AreEqual(string.Join(", ", expected), string.Join(", ", received));
        }

        [TestMethod]
        public void Post_Ordered_KeepsItsPlaceAmongRequests()
        {
            const int count = 120;
            var handled = new List<int>();
            Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((id, payload) =>
            {
                int i = BitConverter.ToInt32(payload, 0);
                if (i % 20 == 0)
                {
                    Thread.Sleep(3);
                }
                lock (handled)
                {
                    handled.Add(i);
                }
                return payload;
            }), new RpcBufferOptions { BufferCapacity = Capacity, Dispatch = RpcDispatch.Ordered }));
            var opener = Own(new RpcBuffer(name));

            // Two posts, then a request, over and over
            var calls = new List<Task<RpcResponse>>();
            int posts = 0;
            for (int i = 0; i < count; i++)
            {
                var payload = BitConverter.GetBytes(i);
                if (i % 3 == 2)
                {
                    calls.Add(opener.RemoteRequestAsync(payload, timeoutMs: 30000));
                }
                else if (opener.Post(payload))
                {
                    posts++;
                }
            }
            Task.WaitAll(calls.ToArray());

            Assert.AreEqual(
                "posted 80, answered 40, handled in order True; ignored replies 0, discarded responses 0",
                $"posted {posts}, answered {calls.Count(c => c.Result.Success)}, handled in order {handled.SequenceEqual(Enumerable.Range(0, count))}; " +
                $"ignored replies {opener.Statistics.IgnoredReplies}, discarded responses {opener.Statistics.DiscardedResponses}");
        }

        [TestMethod]
        public void PostAndRequestIds_NeverCollide()
        {
            const int each = 10000;
            var ids = new List<KeyValuePair<bool, ulong>>(); // whether it was posted, and its id
            Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((id, payload) =>
            {
                lock (ids)
                {
                    ids.Add(new KeyValuePair<bool, ulong>(payload[0] == 1, id));
                }
                return null;
            }), new RpcBufferOptions { BufferCapacity = Capacity, BufferNodeCount = 64, Dispatch = RpcDispatch.Ordered }));
            var opener = Own(new RpcBuffer(name));

            // From four threads at once
            int sent = 0;
            Parallel.For(0, 4, new ParallelOptions { MaxDegreeOfParallelism = 4 }, _ =>
            {
                var calls = new List<Task<RpcResponse>>();
                for (int i = 0; i < each / 4; i++)
                {
                    calls.Add(opener.RemoteRequestAsync(new byte[] { 0 }, timeoutMs: 60000));
                    if (opener.Post(new byte[] { 1 }, 60000))
                    {
                        Interlocked.Increment(ref sent);
                    }
                }
                Interlocked.Add(ref sent, calls.Count(c => c.Result.Success));
            });
            WaitUntil(() => { lock (ids) { return ids.Count >= 2 * each; } }, 30000);

            Assert.AreEqual(
                $"sent {2 * each}, distinct ids {2 * each}; posts {each}, all with the top bit True; requests {each}, any with the top bit False",
                $"sent {sent}, distinct ids {ids.Select(i => i.Value).Distinct().Count()}; " +
                $"posts {ids.Count(i => i.Key)}, all with the top bit {ids.Where(i => i.Key).All(i => (i.Value & TopBit) != 0)}; " +
                $"requests {ids.Count(i => !i.Key)}, any with the top bit {ids.Any(i => !i.Key && (i.Value & TopBit) != 0)}");
        }

        [TestMethod]
        public void Post_DoesNotPassThroughASubclassSendMessage()
        {
            var owner = Own(new SendMessageCounter(name));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            owner.Post(new byte[] { 1 });
            var afterPost = owner.Calls;
            owner.RemoteRequest(new byte[] { 1 }, timeoutMs: 0);

            Assert.AreEqual("the override's calls: after a post 0, after a request 1", $"the override's calls: after a post {afterPost}, after a request {owner.Calls}");
        }

        [TestMethod]
        public void UnknownHintBit_IsIgnored()
        {
            Own(new RpcBuffer(name, (msgId, payload) => new byte[] { 7 }, bufferCapacity: Capacity));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            // Every hint bit but the one that is known: an ordinary request. Every bit: a post
            WritePacket(toOwner, PostPacket(5, ~1, new byte[] { 1 }));
            var request = ReadPacketBytes(fromOwner, 3000);
            WritePacket(toOwner, PostPacket(6, -1, new byte[] { 1 }));
            PacketHeader more;
            var answered = TryReadPacket(fromOwner, 300, out more);

            Assert.AreEqual(
                "20 02 00 00 01 00 00 00 <MsgId> 05 00 00 00 00 00 00 00 00 00 00 00 01 00 00 00 07; with every bit, answered False",
                $"{Hex(request)}; with every bit, answered {answered}");
        }

        [TestMethod]
        public void HeaderShorterThan36Bytes_HasNoHints()
        {
            Own(new RpcBuffer(name, (msgId, payload) => payload, bufferCapacity: Capacity));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            // Headers of 32 and 34 bytes, each followed by a payload whose first bytes would read as the hint
            var outcomes = new List<string>();
            foreach (var extra in new[] { 0, 2 })
            {
                var payload = new byte[] { 1, 0, 0, 0 };
                WritePacket(toOwner, Packet(new PacketHeader
                {
                    HeaderLength = HeaderSize + extra,
                    Type = MessageType.RpcRequest,
                    PayloadSize = payload.Length,
                    MsgId = 7,
                    PacketLength = payload.Length,
                }, (extra == 0 ? new byte[0] : new byte[] { 1, 0 }).Concat(payload).ToArray()));
                var reply = ReadPacketBytes(fromOwner, 3000);
                outcomes.Add($"{HeaderSize + extra}: answered {BitConverter.ToString(reply.Skip(32).ToArray())}");
            }

            Assert.AreEqual("32: answered 01-00-00-00; 34: answered 01-00-00-00", string.Join("; ", outcomes));
        }

        [TestMethod]
        public void HeaderLongerThan36Bytes_HasTheHint()
        {
            var handled = new List<string>();
            Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((msgId, payload) =>
            {
                lock (handled)
                {
                    handled.Add($"{msgId}: {BitConverter.ToString(payload)}");
                }
                return payload;
            }), new RpcBufferOptions { BufferCapacity = Capacity, Dispatch = RpcDispatch.Ordered }));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            // Headers of 40 bytes, as a later version might send, with the hint and without it
            foreach (var hint in new byte[] { 1, 0 })
            {
                WritePacket(toOwner, Packet(new PacketHeader
                {
                    HeaderLength = 40,
                    Type = MessageType.RpcRequest,
                    PayloadSize = 2,
                    MsgId = 7UL + hint,
                    PacketLength = 2,
                }, new byte[] { hint, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF, 5, 6 }));
            }
            PacketHeader reply, more;
            TryReadPacket(fromOwner, 3000, out reply);

            Assert.AreEqual(
                "handled 8: 05-06, 7: 05-06; answered 7, and nothing more True",
                $"handled {string.Join(", ", handled)}; answered {reply.ResponseId}, and nothing more {!TryReadPacket(fromOwner, 300, out more)}");
        }

        [TestMethod]
        public void HintOfTheFirstPacket_IsTheMessages()
        {
            var handled = new List<string>();
            Own(new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((msgId, payload) =>
            {
                lock (handled)
                {
                    handled.Add($"{msgId}: {BitConverter.ToString(payload)}");
                }
                return payload;
            }), new RpcBufferOptions { BufferCapacity = Capacity, Dispatch = RpcDispatch.Ordered }));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            // Two packets each: the hint in the first only, and in the second only
            foreach (var first in new byte[] { 1, 0 })
            {
                for (int packet = 0; packet < 2; packet++)
                {
                    WritePacket(toOwner, Packet(new PacketHeader
                    {
                        HeaderLength = 36,
                        Type = MessageType.RpcRequest,
                        PayloadSize = 2,
                        MsgId = 7UL + first,
                        PayloadOffset = packet,
                        PacketLength = 1,
                    }, new byte[] { (byte)(packet == 0 ? first : 1 - first), 0, 0, 0, (byte)(5 + packet) }));
                }
            }
            PacketHeader reply, more;
            TryReadPacket(fromOwner, 3000, out reply);

            Assert.AreEqual(
                "handled 8: 05-06, 7: 05-06; answered 7, and nothing more True",
                $"handled {string.Join(", ", handled)}; answered {reply.ResponseId}, and nothing more {!TryReadPacket(fromOwner, 300, out more)}");
        }

        [TestMethod]
        public void HintOnAResponse_IsIgnored()
        {
            var owner = Own(new RpcBuffer(name, bufferCapacity: Capacity));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            var pending = owner.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 5000);
            var id = BitConverter.ToUInt64(ReadPacketBytes(fromOwner, 3000), 8);
            WritePacket(toOwner, Packet(new PacketHeader
            {
                HeaderLength = 36,
                Type = MessageType.RpcResponse,
                PayloadSize = 1,
                MsgId = 8,
                ResponseId = id,
                PacketLength = 1,
            }, new byte[] { 1, 0, 0, 0, 5 }));

            Assert.AreEqual("Ok, data 05", $"{pending.Result.Status}, data {BitConverter.ToString(pending.Result.Data ?? new byte[0])}");
        }

        [TestMethod]
        public void PostWithAFlag_GetsNotUnderstood()
        {
            int handled = 0;
            Own(new RpcBuffer(name, (msgId, payload) => { Interlocked.Increment(ref handled); }, bufferCapacity: Capacity));
            var toOwner = Own(new CircularBuffer(name + "_Owner_SharedMemory_MMF"));
            var fromOwner = Own(new CircularBuffer(name + "_Opener_SharedMemory_MMF"));

            WritePacket(toOwner, WithFlags(PostPacket(5, 1, new byte[] { 1 }), 0x8000));
            var reply = ReadPacketBytes(fromOwner, 3000);

            Assert.AreEqual(
                "20 03 01 00 00 00 00 00 <MsgId> 05 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00; handled 0",
                $"{Hex(reply)}; handled {handled}");
        }

        /// <summary>
        /// A packet's bytes in hex, with the eight bytes of its own id shown as &lt;MsgId&gt;.
        /// </summary>
        static string Hex(byte[] packet)
        {
            var parts = packet.Select(b => b.ToString("X2")).ToList();
            if (parts.Count >= 16)
            {
                parts.RemoveRange(8, 8);
                parts.Insert(8, "<MsgId>");
            }
            return string.Join(" ", parts);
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

        T Own<T>(T item) where T : IDisposable
        {
            owned.Add(item);
            return item;
        }

        /// <summary>
        /// Overrides SendMessage, and counts its calls.
        /// </summary>
        class SendMessageCounter : RpcBuffer
        {
            int calls;

            public SendMessageCounter(string name)
                : base(name, bufferCapacity: Capacity)
            {
            }

            public int Calls { get { return Volatile.Read(ref calls); } }

#pragma warning disable CS0618, CS0672 // RpcRequest and the members that take it are obsolete, and tested until 3.0 removes them
            protected override Task<RpcResponse> SendMessage(MessageType msgType, RpcRequest request, byte[] payload, ulong responseMsgId = 0, int timeout = 30000, CancellationToken cancellationToken = default(CancellationToken))
            {
                Interlocked.Increment(ref calls);
                return base.SendMessage(msgType, request, payload, responseMsgId, timeout, cancellationToken);
            }
#pragma warning restore CS0618, CS0672
        }
    }
}
#endif

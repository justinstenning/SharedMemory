#if HAS_RPC_BUFFER
using System;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// RPC packets built and read by hand, for the tests that stand in for a peer at the ring level. The packet format lives
    /// here alone, so that the tests that use it need no change when it does.
    /// </summary>
    internal static class RpcPackets
    {
        /// <summary>
        /// The node size of the channels these tests make, and so the most a packet can take.
        /// </summary>
        public const int Capacity = 256;

        public const int HeaderSize = 32;

        /// <summary>
        /// The payload bytes in each packet of a message but its last.
        /// </summary>
        public const int PacketPayload = Capacity - HeaderSize;

        /// <summary>
        /// Packet number <paramref name="packet"/>, counting from 1, of a message that an RpcBuffer on these channels sends in
        /// <paramref name="totalPackets"/> packets: its bytes start at (packet - 1) × PacketPayload in the payload, and are
        /// PacketPayload long, or what is left of the payload.
        /// </summary>
        public static byte[] Packet(MessageType type, ulong msgId, ulong responseId, byte[] payload, int packet, int totalPackets)
        {
            int offset = (packet - 1) * PacketPayload;
            int length = Math.Min(PacketPayload, payload.Length - offset);
            var bytes = new byte[length];
            Buffer.BlockCopy(payload, offset, bytes, 0, length);
            return Packet(new PacketHeader
            {
                HeaderLength = HeaderSize,
                Type = type,
                PayloadSize = payload.Length,
                MsgId = msgId,
                ResponseId = responseId,
                PayloadOffset = offset,
                PacketLength = length,
            }, bytes);
        }

        /// <summary>
        /// A packet with the header's fields as given, then <paramref name="afterHeader"/> from byte 32: any header bytes past
        /// byte 32, then the packet's part of the payload. The header as protocol 2 lays it out: HeaderLength at byte 0,
        /// MsgType at 1, Flags at 2, PayloadSize at 4, MsgId at 8, ResponseId at 16, PayloadOffset at 24, PacketLength at 28.
        /// Nothing is checked, so it builds packets that no RpcBuffer sends.
        /// </summary>
        public static byte[] Packet(PacketHeader header, byte[] afterHeader)
        {
            var bytes = new byte[HeaderSize + afterHeader.Length];
            bytes[0] = (byte)header.HeaderLength;
            bytes[1] = (byte)header.Type;
            BitConverter.GetBytes(header.Flags).CopyTo(bytes, 2);
            BitConverter.GetBytes(header.PayloadSize).CopyTo(bytes, 4);
            BitConverter.GetBytes(header.MsgId).CopyTo(bytes, 8);
            BitConverter.GetBytes(header.ResponseId).CopyTo(bytes, 16);
            BitConverter.GetBytes(header.PayloadOffset).CopyTo(bytes, 24);
            BitConverter.GetBytes(header.PacketLength).CopyTo(bytes, 28);
            Buffer.BlockCopy(afterHeader, 0, bytes, HeaderSize, afterHeader.Length);
            return bytes;
        }

        /// <summary>
        /// Changes the size of the whole message that a packet claims, leaving the rest of the packet as it is.
        /// </summary>
        public static void SetPayloadSize(byte[] packet, int payloadSize)
        {
            BitConverter.GetBytes(payloadSize).CopyTo(packet, 4);
        }

        /// <summary>
        /// Sets the flags in a packet's header, leaving the rest of the packet as it is, and returns the packet.
        /// </summary>
        public static byte[] WithFlags(byte[] packet, ushort flags)
        {
            BitConverter.GetBytes(flags).CopyTo(packet, 2);
            return packet;
        }

        public static void WritePacket(CircularBuffer ring, byte[] packet)
        {
            Assert.AreEqual(packet.Length, ring.Write(packet, 0, 1000), "the packet did not fit in the ring");
        }

        /// <summary>
        /// A packet's header. Packet and TotalPackets, counting from 1, are worked out from the offset and the sizes, as an
        /// RpcBuffer on these channels sends PacketPayload bytes in each packet but the last.
        /// </summary>
        public struct PacketHeader
        {
            public int HeaderLength;
            public MessageType Type;
            public ushort Flags;
            public int PayloadSize;
            public ulong MsgId;
            public ulong ResponseId;
            public int PayloadOffset;
            public int PacketLength;
            public int Packet;
            public int TotalPackets;
        }

        public static bool TryReadPacket(CircularBuffer ring, int timeoutMs, out PacketHeader header)
        {
            var bytes = new byte[Capacity];
            header = new PacketHeader();
            if (ring.Read(bytes, 0, timeoutMs) < HeaderSize)
            {
                return false;
            }
            header.HeaderLength = bytes[0];
            header.Type = (MessageType)bytes[1];
            header.Flags = BitConverter.ToUInt16(bytes, 2);
            header.PayloadSize = BitConverter.ToInt32(bytes, 4);
            header.MsgId = BitConverter.ToUInt64(bytes, 8);
            header.ResponseId = BitConverter.ToUInt64(bytes, 16);
            header.PayloadOffset = BitConverter.ToInt32(bytes, 24);
            header.PacketLength = BitConverter.ToInt32(bytes, 28);
            header.Packet = header.PayloadOffset / PacketPayload + 1;
            header.TotalPackets = header.PayloadSize == 0 ? 1 : (header.PayloadSize + PacketPayload - 1) / PacketPayload;
            return true;
        }

        /// <summary>
        /// The next packet in the ring, every byte that was written, or an empty array if none comes within the timeout.
        /// </summary>
        public static byte[] ReadPacketBytes(CircularBuffer ring, int timeoutMs)
        {
            var node = new byte[Capacity];
            int read = ring.Read(node, 0, timeoutMs);
            if (read < HeaderSize)
            {
                return new byte[0];
            }
            var packet = new byte[read];
            Buffer.BlockCopy(node, 0, packet, 0, read);
            return packet;
        }

        /// <summary>
        /// A request of one packet with a 36-byte header, whose last four bytes are <paramref name="hints"/>.
        /// </summary>
        public static byte[] PostPacket(ulong msgId, int hints, byte[] payload)
        {
            return Packet(new PacketHeader
            {
                HeaderLength = 36,
                Type = MessageType.RpcRequest,
                PayloadSize = payload.Length,
                MsgId = msgId,
                PacketLength = payload.Length,
            }, BitConverter.GetBytes(hints).Concat(payload).ToArray());
        }

        /// <summary>
        /// When the last packet that an RpcBuffer sent, or is waiting to send, was first tried.
        /// </summary>
        public static DateTime LastWriteStarted(RpcBuffer rpc)
        {
            var started = typeof(RpcStatistics).GetProperty("StartWaitWriteTimestamp", BindingFlags.Instance | BindingFlags.NonPublic);
            var last = (DateTime)started.GetValue(rpc.Statistics, null);
            // The clock can stand still for 16 ms on .NET Framework. Let it move, so that the next send shows another time
            WaitUntil(() => DateTime.UtcNow != last, 1000);
            return last;
        }

        /// <summary>
        /// Whether a send has come as far as a packet since <paramref name="before"/>. With the ring full, it has the send lock
        /// and is waiting for room, past every look at the channel but those of that wait.
        /// </summary>
        public static bool HasTriedToWrite(RpcBuffer rpc, DateTime before = default(DateTime))
        {
            return LastWriteStarted(rpc) != before;
        }

        /// <summary>
        /// Fills a ring, so that its writer finds no room, and returns how many nodes that took.
        /// </summary>
        public static int Fill(CircularBuffer ring)
        {
            var junk = new byte[Capacity];
            int count = 0;
            while (ring.Write(junk, 0, 0) > 0)
            {
                count++;
            }
            return count;
        }

        /// <summary>
        /// Looks at the condition every 10 ms until it holds or the time is up, and returns whether it held.
        /// </summary>
        public static bool WaitUntil(Func<bool> condition, int timeoutMs)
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

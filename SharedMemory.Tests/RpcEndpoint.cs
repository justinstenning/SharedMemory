#if HAS_RPC_BUFFER
using System;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// An RpcBuffer that answers every call with the payload, its own increment added to each byte, so that a caller can tell
    /// which end answered. Compiled into the tests and the RPC peer.
    /// </summary>
    public sealed class RpcEndpoint : RpcBuffer
    {
        public RpcEndpoint(string name, byte increment)
            : base(name, (Func<ulong, byte[], byte[]>)((id, payload) => Add(payload, increment)), bufferCapacity: 4096)
        {
        }

        /// <summary>
        /// The same through the constructor that takes options, given <paramref name="options"/> as they are, null included.
        /// </summary>
        public RpcEndpoint(string name, byte increment, RpcBufferOptions options)
            : base(name, (Func<ulong, byte[], byte[]>)((id, payload) => Add(payload, increment)), options)
        {
        }

        /// <summary>
        /// Options with the capacity of the endpoints made without options, 4096 bytes, and <paramref name="directory"/>.
        /// </summary>
        public static RpcBufferOptions InDirectory(string directory)
        {
            return new RpcBufferOptions { BufferCapacity = 4096, UnixDirectory = directory };
        }

        public static byte[] Add(byte[] payload, byte increment)
        {
            var answer = new byte[payload.Length];
            for (int i = 0; i < payload.Length; i++)
                answer[i] = (byte)(payload[i] + increment);
            return answer;
        }
    }
}
#endif

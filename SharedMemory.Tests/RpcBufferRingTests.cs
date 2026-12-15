#if HAS_RPC_BUFFER
using System;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// The rings of an <see cref="RpcBuffer"/>, which a subclass reaches through its protected members, take a claim as any
    /// <see cref="CircularBuffer"/> does, with the default options, and the channel's own traffic goes on around it.
    /// </summary>
    [TestClass]
    public class RpcBufferRingTests
    {
        sealed class Channel : RpcBuffer
        {
            public Channel(string name) : base(name) { }
            public Channel(string name, Func<ulong, byte[], byte[]> handler) : base(name, handler) { }
            public CircularBuffer Written { get { return WriteBuffer; } }
        }

        static void AssertSum(Channel owner, byte left, byte right)
        {
            RpcResponse response = owner.RemoteRequest(new[] { left, right });
            Assert.IsTrue(response.Success, "The request");
            Assert.AreEqual(left + right, BitConverter.ToInt32(response.Data, 0));
        }

        [TestMethod]
        public void Claim_OnAnRpcBuffersRing_WorksAndLeavesItsTrafficAlone()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = new Channel(name))
            using (var opener = new Channel(name, (id, payload) => BitConverter.GetBytes(payload[0] + payload[1])))
            {
                AssertSum(owner, 1, 2);

                // A claim on the ring the owner writes to. Aborted, it leaves an empty item, which the opener's reader skips
                CircularBuffer ring = owner.Written;
                CircularBufferWriteClaim claim;
                Assert.AreEqual(CircularBufferStatus.Ok, ring.TryClaimForWriting(out claim, TimeSpan.Zero));
                try
                {
                    Assert.AreEqual(ring.NodeBufferSize, claim.Capacity);
                    Marshal.WriteByte(claim.Pointer, 0xEE);
                    Marshal.WriteByte(claim.Pointer, claim.Capacity - 1, 0xEE);
                }
                finally
                {
                    claim.Dispose();
                }
                AssertSum(owner, 3, 4);

                // The same with a batch of every free node
                CircularBufferWriteBatch batch;
                Assert.AreEqual(CircularBufferStatus.Ok, ring.TryClaimBatchForWriting(ring.NodeCount - 1, out batch, TimeSpan.Zero));
                try
                {
                    Assert.IsTrue(batch.Count >= 1 && batch.Count <= ring.NodeCount - 1, "The batch's count, " + batch.Count);
                    Assert.AreEqual(ring.NodeBufferSize, batch.Capacity);
                }
                finally
                {
                    batch.Dispose();
                }
                AssertSum(owner, 5, 6);

                // The channel's rings wait when they are full, drop nothing and do not spin
                Assert.AreEqual(0L, ring.DroppedItemCount);
                Assert.AreEqual(0L, opener.Written.DroppedItemCount);
            }
        }
    }
}
#endif

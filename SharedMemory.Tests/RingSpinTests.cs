using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// <see cref="CircularBufferOptions.SpinCount"/>: a read or write that finds nothing to take looks again that many times
    /// before its first wait, and no more after it. The looks and waits are counted through the library's test hook, with the
    /// machine taken to have four processors unless a test says otherwise. Against every library build: the rows that use a
    /// Try call, a claim or a batch are not against the .NET Framework 3.5 build, which has none.
    /// </summary>
    [TestClass]
    public class RingSpinTests
    {
        const int NodeCount = 4;
        const int NodeSize = 32;
        // How soon a call returns that has nothing to wait for
        const int PromptLimit = 250;

        static CircularBufferOptions Spin(int count)
        {
            return new CircularBufferOptions { SpinCount = count };
        }

        // A read on an empty ring or a write on a full one, through one of the calls: whether it took a node
        static bool Call(CircularBuffer ring, string call, int timeout)
        {
            var buffer = new byte[ring.NodeBufferSize];
            switch (call)
            {
                case "Read":
                    return ring.Read(buffer, timeout: timeout) != 0;
                case "Write":
                    return ring.Write(new byte[] { 9 }, timeout: timeout) != 0;
#if !LIBRARY_NET35
                case "TryRead":
                {
                    int length;
                    return ring.TryRead(buffer, out length, TimeSpan.FromMilliseconds(timeout)) == CircularBufferStatus.Ok;
                }
                case "TryWrite":
                    return ring.TryWrite(new byte[] { 9 }, TimeSpan.FromMilliseconds(timeout)) == CircularBufferStatus.Ok;
                case "ReadClaim":
                {
                    CircularBufferReadClaim claim;
                    CircularBufferStatus status = ring.TryClaimForReading(out claim, TimeSpan.FromMilliseconds(timeout));
                    claim.Dispose();
                    return status == CircularBufferStatus.Ok;
                }
                case "WriteClaim":
                {
                    CircularBufferWriteClaim claim;
                    CircularBufferStatus status = ring.TryClaimForWriting(out claim, TimeSpan.FromMilliseconds(timeout));
                    claim.Dispose();
                    return status == CircularBufferStatus.Ok;
                }
                case "ReadBatch":
                {
                    CircularBufferReadBatch batch;
                    CircularBufferStatus status = ring.TryClaimBatchForReading(2, out batch, TimeSpan.FromMilliseconds(timeout));
                    batch.Dispose();
                    return status == CircularBufferStatus.Ok;
                }
                case "WriteBatch":
                {
                    CircularBufferWriteBatch batch;
                    CircularBufferStatus status = ring.TryClaimBatchForWriting(2, out batch, TimeSpan.FromMilliseconds(timeout));
                    batch.Dispose();
                    return status == CircularBufferStatus.Ok;
                }
#endif
                default:
                    throw new ArgumentException("Unknown call: " + call);
            }
        }

        // A ring on which the call finds nothing: empty for a read, full for a write
        static CircularBuffer RingFor(string call, string name, CircularBufferOptions options)
        {
            var ring = new CircularBuffer(name, NodeCount, NodeSize, options);
            if (call.Contains("Write"))
            {
                for (int i = 1; i < NodeCount; i++)
                    Assert.AreEqual(1, ring.Write(new[] { (byte)i }, timeout: 0), "Filling the ring");
            }
            return ring;
        }

        /// <summary>
        /// A read on an empty ring with a spin count of 50 looks 51 times before its first wait, and after it looks once
        /// before each wait.
        /// </summary>
        [TestMethod]
        [DataRow("Read")]
#if !LIBRARY_NET35
        [DataRow("TryRead")]
        [DataRow("ReadClaim")]
        [DataRow("ReadBatch")]
#endif
        public void Spin_LooksAgainSpinCountTimesThenWaits(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (CircularBuffer ring = RingFor(call, name, Spin(50)))
            using (var steps = new RingStepRecorder(name, processors: 4))
            {
                Assert.IsFalse(Call(ring, call, 100));

                CircularBuffer.RingStep[] recorded = steps.Steps;
                Assert.AreEqual(51, steps.LooksBeforeTheFirstWait, "Looks before the first wait");
                // The budget is the call's: once it has waited, each look is followed by a wait, or is the call's last
                CircularBuffer.RingStep[] after = recorded.SkipWhile(s => s != CircularBuffer.RingStep.Waiting).ToArray();
                Assert.IsTrue(after.Length >= 3, "The call should have waited more than once in 100 ms: " + after.Length + " steps");
                for (int i = 0; i < after.Length; i++)
                    Assert.AreEqual(i % 2 == 0 ? CircularBuffer.RingStep.Waiting : CircularBuffer.RingStep.FoundNothing, after[i], "Step " + i + " from the first wait on");
            }
        }

        /// <summary>
        /// Writes spin as reads do: a write on a full ring with a spin count of 50 looks 51 times before its first wait.
        /// </summary>
        [TestMethod]
        [DataRow("Write")]
#if !LIBRARY_NET35
        [DataRow("TryWrite")]
        [DataRow("WriteClaim")]
        [DataRow("WriteBatch")]
#endif
        public void Spin_WritersSpinToo(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (CircularBuffer ring = RingFor(call, name, Spin(50)))
            using (var steps = new RingStepRecorder(name, processors: 4))
            {
                Assert.IsFalse(Call(ring, call, 100));
                Assert.AreEqual(51, steps.LooksBeforeTheFirstWait, "Looks before the first wait");
            }
        }

        /// <summary>
        /// With a spin count of 0, set or by default, a call looks once and waits.
        /// </summary>
        [TestMethod]
        [DataRow("Read", true)]
        [DataRow("Read", false)]
        [DataRow("Write", true)]
        [DataRow("Write", false)]
        public void Spin_Zero_LooksOnceThenWaits(string call, bool withOptions)
        {
            string name = Guid.NewGuid().ToString();
            using (CircularBuffer ring = RingFor(call, name, withOptions ? Spin(0) : new CircularBufferOptions()))
            using (var steps = new RingStepRecorder(name, processors: 4))
            {
                Assert.IsFalse(Call(ring, call, 100));
                Assert.AreEqual(1, steps.LooksBeforeTheFirstWait, "Looks before the first wait");
                Assert.IsTrue(steps.Count(CircularBuffer.RingStep.Waiting) >= 2, "The call should have waited more than once in 100 ms");
            }
        }

        /// <summary>
        /// An item written while a read spins is taken without a wait.
        /// </summary>
        [TestMethod]
        public void Spin_ItemArrivesDuringTheSpin_NoWait()
        {
            string name = Guid.NewGuid().ToString();
            using (CircularBuffer ring = RingFor("Read", name, Spin(50)))
            using (var writer = new CircularBuffer(name))
            using (var steps = new RingStepRecorder(name, processors: 4))
            {
                int looks = 0;
                steps.Action = step =>
                {
                    if (step == CircularBuffer.RingStep.FoundNothing && ++looks == 10)
                        Assert.AreEqual(1, writer.Write(new byte[] { 7 }, timeout: 0), "The write after the tenth look");
                };

                var buffer = new byte[NodeSize];
                Assert.AreEqual(1, ring.Read(buffer, timeout: 5000), "The read");
                Assert.AreEqual((byte)7, buffer[0]);
                Assert.AreEqual(10, steps.Count(CircularBuffer.RingStep.FoundNothing), "Looks that found nothing");
                Assert.AreEqual(0, steps.Count(CircularBuffer.RingStep.Waiting), "Waits");
            }
        }

        /// <summary>
        /// On a machine with one processor nothing can change while the call spins, so it does not.
        /// </summary>
        [TestMethod]
        public void Spin_OneProcessor_DoesNotSpin()
        {
            string name = Guid.NewGuid().ToString();
            using (CircularBuffer ring = RingFor("Read", name, Spin(50)))
            using (var steps = new RingStepRecorder(name, processors: 1))
            {
                Assert.IsFalse(Call(ring, "Read", 100));
                Assert.AreEqual(1, steps.LooksBeforeTheFirstWait, "Looks before the first wait");
            }
        }

        /// <summary>
        /// A spin ends at the call's deadline, however many looks it may make.
        /// </summary>
        [TestMethod]
        [DataRow("Read")]
        [DataRow("Write")]
        public void Spin_StopsAtTheDeadline(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (CircularBuffer ring = RingFor(call, name, Spin(int.MaxValue)))
            using (var steps = new RingStepRecorder(name, processors: 4))
            {
                var watch = Stopwatch.StartNew();
                Assert.IsFalse(Call(ring, call, 50));
                long elapsed = watch.ElapsedMilliseconds;
                Assert.IsTrue(elapsed >= 50 - 16 && elapsed <= PromptLimit, "The call returned after " + elapsed + " ms");
                Assert.IsTrue(steps.LooksBeforeTheFirstWait > 51, "The call should have spun to its deadline: " + steps.LooksBeforeTheFirstWait + " looks");
            }
        }

#if !LIBRARY_NET35
        /// <summary>
        /// A call cancelled while it spins throws, though it spins to its deadline and never waits.
        /// </summary>
        [TestMethod]
        [DataRow("TryRead")]
        [DataRow("TryWrite")]
        public void Spin_CancelledBeforeTheDeadline_Throws(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (CircularBuffer ring = RingFor(call, name, Spin(int.MaxValue)))
            using (var cancel = new CancellationTokenSource())
            using (var steps = new RingStepRecorder(name, processors: 4))
            {
                int looks = 0;
                steps.Action = step =>
                {
                    if (step == CircularBuffer.RingStep.FoundNothing && ++looks == 10)
                        cancel.Cancel();
                };

                var buffer = new byte[NodeSize];
                int length;
                Assert.ThrowsExactly<OperationCanceledException>(() =>
                {
                    if (call == "TryRead")
                        ring.TryRead(buffer, out length, TimeSpan.FromMilliseconds(50), cancel.Token);
                    else
                        ring.TryWrite(buffer, TimeSpan.FromMilliseconds(50), cancel.Token);
                });
            }
        }
#endif

        /// <summary>
        /// A call with a timeout of zero never waits, so it never spins.
        /// </summary>
        [TestMethod]
        [DataRow("Read")]
        [DataRow("Write")]
        public void Spin_TimeoutZero_DoesNotSpin(string call)
        {
            string name = Guid.NewGuid().ToString();
            using (CircularBuffer ring = RingFor(call, name, Spin(50)))
            using (var steps = new RingStepRecorder(name, processors: 4))
            {
                Assert.IsFalse(Call(ring, call, 0));
                Assert.AreEqual(1, steps.Count(CircularBuffer.RingStep.FoundNothing), "Looks");
            }
        }

        /// <summary>
        /// A write that fails on a full ring never waits, so it never spins; one that drops behind a read in progress spins
        /// before its first wait.
        /// </summary>
        [TestMethod]
        public void Spin_FullModes_SpinOnlyBeforeAWait()
        {
            string name = Guid.NewGuid().ToString();
            using (var owner = RingFor("Write", name, new CircularBufferOptions()))
            using (var fails = new CircularBuffer(name, new CircularBufferOptions { SpinCount = 50, FullMode = CircularBufferFullMode.Fail }))
            using (var drops = new CircularBuffer(name, new CircularBufferOptions { SpinCount = 50, FullMode = CircularBufferFullMode.DropOldest }))
            using (var reader = new ReadingRing(name))
            using (var steps = new RingStepRecorder(name, processors: 4))
            {
                Assert.AreEqual(0, fails.Write(new byte[] { 9 }, timeout: 100));
                Assert.AreEqual(1, steps.Count(CircularBuffer.RingStep.FoundNothing), "Looks of the write that fails");
                Assert.AreEqual(0, steps.Count(CircularBuffer.RingStep.Waiting), "Waits of the write that fails");

                reader.Take();
                steps.Clear();
                Assert.AreEqual(0, drops.Write(new byte[] { 9 }, timeout: 100));
                Assert.AreEqual(51, steps.LooksBeforeTheFirstWait, "Looks of the write that drops, before its first wait");
                Assert.AreEqual(0L, drops.DroppedItemCount);
                reader.Return();
            }
        }

        // A ring whose subclass takes the next item and holds it, as a reader part-way through it
#pragma warning disable CS0618 // Node is obsolete, and tested until 3.0 removes it
        unsafe class ReadingRing : CircularBuffer
        {
            Node* reading;

            public ReadingRing(string name) : base(name) { }

            public void Take()
            {
                reading = GetNodeForReading(0);
                Assert.IsTrue(reading != null, "The reader's take of the oldest item");
            }

            public void Return()
            {
                ReturnNode(reading);
            }
        }
#pragma warning restore CS0618

        /// <summary>
        /// How long a spin count of 100 keeps a read on an empty ring before its first wait, on this machine: the median of
        /// 100 reads, written to the test's output. It is recorded, and held only to a loose limit.
        /// </summary>
        [TestMethod]
        public void Spin_OneHundredLooks_TakeMicroseconds()
        {
            string name = Guid.NewGuid().ToString();
            using (CircularBuffer ring = RingFor("Read", name, Spin(100)))
            {
                var ticks = new long[100];
                long started = 0;
                int reads = -1;
                CircularBuffer.RingStepped = (ringName, step) =>
                {
                    if (ringName != name)
                        return;
                    // From the read's first look to its first wait
                    if (step == CircularBuffer.RingStep.FoundNothing && started == 0)
                        started = Stopwatch.GetTimestamp();
                    else if (step == CircularBuffer.RingStep.Waiting && started != 0 && reads >= 0 && ticks[reads] == 0)
                        ticks[reads] = Stopwatch.GetTimestamp() - started;
                };
                try
                {
                    var buffer = new byte[NodeSize];
                    for (reads = 0; reads < ticks.Length; reads++)
                    {
                        started = 0;
                        Assert.AreEqual(0, ring.Read(buffer, timeout: 20));
                    }
                }
                finally
                {
                    CircularBuffer.RingStepped = null;
                }

                double[] microseconds = ticks.Select(t => t * 1e6 / Stopwatch.Frequency).OrderBy(t => t).ToArray();
                if (Environment.ProcessorCount == 1)
                {
                    Console.WriteLine("SpinCount 100 on one processor: no spin");
                    return;
                }
                Console.WriteLine("SpinCount 100, {0} processors: median {1:F1} us, fastest {2:F1} us, slowest {3:F1} us before the first wait, over {4} reads",
                    Environment.ProcessorCount, microseconds[microseconds.Length / 2], microseconds[0], microseconds[microseconds.Length - 1], microseconds.Length);
                Assert.IsTrue(microseconds[microseconds.Length / 2] < 20000, "100 looks took " + microseconds[microseconds.Length / 2] + " us");
            }
        }
    }
}

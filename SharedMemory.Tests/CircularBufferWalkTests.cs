using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// The walks that <see cref="CircularBuffer"/> makes after each write and read, to move WriteEnd over the nodes that are
    /// written and ReadEnd over the nodes that are read. A thread paused in its walk while the others take the ring once round
    /// must not stop the ring.
    /// </summary>
    [TestClass]
    public class CircularBufferWalkTests
    {
        const int NodeCount = 4;
        const int NodeSize = 8;
        // A call that should finish at once, with room for a slow machine's scheduling
        const int Prompt = 2000;
        const int LongTimeout = 30000;

#pragma warning disable CS0618, CS0672 // Node and the members that take one are tested here whether or not they are marked obsolete
        /// <summary>
        /// A ring whose next walk can be paused where the test asks: after the walk has read WriteEnd (or ReadEnd), and before it
        /// looks at that node's flag. The walk asks the indexer for the node between the two.
        /// </summary>
        unsafe class PausingRing : CircularBuffer
        {
            const int Post = 1, Return = 2;

            [ThreadStatic]
            static bool _pauseAtNextNode;
            [ThreadStatic]
            static List<int> _walked;

            int _armed;

            public readonly ManualResetEventSlim Paused = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim Resume = new ManualResetEventSlim(false);

            public PausingRing(string name)
                : base(name, CircularBufferWalkTests.NodeCount, CircularBufferWalkTests.NodeSize)
            {
            }

            public void PauseNextPost() { Volatile.Write(ref _armed, Post); }
            public void PauseNextReturn() { Volatile.Write(ref _armed, Return); }

            /// <summary>The nodes the walk of one write asks the indexer for, in order.</summary>
            public List<int> WalkOfAWrite(byte[] item)
            {
                _walked = null;
                Volatile.Write(ref _armed, -Post);
                Assert.AreEqual(item.Length, Write(item, timeout: Prompt));
                return _walked;
            }

            /// <summary>The nodes the walk of one read asks the indexer for, in order.</summary>
            public List<int> WalkOfARead(byte[] destination)
            {
                _walked = null;
                Volatile.Write(ref _armed, -Return);
                Assert.AreEqual(destination.Length, Read(destination, timeout: Prompt));
                return _walked;
            }

            protected override void PostNode(Node* node)
            {
                Walk(Post);
                try { base.PostNode(node); }
                finally { _pauseAtNextNode = false; }
            }

            protected override void ReturnNode(Node* node)
            {
                Walk(Return);
                try { base.ReturnNode(node); }
                finally { _pauseAtNextNode = false; }
            }

            void Walk(int which)
            {
                if (Interlocked.CompareExchange(ref _armed, 0, which) == which)
                    _pauseAtNextNode = true;
                else if (Interlocked.CompareExchange(ref _armed, 0, -which) == -which)
                    _walked = new List<int>();
                else
                    _walked = null;
            }

            protected override Node* this[int i]
            {
                get
                {
                    if (_walked != null)
                        _walked.Add(i);
                    if (_pauseAtNextNode)
                    {
                        _pauseAtNextNode = false;
                        Paused.Set();
                        Resume.Wait(LongTimeout);
                    }
                    return base[i];
                }
            }
        }
#pragma warning restore CS0618, CS0672

        static byte[] Item(byte value)
        {
            var item = new byte[NodeSize];
            for (int i = 0; i < item.Length; i++)
                item[i] = value;
            return item;
        }

        static void WriteItem(CircularBuffer ring, byte value, string because)
        {
            Assert.AreEqual(NodeSize, ring.Write(Item(value), timeout: Prompt), because);
        }

        static void ReadItem(CircularBuffer ring, byte value, string because)
        {
            var destination = new byte[NodeSize];
            Assert.AreEqual(NodeSize, ring.Read(destination, timeout: Prompt), because);
            CollectionAssert.AreEqual(Item(value), destination, because);
        }

        static Thread Start(Action body, List<Exception> failures)
        {
            var thread = new Thread(() =>
            {
                try { body(); }
                catch (Exception e) { lock (failures) failures.Add(e); }
            });
            thread.IsBackground = true;
            thread.Start();
            return thread;
        }

        static void Finish(Thread thread, List<Exception> failures)
        {
            Assert.IsTrue(thread.Join(LongTimeout), "The thread should finish");
            lock (failures)
                Assert.AreEqual(0, failures.Count, failures.Count > 0 ? failures[0].ToString() : null);
        }

        /// <summary>
        /// A writer is paused in its walk, having read WriteEnd. The others take the ring once round and write that node again,
        /// while WriteEnd waits behind it for a slower writer. The paused writer wakes and takes the node's flag, which is not
        /// the one it came for. The item must still become readable, and the ring must go on.
        /// </summary>
        [TestMethod]
        public void PostNode_PausedWhileTheRingGoesRound_KeepsTheLaterWrite()
        {
            string name = Guid.NewGuid().ToString();
            var failures = new List<Exception>();
            using (var pausing = new PausingRing(name))
            using (var ring = new CircularBuffer(name))
            using (var slowWriterHasItsNode = new ManualResetEventSlim(false))
            using (var slowWriterGoesOn = new ManualResetEventSlim(false))
            {
                // Node 0: its writer stops in the walk, having read WriteEnd as 0
                pausing.PauseNextPost();
                Thread paused = Start(() => Assert.AreEqual(NodeSize, pausing.Write(Item(1), timeout: Prompt)), failures);
                Assert.IsTrue(pausing.Paused.Wait(LongTimeout), "The first writer should reach its walk");

                // Node 1: this walk moves WriteEnd over nodes 0 and 1
                WriteItem(ring, 2, "the second item");

                // Node 2: a slow writer keeps it, so WriteEnd waits there
                Thread slow = Start(() => Assert.AreEqual(NodeSize, ring.Write(pointer =>
                {
                    slowWriterHasItsNode.Set();
                    slowWriterGoesOn.Wait(LongTimeout);
                    Marshal.Copy(Item(3), 0, pointer, NodeSize);
                    return NodeSize;
                }, Prompt)), failures);
                Assert.IsTrue(slowWriterHasItsNode.Wait(LongTimeout), "The slow writer should get its node");

                // Once round: nodes 0 and 1 are read, then nodes 3 and 0 are written, behind the slow writer
                ReadItem(ring, 1, "the first item");
                ReadItem(ring, 2, "the second item");
                WriteItem(ring, 4, "the item in node 3");
                WriteItem(ring, 5, "the item in node 0, written a second time");

                // The paused writer finds node 0 written, and WriteEnd elsewhere
                pausing.Resume.Set();
                Finish(paused, failures);
                slowWriterGoesOn.Set();
                Finish(slow, failures);

                ReadItem(ring, 3, "the slow writer's item");
                ReadItem(ring, 4, "the item in node 3");
                ReadItem(ring, 5, "the item in node 0, whose flag the paused writer took");

                // And the ring goes on
                for (byte lap = 0; lap < 3; lap++)
                {
                    for (byte i = 0; i < NodeCount - 1; i++)
                        WriteItem(ring, (byte)(10 + i), "a later write");
                    for (byte i = 0; i < NodeCount - 1; i++)
                        ReadItem(ring, (byte)(10 + i), "a later read");
                }
            }
        }

        /// <summary>
        /// A reader is paused in its walk, having read ReadEnd. The others take the ring once round and read that node again,
        /// while ReadEnd waits behind it for a slower reader. The paused reader wakes and takes the node's flag, which is not
        /// the one it came for. The node must still become free, and the ring must go on.
        /// </summary>
        [TestMethod]
        public void ReturnNode_PausedWhileTheRingGoesRound_KeepsTheLaterReturn()
        {
            string name = Guid.NewGuid().ToString();
            var failures = new List<Exception>();
            using (var pausing = new PausingRing(name))
            using (var ring = new CircularBuffer(name))
            using (var slowReaderHasItsNode = new ManualResetEventSlim(false))
            using (var slowReaderGoesOn = new ManualResetEventSlim(false))
            {
                for (byte i = 1; i <= 3; i++)
                    WriteItem(ring, i, "filling the ring");

                // Node 0: its reader stops in the walk, having read ReadEnd as 0
                pausing.PauseNextReturn();
                Thread paused = Start(() => Assert.AreEqual(NodeSize, pausing.Read(new byte[NodeSize], timeout: Prompt)), failures);
                Assert.IsTrue(pausing.Paused.Wait(LongTimeout), "The first reader should reach its walk");

                // Node 1: this walk moves ReadEnd over nodes 0 and 1
                ReadItem(ring, 2, "the second item");

                // Node 2: a slow reader keeps it, so ReadEnd waits there
                Thread slow = Start(() => Assert.AreEqual(NodeSize, ring.Read(pointer =>
                {
                    slowReaderHasItsNode.Set();
                    slowReaderGoesOn.Wait(LongTimeout);
                    return NodeSize;
                }, Prompt)), failures);
                Assert.IsTrue(slowReaderHasItsNode.Wait(LongTimeout), "The slow reader should get its node");

                // Once round: nodes 3 and 0 are written, then read, behind the slow reader
                WriteItem(ring, 4, "the item in node 3");
                WriteItem(ring, 5, "the item in node 0");
                ReadItem(ring, 4, "the item in node 3");
                ReadItem(ring, 5, "the item in node 0, read a second time");

                // The paused reader finds node 0 returned, and ReadEnd elsewhere
                pausing.Resume.Set();
                Finish(paused, failures);
                slowReaderGoesOn.Set();
                Finish(slow, failures);

                // The ring is empty, so it takes one item fewer than it has nodes, and goes on
                for (byte lap = 0; lap < 3; lap++)
                {
                    for (byte i = 0; i < NodeCount - 1; i++)
                        WriteItem(ring, (byte)(10 + i), "write " + (i + 1) + " of " + (NodeCount - 1) + " into the empty ring, whose node 0 the paused reader took the flag of");
                    for (byte i = 0; i < NodeCount - 1; i++)
                        ReadItem(ring, (byte)(10 + i), "a later read");
                }
            }
        }

        /// <summary>
        /// What a subclass that overrides the indexer sees of a walk when nothing competes: the node at WriteEnd, which the
        /// walk moves over, then the next, where it stops.
        /// </summary>
        [TestMethod]
        public void PostNode_Uncontended_AsksForTheNodeAtWriteEndThenTheNext()
        {
            using (var ring = new PausingRing(Guid.NewGuid().ToString()))
            {
                CollectionAssert.AreEqual(new[] { 0, 1 }, ring.WalkOfAWrite(Item(1)));
                CollectionAssert.AreEqual(new[] { 1, 2 }, ring.WalkOfAWrite(Item(2)));
            }
        }

        /// <summary>
        /// The same for a read: the node at ReadEnd, which the walk moves over, then the next, where it stops.
        /// </summary>
        [TestMethod]
        public void ReturnNode_Uncontended_AsksForTheNodeAtReadEndThenTheNext()
        {
            using (var ring = new PausingRing(Guid.NewGuid().ToString()))
            {
                ring.Write(Item(1), timeout: Prompt);
                ring.Write(Item(2), timeout: Prompt);
                CollectionAssert.AreEqual(new[] { 0, 1 }, ring.WalkOfARead(new byte[NodeSize]));
                CollectionAssert.AreEqual(new[] { 1, 2 }, ring.WalkOfARead(new byte[NodeSize]));
            }
        }
    }
}

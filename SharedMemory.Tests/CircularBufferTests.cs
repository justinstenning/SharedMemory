// SharedMemory (File: SharedMemoryTests\CircularBufferTests.cs)
// Copyright (c) 2014 Justin Stenning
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
//
// The SharedMemory library is inspired by the following Code Project article:
//   "Fast IPC Communication Using Shared Memory and InterlockedCompareExchange"
//   http://www.codeproject.com/Articles/14740/Fast-IPC-Communication-Using-Shared-Memory-and-Int

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using System.Threading;
using SharedMemory;

namespace SharedMemoryTests
{
    [TestClass]
    public class CircularBufferTests
    {
        #region Constructor tests

        [TestMethod]
        public void Constructor_ProducerEmptyName_ExceptionThrown()
        {
            string name = String.Empty;
            try
            {
                using (var smr = new CircularBuffer(name, 2, 1))
                {
                    // Allowed String.Empty name
                    Assert.Fail();
                }
            }
            catch (ArgumentException ae)
            {
                Assert.AreEqual("name", ae.ParamName);
                return;
            }
        }

        //[TestMethod]
        //public void Constructor_ConsumerNodeCount1_ValueIgnored()
        //{
        //    string name = Guid.NewGuid().ToString();
        //    using (var smr = new CircularBuffer(name, 1, 0, false))
        //    {
        //        Assert.AreEqual(0, smr.NodeCount);
        //        Assert.AreEqual(0, smr.BufferSize);
        //    }
        //}

        //[TestMethod]
        //public void Constructor_ConsumerBufferSize1_ValueIgnored()
        //{
        //    string name = Guid.NewGuid().ToString();
        //    using (var smr = new CircularBuffer(name, 0, 1, false))
        //    {
        //        Assert.AreEqual(0, smr.BufferSize);
        //    }
        //}

        [TestMethod]
        public void Constructor_ProducerNodeCount1_ExceptionThrown()
        {
            string name = Guid.NewGuid().ToString();
            try
            {
                using (var smr = new CircularBuffer(name, 1, 1))
                {
                    // Allowed single element circular buffer
                    Assert.Fail();
                }
            }
            catch (ArgumentOutOfRangeException aor)
            {
                Assert.AreEqual("nodeCount", aor.ParamName);
                return;
            }
        }

        [TestMethod]
        public void Constructor_ProducerNodeCount0_ExceptionThrown()
        {
            string name = Guid.NewGuid().ToString();
            try
            {
                using (var smr = new CircularBuffer(name, 0, 1))
                {
                    // Allowed zero element circular buffer
                    Assert.Fail();
                }
            }
            catch (ArgumentOutOfRangeException aor)
            {
                Assert.AreEqual("nodeCount", aor.ParamName);
                return;
            }
        }

        [TestMethod]
        [DataRow(0)]
        [DataRow(-1)]
        public void Constructor_ProducerNodeBufferSizeBelow1_ExceptionThrown(int nodeBufferSize)
        {
            string name = Guid.NewGuid().ToString();

            var e = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new CircularBuffer(name, 4, nodeBufferSize));
            Assert.AreEqual("nodeBufferSize", e.ParamName);

            // Nothing was created, so the name is free for a ring that can hold data
            using (var owner = new CircularBuffer(name, 4, 1))
                Assert.AreEqual(1, owner.NodeBufferSize);
        }

        #endregion

        #region Open/Close tests

        [TestMethod]
        public void Constructor_Producer_True()
        {
            string name = Guid.NewGuid().ToString();
            using (var smr = new CircularBuffer(name, 2, 1))
            {
            }
        }

        [TestMethod]
        public void Constructor_ConsumerWithoutProducer_FileNotFoundException()
        {
            string name = Guid.NewGuid().ToString();
            try
            {
                using (var smr = new CircularBuffer(name))
                {
                }
            }
            catch (System.IO.FileNotFoundException)
            {
                return;
            }
            Assert.Fail("Trying to open non-existant MMF did not throw FileNotFoundException");
        }

        [TestMethod]
        public void Constructor_DuplicateProducer_IOException()
        {
            string name = Guid.NewGuid().ToString();
            try
            {
                using (var smr = new CircularBuffer(name, 2, 1))
                using (var smr2 = new CircularBuffer(name, 2, 1))
                {
                }
            }
            catch (System.IO.IOException)
            {
                return;
            }
            Assert.Fail("Trying to create duplicate MMF did not throw IOException");
        }

        [TestMethod]
        public void Constructor_ProducerAndConsumer_True()
        {
            string name = Guid.NewGuid().ToString();
            using (var producer = new CircularBuffer(name, 2, 1))
            using (var consumer = new CircularBuffer(name))
            {

            }
        }

        [TestMethod]
        public void Close_CheckShuttingDown_True()
        {
            string name = Guid.NewGuid().ToString();
            using (var producer = new CircularBuffer(name, 2, 1))
            using (var consumer = new CircularBuffer(name))
            {
                producer.Close();

                Assert.IsTrue(consumer.ShuttingDown);
            }
        }

        [TestMethod]
        public void Constructor_BufferTooLarge_ArgumentOutOfRangeException()
        {
            // If it's not 32-bit build, then we can't test for out-of-range.
            // Test below always succeeds on 64-bit systems.

            if (IntPtr.Size != sizeof(int)) return;

            string name = Guid.NewGuid().ToString();
            try
            {
                using (var smr = new CircularBuffer(name, 6, int.MaxValue))
                {
                }
            }
            catch (System.IO.IOException)
            {
                // Success (insufficient resources)
                return;
            }
            catch (ArgumentOutOfRangeException)
            {
                // Success
                return;
            }
            Assert.Fail("Opening memory mapped file did not throw ArgumentOutOfRangeException for large memory buffer.");

        }

        #endregion

        #region Size assumption tests

        [TestMethod]
        public void StructSize_SharedMemoryHeader_Is16bytes()
        {
            Assert.AreEqual(16, Marshal.SizeOf(typeof(SharedHeader)));
        }

#pragma warning disable CS0618 // Node is obsolete, and tested until 3.0 removes it
        [TestMethod]
        public void StructSize_Node_Is32bytes()
        {
            Assert.AreEqual(32, Marshal.SizeOf(typeof(CircularBuffer.Node)));
        }
#pragma warning restore CS0618

        [TestMethod]
        public void StructSize_SharedMemoryNodeHeader_Is24bytes()
        {
#pragma warning disable CS0618 // NodeHeader and ReadNodeHeader are obsolete, and tested until 3.0 removes them
            Assert.AreEqual(24, Marshal.SizeOf(typeof(CircularBuffer.NodeHeader)));
#pragma warning restore CS0618
        }

        #endregion

        #region Read/Write tests

        [TestMethod]
        public void ReadWrite_SingleNode_DataMatches()
        {
            string name = Guid.NewGuid().ToString();
            Random r = new Random();
            int bufSize = 1024;
            byte[] data = new byte[bufSize];
            byte[] readBuf = new byte[bufSize];

            // Fill with random data
            r.NextBytes(data);
            
            using (var smr = new CircularBuffer(name, 2, bufSize))
            {
                Assert.AreEqual(bufSize, smr.Write(data), String.Format("Failed to write {0} bytes", bufSize));
                Assert.AreEqual(bufSize, smr.Read(readBuf), String.Format("Failed to read {0} bytes", bufSize));

                for (var i = 0; i < data.Length; i++)
                    Assert.AreEqual(data[i], readBuf[i], String.Format("Data written does not match data read at index {0}", i));

#pragma warning disable CS0618 // NodeHeader and ReadNodeHeader are obsolete, and tested until 3.0 removes them
                CircularBuffer.NodeHeader header = smr.ReadNodeHeader();
#pragma warning restore CS0618
                Assert.AreEqual(1, header.WriteStart);
                Assert.AreEqual(1, header.WriteEnd);
                Assert.AreEqual(1, header.ReadStart);
                Assert.AreEqual(1, header.ReadEnd);
            }
        }

        /// <summary>
        /// Test that the SharedHeader is correct before, during and after a single read/write
        /// </summary>
        [TestMethod]
        public void ReadWrite_SingleNode_HeaderIndexesCorrect()
        {
            string name = Guid.NewGuid().ToString();
            Random r = new Random();
            int bufSize = 1024;
            byte[] data = new byte[bufSize];
            byte[] readBuf = new byte[bufSize];
#pragma warning disable CS0618 // NodeHeader and ReadNodeHeader are obsolete, and tested until 3.0 removes them
            CircularBuffer.NodeHeader header;

            // Fill with random data
            r.NextBytes(data);

            using (var smr = new CircularBuffer(name, 2, bufSize))
            {
                header = smr.ReadNodeHeader();
                Assert.AreEqual(0, header.WriteStart, "Initial WriteStart");
                Assert.AreEqual(0, header.WriteEnd, "Intial WriteEnd");
                Assert.AreEqual(0, header.ReadStart, "Initial ReadStart");
                Assert.AreEqual(0, header.ReadEnd, "Initial ReadEnd");

                Assert.AreEqual(bufSize, smr.Write((ptr) => {
                    header = smr.ReadNodeHeader();
                    Assert.AreEqual(1, header.WriteStart, "During single write WriteStart");
                    Assert.AreEqual(0, header.WriteEnd, "During single write WriteEnd");

                    Marshal.Copy(data, 0, ptr, bufSize);
                    return data.Length;
                }), String.Format("Failed to write {0} bytes", bufSize));

                header = smr.ReadNodeHeader();
                Assert.AreEqual(1, header.WriteStart, "After single write WriteStart");
                Assert.AreEqual(1, header.WriteEnd, "After single write WriteEnd");

                Assert.AreEqual(bufSize, smr.Read((ptr) =>
                    {
                        header = smr.ReadNodeHeader();
                        Assert.AreEqual(1, header.ReadStart, "During single read ReadStart");
                        Assert.AreEqual(0, header.ReadEnd, "During single read ReadEnd");

                        Marshal.Copy(ptr, readBuf, 0, smr.NodeBufferSize);
                        return smr.NodeBufferSize;
                    }), String.Format("Failed to read {0} bytes", bufSize));

                header = smr.ReadNodeHeader();
#pragma warning restore CS0618
                Assert.AreEqual(1, header.ReadStart, "After single read ReadStart");
                Assert.AreEqual(1, header.ReadEnd, "After single read ReadEnd");
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct MyTestStruct
        {
            public int Prop1;
            public int Prop2;
            public int Prop3;
            public int Prop4;
        }

        [TestMethod]
        public void ReadWrite_MyTestStruct_DataMatches()
        {
            string name = Guid.NewGuid().ToString();
            int nodeSize = Marshal.SizeOf(typeof(MyTestStruct));

            using (var smr = new CircularBuffer(name, 2, nodeSize))
            using (var sm2 = new CircularBuffer(name))
            {
                MyTestStruct obj = new MyTestStruct
                {
                    Prop1 = 1,
                    Prop2 = 2,
                    Prop3 = 3,
                    Prop4 = 4
                };

                smr.Write(ref obj);

                MyTestStruct read;
                int bytesRead = sm2.Read(out read);
                if (bytesRead > 0)
                {
                    Assert.AreEqual(FastStructure.SizeOf<MyTestStruct>(), bytesRead);
                    Assert.AreEqual(obj, read);
                }
                else
                {
                    Assert.Fail();
                }
            }
        }

        [TestMethod]
        public void ReadWrite_1000NodesIn2NodeRing_DataMatches()
        {
            string name = Guid.NewGuid().ToString();
            Random r = new Random();
            int bufSize = 32;
            int iterations = 1000;
            byte[][] data = new byte[iterations][];
            byte[] readBuf = new byte[bufSize];
            byte[] writeBuf = null;

            // Fill with random data
            for (var i = 0; i < data.Length; i++)
            {
                data[i] = new byte[bufSize];
                r.NextBytes(data[i]);
            }

            using (var smr = new CircularBuffer(name, 2, bufSize))
            {
                for (var iteration = 0; iteration < iterations; iteration++)
                {
                    writeBuf = data[iteration];
                    Assert.AreEqual(bufSize, smr.Write(writeBuf), String.Format("Failed to write {0} bytes", bufSize));
                    Assert.AreEqual(bufSize, smr.Read(readBuf), String.Format("Failed to read {0} bytes", bufSize));

                    for (var i = 0; i < writeBuf.Length; i++)
                        Assert.AreEqual(writeBuf[i], readBuf[i], String.Format("Data written does not match data read at index {0}", i));
                }
            }
        }

        private long WriteMultiple<T>(CircularBuffer smr, T[][] data, out int timeouts, int delay = 0, int timeout = 1000)
            where T: struct
        {
            T[] writeBuf = null;
            long totalBytesWritten = 0;
            int iteration = 0;
            timeouts = 0;
            while (iteration < data.Length)
            {
                if (delay > 0)
                    Thread.Sleep(delay);

                writeBuf = data[iteration];
                int written = smr.Write(writeBuf, timeout: timeout);
                totalBytesWritten += written;
                if (written == 0)
                    timeouts++;
                else
                    iteration++;
            }

            return totalBytesWritten;
        }

        private long ReadMultiple<T>(CircularBuffer smr, T[][] writtenData, out int timeouts, int delay = 0, int timeout = 1000)
            where T : struct
        {
            T[] readBuf = new T[writtenData[0].Length];
            long totalBytesRead = 0;
            int iteration = 0;
            timeouts = 0;
            while (iteration < writtenData.Length)
            {
                if (delay > 0)
                    Thread.Sleep(delay);

                int read = smr.Read(readBuf, timeout: timeout);
                totalBytesRead += read;
                if (read == 0)
                    timeouts++;
                else
                {
                    iteration++;
                }
            }

            return totalBytesRead;
        }

        private long ReadMultipleWithCheck<T>(CircularBuffer smr, T[][] writtenData, out int timeouts, int delay = 0, int timeout = 1000)
            where T: struct
        {
            T[] readBuf = new T[writtenData[0].Length];
            long totalBytesRead = 0;
            int iteration = 0;
            timeouts = 0;
            while (iteration < writtenData.Length)
            {
                int read = smr.Read(readBuf, timeout: timeout);
                totalBytesRead += read;
                if (read == 0)
                    timeouts++;
                else
                {
                    for (var i = 0; i < readBuf.Length; i++)
                        Assert.AreEqual(writtenData[iteration][i], readBuf[i], String.Format("Data written does not match data read for iteration {0} at index {1}", iteration, i));
                    iteration++;
                }

                if (delay > 0)
                    Thread.Sleep(delay);
            }

            return totalBytesRead;
        }

        [TestMethod]
        public void ReadWriteAsync_1000NodesIn2NodeRing_DataMatches()
        {
            string name = Guid.NewGuid().ToString();
            Random r = new Random();
            int bufSize = 32;
            int iterations = 1000;
            byte[][] data = new byte[iterations][];
            int timeouts = 0;
            // Fill with random data
            for (var i = 0; i < data.Length; i++)
            {
                data[i] = new byte[bufSize];
                r.NextBytes(data[i]);
            }

            using (var producer = new CircularBuffer(name, 2, bufSize))
            using (var consumer = new CircularBuffer(name))
            {
                Action writer = () =>
                {
                    long totalBytesWritten = WriteMultiple(producer, data, out timeouts);
                    Assert.AreEqual(totalBytesWritten, iterations * bufSize, "Failed to write all bytes");
                };

                Action reader = () =>
                {
                    long totalBytesRead = ReadMultipleWithCheck(consumer, data, out timeouts);
                    Assert.AreEqual(totalBytesRead, iterations * bufSize, "Failed to read all bytes");
                };

                Task tWriter = Task.Factory.StartNew(writer);
                Task tReader = Task.Factory.StartNew(reader);

                if (!Task.WaitAll(new Task[] { tWriter, tReader }, 5000))
                {
                    Assert.Fail("Reader or writer took too long");
                }
            }
        }

        /// <summary>
        /// Fill the ring and check that a write times out before starting the reader, then check the data while a slow reader frees nodes for the writer.
        /// </summary>
        [TestMethod]
        public void ReadWriteAsync_SlowReaderSmallWriterTimeout_DataMatches()
        {
            string name = Guid.NewGuid().ToString();
            Random r = new Random();
            int bufSize = 32;
            int iterations = 10;
            byte[][] data = new byte[iterations][];

            // Fill with random data
            for (var i = 0; i < data.Length; i++)
            {
                data[i] = new byte[bufSize];
                r.NextBytes(data[i]);
            }

            using (var producer = new CircularBuffer(name, 2, bufSize))
            using (var consumer = new CircularBuffer(name))
            {
                // A two-node ring holds one item. With no reader running, the next write must time out.
                Assert.AreEqual(bufSize, producer.Write(data[0]));
                Assert.AreEqual(0, producer.Write(data[1], timeout: 1), "A write to the full ring should time out");

                Action writer = () =>
                {
                    int writeTimeouts = 0;
                    long totalBytesWritten = WriteMultiple(producer, data.Skip(1).ToArray(), out writeTimeouts, 0, 1);
                    Assert.AreEqual((iterations - 1) * (long)bufSize, totalBytesWritten, "Failed to write all remaining bytes");
                };

                Action reader = () =>
                {
                    int readTimeouts = 0;
                    long totalBytesRead = ReadMultipleWithCheck(consumer, data, out readTimeouts, 1);
                    Assert.AreEqual(iterations * (long)bufSize, totalBytesRead, "Failed to read all bytes");
                };

                Task tWriter = Task.Factory.StartNew(writer);
                Task tReader = Task.Factory.StartNew(reader);

                if (!Task.WaitAll(new Task[] { tWriter, tReader }, 5000))
                {
                    Assert.Fail("Reader or writer took too long");
                }
            }
        }

        /// <summary>
        /// Test the read data exists event signal by making the reader thread wait for the writer thread. Done by simulating a slightly slower write vs read, with a low read timeout of 1ms.
        /// </summary>
        [TestMethod]
        public void ReadWriteAsync_SlowWriterSmallReaderTimeout_DataMatches()
        {
            string name = Guid.NewGuid().ToString();
            Random r = new Random();
            int bufSize = 32;
            int iterations = 10;
            byte[][] data = new byte[iterations][];

            // Fill with random data
            for (var i = 0; i < data.Length; i++)
            {
                data[i] = new byte[bufSize];
                r.NextBytes(data[i]);
            }

            using (var producer = new CircularBuffer(name, 2, bufSize))
            using (var consumer = new CircularBuffer(name))
            {
                Action writer = () =>
                {
                    int writeTimeouts = 0;
                    // 20 ms outlasts the reader's 1 ms timeout plus a 15.6 ms Windows timer tick, so the reader times out on every OS
                    long totalBytesWritten = WriteMultiple(producer, data, out writeTimeouts, 20);
                };

                Action reader = () =>
                {
                    int readTimeouts = 0;
                    long totalBytesRead = ReadMultiple(consumer, data, out readTimeouts, 0, 1);
                    Assert.IsTrue(readTimeouts > 0);
                };

                Task tWriter = Task.Factory.StartNew(writer);
                Task tReader = Task.Factory.StartNew(reader);

                //Task.WaitAll(tReader, tWriter);

                if (!Task.WaitAll(new Task[] { tWriter, tReader }, 10000))
                {
                    Assert.Fail("Reader or writer took too long");
                }
            }
        }


        /// <summary>
        /// <para>Tests the integrity of the protected <see cref="SharedMemoryRing.PostNode"/> and <see cref="SharedMemoryRing.ReturnNode"/> functions to ensure that
        /// nodes are made available in the same order that they were reserved regardless of the order Post/ReturnNode is called.</para>
        /// <para>E.g. if nodes 1, 2 & 3 are reserved for writing in sequence, but they are ready in reverse order (i.e. PostNode is called for node 3, 2 and then 1), 
        /// the call to PostNode for node 3 and 2 will simply mark <see cref="SharedMemoryRing.Node.DoneWrite"/> as 1 and then return, while the call to PostNode 
        /// for node 1 will move the WriteEnd pointer for node 1, 2 and then 3 also clearing the DoneWrite flag. This ensures that the nodes are ready for reading in 
        /// the correct order and the read/write indexes maintain their integrity. The same applies to reading and ReturnNode.</para>
        /// </summary>
        [TestMethod]
        public void ReadWrite_NonSequentialReadWrite_HeaderIndexesCorrect()
        {
            string name = Guid.NewGuid().ToString();
            Random r = new Random();
            int bufSize = 1024;
            byte[] data = new byte[bufSize];
            byte[] readBuf = new byte[bufSize];
#pragma warning disable CS0618 // NodeHeader and ReadNodeHeader are obsolete, and tested until 3.0 removes them
            CircularBuffer.NodeHeader header;

            // Fill with random data
            r.NextBytes(data);

            using (var smr = new CircularBuffer(name, 5, bufSize))
            {
                header = smr.ReadNodeHeader();
                Assert.AreEqual(0, header.WriteStart, "Initial WriteStart");
                Assert.AreEqual(0, header.WriteEnd, "Intial WriteEnd");
                Assert.AreEqual(0, header.ReadStart, "Initial ReadStart");
                Assert.AreEqual(0, header.ReadEnd, "Initial ReadEnd");

                Assert.AreEqual(bufSize, smr.Write((ptr) =>
                {
                    header = smr.ReadNodeHeader();
                    Assert.AreEqual(1, header.WriteStart, "During nested out of order write (1) WriteStart");
                    Assert.AreEqual(0, header.WriteEnd, "During nested out of order write (1) WriteEnd");

                    smr.Write((ptr2) =>
                    {
                        header = smr.ReadNodeHeader();
                        Assert.AreEqual(2, header.WriteStart, "During nested out of order write (2) WriteStart");
                        Assert.AreEqual(0, header.WriteEnd, "During nested out of order write (2) WriteEnd");

                        smr.Write((ptr3) =>
                        {
                            header = smr.ReadNodeHeader();
                            Assert.AreEqual(3, header.WriteStart, "During nested out of order write (3) WriteStart");
                            Assert.AreEqual(0, header.WriteEnd, "During nested out of order write (3) WriteEnd");

                            Marshal.Copy(data, 0, ptr3, bufSize);
                            return bufSize;
                        });
                        header = smr.ReadNodeHeader();
                        Assert.AreEqual(0, header.WriteEnd, "After nested out of order write (3) WriteEnd");

                        Marshal.Copy(data, 0, ptr2, bufSize);
                        return bufSize;
                    });
                    header = smr.ReadNodeHeader();
                    Assert.AreEqual(0, header.WriteEnd, "After nested out of order write (2) WriteEnd");

                    Marshal.Copy(data, 0, ptr, bufSize);
                    return data.Length;
                }), String.Format("Failed to write {0} bytes", bufSize));

                header = smr.ReadNodeHeader();
                Assert.AreEqual(3, header.WriteStart, "After nested out of order writes (1,2,3) WriteStart");
                Assert.AreEqual(3, header.WriteEnd, "After nested out of order writes (1,2,3) WriteEnd");

                Assert.AreEqual(bufSize, smr.Read((ptr) =>
                {
                    header = smr.ReadNodeHeader();
                    Assert.AreEqual(1, header.ReadStart, "During nested out of order read (1) ReadStart");
                    Assert.AreEqual(0, header.ReadEnd, "During nested out of order read (1) ReadEnd");

                    smr.Read((ptr2) =>
                    {
                        header = smr.ReadNodeHeader();
                        Assert.AreEqual(2, header.ReadStart, "During nested out of order read (2) ReadStart");
                        Assert.AreEqual(0, header.ReadEnd, "During nested out of order read (2) ReadEnd");

                        smr.Read((ptr3) =>
                        {
                            header = smr.ReadNodeHeader();
                            Assert.AreEqual(3, header.ReadStart, "During nested out of order read (3) ReadStart");
                            Assert.AreEqual(0, header.ReadEnd, "During nested out of order read (3) ReadEnd");

                            Marshal.Copy(ptr3, readBuf, 0, smr.NodeBufferSize);
                            return smr.NodeBufferSize;
                        });
                        header = smr.ReadNodeHeader();
                        Assert.AreEqual(0, header.ReadEnd, "After nested out of order read (3) ReadEnd");

                        Marshal.Copy(ptr2, readBuf, 0, smr.NodeBufferSize);
                        return smr.NodeBufferSize;
                    });
                    header = smr.ReadNodeHeader();
                    Assert.AreEqual(0, header.ReadEnd, "After nested out of order read (2) ReadEnd");

                    Marshal.Copy(ptr, readBuf, 0, smr.NodeBufferSize);
                    return smr.NodeBufferSize;
                }), String.Format("Failed to read {0} bytes", bufSize));

                header = smr.ReadNodeHeader();
#pragma warning restore CS0618
                Assert.AreEqual(3, header.ReadStart, "After nested out of order read (1,2,3) ReadStart");
                Assert.AreEqual(3, header.ReadEnd, "After nested out of order read (1,2,3) ReadEnd");
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct TestStruct
        {
            public int Value1;
            public int Value2;
        }

        [TestMethod]
        public void ReadWrite_StructuredData_DataMatches()
        {
            string name = Guid.NewGuid().ToString();
            Random r = new Random();
            TestStruct[] data = new TestStruct[100];
            TestStruct[] readBuff = new TestStruct[100];
            int bufSize = Marshal.SizeOf(typeof(TestStruct)) * 100;

            // Fill with random data
            for (var i = 0; i < data.Length; i++)
            {
                data[i].Value1 = r.Next();
                data[i].Value2 = r.Next();
            }

            using (var smr = new CircularBuffer(name, 2, bufSize))
            {
                var writeCount = smr.Write(data);
                var readCount = smr.Read(readBuff);

                Assert.AreEqual(100, writeCount);
                Assert.AreEqual(100, readCount);

                for (var i = 0; i < data.Length; i++)
                    Assert.AreEqual(data[i], readBuff[i], String.Format("Data written does not match data read at index {0}", i));
            }
        }

        [TestMethod]
        public void ReadWrite_StructuredData_ReadWriteStartIndex()
        {
            string name = Guid.NewGuid().ToString();
            Random r = new Random();
            TestStruct[] data = new TestStruct[88];
            TestStruct[] readBuff = new TestStruct[88];
            
            // Enough room to only fit 3 TestStruct elements
            int bufSize = Marshal.SizeOf(typeof(TestStruct)) * 3;

            // Fill with random data
            for (var i = 0; i < data.Length; i++)
            {
                data[i].Value1 = r.Next();
                data[i].Value2 = r.Next();
            }

            // Tests that writing to the circular buffer using startIndex will correctly write and read the entire
            // source array, even though its size in bytes is not evenly divisible by the buffer size.
            using (var smr = new CircularBuffer(name, 2, bufSize))
            {
                var totalWriteCount = 0;
                var iterations = 0;
                while (totalWriteCount < data.Length)
                {
                    var writeCount = smr.Write(data, startIndex: totalWriteCount);
                    var readCount = smr.Read(readBuff, startIndex: totalWriteCount);

                    Assert.AreEqual(writeCount, readCount);

                    totalWriteCount += writeCount;
                    iterations++;
                }
                Assert.AreEqual(Math.Ceiling((double)(data.Length * Marshal.SizeOf(typeof(TestStruct))) / bufSize), iterations);
                Assert.AreEqual(data.Length, totalWriteCount);
                for (var i = 0; i < totalWriteCount; i++)
                    Assert.AreEqual(data[i], readBuff[i], String.Format("Data written does not match data read at index {0}", i));
            }
        }

        [TestMethod]
        public unsafe void ReadWrite_IntPtr_DataMatches()
        {
            string name = Guid.NewGuid().ToString();
            Random r = new Random();
            int bufSize = 32;
            int iterations = 1;
            byte[][] data = new byte[iterations][];
            byte[] readBuf = new byte[bufSize];
            byte[] writeBuf = null;

            // Fill with random data
            for (var i = 0; i < data.Length; i++)
            {
                data[i] = new byte[bufSize];
                r.NextBytes(data[i]);
            }

            using (var smr = new CircularBuffer(name, 2, bufSize))
            {
                for (var iteration = 0; iteration < iterations; iteration++)
                {
                    writeBuf = data[iteration];
                    fixed (byte* wPtr = &writeBuf[0])
                    {
                        Assert.AreEqual(bufSize, smr.Write((IntPtr)wPtr, bufSize), String.Format("Failed to write {0} bytes", bufSize));
                    }
                    fixed (byte* rPtr = &readBuf[0])
                    {
                        Assert.AreEqual(bufSize, smr.Read((IntPtr)rPtr, bufSize), String.Format("Failed to write {0} bytes", bufSize));
                    }

                    for (var i = 0; i < writeBuf.Length; i++)
                        Assert.AreEqual(writeBuf[i], readBuf[i], String.Format("Data written does not match data read at index {0}", i));
                }
            }
        }

        [TestMethod]
        public unsafe void ReadWrite_DelegateIntPtr_DataMatches()
        {
            string name = Guid.NewGuid().ToString();
            Random r = new Random();
            int bufSize = 32;
            int iterations = 1;
            byte[][] data = new byte[iterations][];
            byte[] readBuf = new byte[bufSize];
            byte[] writeBuf = null;

            // Fill with random data
            for (var i = 0; i < data.Length; i++)
            {
                data[i] = new byte[bufSize];
                r.NextBytes(data[i]);
            }

            // create write delegate
            Func<IntPtr,int> writeFunc = (addr) =>
            {
                int indx = 0;
                int count = writeBuf.Length;
                while (count > 0)
                {
                    Marshal.WriteByte(addr, indx, writeBuf[indx]);
                    indx++;
                    count--;
                }
                return writeBuf.Length;
            };

            // create read delegate
            Func<IntPtr, int> readFunc = (addr) =>
            {
                int indx = 0;
                int count = readBuf.Length;
                while (count > 0)
                {
                    readBuf[indx] = Marshal.ReadByte(addr, indx);
                    indx++;
                    count--;
                }
                return readBuf.Length;
            };

            using (var smr = new CircularBuffer(name, 2, bufSize))
            {
                for (var iteration = 0; iteration < iterations; iteration++)
                {
                    writeBuf = data[iteration];
                    Assert.AreEqual(bufSize, smr.Write(writeFunc), String.Format("Failed to write {0} bytes", bufSize));
                    Assert.AreEqual(bufSize, smr.Read(readFunc), String.Format("Failed to write {0} bytes", bufSize));

                    for (var i = 0; i < writeBuf.Length; i++)
                        Assert.AreEqual(writeBuf[i], readBuf[i], String.Format("Data written does not match data read at index {0}", i));
                }
            }
        }

        [TestMethod]
        public void Write_RingFullTimeout0_ReturnsAtOnce()
        {
            string name = Guid.NewGuid().ToString();
            byte[] data = new byte[] { 1, 2, 3, 4 };

            using (var smr = new CircularBuffer(name, 2, 32))
            {
                // A ring of 2 nodes holds one item
                Assert.AreEqual(data.Length, smr.Write(data, timeout: 0));

                var timer = Stopwatch.StartNew();
                for (int i = 0; i < 10; i++)
                    Assert.AreEqual(0, smr.Write(data, timeout: 0));
                timer.Stop();

                TimeBound.Below(timer.ElapsedMilliseconds, 50, String.Format("10 writes to a full ring with timeout 0 took {0} ms", timer.ElapsedMilliseconds));
            }
        }

        [TestMethod]
        public void Write_RingFull_WaitsForWholeTimeout()
        {
            string name = Guid.NewGuid().ToString();
            byte[] data = new byte[] { 1, 2, 3, 4 };

            using (var smr = new CircularBuffer(name, 2, 32))
            {
                Assert.AreEqual(data.Length, smr.Write(data, timeout: 0));

                var timer = Stopwatch.StartNew();
                Assert.AreEqual(0, smr.Write(data, timeout: 200));
                timer.Stop();

                // Windows can end a wait up to one timer tick (15.6 ms) early
                Assert.IsTrue(timer.ElapsedMilliseconds >= 180 && timer.ElapsedMilliseconds < 2000, String.Format("A write to a full ring with timeout 200 gave up after {0} ms", timer.ElapsedMilliseconds));
            }
        }

        #endregion

        #region Start-up tests (#77)

#pragma warning disable CS0618 // Node, NodeHeader and ReadNodeHeader are obsolete, and tested until 3.0 removes them
        /// <summary>
        /// An owner that can put its node header and node list back into the state that an opener in another
        /// process sees while the owner is still initialising them.
        /// </summary>
        unsafe class InitialisingCircularBuffer : CircularBuffer
        {
            /// <summary>
            /// The node count in shared memory each time the owner's list build asked where the node buffers start
            /// </summary>
            public readonly List<int> SharedNodeCountsDuringListBuild = new List<int>();

            public InitialisingCircularBuffer(string name, int nodeCount, int nodeBufferSize)
                : base(name, nodeCount, nodeBufferSize)
            {
            }

            protected override long NodeBufferOffset
            {
                get
                {
                    if (BufferStartPtr != null)
                        SharedNodeCountsDuringListBuild.Add(SharedNodeCount);
                    return base.NodeBufferOffset;
                }
            }

            NodeHeader* SharedNodeHeader
            {
                get { return (NodeHeader*)(BufferStartPtr + NodeHeaderOffset); }
            }

            /// <summary>
            /// The node count in shared memory, which an opener reads
            /// </summary>
            public int SharedNodeCount
            {
                get { return SharedNodeHeader->NodeCount; }
                set { SharedNodeHeader->NodeCount = value; }
            }

            /// <summary>
            /// Sets every node's <see cref="CircularBuffer.Node.Next"/> to 0, as it is before the owner builds the list
            /// </summary>
            public void ClearNodeList()
            {
                for (int i = 0; i < NodeCount; i++)
                    this[i]->Next = 0;
            }
        }
#pragma warning restore CS0618

        [TestMethod]
        public void Constructor_Producer_WritesNodeCountAfterNodeList()
        {
            string name = Guid.NewGuid().ToString();

            using (var owner = new InitialisingCircularBuffer(name, 4, 32))
            {
                Assert.AreNotEqual(0, owner.SharedNodeCountsDuringListBuild.Count, "The node list build was not seen");
                foreach (int nodeCount in owner.SharedNodeCountsDuringListBuild)
                    Assert.AreEqual(0, nodeCount, "The owner wrote the node count before it finished building the node list");
                Assert.AreEqual(4, owner.SharedNodeCount);
            }
        }

        [TestMethod]
        public void Write_OpenedBeforeNodeListBuilt_DoesNotNeedTheList()
        {
            string name = Guid.NewGuid().ToString();

            using (var owner = new InitialisingCircularBuffer(name, 4, 32))
            {
                // The node list as an opener sees it while the owner is still building it (#77); it stays that way.
                // Each node's neighbours come from its index, so neither end reads the list.
                owner.ClearNodeList();

                using (var opener = new CircularBuffer(name))
                {
                    // More items than nodes, so the ring goes round
                    for (byte i = 0; i < 6; i++)
                    {
                        byte[] data = new byte[] { i, 1, 2, 3 };
                        Assert.AreEqual(data.Length, opener.Write(data, timeout: 1000), "The opener's write " + i + " waited for the node list");

                        byte[] read = new byte[data.Length];
                        Assert.AreEqual(data.Length, owner.Read(read, timeout: 1000), "The owner did not read write " + i);
                        CollectionAssert.AreEqual(data, read, "Write " + i + " came back changed");
                    }
                }
            }
        }

        [TestMethod]
        public void Constructor_ConsumerBeforeNodeCountWritten_WaitsForNodeCount()
        {
            string name = Guid.NewGuid().ToString();

            using (var owner = new InitialisingCircularBuffer(name, 4, 32))
            using (var opening = new ManualResetEvent(false))
            {
                owner.SharedNodeCount = 0;

                long openMilliseconds = 0;
                var open = Task.Factory.StartNew(() =>
                {
                    opening.Set();
                    var timer = Stopwatch.StartNew();
                    var opened = new CircularBuffer(name);
                    openMilliseconds = timer.ElapsedMilliseconds;
                    return opened;
                }, TaskCreationOptions.LongRunning);

                opening.WaitOne();
                Thread.Sleep(100);
                bool openedEarly = open.IsCompleted;
                owner.SharedNodeCount = 4;

                Assert.IsTrue(open.Wait(5000), "The open did not return");
                using (var opener = open.Result)
                {
                    Assert.AreEqual(4, opener.NodeCount);
                    Assert.AreEqual(32, opener.NodeBufferSize);
                    Assert.IsFalse(openedEarly, "The open returned before the node count was written");
                    if (openMilliseconds < 50)
                        Assert.Inconclusive(String.Format("The open took {0} ms: it started after the node count was written, so it did not wait for it", openMilliseconds));
                }
            }
        }

        [TestMethod]
        public void Constructor_ConsumerNodeCountStays0_InvalidOperationException()
        {
            string name = Guid.NewGuid().ToString();

            using (var owner = new InitialisingCircularBuffer(name, 4, 32))
            {
                owner.SharedNodeCount = 0;

                var timer = Stopwatch.StartNew();
                var e = Assert.ThrowsExactly<InvalidOperationException>(() =>
                {
                    using (new CircularBuffer(name))
                    {
                    }
                });
                timer.Stop();

                Assert.Contains(name, e.Message);
                Assert.IsTrue(timer.ElapsedMilliseconds >= 900 && timer.ElapsedMilliseconds < 5000, String.Format("The open gave up after {0} ms", timer.ElapsedMilliseconds));
            }

            // The failed open released its mapping: once the owner has gone, the name can be created again
            using (new CircularBuffer(name, 4, 32))
            {
            }
        }

        #endregion

    }
}

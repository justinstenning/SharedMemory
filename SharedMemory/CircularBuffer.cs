// SharedMemory (File: SharedMemory\CircularBuffer.cs)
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
using System.ComponentModel;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Permissions;
using System.Text;
using System.Threading;

// Node and NodeHeader are obsolete for callers, and still the ring's layout: this file works on them throughout
#pragma warning disable CS0618

namespace SharedMemory
{
    /// <summary>
    /// A lock-free FIFO shared memory circular buffer (or ring buffer) utilising a <see cref="MemoryMappedFile"/>.
    /// </summary>
    /// <remarks>
    /// <para>Readers compete for items: each item goes to the one reader that claims its node first, not to every reader.</para>
    /// <para>A buffer of <see cref="NodeCount"/> nodes holds at most <see cref="NodeCount"/> - 1 unread items, because one node always stays free.</para>
    /// <para>A read that finds nothing to read, or a write that finds no free node, waits up to its timeout, which is for the whole call. While it
    /// waits it looks at the buffer again every 10 ms, or every tick of the system timer where that is longer (about 15.6 ms on Windows by default),
    /// and once more at the end of its timeout.</para>
    /// <para>Once the owner has shut down (<see cref="SharedBuffer.ShuttingDown"/>), a read still takes what is left in the buffer and a write still
    /// writes while there is room, but a read that finds nothing to read, or a write that finds no free node, returns 0 at once rather than wait. A
    /// loop that reads or writes until the owner goes should check <see cref="SharedBuffer.ShuttingDown"/>. A read or write that is waiting when
    /// this instance is closed returns 0; one that starts after <see cref="SharedBuffer.Close"/> throws <see cref="ObjectDisposedException"/>.</para>
    /// <para>A read or write checks its arguments before it takes a node. One whose copy or callback throws still gives its node back: a write
    /// posts it empty, and a read returns it for writing, so the ring goes on working for every process.</para>
    /// <para>A read skips an empty node, from a write that failed or wrote nothing, and goes on to the next item within its timeout, so it never
    /// returns 0 for one or runs a callback on one. Readers using a version before 2.4.0 do not skip empty nodes.</para>
    /// <para>What other processes can write in the shared memory is checked before it is used: a node's buffer is found from the node's index,
    /// an amount is limited to 0 to <see cref="NodeBufferSize"/>, and an index in the node header outside the node list, or a node header that
    /// does not fit the buffer when it is opened, throws <see cref="InvalidOperationException"/> naming the buffer.</para>
    /// </remarks>
#if NETFULL
    [PermissionSet(SecurityAction.LinkDemand)]
    [PermissionSet(SecurityAction.InheritanceDemand)]
#endif
    public unsafe class CircularBuffer : SharedBuffer
    {
        #region Public/Protected properties
        
        /// <summary>
        /// The number of nodes within the circular linked-list
        /// </summary>
        public int NodeCount { get; private set; }
        
        /// <summary>
        /// The buffer size of each node
        /// </summary>
        public int NodeBufferSize { get; private set; }
        
        /// <summary>
        /// How many unread items this instance's writes have removed to make room, under
        /// <see cref="CircularBufferFullMode.DropOldest"/>, since it was constructed.
        /// </summary>
        /// <remarks>The count is this instance's own: nothing is recorded in shared memory, so another instance of the same
        /// buffer, in this process or another, does not see it. A reader that must notice a gap puts a sequence number in its
        /// items. An empty item, which readers skip, is not counted.</remarks>
        public long DroppedItemCount
        {
            get { return Interlocked.Read(ref _droppedItemCount); }
        }

        /// <summary>
        /// Event signaled when data has been written if the reading index has caught up to the writing index
        /// </summary>
        /// <remarks>Obsolete. Null on Linux and macOS, where the named events are not <see cref="EventWaitHandle"/>s. The buffer waits on and signals its own
        /// event, so a handle a subclass assigns here is not used. Using it is a compile error from SharedMemory 2.5.0, and it is removed in 3.0.</remarks>
        [Obsolete("Set on Windows only, and null on Linux and macOS. Read and Write wait on and signal the buffer's own event, and a handle assigned here is not used. Using it is a compile error from SharedMemory 2.5.0, and it is removed in 3.0.", error: true)]
        protected EventWaitHandle DataExists
        {
            get { return _dataExistsHandle; }
            set { _dataExistsHandle = value; }
        }

        /// <summary>
        /// Event signaled when a node becomes available after reading if the writing index has caught up to the reading index
        /// </summary>
        /// <remarks>Obsolete. Null on Linux and macOS, where the named events are not <see cref="EventWaitHandle"/>s. The buffer waits on and signals its own
        /// event, so a handle a subclass assigns here is not used. Using it is a compile error from SharedMemory 2.5.0, and it is removed in 3.0.</remarks>
        [Obsolete("Set on Windows only, and null on Linux and macOS. Read and Write wait on and signal the buffer's own event, and a handle assigned here is not used. Using it is a compile error from SharedMemory 2.5.0, and it is removed in 3.0.", error: true)]
        protected EventWaitHandle NodeAvailable
        {
            get { return _nodeAvailableHandle; }
            set { _nodeAvailableHandle = value; }
        }

        /// <summary>
        /// The size of <see cref="NodeHeader"/> in bytes
        /// </summary>
        internal static int NodeHeaderSize
        {
            get
            {
#if NET10_0_OR_GREATER
                return Marshal.SizeOf<NodeHeader>();
#else
                return Marshal.SizeOf(typeof(NodeHeader));
#endif
            }
        }

        /// <summary>
        /// The size of <see cref="Node"/> in bytes
        /// </summary>
        private static int NodeSize
        {
            get
            {
#if NET10_0_OR_GREATER
                return Marshal.SizeOf<Node>();
#else
                return Marshal.SizeOf(typeof(Node));
#endif
            }
        }

        /// <summary>
        /// The offset relative to <see cref="SharedBuffer.BufferStartPtr"/> where the node header starts within the buffer region of the shared memory
        /// </summary>
        protected virtual long NodeHeaderOffset
        {
            get
            {
                return 0;
            }
        }
            
        /// <summary>
        /// Where the linked-list nodes are located within the buffer
        /// </summary>
        protected virtual long NodeOffset
        {
            get
            {
                return NodeHeaderOffset + NodeHeaderSize;
            }
        }

        /// <summary>
        /// Where the list of buffers are located within the shared memory
        /// </summary>
        protected virtual long NodeBufferOffset
        {
            get
            {
                return NodeOffset + (NodeSize * NodeCount);
            }
        }

        /// <summary>
        /// Provide direct access to the Node[] memory
        /// </summary>
        /// <param name="i"></param>
        /// <returns></returns>
        [Obsolete(NodeIsObsolete)]
        [EditorBrowsable(EditorBrowsableState.Never)]
        protected virtual Node* this[int i]
        {
            get
            {
                if (i < 0 || i >= NodeCount)
                    throw new ArgumentOutOfRangeException();

                return ((Node*)(BufferStartPtr + NodeOffset)) + i;
            }
        }

        #endregion

        #region Private field members

        private NodeHeader* _nodeHeader = null;

        // Where the node buffers start, read from NodeBufferOffset once each Open, when the node count is known. A node's buffer is
        // computed from it and the node's index, never read from the node's Offset (BufferAndRingSafety FR-010).
        private long _nodeBufferOffset;

        private NamedEvent _dataExists;
        private NamedEvent _nodeAvailable;
        // What DataExists and NodeAvailable return: the events' handles from DoOpen to DoClose, unless a subclass assigns others
        private EventWaitHandle _dataExistsHandle;
        private EventWaitHandle _nodeAvailableHandle;

        // Whether a subclass overrides GetNodeForWriting or GetNodeForReading. The overloads then reserve through the override, holding
        // a lease across it, as the override's node comes without one.
        private readonly bool _overridesGetNodeForWriting;
        private readonly bool _overridesGetNodeForReading;

        // The kind a creator records in the layout marker: 3, or 4 for RpcBuffer's rings
        private readonly int _kind = LayoutMarker.KindCircularBuffer;
        // The node count and node size the constructor asked for, which create-or-open checks against the ring already there
        private readonly int _requestedNodeCount;
        private readonly int _requestedNodeBufferSize;

        /// <summary>
        /// For tests: called with the buffer's name by a TryRead that has looked at the next item and found that it fits, just
        /// before it takes the item. Null outside tests.
        /// </summary>
        internal static Action<string> TryReadLookedAtAnItem;

        /// <summary>
        /// For tests: called with the buffer's name by a TryRead whose destination holds less than a node, once it has found a
        /// posted item and before it looks at the item's size. Null outside tests.
        /// </summary>
        internal static Action<string> TryReadFoundAnItem;

        // What this instance's writes do when no node is free, and how often a call looks again before its first wait: read from
        // the options once, by the constructor
        private readonly CircularBufferFullMode _fullMode;
        private readonly int _spinCount;
        // The items with at least one byte that this instance's writes have dropped
        private long _droppedItemCount;

        /// <summary>
        /// What a reservation tells <see cref="RingStepped"/>. A call for one node that finds it at its first look tells
        /// nothing; a batch tells <see cref="TookBatch"/> whenever it takes its nodes.
        /// </summary>
        internal enum RingStep
        {
            // A look found no free node to write, or nothing to read
            FoundNothing,
            // The call is about to wait for the buffer's event, having spun as often as it may
            Waiting,
            // A batch moved the node header's WriteStart or ReadStart, once
            TookBatch,
            // A write took the oldest item and returned its node unread
            Dropped,
            // A batch set the buffer's event as it was committed or released
            SetEvent,
        }

        /// <summary>
        /// For tests: called with the buffer's name at each <see cref="RingStep"/> of a reservation. Null outside tests.
        /// </summary>
        internal static Action<string, RingStep> RingStepped;

        /// <summary>
        /// For tests: the processors a call that may spin takes the machine to have. Null outside tests.
        /// </summary>
        internal static Func<int> RingProcessorCount;

        private static readonly int ProcessorCount = Environment.ProcessorCount;

        // The fit limit of a reservation that takes whatever item comes: today's calls, and the TryRead calls that take any size
        private const int AnySize = int.MaxValue;

        /// <summary>
        /// Why a reservation of a node returned one or none. The values are <c>CircularBufferStatus</c>'s, which the .NET Framework
        /// 3.5 build does not have.
        /// </summary>
        private enum Reservation
        {
            // A node was taken
            Taken = 0,
            // None by the timeout
            TimedOut = 1,
            // None, and the owner has shut down; or this instance was closed while the call waited
            Closed = 2,
            // A read's next item is bigger than its fit limit, and was left in the ring
            TooSmall = 3,
        }

#if !NET40Plus
        /// <summary>
        /// The .NET Framework 3.5 build has no tokens, and no TryRead or TryWrite calls: this stands in for the token that the
        /// reservation core looks at, which today's calls give none.
        /// </summary>
        private struct CancellationToken
        {
            public void ThrowIfCancellationRequested()
            {
            }
        }
#endif

        #endregion

        #region Structures

        /// <summary>
        /// Provides cursors for the circular buffer along with dimensions
        /// </summary>
        /// <remarks>This structure is the same size on 32-bit and 64-bit architectures.</remarks>
        [StructLayout(LayoutKind.Sequential)]
        [Obsolete("Use CircularBuffer's NodeCount and NodeBufferSize for the ring's sizes. It will be removed in 3.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public struct NodeHeader
        {
            /// <summary>
            /// The index of the first unreadable node
            /// </summary>
            public volatile int ReadEnd;
            /// <summary>
            /// The index of the next readable node
            /// </summary>
            public volatile int ReadStart;

            /// <summary>
            /// The index of the first unwritable node
            /// </summary>
            public volatile int WriteEnd;
            /// <summary>
            /// The index of the next writable node
            /// </summary>
            public volatile int WriteStart;

            /// <summary>
            /// The number of nodes within the buffer
            /// </summary>
            public int NodeCount;

            /// <summary>
            /// The size of the buffer for each node
            /// </summary>
            public int NodeBufferSize;
        }

#if NET40Plus
        private const string NodeIsObsolete = "Use TryClaimForWriting and TryClaimForReading to work on a node's bytes in place. It will be removed in 3.0.";
#else
        private const string NodeIsObsolete = "Use Write(Func<IntPtr, int>, int) and Read(Func<IntPtr, int>, int) to work on a node's bytes in place. It will be removed in 3.0.";
#endif

        /// <summary>
        /// Represents a node within the buffer's circular linked list
        /// </summary>
        /// <remarks>This structure is the same size on 32-bit and 64-bit architectures.</remarks>
        [StructLayout(LayoutKind.Sequential)]
        [Obsolete(NodeIsObsolete)]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public struct Node
        {
            /// <summary>
            /// The next node.
            /// </summary>
            [Obsolete(NodeIsObsolete)]
            [EditorBrowsable(EditorBrowsableState.Never)]
            public int Next;

            /// <summary>
            /// The previous node.
            /// </summary>
            [Obsolete(NodeIsObsolete)]
            [EditorBrowsable(EditorBrowsableState.Never)]
            public int Prev;

            /// <summary>
            /// A flag used while returning a node for writing after having been read.
            /// </summary>
            [Obsolete(NodeIsObsolete)]
            [EditorBrowsable(EditorBrowsableState.Never)]
            public volatile int DoneRead;

            /// <summary>
            /// A flag used while posting a node for reading after writing is completed.
            /// </summary>
            [Obsolete(NodeIsObsolete)]
            [EditorBrowsable(EditorBrowsableState.Never)]
            public volatile int DoneWrite;

            /// <summary>
            /// Represents the offset relative to <see cref="SharedBuffer.BufferStartPtr"/> where the data for this node can be found.
            /// </summary>
            [Obsolete(NodeIsObsolete)]
            [EditorBrowsable(EditorBrowsableState.Never)]
            public long Offset;
            
            /// <summary>
            /// Represents the index of the current node.
            /// </summary>
            [Obsolete(NodeIsObsolete)]
            [EditorBrowsable(EditorBrowsableState.Never)]
            public int Index;

            /// <summary>
            /// Holds the number of bytes written into this node.
            /// </summary>
            [Obsolete(NodeIsObsolete)]
            [EditorBrowsable(EditorBrowsableState.Never)]
            public int AmountWritten;
        }

        #endregion

        #region Constructors

        /// <summary>
        /// Creates and opens a new <see cref="CircularBuffer"/> instance with the specified name, node count and buffer size per node.
        /// </summary>
        /// <param name="name">The name of the shared memory to be created</param>
        /// <param name="nodeCount">The number of nodes within the circular linked-list (minimum of 2). The buffer holds at most <paramref name="nodeCount"/> - 1 unread items.</param>
        /// <param name="nodeBufferSize">The buffer size per node in bytes (minimum of 1). The total shared memory size will be <code>Marshal.SizeOf(SharedMemory.SharedHeader) + Marshal.SizeOf(CircularBuffer.NodeHeader) + (Marshal.SizeOf(CircularBuffer.Node) * nodeCount) + (bufferSize * nodeCount)</code></param>
        /// <remarks>
        /// <para>The maximum total shared memory size is dependent upon the system and current memory fragmentation.</para>
        /// <para>The shared memory layout on 32-bit and 64-bit architectures is:<br />
        /// <code>
        /// |       Header       |   NodeHeader  | Node[0] | ... | Node[N-1] | buffer[0] | ... | buffer[N-1] |<br />
        /// |      16-bytes      |    24-bytes   |       32-bytes * N        |     NodeBufferSize * N        |<br />
        ///                      |------------------------------BufferSize-----------------------------------|<br />
        /// |-----------------------------------------SharedMemorySize---------------------------------------|
        /// </code>
        /// </para>
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="nodeCount"/> is less than 2, or <paramref name="nodeBufferSize"/> is less than 1.</exception>
        public CircularBuffer(string name, int nodeCount, int nodeBufferSize)
            : this(name, nodeCount, nodeBufferSize, CircularBufferOptions.Defaults)
        {
        }

        /// <summary>
        /// Creates and opens a new <see cref="CircularBuffer"/> instance with the specified name, node count and buffer size per node,
        /// as <paramref name="options"/> say.
        /// </summary>
        /// <param name="name">The name of the shared memory to be created</param>
        /// <param name="nodeCount">The number of nodes within the circular linked-list (minimum of 2). The buffer holds at most <paramref name="nodeCount"/> - 1 unread items.</param>
        /// <param name="nodeBufferSize">The buffer size per node in bytes (minimum of 1).</param>
        /// <param name="options">The open mode, the waits of an open, and on Linux and macOS the folder of the buffer's files.
        /// With the default options, this creates the buffer as
        /// <see cref="CircularBuffer(string, int, int)"/> does.</param>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentException"><see cref="SharedMemoryOptions.UnixDirectory"/> is not an absolute path: it is empty, does not
        /// start with <c>/</c>, or holds a NUL character.</exception>
        /// <exception cref="System.IO.DirectoryNotFoundException">On Linux and macOS, the folder that <see cref="SharedMemoryOptions.UnixDirectory"/>
        /// names does not exist or is not a folder, even with an open timeout.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="nodeCount"/> is less than 2, or <paramref name="nodeBufferSize"/> is
        /// less than 1. -or- An option is out of range: see <see cref="SharedMemoryOptions"/>.</exception>
        /// <remarks>With <see cref="SharedMemoryOpenMode.CreateOrOpen"/>, if the name is already in use, this opens the circular buffer there,
        /// which must be a CircularBuffer with the same node count and node size, waiting for its owner to finish creating it. <see cref="SharedBuffer.CreatedSharedMemory"/>
        /// is then false. If its owner had closed it, this instance takes it over and becomes its owner
        /// (<see cref="SharedBuffer.IsOwnerOfSharedMemory"/>); its contents are kept.</remarks>
        /// <exception cref="System.IO.IOException">With <see cref="SharedMemoryOpenMode.CreateNew"/>, the name is already in use.</exception>
        /// <exception cref="InvalidOperationException">With <see cref="SharedMemoryOpenMode.CreateOrOpen"/>, the circular buffer already there is
        /// another kind of buffer, or has other sizes; or it is not ready: its owner had not finished creating it within the open
        /// timeout, or 1 s without one, or closed it first; or it was created by a later version of SharedMemory, with a layout this
        /// version cannot read.</exception>
        /// <exception cref="OperationCanceledException">The options' <c>OpenCancellationToken</c>, in every build but .NET Framework 3.5, is already cancelled, or
        /// is cancelled while create-or-open waits.</exception>
        public CircularBuffer(string name, int nodeCount, int nodeBufferSize, CircularBufferOptions options)
            : this(name, nodeCount, nodeBufferSize, true, options)
        {
            Open();
        }

        /// <summary>
        /// Opens an existing <see cref="CircularBuffer"/> with the specified name.
        /// </summary>
        /// <param name="name">The name of an existing <see cref="CircularBuffer"/> previously created with <see cref="SharedBuffer.IsOwnerOfSharedMemory"/>=true</param>
        /// <remarks>If the owner is still creating the buffer, this waits up to 1 s for it to finish. A buffer created by SharedMemory 2.3.x
        /// or earlier records no ready flag, and this waits up to 1 s for its size, then up to 1 s for its node count.</remarks>
        /// <exception cref="InvalidOperationException">The buffer is not ready: its owner had not finished creating it after 1 s, or closed
        /// it first. -or- It is not a circular buffer: it was created as another kind, such as a <see cref="BufferReadWrite"/>. -or- It was
        /// created by a later version of SharedMemory, with a layout this version cannot read. -or- Its header is damaged, or its node header
        /// does not describe at least 2 nodes of at least 1 byte that fit in the buffer.</exception>
        public CircularBuffer(string name)
            : this(name, CircularBufferOptions.Defaults)
        {
        }

        /// <summary>
        /// Opens an existing <see cref="CircularBuffer"/> with the specified name, waiting for it as <paramref name="options"/> say.
        /// </summary>
        /// <param name="name">The name of an existing <see cref="CircularBuffer"/> previously created with <see cref="SharedBuffer.IsOwnerOfSharedMemory"/>=true</param>
        /// <param name="options">The waits of the open: <see cref="SharedMemoryOptions.OpenTimeout"/>, and on .NET Framework 4 and later
        /// <c>OpenCancellationToken</c>; and on Linux and macOS the folder it looks in, <see cref="SharedMemoryOptions.UnixDirectory"/>.
        /// <see cref="SharedMemoryOptions.OpenMode"/> is ignored. With the
        /// default options, this opens the buffer as <see cref="CircularBuffer(string)"/> does.</param>
        /// <remarks>With an <see cref="SharedMemoryOptions.OpenTimeout"/>, this waits within it for the name to appear and for the owner
        /// to finish creating the buffer, a buffer created by SharedMemory 2.3.x or earlier included; without one, a missing name throws
        /// at once, and the owner is waited for as <see cref="CircularBuffer(string)"/> waits.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentException"><see cref="SharedMemoryOptions.UnixDirectory"/> is not an absolute path: it is empty, does not
        /// start with <c>/</c>, or holds a NUL character.</exception>
        /// <exception cref="System.IO.DirectoryNotFoundException">On Linux and macOS, the folder that <see cref="SharedMemoryOptions.UnixDirectory"/>
        /// names does not exist or is not a folder, even with an open timeout.</exception>
        /// <exception cref="ArgumentOutOfRangeException">An option is out of range: see <see cref="SharedMemoryOptions"/>.</exception>
        /// <exception cref="System.IO.FileNotFoundException">The name does not exist, or did not appear within the open timeout.</exception>
        /// <exception cref="InvalidOperationException">The buffer is not ready: its owner had not finished creating it after 1 s, or within
        /// the open timeout, or closed it first. -or- It is not a circular buffer: it was created as another kind, such as a
        /// <see cref="BufferReadWrite"/>. -or- It was created by a later version of SharedMemory, with a layout this version cannot read.
        /// -or- Its header is damaged, or its node header does not describe at least 2 nodes of at least 1 byte that fit in the
        /// buffer.</exception>
        /// <exception cref="OperationCanceledException">The options' <c>OpenCancellationToken</c>, in every build but .NET Framework 3.5, was cancelled before or
        /// during the open.</exception>
        public CircularBuffer(string name, CircularBufferOptions options)
            : this(name, 0, 0, false, options)
        {
            Open();
        }

        /// <summary>
        /// Creates and opens one of an <c>RpcBuffer</c> channel's two rings, which records <paramref name="kind"/> in the layout marker,
        /// in <paramref name="folder"/>: a folder <see cref="UnixFiles.Folder"/> has checked, or null for the backend's own. The kind is
        /// set before <see cref="SharedBuffer.Open"/> writes it.
        /// </summary>
        internal CircularBuffer(string name, int nodeCount, int nodeBufferSize, int kind, string folder)
            : this(name, nodeCount, nodeBufferSize, true, CircularBufferOptions.InFolder(folder))
        {
            _kind = kind;
            Open();
        }

        private CircularBuffer(string name, int nodeCount, int nodeBufferSize, bool ownsSharedMemory, SharedMemoryOptions options)
            : base(name, NodeHeaderSize + (NodeSize * nodeCount) + (nodeCount * (long)nodeBufferSize), ownsSharedMemory, options)
        {
            #region Argument validation
            if (ownsSharedMemory && nodeCount < 2)
                throw new ArgumentOutOfRangeException("nodeCount", nodeCount, "The node count must be a minimum of 2.");
            else if (ownsSharedMemory && nodeBufferSize < 1)
                throw new ArgumentOutOfRangeException("nodeBufferSize", nodeBufferSize, "The node buffer size must be a minimum of 1.");
#if DEBUG
            else if (!ownsSharedMemory && (nodeCount != 0 || nodeBufferSize > 0))
                System.Diagnostics.Debug.Write("Node count and nodeBufferSize are ignored when opening an existing shared memory circular buffer.", "Warning");
#endif
            #endregion

            if (IsOwnerOfSharedMemory)
            {
                NodeCount = nodeCount;
                NodeBufferSize = nodeBufferSize;
                _requestedNodeCount = nodeCount;
                _requestedNodeBufferSize = nodeBufferSize;
            }

            // Each read once: the value checked is the value the instance uses. Nothing is created or opened yet
            var ringOptions = options as CircularBufferOptions;
            if (ringOptions != null)
            {
                CircularBufferFullMode fullMode = ringOptions.FullMode;
                if (fullMode != CircularBufferFullMode.Wait && fullMode != CircularBufferFullMode.Fail && fullMode != CircularBufferFullMode.DropOldest)
                    throw new ArgumentOutOfRangeException("options", fullMode, "FullMode is not a CircularBufferFullMode value.");
                int spinCount = ringOptions.SpinCount;
                if (spinCount < 0)
                    throw new ArgumentOutOfRangeException("options", spinCount, "SpinCount must be zero or more.");
                _fullMode = fullMode;
                _spinCount = spinCount;
            }

#if NET10_0_OR_GREATER
            // Asked of a delegate, which names the override it would call. A trimmed or Native AOT app keeps a delegate's
            // method, but not a subclass's methods for reflection to find by name.
            if (GetType() != typeof(CircularBuffer))
            {
                _overridesGetNodeForWriting = new GetNodeDelegate(GetNodeForWriting).Method.DeclaringType != typeof(CircularBuffer);
                _overridesGetNodeForReading = new GetNodeDelegate(GetNodeForReading).Method.DeclaringType != typeof(CircularBuffer);
            }
#else
            _overridesGetNodeForWriting = Overrides("GetNodeForWriting");
            _overridesGetNodeForReading = Overrides("GetNodeForReading");
#endif
        }

#if NET10_0_OR_GREATER
        private delegate Node* GetNodeDelegate(int timeout);
#else
        // Whether this instance's type overrides CircularBuffer's protected method of that name, which takes a timeout
        private bool Overrides(string methodName)
        {
            for (Type type = GetType(); type != typeof(CircularBuffer); type = type.BaseType)
            {
                MethodInfo method = type.GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, new[] { typeof(int) }, null);
                if (method != null && method.GetBaseDefinition().DeclaringType == typeof(CircularBuffer))
                    return true;
            }
            return false;
        }
#endif

        #endregion

        #region Open / Close

        internal override int BufferKind
        {
            get { return _kind; }
        }

        /// <summary>
        /// A ring opener opens only a ring: a <see cref="CircularBuffer"/>, or one of an <c>RpcBuffer</c> channel's rings. It refuses
        /// other kinds at once, before it waits for the node count.
        /// </summary>
        internal override bool AcceptsKind(int kind)
        {
            return kind == LayoutMarker.KindCircularBuffer || kind == LayoutMarker.KindRpcBufferRing;
        }

        /// <summary>
        /// Create-or-open checks a ring's node count and node size once <see cref="DoOpen"/> has read them
        /// (<see cref="CheckAttachedGeometry"/>), so not its size in bytes, which follows from them.
        /// </summary>
        internal override void CheckAttachedSize(long requestedBufferSize)
        {
        }

        /// <summary>
        /// Create-or-open's check of the ring it attached to: the node count and node size it read must be the constructor's.
        /// </summary>
        /// <exception cref="InvalidOperationException">They differ.</exception>
        internal override void CheckAttachedGeometry()
        {
            if (NodeCount != _requestedNodeCount || NodeBufferSize != _requestedNodeBufferSize)
                throw new InvalidOperationException(String.Format("The circular buffer \"{0}\" already exists with {1} nodes of {2} bytes, not {3} nodes of {4} bytes.",
                    Name, NodeCount, NodeBufferSize, _requestedNodeCount, _requestedNodeBufferSize));
        }

        /// <summary>
        /// Attempts to create the <see cref="EventWaitHandle"/> handles and initialise the node header and buffers.
        /// </summary>
        /// <returns>True if the events and nodes were initialised successfully.</returns>
        protected override bool DoOpen()
        {
            // Create signal events, in the buffer's folder
            _dataExists = NamedEvent.CreateOrOpen(Name + "_evt_dataexists", false, EventResetMode.AutoReset, UnixFolder);
            _dataExistsHandle = _dataExists.WaitHandle;
            _nodeAvailable = NamedEvent.CreateOrOpen(Name + "_evt_nodeavail", false, EventResetMode.AutoReset, UnixFolder);
            _nodeAvailableHandle = _nodeAvailable.WaitHandle;

            if (IsOwnerOfSharedMemory)
            {
                // The constructor's sizes, which an earlier open that attached to a ring already there replaced with the ones it found
                NodeCount = _requestedNodeCount;
                NodeBufferSize = _requestedNodeBufferSize;

                // Retrieve pointer to node header
                _nodeHeader = (NodeHeader*)(BufferStartPtr + NodeHeaderOffset);
                _nodeBufferOffset = NodeBufferOffset;

                // Initialise nodes entries first: an opener takes a non-zero NodeCount to mean the buffer is ready
                InitialiseLinkedListNodes();

                // Initialise the node header, writing NodeCount last
                InitialiseNodeHeader();
            }
            else
            {
                // Load the NodeHeader, waiting for the owner to finish initialising it, and check it before using it
                _nodeHeader = (NodeHeader*)(BufferStartPtr + NodeHeaderOffset);
                NodeCount = WaitForNodeCount();
                NodeBufferSize = _nodeHeader->NodeBufferSize;
                _nodeBufferOffset = NodeBufferOffset;
                CheckNodeHeader();
            }

            return true;
        }

        /// <summary>
        /// An opener's check of the node count and node size it read from the node header: at least 2 nodes of at least 1 byte, with
        /// the node list and the node buffers inside the buffer (BufferAndRingSafety FR-010).
        /// </summary>
        /// <exception cref="InvalidOperationException">The node header does not describe a circular buffer that fits.</exception>
        private void CheckNodeHeader()
        {
            if (NodeCount < 2 || NodeBufferSize < 1)
                throw new InvalidOperationException(String.Format("The circular buffer \"{0}\" is damaged: its header gives {1} nodes of {2} bytes, where a circular buffer has at least 2 nodes of at least 1 byte.", Name, NodeCount, NodeBufferSize));

            long nodeListEnd = NodeOffset + (long)NodeSize * NodeCount;
            long nodeBuffersEnd = _nodeBufferOffset + (long)NodeBufferSize * NodeCount;
            if (NodeOffset < 0 || _nodeBufferOffset < 0 || nodeListEnd > BufferSize || nodeBuffersEnd > BufferSize)
                throw new InvalidOperationException(String.Format("The circular buffer \"{0}\" is damaged: its header gives {1} nodes of {2} bytes, which need {3} bytes, but it holds {4}.", Name, NodeCount, NodeBufferSize, Math.Max(nodeListEnd, nodeBuffersEnd), BufferSize));
        }

        /// <summary>
        /// Reads the node count from the node header, waiting up to 1 s while it is 0 because the owner is still initialising the buffer,
        /// or where the open has a timeout, until it runs out. Only a buffer created by SharedMemory 2.3.x or earlier, which records no
        /// ready flag, can be opened before its node count is written.
        /// </summary>
        /// <exception cref="InvalidOperationException">The node count was still 0 after 1 s, or at the end of the open's timeout.</exception>
        /// <exception cref="OperationCanceledException">The open's token was cancelled.</exception>
        private int WaitForNodeCount()
        {
            // A fenced read, so that the node list and NodeBufferSize written before NodeCount are read after it
            int nodeCount = Interlocked.CompareExchange(ref _nodeHeader->NodeCount, 0, 0);
            if (nodeCount != 0)
                return nodeCount;

            OpenWait wait = CurrentOpenWait;
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while ((nodeCount = Interlocked.CompareExchange(ref _nodeHeader->NodeCount, 0, 0)) == 0)
            {
                if (wait.IsOver(waited, 1000))
                    throw new InvalidOperationException(String.Format("The circular buffer \"{0}\" is not ready: its node count was still 0 after waiting {1} for its owner to initialise it.", Name, wait.Waited(1000)));
                wait.Pause(1);
            }
            return nodeCount;
        }

        /// <summary>
        /// Initialises the node header within the shared memory. Only applicable if <see cref="SharedBuffer.IsOwnerOfSharedMemory"/> is true.
        /// </summary>
        private void InitialiseNodeHeader()
        {
            if (!IsOwnerOfSharedMemory)
                return;

            NodeHeader header = new NodeHeader();
            header.ReadStart = 0;
            header.ReadEnd = 0;
            header.WriteEnd = 0;
            header.WriteStart = 0;
            header.NodeBufferSize = NodeBufferSize;
            header.NodeCount = 0;
            base.Write<NodeHeader>(ref header, NodeHeaderOffset);

            // NodeCount goes last, with a full fence, so an opener that reads it non-zero also sees everything written before it
            Interlocked.Exchange(ref _nodeHeader->NodeCount, NodeCount);
        }

        /// <summary>
        /// Initialise the nodes of the circular linked-list. Only applicable if <see cref="SharedBuffer.IsOwnerOfSharedMemory"/> is true.
        /// </summary>
        private void InitialiseLinkedListNodes()
        {
            if (!IsOwnerOfSharedMemory)
                return;

            int N = 0;

            Node[] nodes = new Node[NodeCount];

            // First node
            nodes[N].Next = 1;
            nodes[N].Prev = NodeCount - 1;
            nodes[N].Offset = NodeBufferOffset;
            nodes[N].Index = N;
            // Middle nodes
            for (N = 1; N < NodeCount - 1; N++)
            {
                nodes[N].Next = N + 1;
                nodes[N].Prev = N - 1;
                nodes[N].Offset = NodeBufferOffset + (NodeBufferSize * N);
                nodes[N].Index = N;
            }
            // Last node
            nodes[N].Next = 0;
            nodes[N].Prev = NodeCount - 2;
            nodes[N].Offset = NodeBufferOffset + (NodeBufferSize * N);
            nodes[N].Index = N;

            // Write the nodes to the shared memory
            base.WriteArray<Node>(nodes, 0, nodes.Length, NodeOffset);
        }

        /// <summary>
        /// Stops the protected wait-handle properties returning the events. The events are closed with the mapping, once no read or
        /// write uses them. The shared memory could still be open within one or more other instances.
        /// </summary>
        protected override void DoClose()
        {
            _dataExistsHandle = null;
            _nodeAvailableHandle = null;
        }

        /// <summary>
        /// Closes the events and forgets the node header, once no read or write uses them, as the mapping is released.
        /// </summary>
        internal override void OnUnmap()
        {
            if (_dataExists != null)
            {
                _dataExists.Dispose();
                _dataExists = null;
            }
            if (_nodeAvailable != null)
            {
                _nodeAvailable.Dispose();
                _nodeAvailable = null;
            }

            _nodeHeader = null;
#if NET40Plus
            // No claim is live here, since each holds a lease on the mapping
            _claimStamps = null;
#endif
        }

        #endregion

        #region Node Writing

        /// <summary>
        /// Attempts to reserve a node from the linked-list for writing with the specified timeout.
        /// </summary>
        /// <param name="timeout">The number of milliseconds to wait if a node is not immediately available for writing.</param>
        /// <returns>An unsafe pointer to the node if successful, otherwise null: at the timeout, at once when the owner has shut down and no
        /// node is free, or when this instance is closed while the call waits.</returns>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>The node is valid until the buffer is closed: a subclass that writes to it itself must post it before Close is called, on
        /// this thread or another.</remarks>
        [Obsolete(NodeIsObsolete)]
        [EditorBrowsable(EditorBrowsableState.Never)]
        protected virtual Node* GetNodeForWriting(int timeout)
        {
            // The caller holds no lease on the mapping, as before
            int index;
            Reservation reservation;
            Node* node = TakeNodeForWriting(timeout, default(CancellationToken), out index, out reservation);
            if (node != null)
                Exit();
            return node;
        }

        /// <summary>
        /// The overloads' reservation of a node for writing: the node and its index, with a lease on the mapping, which the caller
        /// releases once it has posted the node; or null at the timeout, at once when the owner has shut down and no node is free, or
        /// when this instance is closed while the call waits.
        /// </summary>
        private Node* ReserveNodeForWriting(int timeout, out int index)
        {
            Reservation reservation;
            if (!_overridesGetNodeForWriting)
                return TakeNodeForWriting(timeout, default(CancellationToken), out index, out reservation);

            // A subclass's own reservation holds no lease of its own, so this one keeps the node it returns mapped until it is posted
            Enter();
            Node* node = null;
            index = -1;
            try
            {
                node = GetNodeForWriting(timeout);
                if (node != null)
                    index = IndexOf(node);
            }
            finally
            {
                if (index < 0)
                    Exit();
            }
            return node;
        }

        /// <summary>
        /// The index of a node that a subclass's <see cref="GetNodeForWriting"/> or <see cref="GetNodeForReading"/> returned: where it
        /// sits in the node list, which must be where <see cref="this[int]"/> puts that index.
        /// </summary>
        /// <exception cref="InvalidOperationException">The node is not one of this buffer's nodes.</exception>
        private int IndexOf(Node* node)
        {
            long index = node - this[0];
            if (index < 0 || index >= NodeCount || this[(int)index] != node)
                throw new InvalidOperationException(String.Format("The node a subclass reserved is not one of the circular buffer \"{0}\"'s nodes.", Name));
            return (int)index;
        }

        /// <summary>
        /// Reserves a node for writing, and returns it with a lease on the mapping for the caller to release. Each look at the ring
        /// holds a lease of its own, and a wait holds none, so that a wait never keeps a closed instance's mapping.
        /// </summary>
        /// <param name="timeout">The call's timeout in milliseconds.</param>
        /// <param name="cancellationToken">A TryWrite's token, looked at after each slice of the wait; today's calls give none.</param>
        /// <param name="index">The node's index.</param>
        /// <param name="reservation">Why there is a node or none: <see cref="Reservation.Taken"/>, <see cref="Reservation.TimedOut"/>,
        /// or <see cref="Reservation.Closed"/> when the owner has shut down or this instance was closed while the call waited.</param>
        /// <returns>The node, and its index in <paramref name="index"/>; or null at the timeout, at once when the owner has shut down
        /// and no node is free, or when this instance is closed while the call waits.</returns>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="OperationCanceledException">The token was cancelled while the call waited.</exception>
        /// <exception cref="InvalidOperationException">An index in the node header is outside the node list.</exception>
        private Node* TakeNodeForWriting(int timeout, CancellationToken cancellationToken, out int index, out Reservation reservation)
        {
            int count;
            return TakeNodesForWriting(timeout, cancellationToken, 1, out index, out count, out reservation);
        }

        /// <summary>
        /// <see cref="TakeNodeForWriting"/> for up to <paramref name="maxCount"/> nodes, taken with one compare-and-swap: the
        /// first node, its index, and in <paramref name="count"/> how many were taken, at least one, the free nodes at the look
        /// when there are fewer. When no node is free the call does what this instance's full mode says.
        /// </summary>
        /// <remarks>The node header's WriteStart is read before its ReadEnd. ReadEnd only moves forward, so one read late counts
        /// too few free nodes; the other order could count too many, and move WriteStart onto ReadEnd.</remarks>
        private Node* TakeNodesForWriting(int timeout, CancellationToken cancellationToken, int maxCount, out int index, out int count, out Reservation reservation)
        {
            index = -1;
            count = 0;
            long deadline = Deadline(timeout);
            int spins = SpinsNotCounted;
            int drops = 0;
            for (bool firstLook = true; ; firstLook = false)
            {
                if (!EnterForLook(firstLook))
                {
                    reservation = Reservation.Closed;
                    return null;
                }
                bool leased = false;
                bool lookAgain, dropped;
                NamedEvent nodeAvailable;
                try
                {
                    int blockIndex = HeaderIndex(_nodeHeader->WriteStart, "WriteStart");
                    Node* node = this[blockIndex];
                    int next = Next(blockIndex);
                    int readEnd = HeaderIndex(_nodeHeader->ReadEnd, "ReadEnd");
                    if (next != readEnd)
                    {
                        int taken = 1;
                        if (maxCount > 1)
                        {
                            // Every node up to the one before ReadEnd is free, and one node always stays free
                            taken = Math.Min(maxCount, (readEnd - blockIndex - 1 + NodeCount) % NodeCount);
                            next = After(blockIndex, taken);
                        }
#pragma warning disable 0420 // ignore ref to volatile warning - Interlocked API
                        if (Interlocked.CompareExchange(ref _nodeHeader->WriteStart, next, blockIndex) == blockIndex)
                        {
                            leased = true;
                            index = blockIndex;
                            count = taken;
                            reservation = Reservation.Taken;
                            if (maxCount > 1)
                                Stepped(RingStep.TookBatch);
                            return node;
                        }
#pragma warning restore 0420

                        // Another thread has already acquired this node for writing, try again.
                        continue;
                    }

                    // No room, and the owner has shut down (ShuttingDown): return now rather than wait
                    if (Header->Shutdown == 1)
                    {
                        reservation = Reservation.Closed;
                        return null;
                    }

                    // No room: what the full mode says
                    int full = WhenFull(readEnd, timeout, deadline, ref drops);
                    if (full == FullGiveUp)
                    {
                        reservation = Reservation.TimedOut;
                        return null;
                    }
                    lookAgain = full != FullWait;
                    dropped = full == FullDropped;
                    nodeAvailable = _nodeAvailable;
                }
                finally
                {
                    if (!leased)
                        Exit();
                }

                // A drop freed a node, or a reader took the item first: look again at once. A call that has just dropped an
                // item goes on to write whatever its token says; another looks at the token first
                if (lookAgain)
                {
                    if (!dropped)
                        cancellationToken.ThrowIfCancellationRequested();
                    continue;
                }

                // No room is available: look again a few times if the options say so, then wait for a reader to free a node
                if (spins != 0 && SpinBeforeWait(ref spins, timeout, deadline, cancellationToken))
                    continue;
                Stepped(RingStep.Waiting);
                if (!WaitBeforeNextLook(nodeAvailable, timeout, deadline, cancellationToken, out reservation))
                    return null;
            }
        }

        // What WhenFull tells a write that found no free node
        private const int FullWait = 0;
        private const int FullLookAgain = 1;
        private const int FullGiveUp = 2;
        private const int FullDropped = 3;

        /// <summary>
        /// What a write does that has found no free node, on a buffer whose owner has not shut down, as this instance's
        /// <see cref="CircularBufferFullMode"/> says. The caller holds a lease on the mapping.
        /// </summary>
        /// <param name="readEnd">The node header's ReadEnd as the caller's look read it, when the node after WriteStart was
        /// that one.</param>
        /// <param name="timeout">The call's timeout in milliseconds.</param>
        /// <param name="deadline">The call's deadline, from <see cref="Deadline"/>.</param>
        /// <param name="drops">How many nodes this call has dropped, which a drop adds one to.</param>
        /// <returns><see cref="FullWait"/> to wait for a reader, within the call's timeout; <see cref="FullLookAgain"/> to look
        /// again at once, since a node was freed or a reader took the item first; <see cref="FullDropped"/> to look again at
        /// once, having dropped an item; <see cref="FullGiveUp"/> to return as at the timeout.</returns>
        /// <remarks>
        /// <para>A drop is one more reader: it takes the oldest item with the compare-and-swap a reader makes, so an item a
        /// reader took first is the reader's, and returns its node unread. It drops only while no read is in progress, since
        /// ReadEnd moves forward only over nodes returned in order: behind a reader part-way through an older item a drop would
        /// free nothing, and the write waits for that reader instead.</para>
        /// <para>Whether a read is in progress is judged against the ReadEnd the caller's look read, not one read again. ReadStart
        /// and that ReadEnd then sat together from the look to the swap, so the buffer was still full when the item was taken; a
        /// ReadEnd read again could match after a reader took and returned the oldest item, and a second item would go with a
        /// node already free.</para>
        /// <para>The node a drop frees goes to whichever writer takes it first, so one call may drop more than once. It drops at
        /// most as many nodes as the buffer has, and after its first drop none past its deadline.</para>
        /// </remarks>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private int WhenFull(int readEnd, int timeout, long deadline, ref int drops)
        {
            Stepped(RingStep.FoundNothing);
            if (_fullMode == CircularBufferFullMode.Wait)
                return FullWait;
            if (_fullMode == CircularBufferFullMode.Fail)
                return FullGiveUp;

            int readStart = HeaderIndex(_nodeHeader->ReadStart, "ReadStart");
            if (readStart != readEnd || readStart == HeaderIndex(_nodeHeader->WriteEnd, "WriteEnd"))
            {
                // A read is in progress, or writers hold every node: wait. But a ReadEnd that has moved since the look is a
                // node freed since then, by a reader or by another writer's drop: look again at once, within the timeout
                return HeaderIndex(_nodeHeader->ReadEnd, "ReadEnd") != readEnd ? LookAgainInTime(timeout, deadline) : FullWait;
            }
            if (drops >= NodeCount || (drops > 0 && timeout > 0 && System.Diagnostics.Stopwatch.GetTimestamp() >= deadline))
                return FullGiveUp;

            Node* node = this[readStart];
#pragma warning disable 0420 // ignore ref to volatile warning - Interlocked API
            if (Interlocked.CompareExchange(ref _nodeHeader->ReadStart, Next(readStart), readStart) != readStart)
                return LookAgainInTime(timeout, deadline);
#pragma warning restore 0420

            // An empty node, from a write that failed or wrote nothing, is no item
            bool item = Clamp(node->AmountWritten) != 0;
            ReturnDroppedNode(node);
            drops++;
            if (item)
                Interlocked.Increment(ref _droppedItemCount);
            Stepped(RingStep.Dropped);
            return FullDropped;
        }

        /// <summary>
        /// <see cref="FullLookAgain"/> while the call has time left; <see cref="FullWait"/> once its deadline has passed, where
        /// the wait ends the call. Other writers and readers could otherwise keep a call looking past its timeout.
        /// </summary>
        private static int LookAgainInTime(int timeout, long deadline)
        {
            return timeout > 0 && System.Diagnostics.Stopwatch.GetTimestamp() >= deadline ? FullWait : FullLookAgain;
        }

        /// <summary>
        /// <see cref="ReturnNode"/> for a node that a drop took: makes it available for writing without setting the "node
        /// available" event for it.
        /// </summary>
        /// <remarks>The write that dropped the item takes the node itself at its next look. Setting the event first would
        /// hand the node to a second writer waiting on it, time after time, while this one dropped again for each. The event
        /// is still set for a node past the dropped one, which a reader returned and this walk frees. A subclass that
        /// overrides <see cref="ReturnNode"/> is given the node, as it is given the node of a read.</remarks>
        private void ReturnDroppedNode(Node* node)
        {
            if (Overrides(ref _overridesReturnNode, "ReturnNode"))
            {
                ReturnNode(node);
                return;
            }

            node->AmountWritten = 0;
#pragma warning disable 0420 // ignore ref to volatile warning - Interlocked API
            Interlocked.Exchange(ref node->DoneRead, 1);

            bool writerAtTheBoundary = false;
            for (int freed = 0; ; )
            {
                int blockIndex = HeaderIndex(_nodeHeader->ReadEnd, "ReadEnd");
                node = this[blockIndex];
                if (Interlocked.CompareExchange(ref node->DoneRead, 0, 1) != 1)
                    break;

                if (Interlocked.CompareExchange(ref _nodeHeader->ReadEnd, Next(blockIndex), blockIndex) != blockIndex)
                {
                    // The flag was the node's next return, made before ReadEnd came round to it: give it back
                    Interlocked.Exchange(ref node->DoneRead, 1);
                    continue;
                }

                // The first node freed is the dropped one, unless another reader's walk freed it first: then the event is
                // not set for the next node either, and a writer waiting for it looks again within its slice
                if (freed++ > 0 && Prev(blockIndex) == HeaderIndex(_nodeHeader->WriteStart, "WriteStart"))
                    writerAtTheBoundary = true;
            }
#pragma warning restore 0420

            if (writerAtTheBoundary)
                _nodeAvailable.Set();
        }

        // Whether this instance's type overrides ReturnNode: 0 until a batch or a drop first asks, then 1 for no and 2 for yes
        private int _overridesReturnNode;

        /// <summary>
        /// Whether this instance's type overrides <see cref="PostNode"/> or <see cref="ReturnNode"/>, asked once and kept in
        /// <paramref name="known"/>.
        /// </summary>
        private bool Overrides(ref int known, string methodName)
        {
            int overrides = known;
            if (overrides == 0)
            {
                overrides = 1;
                if (GetType() != typeof(CircularBuffer))
                {
#if NET10_0_OR_GREATER
                    // Asked of a delegate, as the constructor asks for the reservations
                    NodeDelegate method = methodName == "PostNode" ? new NodeDelegate(PostNode) : new NodeDelegate(ReturnNode);
                    if (method.Method.DeclaringType != typeof(CircularBuffer))
                        overrides = 2;
#else
                    for (Type type = GetType(); type != typeof(CircularBuffer) && overrides == 1; type = type.BaseType)
                    {
                        MethodInfo method = type.GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, new[] { typeof(Node*) }, null);
                        if (method != null && method.GetBaseDefinition().DeclaringType == typeof(CircularBuffer))
                            overrides = 2;
                    }
#endif
                }
                known = overrides;
            }
            return overrides == 2;
        }

#if NET10_0_OR_GREATER
        private delegate void NodeDelegate(Node* node);
#endif

        // A call's spins before it has found nothing for the first time, when its budget is counted
        private const int SpinsNotCounted = -1;

        /// <summary>
        /// One pause of a call that has found nothing and has not waited yet, when the options' spin count allows one: the call
        /// then looks again in place of waiting. The pauses double from 1 to 64 iterations.
        /// </summary>
        /// <param name="spins">The looks the call may still make before its first wait: <see cref="SpinsNotCounted"/> at its
        /// first miss, and 0 once it has made them all, which it stays at however long the call then waits.</param>
        /// <param name="timeout">The call's timeout in milliseconds. A call with a timeout of 0 never waits, so it never spins.</param>
        /// <param name="deadline">The call's deadline, from <see cref="Deadline"/>, which ends the spinning.</param>
        /// <param name="cancellationToken">A Try call's token, looked at after the last pause, or at the deadline.</param>
        /// <returns>true to look again; false to wait.</returns>
        /// <exception cref="OperationCanceledException">The token was cancelled by the end of the last pause.</exception>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private bool SpinBeforeWait(ref int spins, int timeout, long deadline, CancellationToken cancellationToken)
        {
            if (spins == SpinsNotCounted)
            {
                // On one processor nothing can change while this thread spins
                spins = 0;
                if (_spinCount > 0 && (timeout > 0 || timeout == Timeout.Infinite))
                {
                    Func<int> processors = RingProcessorCount;
                    if ((processors != null ? processors() : ProcessorCount) > 1)
                        spins = _spinCount;
                }
            }
            if (spins == 0)
                return false;
            if (timeout > 0 && System.Diagnostics.Stopwatch.GetTimestamp() >= deadline)
            {
                spins = 0;
                cancellationToken.ThrowIfCancellationRequested();
                return false;
            }

            int made = _spinCount - spins;
            Thread.SpinWait(made < 6 ? 1 << made : 64);
            if (--spins == 0)
                cancellationToken.ThrowIfCancellationRequested();
            return true;
        }

        /// <summary>
        /// Tells a test's <see cref="RingStepped"/> what a reservation has just done.
        /// </summary>
        private void Stepped(RingStep step)
        {
            Action<string, RingStep> stepped = RingStepped;
            if (stepped != null)
                stepped(Name, step);
        }

        /// <summary>
        /// The node <paramref name="count"/> nodes after node <paramref name="index"/> in the ring, for a count up to the node count.
        /// </summary>
        private int After(int index, int count)
        {
            index += count;
            return index >= NodeCount ? index - NodeCount : index;
        }

        /// <summary>
        /// Waits on one of the buffer's events before a call's next look at the ring, asking for at most <see cref="WaitSlice"/> ms and
        /// no later than the call's deadline. A post or a return sets an event only for a waiter at the boundary, and one set wakes
        /// one waiter, so the call looks again after each slice whether or not the event was set. The look after the last slice is
        /// the call's last look, at its deadline.
        /// </summary>
        /// <param name="namedEvent">The event, which the call took while it held its lease. A Close since then may have released it
        /// with the mapping.</param>
        /// <param name="timeout">The call's timeout in milliseconds.</param>
        /// <param name="deadline">The call's deadline, from <see cref="Deadline"/>.</param>
        /// <param name="cancellationToken">A Try call's token, looked at after the slice; today's calls give none.</param>
        /// <param name="reservation">When this returns false, why: <see cref="Reservation.TimedOut"/> at the deadline, or
        /// <see cref="Reservation.Closed"/> if this instance was closed while the call waited.</param>
        /// <returns>false, without waiting, once the deadline has passed or for a timeout of 0: the look just made was the last. Also
        /// false if this instance was closed while the call waited.</returns>
        /// <exception cref="OperationCanceledException">The token was cancelled by the end of the slice.</exception>
        private bool WaitBeforeNextLook(NamedEvent namedEvent, int timeout, long deadline, CancellationToken cancellationToken, out Reservation reservation)
        {
            reservation = Reservation.TimedOut;
            int wait;
            if (timeout == Timeout.Infinite)
                wait = WaitSlice;
            else if (timeout < 0)
                wait = timeout; // refused by the wait with ArgumentOutOfRangeException, as before
            else if (timeout == 0)
                return false;
            else
            {
                long left = deadline - System.Diagnostics.Stopwatch.GetTimestamp();
                if (left <= 0)
                    return false;
                // Rounded up, so that the last look comes at the deadline, not before it
                long leftMs = (left * 1000 + System.Diagnostics.Stopwatch.Frequency - 1) / System.Diagnostics.Stopwatch.Frequency;
                wait = leftMs < WaitSlice ? (int)leftMs : WaitSlice;
            }
            try
            {
                namedEvent.WaitOne(wait);
            }
            catch (ObjectDisposedException)
            {
                // This instance was closed while the call waited, which released the event with the mapping
                reservation = Reservation.Closed;
                return false;
            }
            // A cancel is seen within one slice. The call holds no node and no lease here, so throwing leaves the ring as it was
            cancellationToken.ThrowIfCancellationRequested();
            return true;
        }

        // The longest wait a waiting call asks for before it looks at the ring again. Where the system timer is coarser, as on Windows
        // (about 15.6 ms by default), the wait lasts a tick.
        private const int WaitSlice = 10;

        /// <summary>
        /// Takes a lease on the mapping for a look at the ring. A call's first look throws if this instance is closed, as any call
        /// after Close does; a later look finds that it was closed while the call waited, and the call then returns as at its timeout.
        /// </summary>
        /// <returns>true with the lease taken; false, for a later look, if this instance is closed.</returns>
        /// <exception cref="ObjectDisposedException">This instance is closed, at the call's first look.</exception>
        private bool EnterForLook(bool firstLook)
        {
            if (!firstLook)
                return TryEnter();
            Enter();
            return true;
        }

        /// <summary>
        /// When a call with this timeout gives up, as a <see cref="System.Diagnostics.Stopwatch"/> timestamp: the timeout is for the
        /// whole call, however often it waits.
        /// </summary>
        /// <param name="timeout">The call's timeout in milliseconds.</param>
        /// <returns>The deadline, or 0 for a timeout of 0, <see cref="Timeout.Infinite"/> or below, which have none.</returns>
        private static long Deadline(int timeout)
        {
            if (timeout <= 0)
                return 0;
            return System.Diagnostics.Stopwatch.GetTimestamp() + timeout * System.Diagnostics.Stopwatch.Frequency / 1000;
        }

        /// <summary>
        /// Makes a node available for reading after writing is complete
        /// </summary>
        /// <param name="node">An unsafe pointer to the node to return</param>
        /// <exception cref="InvalidOperationException">An index in the node header is outside the node list.</exception>
        [Obsolete(NodeIsObsolete)]
        [EditorBrowsable(EditorBrowsableState.Never)]
        protected virtual void PostNode(Node* node)
        {
            // Set the write flag for this node (the node is reserved so no need for locks). The exchange is a full fence: the node's
            // data and AmountWritten are visible before the flag, and the flag before the loads of WriteEnd below.
#pragma warning disable 0420 // ignore ref to volatile warning - Interlocked API
            Interlocked.Exchange(ref node->DoneWrite, 1);
#pragma warning restore 0420

            // Move the write pointer as far forward as we can
            // always starting from WriteEnd to make all contiguous
            // completed nodes available for reading.
            for (; ; )
            {
                int blockIndex = HeaderIndex(_nodeHeader->WriteEnd, "WriteEnd");
                node = this[blockIndex];
#pragma warning disable 0420 // ignore ref to volatile warning - Interlocked API
                if (Interlocked.CompareExchange(ref node->DoneWrite, 0, 1) != 1)
                {
                    // If we get here then another thread either another thread
                    // has already moved the write index or we have moved forward 
                    // as far as we can
                    return;
                }

                // Move the pointer one forward
                if (Interlocked.CompareExchange(ref _nodeHeader->WriteEnd, Next(blockIndex), blockIndex) != blockIndex)
                {
                    // WriteEnd moved on between its read and the flag's swap, so the flag was not for that pass: it is the node's
                    // next post, made before WriteEnd came round to it. Give it back, or WriteEnd would stop there for good
                    Interlocked.Exchange(ref node->DoneWrite, 1);
                    continue;
                }
#pragma warning restore 0420

                // Signal the "data exists" event if read threads are waiting
                if (blockIndex == HeaderIndex(_nodeHeader->ReadStart, "ReadStart"))
                    _dataExists.Set();
            }
        }

        /// <summary>
        /// The node after node <paramref name="index"/> in the ring, as every creator links them; the node's own Next is not read
        /// (BufferAndRingSafety FR-010).
        /// </summary>
        private int Next(int index)
        {
            return index + 1 == NodeCount ? 0 : index + 1;
        }

        /// <summary>
        /// The node before node <paramref name="index"/> in the ring, as every creator links them; the node's own Prev is not read.
        /// </summary>
        private int Prev(int index)
        {
            return index == 0 ? NodeCount - 1 : index - 1;
        }

        /// <summary>
        /// An index read from the node header, checked against the node list (BufferAndRingSafety FR-010).
        /// </summary>
        /// <exception cref="InvalidOperationException">The index is outside 0 to <see cref="NodeCount"/> - 1.</exception>
        private int HeaderIndex(int index, string field)
        {
            if (index < 0 || index >= NodeCount)
                throw new InvalidOperationException(String.Format("The circular buffer \"{0}\" is damaged: its {1} is {2}, outside 0 to {3}.", Name, field, index, NodeCount - 1));
            return index;
        }

        /// <summary>
        /// Where node <paramref name="index"/>'s buffer starts, from <see cref="SharedBuffer.BufferStartPtr"/>: computed from the index,
        /// as every creator lays the buffers out, not read from the node's Offset (BufferAndRingSafety FR-010).
        /// </summary>
        private long NodeBufferPosition(int index)
        {
            return _nodeBufferOffset + (long)NodeBufferSize * index;
        }

        /// <summary>
        /// An amount of a node's buffer, limited to 0 to <see cref="NodeBufferSize"/>: an AmountWritten read from shared memory, or
        /// one about to be written there (BufferAndRingSafety FR-010).
        /// </summary>
        private int Clamp(int amount)
        {
            if (amount > NodeBufferSize)
                amount = NodeBufferSize;
            return amount < 0 ? 0 : amount;
        }

#if !NET40Plus
#pragma warning disable CS1574 // the docs name TryRead and TryWrite, which every build but this one has
#endif
        /// <summary>
        /// Writes the byte array buffer to the next available node for writing
        /// </summary>
        /// <param name="source">Reference to the buffer to write</param>
        /// <param name="startIndex">The index within the buffer to start writing from</param>
        /// <param name="timeout">The maximum number of milliseconds to wait for a node to become available for writing (default 1000ms)</param>
        /// <returns>The number of bytes written</returns>
        /// <remarks>The maximum number of bytes that can be written is the minimum of the length of <paramref name="source"/> and <see cref="NodeBufferSize"/>. What the call does when no node is free follows this instance's <see cref="CircularBufferOptions.FullMode"/>: by default it waits, up to <paramref name="timeout"/>.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="source"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="startIndex"/> is negative or greater than the length of <paramref name="source"/>.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <seealso cref="TryWrite{T}(T[], TimeSpan, CancellationToken)"/>
        public virtual int Write(byte[] source, int startIndex = 0, int timeout = 1000)
        {
            CheckArray(source, startIndex, "source");

            // Grab a node for writing, and a lease on the mapping until it is posted
            int index;
            Node* node = ReserveNodeForWriting(timeout, out index);
            if (node == null) return 0;

            int amount = 0;
            try
            {
                // Copy the data
                int count = Math.Min(source.Length - startIndex, NodeBufferSize);
                Marshal.Copy(source, startIndex, new IntPtr(BufferStartPtr + NodeBufferPosition(index)), count);
                amount = count;
            }
            finally
            {
                // Writing is complete, make readable; a copy that failed posts the node empty
                PostAndExit(node, amount);
            }
            return amount;
        }

        /// <summary>
        /// Writes the structure array buffer to the next available node for writing
        /// </summary>
        /// <param name="source">Reference to the buffer to write</param>
        /// <param name="startIndex">The index within the buffer to start writing from</param>
        /// <param name="timeout">The maximum number of milliseconds to wait for a node to become available for writing (default 1000ms)</param>
        /// <returns>The number of elements written</returns>
        /// <remarks>The maximum number of elements that can be written is the minimum of the length of <paramref name="source"/> subtracted by <paramref name="startIndex"/> and <see cref="NodeBufferSize"/> divided by <code>FastStructure.SizeOf&gt;T&lt;()</code>. What the call does when no node is free follows this instance's <see cref="CircularBufferOptions.FullMode"/>: by default it waits, up to <paramref name="timeout"/>.</remarks>        
        /// <exception cref="ArgumentNullException"><paramref name="source"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="startIndex"/> is negative or greater than the length of <paramref name="source"/>.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <seealso cref="TryWrite{T}(T[], TimeSpan, CancellationToken)"/>
        /// <seealso cref="TryWrite{T}(ArraySegment{T}, TimeSpan, CancellationToken)"/>
        public virtual int Write<T>(T[] source, int startIndex = 0, int timeout = 1000)
            where T : struct
        {
            CheckArray(source, startIndex, "source");
            // Before the node too: FastStructure throws here for a type it cannot copy
            int elementSize = FastStructure.SizeOf<T>();

            // Grab a node for writing, and a lease on the mapping until it is posted
            int index;
            Node* node = ReserveNodeForWriting(timeout, out index);
            if (node == null) return 0;

            int count = 0;
            try
            {
                // Write the data using the FastStructure class (much faster than the MemoryMappedViewAccessor WriteArray<T> method)
                int toWrite = Math.Min(source.Length - startIndex, NodeBufferSize / elementSize);
                WriteArrayLeased<T>(source, startIndex, toWrite, NodeBufferPosition(index));
                count = toWrite;
            }
            finally
            {
                // Writing is complete, make node readable; a copy that failed posts the node empty
                PostAndExit(node, count * elementSize);
            }
            return count;
        }

        /// <summary>
        /// Writes the structure to the next available node for writing
        /// </summary>
        /// <typeparam name="T">The structure type to be written</typeparam>
        /// <param name="source">The structure to be written</param>
        /// <param name="timeout">The maximum number of milliseconds to wait for a node to become available for writing (default 1000ms)</param>
        /// <returns>The number of bytes written - larger than 0 if successful</returns>
        /// <remarks>What the call does when no node is free follows this instance's <see cref="CircularBufferOptions.FullMode"/>: by default it waits, up to <paramref name="timeout"/>.</remarks>
        /// <exception cref="ArgumentOutOfRangeException">If the size of the <typeparamref name="T"/> structure is larger than <see cref="NodeBufferSize"/>.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <seealso cref="TryWrite{T}(ref T, TimeSpan, CancellationToken)"/>
        public virtual int Write<T>(ref T source, int timeout = 1000)
            where T : struct
        {
            int structSize = FastStructure.SizeOf<T>();
            if (structSize > NodeBufferSize)
                throw new ArgumentOutOfRangeException("T", "The size of structure " + typeof(T).Name + " is larger than NodeBufferSize");

            // Attempt to retrieve a node for writing, and a lease on the mapping until it is posted
            int index;
            Node* node = ReserveNodeForWriting(timeout, out index);
            if (node == null) return 0;

            int amount = 0;
            try
            {
                // Copy the data using the MemoryMappedViewAccessor
                WriteStructureLeased<T>(ref source, NodeBufferPosition(index));
                amount = structSize;
            }
            finally
            {
                // Make the node readable; a copy that failed posts it empty
                PostAndExit(node, amount);
            }
            return amount;
        }

        /// <summary>
        /// Writes <paramref name="length"/> bytes from <paramref name="source"/> to the next available node for writing
        /// </summary>
        /// <param name="source">Pointer to the buffer to copy</param>
        /// <param name="timeout">The maximum number of milliseconds to wait for a node to become available (default 1000ms)</param>
        /// <param name="length">The number of bytes to attempt to write</param>
        /// <returns>The number of bytes written</returns>
        /// <remarks>The maximum number of bytes that can be written is the minimum of <paramref name="length"/> and <see cref="NodeBufferSize"/>. What the call does when no node is free follows this instance's <see cref="CircularBufferOptions.FullMode"/>: by default it waits, up to <paramref name="timeout"/>.</remarks>        
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <seealso cref="TryWrite(IntPtr, int, TimeSpan, CancellationToken)"/>
        public virtual int Write(IntPtr source, int length, int timeout = 1000)
        {
            CheckLength(length);

            // Grab a node for writing, and a lease on the mapping until it is posted
            int index;
            Node* node = ReserveNodeForWriting(timeout, out index);
            if (node == null) return 0;

            int amount = 0;
            try
            {
                // Copy the data
                int count = Math.Min(length, NodeBufferSize);
                WriteLeased(source, count, NodeBufferPosition(index));
                amount = count;
            }
            finally
            {
                // Writing is complete, make readable; a copy that failed posts the node empty
                PostAndExit(node, amount);
            }
            return amount;
        }

        /// <summary>
        /// Reserves a node for writing and then calls the provided <paramref name="writeFunc"/> to perform the write operation.
        /// </summary>
        /// <param name="writeFunc">A function to used to write to the node's buffer. The first parameter is a pointer to the node's buffer. 
        /// The provided function should return the number of bytes written.</param>
        /// <param name="timeout">The maximum number of milliseconds to wait for a node to become available for writing (default 1000ms)</param>
        /// <returns>The number of bytes written: what <paramref name="writeFunc"/> returned, limited to 0 to <see cref="NodeBufferSize"/></returns>
        /// <remarks>The pointer stays valid until <paramref name="writeFunc"/> returns, even if the buffer is closed meanwhile. What the call does when no node is free follows this instance's <see cref="CircularBufferOptions.FullMode"/>: by default it waits, up to <paramref name="timeout"/>.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="writeFunc"/> is null.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <seealso cref="TryWrite(Func{IntPtr, int, int}, out int, TimeSpan, CancellationToken)"/>
        public virtual int Write(Func<IntPtr, int> writeFunc, int timeout = 1000)
        {
            if (writeFunc == null)
                throw new ArgumentNullException("writeFunc");

            // Grab a node for writing, and a lease on the mapping until it is posted
            int index;
            Node* node = ReserveNodeForWriting(timeout, out index);
            if (node == null) return 0;

            int amount = 0;
            try
            {
                // Pass destination IntPtr to custom write function, and hold what it says it wrote to the node's size
                amount = Clamp(writeFunc(new IntPtr(BufferStartPtr + NodeBufferPosition(index))));
            }
            finally
            {
                // Writing is complete, make readable; a callback that threw posts the node empty
                PostAndExit(node, amount);
            }
            return amount;
        }
#if !NET40Plus
#pragma warning restore CS1574
#endif

        /// <summary>
        /// Posts a node an overload reserved, holding <paramref name="amount"/> bytes, 0 for a write that failed, and releases the
        /// overload's lease on the mapping.
        /// </summary>
        private void PostAndExit(Node* node, int amount)
        {
            try
            {
                node->AmountWritten = Clamp(amount);
                PostNode(node);
            }
            finally
            {
                Exit();
            }
        }

        /// <summary>
        /// The check of an array and a start index in it that each array overload makes before it reserves a node, so that a bad
        /// argument leaves the ring as it was. A start index equal to the array's length copies nothing.
        /// </summary>
        private static void CheckArray(Array array, int startIndex, string paramName)
        {
            if (array == null)
                throw new ArgumentNullException(paramName);
            if (startIndex < 0 || startIndex > array.Length)
                throw new ArgumentOutOfRangeException("startIndex", startIndex, "The start index must be from 0 to the array's length, " + array.Length + ".");
        }

#if NET40Plus
        /// <summary>
        /// Writes all of <paramref name="source"/> to the next free node, as one item.
        /// </summary>
        /// <typeparam name="T">The element type. A byte array is written as <c>TryWrite&lt;byte&gt;</c>, which C# infers.</typeparam>
        /// <param name="source">The elements to write. An empty array writes an empty item, which readers skip.</param>
        /// <param name="timeout">How long to wait for a free node, for the whole call: <see cref="TimeSpan.Zero"/> to look once,
        /// <c>Timeout.InfiniteTimeSpan</c> (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds,
        /// truncated to whole milliseconds.</param>
        /// <param name="cancellationToken">Cancels the wait for a free node.</param>
        /// <returns><see cref="CircularBufferStatus.Ok"/> once the item is written; <see cref="CircularBufferStatus.TimedOut"/>
        /// if no node was free by the timeout; <see cref="CircularBufferStatus.Closed"/> if no node is free and the owner has shut
        /// the buffer down, or this instance was closed while the call waited. Nothing is written unless the call returns
        /// <see cref="CircularBufferStatus.Ok"/>.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="source"/> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="source"/>'s elements, at <c>FastStructure.SizeOf&lt;T&gt;()</c>
        /// bytes each, do not fit in one node: they hold more than <see cref="NodeBufferSize"/> bytes.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is below zero and not
        /// <c>Timeout.InfiniteTimeSpan</c>, or over <see cref="int.MaxValue"/> milliseconds.</exception>
        /// <exception cref="NotSupportedException">This instance's type overrides <see cref="GetNodeForWriting"/>, which takes an
        /// <see cref="int"/> timeout and no token; <see cref="Write{T}(T[], int, int)"/> writes through the override.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, or
        /// while it waited. Nothing was written.</exception>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>The arguments are checked first, then the token, before anything waits. A cancel is seen within one slice of
        /// the wait: 10 ms, or a tick of the system timer where that is longer (about 15.6 ms on Windows by default). Once the call
        /// has a node, it writes the item and returns <see cref="CircularBufferStatus.Ok"/>, whatever the token does meanwhile.
        /// After the owner has shut down, a write that finds a free node still writes, as <see cref="Write{T}(T[], int, int)"/>
        /// does. What the call does when no node is free follows this instance's
        /// <see cref="CircularBufferOptions.FullMode"/>: by default it waits, up to <paramref name="timeout"/>.</remarks>
        public CircularBufferStatus TryWrite<T>(T[] source, TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
            where T : struct
        {
            if (source == null)
                throw new ArgumentNullException("source");
            return TryWriteElements(source, 0, source.Length, timeout, cancellationToken);
        }

        /// <summary>
        /// Writes all of the elements in <paramref name="source"/> to the next free node, as one item.
        /// </summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <param name="source">The elements to write: <see cref="ArraySegment{T}.Count"/> of them, from
        /// <see cref="ArraySegment{T}.Offset"/> on. An empty segment writes an empty item, which readers skip.</param>
        /// <param name="timeout">How long to wait for a free node, for the whole call: <see cref="TimeSpan.Zero"/> to look once,
        /// <c>Timeout.InfiniteTimeSpan</c> (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds,
        /// truncated to whole milliseconds.</param>
        /// <param name="cancellationToken">Cancels the wait for a free node.</param>
        /// <returns><see cref="CircularBufferStatus.Ok"/> once the item is written; <see cref="CircularBufferStatus.TimedOut"/>
        /// if no node was free by the timeout; <see cref="CircularBufferStatus.Closed"/> if no node is free and the owner has shut
        /// the buffer down, or this instance was closed while the call waited.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="source"/>'s array is null, as in a default segment.</exception>
        /// <exception cref="ArgumentException">The segment's elements do not fit in one node.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is out of range.</exception>
        /// <exception cref="NotSupportedException">This instance's type overrides <see cref="GetNodeForWriting"/>.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, or
        /// while it waited. Nothing was written.</exception>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>As <see cref="TryWrite{T}(T[], TimeSpan, CancellationToken)"/>.</remarks>
        public CircularBufferStatus TryWrite<T>(ArraySegment<T> source, TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
            where T : struct
        {
            if (source.Array == null)
                throw new ArgumentNullException("source");
            return TryWriteElements(source.Array, source.Offset, source.Count, timeout, cancellationToken);
        }

        /// <summary>
        /// Writes the structure <paramref name="source"/> to the next free node, as one item of <c>FastStructure.SizeOf&lt;T&gt;()</c>
        /// bytes.
        /// </summary>
        /// <typeparam name="T">The structure type.</typeparam>
        /// <param name="source">The structure to write.</param>
        /// <param name="timeout">How long to wait for a free node, for the whole call: <see cref="TimeSpan.Zero"/> to look once,
        /// <c>Timeout.InfiniteTimeSpan</c> (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds,
        /// truncated to whole milliseconds.</param>
        /// <param name="cancellationToken">Cancels the wait for a free node.</param>
        /// <returns><see cref="CircularBufferStatus.Ok"/> once the item is written; <see cref="CircularBufferStatus.TimedOut"/>
        /// if no node was free by the timeout; <see cref="CircularBufferStatus.Closed"/> if no node is free and the owner has shut
        /// the buffer down, or this instance was closed while the call waited.</returns>
        /// <exception cref="ArgumentException"><typeparamref name="T"/> is bigger than <see cref="NodeBufferSize"/>, where
        /// <see cref="Write{T}(ref T, int)"/> throws <see cref="ArgumentOutOfRangeException"/>, which derives from
        /// <see cref="ArgumentException"/>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is out of range.</exception>
        /// <exception cref="NotSupportedException">This instance's type overrides <see cref="GetNodeForWriting"/>.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, or
        /// while it waited. Nothing was written.</exception>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>As <see cref="TryWrite{T}(T[], TimeSpan, CancellationToken)"/>.</remarks>
        public CircularBufferStatus TryWrite<T>(ref T source, TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
            where T : struct
        {
            int structSize = FastStructure.SizeOf<T>();
            if (structSize > NodeBufferSize)
                throw StructureTooBigForANode(typeof(T), structSize);

            int index;
            CircularBufferStatus status;
            Node* node = TryReserveNodeForWriting(timeout, cancellationToken, out index, out status);
            if (node == null)
                return status;

            int amount = 0;
            try
            {
                WriteStructureLeased<T>(ref source, NodeBufferPosition(index));
                amount = structSize;
            }
            finally
            {
                // A copy that failed posts the node empty
                PostAndExit(node, amount);
            }
            return CircularBufferStatus.Ok;
        }

        /// <summary>
        /// Writes <paramref name="length"/> bytes from <paramref name="source"/> to the next free node, as one item.
        /// </summary>
        /// <param name="source">Where the bytes to write start.</param>
        /// <param name="length">How many bytes to write, from 0 to <see cref="NodeBufferSize"/>. 0 writes an empty item, which
        /// readers skip.</param>
        /// <param name="timeout">How long to wait for a free node, for the whole call: <see cref="TimeSpan.Zero"/> to look once,
        /// <c>Timeout.InfiniteTimeSpan</c> (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds,
        /// truncated to whole milliseconds.</param>
        /// <param name="cancellationToken">Cancels the wait for a free node.</param>
        /// <returns><see cref="CircularBufferStatus.Ok"/> once the item is written; <see cref="CircularBufferStatus.TimedOut"/>
        /// if no node was free by the timeout; <see cref="CircularBufferStatus.Closed"/> if no node is free and the owner has shut
        /// the buffer down, or this instance was closed while the call waited.</returns>
        /// <exception cref="ArgumentException"><paramref name="length"/> is over <see cref="NodeBufferSize"/>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative, or <paramref name="timeout"/> is
        /// out of range.</exception>
        /// <exception cref="NotSupportedException">This instance's type overrides <see cref="GetNodeForWriting"/>.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, or
        /// while it waited. Nothing was written.</exception>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>As <see cref="TryWrite{T}(T[], TimeSpan, CancellationToken)"/>.</remarks>
        public CircularBufferStatus TryWrite(IntPtr source, int length, TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
        {
            CheckLength(length);
            if (length > NodeBufferSize)
                throw TooBigForANode(length, "length");

            int index;
            CircularBufferStatus status;
            Node* node = TryReserveNodeForWriting(timeout, cancellationToken, out index, out status);
            if (node == null)
                return status;

            int amount = 0;
            try
            {
                WriteLeased(source, length, NodeBufferPosition(index));
                amount = length;
            }
            finally
            {
                // A copy that failed posts the node empty
                PostAndExit(node, amount);
            }
            return CircularBufferStatus.Ok;
        }

        /// <summary>
        /// Reserves the next free node and calls <paramref name="writeFunc"/> to write the item into it.
        /// </summary>
        /// <param name="writeFunc">Writes the item: it gets the node's buffer and its size, <see cref="NodeBufferSize"/>, and
        /// returns how many bytes it wrote.</param>
        /// <param name="length">The item's size in bytes: what <paramref name="writeFunc"/> returned, held to 0 to
        /// <see cref="NodeBufferSize"/>. 0 unless the call returns <see cref="CircularBufferStatus.Ok"/>.</param>
        /// <param name="timeout">How long to wait for a free node, for the whole call: <see cref="TimeSpan.Zero"/> to look once,
        /// <c>Timeout.InfiniteTimeSpan</c> (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds,
        /// truncated to whole milliseconds.</param>
        /// <param name="cancellationToken">Cancels the wait for a free node. It is not looked at while
        /// <paramref name="writeFunc"/> runs.</param>
        /// <returns><see cref="CircularBufferStatus.Ok"/> once the item is written; <see cref="CircularBufferStatus.TimedOut"/>
        /// if no node was free by the timeout; <see cref="CircularBufferStatus.Closed"/> if no node is free and the owner has shut
        /// the buffer down, or this instance was closed while the call waited. <paramref name="writeFunc"/> runs only for
        /// <see cref="CircularBufferStatus.Ok"/>.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="writeFunc"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is out of range.</exception>
        /// <exception cref="NotSupportedException">This instance's type overrides <see cref="GetNodeForWriting"/>.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, or
        /// while it waited. Nothing was written.</exception>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>The pointer stays valid until <paramref name="writeFunc"/> returns, even if the buffer is closed meanwhile. If
        /// <paramref name="writeFunc"/> throws, the node is posted empty, which readers skip, and the exception reaches the
        /// caller. Otherwise as <see cref="TryWrite{T}(T[], TimeSpan, CancellationToken)"/>.</remarks>
        public CircularBufferStatus TryWrite(Func<IntPtr, int, int> writeFunc, out int length, TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (writeFunc == null)
                throw new ArgumentNullException("writeFunc");
            length = 0;

            int index;
            CircularBufferStatus status;
            Node* node = TryReserveNodeForWriting(timeout, cancellationToken, out index, out status);
            if (node == null)
                return status;

            int amount = 0;
            try
            {
                amount = Clamp(writeFunc(new IntPtr(BufferStartPtr + NodeBufferPosition(index)), NodeBufferSize));
            }
            finally
            {
                // A callback that threw posts the node empty
                PostAndExit(node, amount);
            }
            length = amount;
            return CircularBufferStatus.Ok;
        }

#if SPANS
        /// <summary>
        /// Writes all of <paramref name="source"/> to the next free node, as one item.
        /// </summary>
        /// <param name="source">The bytes to write. An empty span writes an empty item, which readers skip.</param>
        /// <param name="timeout">How long to wait for a free node, for the whole call: <see cref="TimeSpan.Zero"/> to look once,
        /// <c>Timeout.InfiniteTimeSpan</c> (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds,
        /// truncated to whole milliseconds.</param>
        /// <param name="cancellationToken">Cancels the wait for a free node.</param>
        /// <returns><see cref="CircularBufferStatus.Ok"/> once the item is written; <see cref="CircularBufferStatus.TimedOut"/>
        /// if no node was free by the timeout; <see cref="CircularBufferStatus.Closed"/> if no node is free and the owner has shut
        /// the buffer down, or this instance was closed while the call waited.</returns>
        /// <exception cref="ArgumentException"><paramref name="source"/> is longer than <see cref="NodeBufferSize"/>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is out of range.</exception>
        /// <exception cref="NotSupportedException">This instance's type overrides <see cref="GetNodeForWriting"/>.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, or
        /// while it waited. Nothing was written.</exception>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>As <see cref="TryWrite{T}(T[], TimeSpan, CancellationToken)"/>. A <see cref="Span{T}"/> of bytes converts to
        /// this call's parameter; a byte array is written by <see cref="TryWrite{T}(T[], TimeSpan, CancellationToken)"/>.</remarks>
        public CircularBufferStatus TryWrite(ReadOnlySpan<byte> source, TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
        {
            return TryWrite<byte>(source, timeout, cancellationToken);
        }

        /// <summary>
        /// Writes all of <paramref name="source"/> to the next free node, as one item.
        /// </summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <param name="source">The elements to write, in the layout shared memory gives <typeparamref name="T"/> in every
        /// process. An empty span writes an empty item, which readers skip.</param>
        /// <param name="timeout">How long to wait for a free node, for the whole call: <see cref="TimeSpan.Zero"/> to look once,
        /// <c>Timeout.InfiniteTimeSpan</c> (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds,
        /// truncated to whole milliseconds.</param>
        /// <param name="cancellationToken">Cancels the wait for a free node.</param>
        /// <returns><see cref="CircularBufferStatus.Ok"/> once the item is written; <see cref="CircularBufferStatus.TimedOut"/>
        /// if no node was free by the timeout; <see cref="CircularBufferStatus.Closed"/> if no node is free and the owner has shut
        /// the buffer down, or this instance was closed while the call waited.</returns>
        /// <exception cref="ArgumentException"><paramref name="source"/>'s elements, at <c>FastStructure.SizeOf&lt;T&gt;()</c>
        /// bytes each, do not fit in one node.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is out of range.</exception>
        /// <exception cref="NotSupportedException">This instance's type overrides <see cref="GetNodeForWriting"/>.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, or
        /// while it waited. Nothing was written.</exception>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>As <see cref="TryWrite{T}(T[], TimeSpan, CancellationToken)"/>. Before C# 14, a <see cref="Span{T}"/> argument does
        /// not infer <typeparamref name="T"/> here: pass a <see cref="ReadOnlySpan{T}"/>, or name <typeparamref name="T"/>, as in
        /// <c>TryWrite&lt;int&gt;(span, timeout)</c>. A span of bytes needs neither, since it converts to
        /// <see cref="TryWrite(ReadOnlySpan{byte}, TimeSpan, CancellationToken)"/>.</remarks>
        public CircularBufferStatus TryWrite<T>(ReadOnlySpan<T> source, TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
            where T : struct
        {
            // Before the node: FastStructure throws here for a type it cannot copy
            int bytes = ItemSize(source.Length, FastStructure.SizeOf<T>());

            int index;
            CircularBufferStatus status;
            Node* node = TryReserveNodeForWriting(timeout, cancellationToken, out index, out status);
            if (node == null)
                return status;

            int amount = 0;
            try
            {
                WriteSpanLeased(source, NodeBufferPosition(index));
                amount = bytes;
            }
            finally
            {
                // A copy that failed posts the node empty
                PostAndExit(node, amount);
            }
            return CircularBufferStatus.Ok;
        }
#endif

        /// <summary>
        /// The array and segment writes: <paramref name="count"/> elements of <paramref name="array"/> from
        /// <paramref name="offset"/>, as one item.
        /// </summary>
        private CircularBufferStatus TryWriteElements<T>(T[] array, int offset, int count, TimeSpan timeout, CancellationToken cancellationToken)
            where T : struct
        {
            // Before the node: FastStructure throws here for a type it cannot copy
            int bytes = ItemSize(count, FastStructure.SizeOf<T>());

            int index;
            CircularBufferStatus status;
            Node* node = TryReserveNodeForWriting(timeout, cancellationToken, out index, out status);
            if (node == null)
                return status;

            int amount = 0;
            try
            {
                WriteArrayLeased<T>(array, offset, count, NodeBufferPosition(index));
                amount = bytes;
            }
            finally
            {
                // A copy that failed posts the node empty
                PostAndExit(node, amount);
            }
            return CircularBufferStatus.Ok;
        }

        /// <summary>
        /// What every TryWrite does once it has checked its own arguments: the timeout, a subclass's own reservation, the token,
        /// and then the reservation, which looks first at whether this instance is closed.
        /// </summary>
        /// <returns>The node, with a lease on the mapping for the caller to release once it has posted the node; or null, with
        /// <paramref name="status"/> saying why.</returns>
        private Node* TryReserveNodeForWriting(TimeSpan timeout, CancellationToken cancellationToken, out int index, out CircularBufferStatus status)
        {
            int milliseconds = WaitTimeout.ToMilliseconds(timeout);
            if (_overridesGetNodeForWriting)
                throw ReservesNodesItself("GetNodeForWriting", "TryWrite", "Write");
            cancellationToken.ThrowIfCancellationRequested();

            Reservation reservation;
            Node* node = TakeNodeForWriting(milliseconds, cancellationToken, out index, out reservation);
            status = (CircularBufferStatus)reservation;
            return node;
        }

        /// <summary>
        /// The bytes of an item of <paramref name="count"/> elements of <paramref name="elementSize"/> bytes, which must fit in one
        /// node.
        /// </summary>
        /// <exception cref="ArgumentException">They do not.</exception>
        private int ItemSize(int count, int elementSize)
        {
            long bytes = (long)count * elementSize;
            if (bytes > NodeBufferSize)
                throw TooBigForANode(bytes, "source");
            return (int)bytes;
        }

        // The exceptions of the Try calls, built out of line so that the calls, and the JIT's inlining of them, stay small
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private ArgumentException TooBigForANode(long bytes, string paramName)
        {
            return new ArgumentException(String.Format("{0} bytes do not fit in one node of the circular buffer \"{1}\", which holds {2}.", bytes, Name, NodeBufferSize), paramName);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private ArgumentException StructureTooBigForANode(Type structure, int bytes)
        {
            return new ArgumentException(String.Format("The structure {0}, {1} bytes, does not fit in one node of the circular buffer \"{2}\", which holds {3}.", structure.Name, bytes, Name, NodeBufferSize), "T");
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private NotSupportedException ReservesNodesItself(string method, string tryCall, string todaysCall)
        {
            return new NotSupportedException(String.Format("The circular buffer \"{0}\" is a {1}, which overrides {2}: {3} does not reserve nodes through a subclass's own reservation. {4} reserves them through it.", Name, GetType().Name, method, tryCall, todaysCall));
        }
#endif

        #endregion

        #region Node Reading

        /// <summary>
        /// Returns a copy of the shared memory header
        /// </summary>
        /// <exception cref="ObjectDisposedException">This instance is closed.</exception>
        [Obsolete("Use NodeCount and NodeBufferSize for the ring's sizes. It will be removed in 3.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public NodeHeader ReadNodeHeader()
        {
            Enter();
            try
            {
#if NET10_0_OR_GREATER
                return Marshal.PtrToStructure<NodeHeader>(new IntPtr(_nodeHeader));
#else
                return (NodeHeader)Marshal.PtrToStructure(new IntPtr(_nodeHeader), typeof(NodeHeader));
#endif
            }
            finally
            {
                Exit();
            }
        }

        /// <summary>
        /// Attempts to reserve a node from the linked-list for reading with the specified timeout
        /// </summary>
        /// <param name="timeout">The number of milliseconds to wait if a node is not immediately available for reading.</param>
        /// <returns>An unsafe pointer to the node if successful, otherwise null: at the timeout, at once when the owner has shut down and
        /// nothing is left to read, or when this instance is closed while the call waits.</returns>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>An empty node, from a write that failed or wrote nothing, is never returned: it is returned for writing unread, and the
        /// call goes on to the next node. The node is valid until the buffer is closed: a subclass that reads it itself must return it before
        /// Close is called, on this thread or another.</remarks>
        [Obsolete(NodeIsObsolete)]
        [EditorBrowsable(EditorBrowsableState.Never)]
        protected virtual Node* GetNodeForReading(int timeout)
        {
            // The caller holds no lease on the mapping, as before
            int index, amount;
            Reservation reservation;
            Node* node = TakeNodeForReading(timeout, default(CancellationToken), AnySize, out index, out reservation, out amount);
            if (node != null)
                Exit();
            return node;
        }

        /// <summary>
        /// The overloads' reservation of a node for reading: the node and its index, with a lease on the mapping, which the caller
        /// releases once it has returned the node; or null at the timeout, at once when the owner has shut down and the ring is empty,
        /// or when this instance is closed while the call waits.
        /// </summary>
        private Node* ReserveNodeForReading(int timeout, out int index)
        {
            int amount;
            Reservation reservation;
            if (!_overridesGetNodeForReading)
                return TakeNodeForReading(timeout, default(CancellationToken), AnySize, out index, out reservation, out amount);

            // A subclass's own reservation holds no lease of its own, so this one keeps the node it returns mapped until it is returned
            Enter();
            Node* node = null;
            index = -1;
            try
            {
                node = GetNodeForReading(timeout);
                if (node != null)
                    index = IndexOf(node);
            }
            finally
            {
                if (index < 0)
                    Exit();
            }
            return node;
        }

        /// <summary>
        /// Reserves a node for reading, and returns it with a lease on the mapping for the caller to release. Each look at the ring
        /// holds a lease of its own, and a wait holds none, so that a wait never keeps a closed instance's mapping.
        /// </summary>
        /// <param name="timeout">The call's timeout in milliseconds.</param>
        /// <param name="cancellationToken">A TryRead's token, looked at after each slice of the wait and after each empty node
        /// skipped; today's calls give none.</param>
        /// <param name="fitLimit">The most bytes the next item may hold for the call to take it: a TryRead's destination, in bytes
        /// that hold no more whole elements than it does. A bigger item is left in the ring, untouched, and the call returns
        /// <see cref="Reservation.TooSmall"/>. <see cref="AnySize"/>, or any limit of <see cref="NodeBufferSize"/> or more,
        /// takes any item without looking at its size first, as today's calls do.</param>
        /// <param name="index">The node's index.</param>
        /// <param name="reservation">Why there is a node or none: <see cref="Reservation.Taken"/>, <see cref="Reservation.TimedOut"/>,
        /// <see cref="Reservation.Closed"/> when the owner has shut down or this instance was closed while the call waited, or
        /// <see cref="Reservation.TooSmall"/>.</param>
        /// <param name="amount">The bytes the node taken holds, or for <see cref="Reservation.TooSmall"/> the bytes the item left in
        /// the ring holds.</param>
        /// <returns>The node, and its index in <paramref name="index"/>; or null at the timeout, at once when the owner has shut down
        /// and the ring is empty, when this instance is closed while the call waits, or when the next item is bigger than
        /// <paramref name="fitLimit"/>.</returns>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="OperationCanceledException">The token was cancelled while the call waited.</exception>
        /// <exception cref="InvalidOperationException">An index in the node header is outside the node list.</exception>
        /// <remarks>A node that another reader takes between this call's look at its size and its own take, while the ring goes all
        /// the way round, may come back to the node header's <c>ReadStart</c> holding another item, which this call then takes
        /// without having looked at it (the ring's ABA hazard). <paramref name="amount"/> is always the size of the item taken.</remarks>
        private Node* TakeNodeForReading(int timeout, CancellationToken cancellationToken, int fitLimit, out int index, out Reservation reservation, out int amount)
        {
            int count;
            return TakeNodesForReading(timeout, cancellationToken, fitLimit, 1, out index, out count, out reservation, out amount);
        }

        /// <summary>
        /// <see cref="TakeNodeForReading"/> for up to <paramref name="maxCount"/> items, taken with one compare-and-swap: the
        /// first item's node, its index and its bytes, and in <paramref name="count"/> how many were taken, at least one. The
        /// items are the posted ones from the next on, up to the first empty node; an empty node that comes first is taken
        /// alone and returned unread, as a single read skips one.
        /// </summary>
        /// <remarks>The node header's ReadStart is read before its WriteEnd. WriteEnd only moves forward, so one read late
        /// counts too few items; the other order could count a node that is not posted.</remarks>
        private Node* TakeNodesForReading(int timeout, CancellationToken cancellationToken, int fitLimit, int maxCount, out int index, out int count, out Reservation reservation, out int amount)
        {
            index = -1;
            count = 0;
            amount = 0;
            long deadline = Deadline(timeout);
            int skips = 0;
            int spins = SpinsNotCounted;
            for (bool firstLook = true; ; firstLook = false)
            {
                if (!EnterForLook(firstLook))
                {
                    reservation = Reservation.Closed;
                    return null;
                }
                bool leased = false;
                bool skipped = false;
                NamedEvent dataExists = null;
                try
                {
                    int blockIndex = HeaderIndex(_nodeHeader->ReadStart, "ReadStart");
                    Node* node = this[blockIndex];
                    int writeEnd = HeaderIndex(_nodeHeader->WriteEnd, "WriteEnd");
                    if (blockIndex != writeEnd)
                    {
                        if (fitLimit < NodeBufferSize)
                        {
                            Action<string> found = TryReadFoundAnItem;
                            if (found != null)
                                found(Name);

                            // A TryRead's look at the item before it takes it. The item is posted: its poster wrote AmountWritten before
                            // the fenced exchange of DoneWrite and the swap of WriteEnd, which the volatile read above saw. One too big
                            // for the destination stays, with the node and the header untouched
                            amount = Clamp(node->AmountWritten);
                            if (amount > fitLimit)
                            {
                                // Another reader may have taken the item since ReadStart was read, and a writer put another item in
                                // its node: TooSmall is only for the item still next, so look again if ReadStart has moved. The fence
                                // keeps the size read before the second read of ReadStart
                                Thread.MemoryBarrier();
                                if (_nodeHeader->ReadStart != blockIndex)
                                    continue;
                                reservation = Reservation.TooSmall;
                                return null;
                            }
                            Action<string> looked = TryReadLookedAtAnItem;
                            if (looked != null)
                                looked(Name);
                        }

                        int next = Next(blockIndex);
                        int taken = 1;
                        if (maxCount > 1)
                        {
                            taken = ItemsToTake(blockIndex, writeEnd, maxCount);
                            next = After(blockIndex, taken);
                        }
#pragma warning disable 0420 // ignore ref to volatile warning - Interlocked API
                        if (Interlocked.CompareExchange(ref _nodeHeader->ReadStart, next, blockIndex) != blockIndex)
                        {
                            // Another thread has already acquired this node for reading, try again
                            continue;
                        }
#pragma warning restore 0420

                        // More than one node is taken only when the first held an item at the look
                        amount = Clamp(node->AmountWritten);
                        if (amount != 0 || taken > 1)
                        {
                            leased = true;
                            index = blockIndex;
                            count = taken;
                            reservation = Reservation.Taken;
                            if (maxCount > 1)
                                Stepped(RingStep.TookBatch);
                            return node;
                        }

                        // An empty node, from a write that failed or wrote nothing: give it back unread, and look again
                        ReturnNode(node);
                        skipped = true;
                    }
                    else
                    {
                        // Nothing to read, and the owner has shut down (ShuttingDown): return now rather than wait
                        if (Header->Shutdown == 1)
                        {
                            reservation = Reservation.Closed;
                            return null;
                        }
                        Stepped(RingStep.FoundNothing);
                        dataExists = _dataExists;
                    }
                }
                finally
                {
                    if (!leased)
                        Exit();
                }

                if (skipped)
                {
                    // Look again at once, without waiting, unless the call's time is up: a stream of empty writes must not hold it
                    // past its timeout, or its token
                    if (SkipsEnd(timeout, deadline, ++skips))
                    {
                        reservation = Reservation.TimedOut;
                        return null;
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    continue;
                }

                // No data is available: look again a few times if the options say so, then wait for a writer to post a node
                if (spins != 0 && SpinBeforeWait(ref spins, timeout, deadline, cancellationToken))
                    continue;
                Stepped(RingStep.Waiting);
                if (!WaitBeforeNextLook(dataExists, timeout, deadline, cancellationToken, out reservation))
                    return null;
            }
        }

        /// <summary>
        /// How many nodes a read of up to <paramref name="maxCount"/> items takes: the posted nodes from
        /// <paramref name="first"/> up to <paramref name="writeEnd"/> that hold an item, stopping before an empty one; or 1 when
        /// the first node is empty, which is then taken alone.
        /// </summary>
        private int ItemsToTake(int first, int writeEnd, int maxCount)
        {
            int items = 0;
            for (int i = first; i != writeEnd && items < maxCount; i = Next(i))
            {
                if (Clamp(this[i]->AmountWritten) == 0)
                    break;
                items++;
            }
            return items == 0 ? 1 : items;
        }

        /// <summary>
        /// Whether a read that has just skipped an empty node gives up rather than look again: at its deadline, or for a timeout of 0,
        /// once it has skipped as many nodes as the ring has, more than were in the ring when it started.
        /// </summary>
        private bool SkipsEnd(int timeout, long deadline, int skips)
        {
            if (timeout == 0)
                return skips >= NodeCount;
            if (timeout < 0)
                return false; // Timeout.Infinite, or a timeout below it that the wait refuses
            return System.Diagnostics.Stopwatch.GetTimestamp() >= deadline;
        }

        /// <summary>
        /// Returns a node to the available list of nodes for writing.
        /// </summary>
        /// <param name="node">An unsafe pointer to the node to be returned</param>
        /// <exception cref="InvalidOperationException">An index in the node header is outside the node list.</exception>
        [Obsolete(NodeIsObsolete)]
        [EditorBrowsable(EditorBrowsableState.Never)]
        protected virtual void ReturnNode(Node* node)
        {
            // Keep it clean and reset AmountWritten to prepare it for next Write, while the node is still this reader's: once the flag
            // is set, another reader's walk can free it for a writer
            node->AmountWritten = 0;

            // Set the finished reading flag for this node (the node is reserved so no need for locks). The exchange is a full fence:
            // AmountWritten is visible before the flag, and the flag before the loads of ReadEnd below.
#pragma warning disable 0420 // ignore ref to volatile warning - Interlocked API
            Interlocked.Exchange(ref node->DoneRead, 1);
#pragma warning restore 0420

            // Move the read pointer forward as far as possible
            // always starting from ReadEnd to make all contiguous
            // read nodes available for writing.
            for (; ; )
            {
                int blockIndex = HeaderIndex(_nodeHeader->ReadEnd, "ReadEnd");
                node = this[blockIndex];
#pragma warning disable 0420 // ignore ref to volatile warning - Interlocked API
                if (Interlocked.CompareExchange(ref node->DoneRead, 0, 1) != 1)
                {
                    // If we get here then another read thread has already moved the pointer
                    // or we have moved ReadEnd as far forward as we can
                    return;
                }

                // Move the pointer forward one node
                if (Interlocked.CompareExchange(ref _nodeHeader->ReadEnd, Next(blockIndex), blockIndex) != blockIndex)
                {
                    // As in PostNode: the flag was the node's next return, made before ReadEnd came round to it
                    Interlocked.Exchange(ref node->DoneRead, 1);
                    continue;
                }
#pragma warning restore 0420

               // If a writer thread is waiting on "node available" signal the event
                if (Prev(blockIndex) == HeaderIndex(_nodeHeader->WriteStart, "WriteStart"))
                        _nodeAvailable.Set();
            }
        }

#if !NET40Plus
#pragma warning disable CS1574 // the docs name TryRead and TryWrite, which every build but this one has
#endif
        /// <summary>
        /// Reads the next available node for reading into the specified byte array
        /// </summary>
        /// <param name="destination">Reference to the buffer</param>
        /// <param name="startIndex">The index within the buffer to start writing from</param>
        /// <param name="timeout">The maximum number of milliseconds to wait for a node to become available for reading (default 1000ms)</param>
        /// <returns>The number of bytes read</returns>
        /// <remarks>The maximum number of bytes that can be read is the minimum of the length of <paramref name="destination"/> subtracted by <paramref name="startIndex"/> and <see cref="NodeBufferSize"/>.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="destination"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="startIndex"/> is negative or greater than the length of <paramref name="destination"/>.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <seealso cref="TryRead{T}(T[], out int, TimeSpan, CancellationToken)"/>
        public virtual int Read(byte[] destination, int startIndex = 0, int timeout = 1000)
        {
            CheckArray(destination, startIndex, "destination");

            // A node to read, and a lease on the mapping until it is returned
            int index;
            Node* node = ReserveNodeForReading(timeout, out index);
            if (node == null) return 0;

            try
            {
                int amount = Math.Min(destination.Length - startIndex, Clamp(node->AmountWritten));

                // Copy the data
                Marshal.Copy(new IntPtr(BufferStartPtr + NodeBufferPosition(index)), destination, startIndex, amount);

                return amount;
            }
            finally
            {
                // Return the node for further writing, whether or not the copy succeeded
                ReturnAndExit(node);
            }
        }

        /// <summary>
        /// Reads the next available node for reading into the specified structure array
        /// </summary>
        /// <typeparam name="T">The structure type to be read</typeparam>
        /// <param name="destination">Reference to the buffer</param>
        /// <param name="startIndex">The index within the destination to start writing to.</param>
        /// <param name="timeout">The maximum number of milliseconds to wait for a node to become available for reading (default 1000ms)</param>
        /// <returns>The number of elements read into destination</returns>
        /// <remarks>The maximum number of elements that can be read is the minimum of the length of <paramref name="destination"/> subtracted by <paramref name="startIndex"/> and <see cref="Node.AmountWritten"/> divided by <code>FastStructure.SizeOf&gt;T&lt;()</code>.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="destination"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="startIndex"/> is negative or greater than the length of <paramref name="destination"/>.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <seealso cref="TryRead{T}(T[], out int, TimeSpan, CancellationToken)"/>
        /// <seealso cref="TryRead{T}(ArraySegment{T}, out int, TimeSpan, CancellationToken)"/>
        public virtual int Read<T>(T[] destination, int startIndex = 0, int timeout = 1000)
            where T : struct
        {
            CheckArray(destination, startIndex, "destination");
            // Before the node too: FastStructure throws here for a type it cannot copy
            int elementSize = FastStructure.SizeOf<T>();

            // A node to read, and a lease on the mapping until it is returned
            int index;
            Node* node = ReserveNodeForReading(timeout, out index);
            if (node == null) return 0;

            try
            {
                // Copy the data using the FastStructure class (much faster than the MemoryMappedViewAccessor ReadArray<T> method)
                int count = Math.Min(destination.Length - startIndex, Clamp(node->AmountWritten) / elementSize);
                ReadArrayLeased<T>(destination, startIndex, count, NodeBufferPosition(index));

                return count;
            }
            finally
            {
                // Return the node for further writing, whether or not the copy succeeded
                ReturnAndExit(node);
            }
        }

        /// <summary>
        /// Reads the next available node for reading into the a structure
        /// </summary>
        /// <typeparam name="T">The structure type to be read</typeparam>
        /// <param name="destination">The resulting structure if successful otherwise default(T)</param>
        /// <param name="timeout">The maximum number of milliseconds to wait for a node to become available for reading (default 1000ms)</param>
        /// <returns>The number of bytes read</returns>
        /// <exception cref="ArgumentOutOfRangeException">If the size of <typeparamref name="T"/> is larger than <see cref="NodeBufferSize"/>.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <seealso cref="TryRead{T}(out T, out int, TimeSpan, CancellationToken)"/>
        public virtual int Read<T>(out T destination, int timeout = 1000)
            where T: struct
        {
            int structSize = FastStructure.SizeOf<T>();
            if (structSize > NodeBufferSize)
                throw new ArgumentOutOfRangeException("T", "The size of structure " + typeof(T).Name + " is larger than NodeBufferSize");

            // Attempt to retrieve a node, and a lease on the mapping until it is returned
            int index;
            Node* node = ReserveNodeForReading(timeout, out index);
            if (node == null)
            {
                destination = default(T);
                return 0;
            }

            try
            {
                // Copy the data using the MemoryMappedViewAccessor
                ReadStructureLeased<T>(out destination, NodeBufferPosition(index));

                return structSize;
            }
            finally
            {
                // Return the node for further writing, whether or not the copy succeeded
                ReturnAndExit(node);
            }
        }

        /// <summary>
        /// Reads the next available node for reading into the specified memory location with the specified length
        /// </summary>
        /// <param name="destination">Pointer to the buffer</param>
        /// <param name="length">The maximum length of <paramref name="destination"/></param>
        /// <param name="timeout">The maximum number of milliseconds to wait for a node to become available for reading (default 1000ms)</param>
        /// <returns>The number of bytes read</returns>
        /// <remarks>The maximum number of bytes that can be read is the minimum of the <paramref name="length"/> and <see cref="Node.AmountWritten"/>.</remarks>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <seealso cref="TryRead(IntPtr, int, out int, TimeSpan, CancellationToken)"/>
        public virtual int Read(IntPtr destination, int length, int timeout = 1000)
        {
            CheckLength(length);

            // A node to read, and a lease on the mapping until it is returned
            int index;
            Node* node = ReserveNodeForReading(timeout, out index);
            if (node == null) return 0;

            try
            {
                int amount = Math.Min(length, Clamp(node->AmountWritten));

                // Copy the data
                ReadLeased(destination, amount, NodeBufferPosition(index));

                return amount;
            }
            finally
            {
                // Return the node for further writing, whether or not the copy succeeded
                ReturnAndExit(node);
            }
        }

        /// <summary>
        /// Reserves a node for reading and then calls the provided <paramref name="readFunc"/> to perform the read operation.
        /// </summary>
        /// <param name="readFunc">A function used to read from the node's buffer. The first parameter is a pointer to the node's buffer. 
        /// The provided function should return the number of bytes read.</param>
        /// <param name="timeout">The maximum number of milliseconds to wait for a node to become available for reading (default 1000ms)</param>
        /// <returns>The number of bytes read</returns>
        /// <remarks>The pointer stays valid until <paramref name="readFunc"/> returns, even if the buffer is closed meanwhile.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="readFunc"/> is null.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <seealso cref="TryRead(Func{IntPtr, int, int}, out int, TimeSpan, CancellationToken)"/>
        public virtual int Read(Func<IntPtr, int> readFunc, int timeout = 1000)
        {
            if (readFunc == null)
                throw new ArgumentNullException("readFunc");

            // A node to read, and a lease on the mapping until it is returned
            int index;
            Node* node = ReserveNodeForReading(timeout, out index);
            if (node == null) return 0;

            try
            {
                // Pass pointer to buffer directly to custom read function
                return readFunc(new IntPtr(BufferStartPtr + NodeBufferPosition(index)));
            }
            finally
            {
                // Return the node for further writing, whether or not the callback threw
                ReturnAndExit(node);
            }
        }
#if !NET40Plus
#pragma warning restore CS1574
#endif

        /// <summary>
        /// Returns a node an overload reserved for further writing, and releases the overload's lease on the mapping.
        /// </summary>
        private void ReturnAndExit(Node* node)
        {
            try
            {
                ReturnNode(node);
            }
            finally
            {
                Exit();
            }
        }

#if NET40Plus
        /// <summary>
        /// Reads the next item into <paramref name="destination"/>, from index 0, if its whole elements fit there.
        /// </summary>
        /// <typeparam name="T">The element type. A byte array is read as <c>TryRead&lt;byte&gt;</c>, which C# infers.</typeparam>
        /// <param name="destination">Where to copy the item's whole elements. An item's bytes past its last whole element of
        /// <c>FastStructure.SizeOf&lt;T&gt;()</c> bytes are not copied.</param>
        /// <param name="length">For <see cref="CircularBufferStatus.Ok"/>, the elements copied; for
        /// <see cref="CircularBufferStatus.TooSmall"/>, the item's whole elements, the length a destination needs; otherwise 0.</param>
        /// <param name="timeout">How long to wait for an item, for the whole call: <see cref="TimeSpan.Zero"/> to look once,
        /// <c>Timeout.InfiniteTimeSpan</c> (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds,
        /// truncated to whole milliseconds.</param>
        /// <param name="cancellationToken">Cancels the wait for an item.</param>
        /// <returns><see cref="CircularBufferStatus.Ok"/> once the item is read and gone from the buffer;
        /// <see cref="CircularBufferStatus.TooSmall"/> if its whole elements are more than <paramref name="destination"/> holds:
        /// nothing is copied and the item stays in the buffer for the next read, by this reader or another;
        /// <see cref="CircularBufferStatus.TimedOut"/> if nothing came to read by the timeout;
        /// <see cref="CircularBufferStatus.Closed"/> if nothing is left to read and the owner has shut the buffer down, or this
        /// instance was closed while the call waited.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="destination"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is below zero and not
        /// <c>Timeout.InfiniteTimeSpan</c>, or over <see cref="int.MaxValue"/> milliseconds.</exception>
        /// <exception cref="NotSupportedException">This instance's type overrides <see cref="GetNodeForReading"/>, which takes an
        /// <see cref="int"/> timeout and no token, and takes an item before it could be looked at;
        /// <see cref="Read{T}(T[], int, int)"/> reads through the override.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, or
        /// while it waited. Nothing was read, and an item waiting is still in the buffer.</exception>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>
        /// <para>The arguments are checked first, then the token, before anything waits. A cancel is seen within one slice of the
        /// wait: 10 ms, or a tick of the system timer where that is longer (about 15.6 ms on Windows by default). Once the call has
        /// taken an item, it reads it, whatever the token does meanwhile. A read skips empty items, as
        /// <see cref="Read{T}(T[], int, int)"/> does. A destination of length 0 gets <see cref="CircularBufferStatus.TooSmall"/>
        /// and the next item's length when the item holds at least one whole element. An item shorter than one element holds
        /// none, so it fits any destination, an empty one included: the call returns <see cref="CircularBufferStatus.Ok"/> with a
        /// length of 0 and takes the item.</para>
        /// <para>The item stays for <see cref="CircularBufferStatus.TooSmall"/> in every case but one race, which needs a second
        /// reader, or a writer with <see cref="CircularBufferFullMode.DropOldest"/>, which takes items as a reader does: a call that has looked at the next item and is paused before it takes it,
        /// while the other readers and the writers go all the way round the buffer, takes the item that is then in that node. If
        /// that item does not fit, the call copies the elements that do, returns <see cref="CircularBufferStatus.TooSmall"/> with
        /// the item's length, and the rest of the item is lost, as with <see cref="Read{T}(T[], int, int)"/>.</para>
        /// </remarks>
        public CircularBufferStatus TryRead<T>(T[] destination, out int length, TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
            where T : struct
        {
            if (destination == null)
                throw new ArgumentNullException("destination");
            return TryReadElements(destination, 0, destination.Length, out length, timeout, cancellationToken);
        }

        /// <summary>
        /// Reads the next item into <paramref name="destination"/> if its whole elements fit there.
        /// </summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <param name="destination">Where to copy the item's whole elements: up to <see cref="ArraySegment{T}.Count"/> of them,
        /// from <see cref="ArraySegment{T}.Offset"/> on.</param>
        /// <param name="length">For <see cref="CircularBufferStatus.Ok"/>, the elements copied; for
        /// <see cref="CircularBufferStatus.TooSmall"/>, the item's whole elements, the count a destination needs; otherwise 0.</param>
        /// <param name="timeout">How long to wait for an item, for the whole call: <see cref="TimeSpan.Zero"/> to look once,
        /// <c>Timeout.InfiniteTimeSpan</c> (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds,
        /// truncated to whole milliseconds.</param>
        /// <param name="cancellationToken">Cancels the wait for an item.</param>
        /// <returns><see cref="CircularBufferStatus.Ok"/> once the item is read and gone from the buffer;
        /// <see cref="CircularBufferStatus.TooSmall"/> if its whole elements are more than the segment holds: nothing is copied
        /// and the item stays in the buffer; <see cref="CircularBufferStatus.TimedOut"/> if nothing came to read by the timeout;
        /// <see cref="CircularBufferStatus.Closed"/> if nothing is left to read and the owner has shut the buffer down, or this
        /// instance was closed while the call waited.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="destination"/>'s array is null, as in a default segment.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is out of range.</exception>
        /// <exception cref="NotSupportedException">This instance's type overrides <see cref="GetNodeForReading"/>.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, or
        /// while it waited. Nothing was read, and an item waiting is still in the buffer.</exception>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>As <see cref="TryRead{T}(T[], out int, TimeSpan, CancellationToken)"/>, the one race in which a
        /// <see cref="CircularBufferStatus.TooSmall"/> item is lost included. A segment of 0 elements gets
        /// <see cref="CircularBufferStatus.TooSmall"/> and the next item's length when the item holds at least one whole element;
        /// an item shorter than one element fits any segment, an empty one included, and the call returns
        /// <see cref="CircularBufferStatus.Ok"/> with a length of 0 and takes the item.</remarks>
        public CircularBufferStatus TryRead<T>(ArraySegment<T> destination, out int length, TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
            where T : struct
        {
            if (destination.Array == null)
                throw new ArgumentNullException("destination");
            return TryReadElements(destination.Array, destination.Offset, destination.Count, out length, timeout, cancellationToken);
        }

        /// <summary>
        /// Reads the next item into the structure <paramref name="destination"/>, if the item is no bigger than it.
        /// </summary>
        /// <typeparam name="T">The structure type.</typeparam>
        /// <param name="destination">The structure read: <c>FastStructure.SizeOf&lt;T&gt;()</c> bytes from the item's node, as
        /// <see cref="Read{T}(out T, int)"/> reads them, also for an item shorter than <typeparamref name="T"/>. The default
        /// unless the call returns <see cref="CircularBufferStatus.Ok"/>, but in the one race the remarks name.</param>
        /// <param name="length">The item's size in bytes, for <see cref="CircularBufferStatus.Ok"/> and
        /// <see cref="CircularBufferStatus.TooSmall"/>; otherwise 0. A length below <c>FastStructure.SizeOf&lt;T&gt;()</c> tells
        /// that the item was shorter than the structure.</param>
        /// <param name="timeout">How long to wait for an item, for the whole call: <see cref="TimeSpan.Zero"/> to look once,
        /// <c>Timeout.InfiniteTimeSpan</c> (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds,
        /// truncated to whole milliseconds.</param>
        /// <param name="cancellationToken">Cancels the wait for an item.</param>
        /// <returns><see cref="CircularBufferStatus.Ok"/> once the item is read and gone from the buffer;
        /// <see cref="CircularBufferStatus.TooSmall"/> if the item is bigger than <typeparamref name="T"/>: nothing is read and the
        /// item stays in the buffer; <see cref="CircularBufferStatus.TimedOut"/> if nothing came to read by the timeout;
        /// <see cref="CircularBufferStatus.Closed"/> if nothing is left to read and the owner has shut the buffer down, or this
        /// instance was closed while the call waited.</returns>
        /// <exception cref="ArgumentException"><typeparamref name="T"/> is bigger than <see cref="NodeBufferSize"/>, where
        /// <see cref="Read{T}(out T, int)"/> throws <see cref="ArgumentOutOfRangeException"/>, which derives from
        /// <see cref="ArgumentException"/>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is out of range.</exception>
        /// <exception cref="NotSupportedException">This instance's type overrides <see cref="GetNodeForReading"/>.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, or
        /// while it waited. Nothing was read, and an item waiting is still in the buffer.</exception>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>As <see cref="TryRead{T}(T[], out int, TimeSpan, CancellationToken)"/>. In the one race in which a
        /// <see cref="CircularBufferStatus.TooSmall"/> item is lost, <paramref name="destination"/> holds the item's first bytes.</remarks>
        public CircularBufferStatus TryRead<T>(out T destination, out int length, TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
            where T : struct
        {
            int structSize = FastStructure.SizeOf<T>();
            if (structSize > NodeBufferSize)
                throw StructureTooBigForANode(typeof(T), structSize);

            int index, amount;
            CircularBufferStatus status;
            Node* node = TryReserveNodeForReading(timeout, cancellationToken, structSize, out index, out status, out amount);
            if (node == null)
            {
                destination = default(T);
                length = status == CircularBufferStatus.TooSmall ? amount : 0;
                return status;
            }

            try
            {
                // Only in the race the remarks name is the item taken bigger than the one looked at
                if (amount > structSize)
                    status = CircularBufferStatus.TooSmall;
                ReadStructureLeased<T>(out destination, NodeBufferPosition(index));
                length = amount;
            }
            finally
            {
                // Return the node for further writing, whether or not the copy succeeded
                ReturnAndExit(node);
            }
            return status;
        }

        /// <summary>
        /// Reads the next item into <paramref name="destination"/> if it fits in <paramref name="capacity"/> bytes.
        /// </summary>
        /// <param name="destination">Where to copy the item.</param>
        /// <param name="capacity">How many bytes <paramref name="destination"/> holds.</param>
        /// <param name="length">The item's size in bytes, for <see cref="CircularBufferStatus.Ok"/> and
        /// <see cref="CircularBufferStatus.TooSmall"/>; otherwise 0.</param>
        /// <param name="timeout">How long to wait for an item, for the whole call: <see cref="TimeSpan.Zero"/> to look once,
        /// <c>Timeout.InfiniteTimeSpan</c> (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds,
        /// truncated to whole milliseconds.</param>
        /// <param name="cancellationToken">Cancels the wait for an item.</param>
        /// <returns><see cref="CircularBufferStatus.Ok"/> once the item is read and gone from the buffer;
        /// <see cref="CircularBufferStatus.TooSmall"/> if the item holds more than <paramref name="capacity"/> bytes: nothing is
        /// copied and the item stays in the buffer; <see cref="CircularBufferStatus.TimedOut"/> if nothing came to read by the
        /// timeout; <see cref="CircularBufferStatus.Closed"/> if nothing is left to read and the owner has shut the buffer down, or
        /// this instance was closed while the call waited.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="capacity"/> is negative, or <paramref name="timeout"/>
        /// is out of range.</exception>
        /// <exception cref="NotSupportedException">This instance's type overrides <see cref="GetNodeForReading"/>.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, or
        /// while it waited. Nothing was read, and an item waiting is still in the buffer.</exception>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>As <see cref="TryRead{T}(T[], out int, TimeSpan, CancellationToken)"/>, the one race in which a
        /// <see cref="CircularBufferStatus.TooSmall"/> item is lost included. A capacity of 0 gets
        /// <see cref="CircularBufferStatus.TooSmall"/> and the next item's size.</remarks>
        public CircularBufferStatus TryRead(IntPtr destination, int capacity, out int length, TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (capacity < 0)
                throw new ArgumentOutOfRangeException("capacity", capacity, "The capacity cannot be negative.");

            int index, amount;
            CircularBufferStatus status;
            Node* node = TryReserveNodeForReading(timeout, cancellationToken, capacity, out index, out status, out amount);
            if (node == null)
            {
                length = status == CircularBufferStatus.TooSmall ? amount : 0;
                return status;
            }

            try
            {
                int copied = amount;
                // Only in the race the remarks name is the item taken bigger than the one looked at
                if (amount > capacity)
                {
                    status = CircularBufferStatus.TooSmall;
                    copied = capacity;
                }
                ReadLeased(destination, copied, NodeBufferPosition(index));
                length = amount;
            }
            finally
            {
                // Return the node for further writing, whether or not the copy succeeded
                ReturnAndExit(node);
            }
            return status;
        }

        /// <summary>
        /// Takes the next item and calls <paramref name="readFunc"/> to read it from its node.
        /// </summary>
        /// <param name="readFunc">Reads the item: it gets the node's buffer and the item's size in bytes, and returns how many
        /// bytes it read.</param>
        /// <param name="length">What <paramref name="readFunc"/> returned, for <see cref="CircularBufferStatus.Ok"/>; otherwise 0.</param>
        /// <param name="timeout">How long to wait for an item, for the whole call: <see cref="TimeSpan.Zero"/> to look once,
        /// <c>Timeout.InfiniteTimeSpan</c> (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds,
        /// truncated to whole milliseconds.</param>
        /// <param name="cancellationToken">Cancels the wait for an item. It is not looked at while <paramref name="readFunc"/>
        /// runs.</param>
        /// <returns><see cref="CircularBufferStatus.Ok"/> once <paramref name="readFunc"/> has read the item, which is then gone
        /// from the buffer; <see cref="CircularBufferStatus.TimedOut"/> if nothing came to read by the timeout;
        /// <see cref="CircularBufferStatus.Closed"/> if nothing is left to read and the owner has shut the buffer down, or this
        /// instance was closed while the call waited. Never <see cref="CircularBufferStatus.TooSmall"/>:
        /// <paramref name="readFunc"/> gets every item.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="readFunc"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is out of range.</exception>
        /// <exception cref="NotSupportedException">This instance's type overrides <see cref="GetNodeForReading"/>.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, or
        /// while it waited. Nothing was read, and an item waiting is still in the buffer.</exception>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>The pointer stays valid until <paramref name="readFunc"/> returns, even if the buffer is closed meanwhile.
        /// If <paramref name="readFunc"/> throws, the item is gone, its node is returned for writing, and the exception reaches
        /// the caller. Otherwise as <see cref="TryRead{T}(T[], out int, TimeSpan, CancellationToken)"/>.</remarks>
        public CircularBufferStatus TryRead(Func<IntPtr, int, int> readFunc, out int length, TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (readFunc == null)
                throw new ArgumentNullException("readFunc");

            int index, amount;
            CircularBufferStatus status;
            Node* node = TryReserveNodeForReading(timeout, cancellationToken, AnySize, out index, out status, out amount);
            if (node == null)
            {
                length = 0;
                return status;
            }

            try
            {
                length = readFunc(new IntPtr(BufferStartPtr + NodeBufferPosition(index)), amount);
            }
            finally
            {
                // Return the node for further writing, whether or not the callback threw
                ReturnAndExit(node);
            }
            return CircularBufferStatus.Ok;
        }

#if SPANS
        /// <summary>
        /// Reads the next item into <paramref name="destination"/> if it fits there.
        /// </summary>
        /// <param name="destination">Where to copy the item.</param>
        /// <param name="length">The item's size in bytes, for <see cref="CircularBufferStatus.Ok"/> and
        /// <see cref="CircularBufferStatus.TooSmall"/>; otherwise 0.</param>
        /// <param name="timeout">How long to wait for an item, for the whole call: <see cref="TimeSpan.Zero"/> to look once,
        /// <c>Timeout.InfiniteTimeSpan</c> (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds,
        /// truncated to whole milliseconds.</param>
        /// <param name="cancellationToken">Cancels the wait for an item.</param>
        /// <returns><see cref="CircularBufferStatus.Ok"/> once the item is read and gone from the buffer;
        /// <see cref="CircularBufferStatus.TooSmall"/> if the item is longer than <paramref name="destination"/>: nothing is
        /// copied and the item stays in the buffer; <see cref="CircularBufferStatus.TimedOut"/> if nothing came to read by the
        /// timeout; <see cref="CircularBufferStatus.Closed"/> if nothing is left to read and the owner has shut the buffer down, or
        /// this instance was closed while the call waited.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is out of range.</exception>
        /// <exception cref="NotSupportedException">This instance's type overrides <see cref="GetNodeForReading"/>.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, or
        /// while it waited. Nothing was read, and an item waiting is still in the buffer.</exception>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>As <see cref="TryRead{T}(T[], out int, TimeSpan, CancellationToken)"/>, the one race in which a
        /// <see cref="CircularBufferStatus.TooSmall"/> item is lost included. A <c>stackalloc</c> of bytes converts to this call's
        /// parameter; a byte array is read by <see cref="TryRead{T}(T[], out int, TimeSpan, CancellationToken)"/>.</remarks>
        public CircularBufferStatus TryRead(Span<byte> destination, out int length, TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
        {
            return TryRead<byte>(destination, out length, timeout, cancellationToken);
        }

        /// <summary>
        /// Reads the next item into <paramref name="destination"/> if its whole elements fit there.
        /// </summary>
        /// <typeparam name="T">The element type.</typeparam>
        /// <param name="destination">Where to copy the item's whole elements, in the layout shared memory gives
        /// <typeparamref name="T"/> in every process.</param>
        /// <param name="length">For <see cref="CircularBufferStatus.Ok"/>, the elements copied; for
        /// <see cref="CircularBufferStatus.TooSmall"/>, the item's whole elements, the length a destination needs; otherwise 0.</param>
        /// <param name="timeout">How long to wait for an item, for the whole call: <see cref="TimeSpan.Zero"/> to look once,
        /// <c>Timeout.InfiniteTimeSpan</c> (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds,
        /// truncated to whole milliseconds.</param>
        /// <param name="cancellationToken">Cancels the wait for an item.</param>
        /// <returns><see cref="CircularBufferStatus.Ok"/> once the item is read and gone from the buffer;
        /// <see cref="CircularBufferStatus.TooSmall"/> if its whole elements are more than <paramref name="destination"/> holds:
        /// nothing is copied and the item stays in the buffer; <see cref="CircularBufferStatus.TimedOut"/> if nothing came to read
        /// by the timeout; <see cref="CircularBufferStatus.Closed"/> if nothing is left to read and the owner has shut the buffer
        /// down, or this instance was closed while the call waited.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is out of range.</exception>
        /// <exception cref="NotSupportedException">This instance's type overrides <see cref="GetNodeForReading"/>.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, or
        /// while it waited. Nothing was read, and an item waiting is still in the buffer.</exception>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>As <see cref="TryRead{T}(T[], out int, TimeSpan, CancellationToken)"/>, the one race in which a
        /// <see cref="CircularBufferStatus.TooSmall"/> item is lost included. A span of 0 elements gets
        /// <see cref="CircularBufferStatus.TooSmall"/> and the next item's length when the item holds at least one whole element;
        /// an item shorter than one element fits any span, an empty one included, and the call returns
        /// <see cref="CircularBufferStatus.Ok"/> with a length of 0 and takes the item.</remarks>
        public CircularBufferStatus TryRead<T>(Span<T> destination, out int length, TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
            where T : struct
        {
            // Before the node: FastStructure throws here for a type it cannot copy
            int elementSize = FastStructure.SizeOf<T>();

            int index, amount;
            CircularBufferStatus status;
            Node* node = TryReserveNodeForReading(timeout, cancellationToken, FitLimit(destination.Length, elementSize), out index, out status, out amount);
            if (node == null)
            {
                length = status == CircularBufferStatus.TooSmall ? amount / elementSize : 0;
                return status;
            }

            try
            {
                int elements = amount / elementSize;
                length = elements;
                // Only in the race the remarks name is the item taken bigger than the one looked at
                if (elements > destination.Length)
                {
                    status = CircularBufferStatus.TooSmall;
                    elements = destination.Length;
                }
                ReadSpanLeased(destination.Slice(0, elements), NodeBufferPosition(index));
            }
            finally
            {
                // Return the node for further writing, whether or not the copy succeeded
                ReturnAndExit(node);
            }
            return status;
        }
#endif

        /// <summary>
        /// The array and segment reads: the item's whole elements into <paramref name="count"/> elements of
        /// <paramref name="array"/> from <paramref name="offset"/>.
        /// </summary>
        private CircularBufferStatus TryReadElements<T>(T[] array, int offset, int count, out int length, TimeSpan timeout, CancellationToken cancellationToken)
            where T : struct
        {
            // Before the node: FastStructure throws here for a type it cannot copy
            int elementSize = FastStructure.SizeOf<T>();

            int index, amount;
            CircularBufferStatus status;
            Node* node = TryReserveNodeForReading(timeout, cancellationToken, FitLimit(count, elementSize), out index, out status, out amount);
            if (node == null)
            {
                length = status == CircularBufferStatus.TooSmall ? amount / elementSize : 0;
                return status;
            }

            try
            {
                int elements = amount / elementSize;
                length = elements;
                // Only in the race the public calls' remarks name is the item taken bigger than the one looked at
                if (elements > count)
                {
                    status = CircularBufferStatus.TooSmall;
                    elements = count;
                }
                ReadArrayLeased<T>(array, offset, elements, NodeBufferPosition(index));
            }
            finally
            {
                // Return the node for further writing, whether or not the copy succeeded
                ReturnAndExit(node);
            }
            return status;
        }

        /// <summary>
        /// What every TryRead does once it has checked its own arguments: the timeout, a subclass's own reservation, the token,
        /// and then the reservation, which looks first at whether this instance is closed.
        /// </summary>
        /// <remarks>The fit limit is the most bytes the next item may hold to be taken: from <see cref="FitLimit"/>, the
        /// structure's size, a capacity, or <see cref="AnySize"/>.</remarks>
        /// <returns>The node, with a lease on the mapping for the caller to release once it has returned the node, and in
        /// <paramref name="amount"/> the item's bytes; or null, with <paramref name="status"/> saying why, and for
        /// <see cref="CircularBufferStatus.TooSmall"/> the bytes of the item left in the buffer in <paramref name="amount"/>.</returns>
        private Node* TryReserveNodeForReading(TimeSpan timeout, CancellationToken cancellationToken, int fitLimit, out int index, out CircularBufferStatus status, out int amount)
        {
            int milliseconds = WaitTimeout.ToMilliseconds(timeout);
            if (_overridesGetNodeForReading)
                throw ReservesNodesItself("GetNodeForReading", "TryRead", "Read");
            cancellationToken.ThrowIfCancellationRequested();

            Reservation reservation;
            Node* node = TakeNodeForReading(milliseconds, cancellationToken, fitLimit, out index, out reservation, out amount);
            status = (CircularBufferStatus)reservation;
            return node;
        }

        /// <summary>
        /// The most bytes an item may hold for its whole elements of <paramref name="elementSize"/> bytes to fit in
        /// <paramref name="count"/> elements: an item of 10 bytes holds 2 whole elements of 4 bytes, and fits 2 or more.
        /// </summary>
        private static int FitLimit(int count, int elementSize)
        {
            long bytes = ((long)count + 1) * elementSize - 1;
            return bytes > int.MaxValue ? int.MaxValue : (int)bytes;
        }
#endif

        #endregion

#if NET40Plus
        #region Claims

        // Which claims are live: one stamp per node, 0 for a node with no live claim. Made by the first claim, and dropped as the
        // mapping is released. A claim is a value that can be copied, so whether it is live is kept here and not in the claim:
        // the first finish swaps the node's stamp back to 0, and a later one, through the claim or a copy, finds another stamp.
        private int[] _claimStamps;
        // The stamp of the last claim made. A claim's stamp is the next value that is not 0
        private int _lastClaimStamp;

        /// <summary>
        /// For tests: sets the stamp of the last claim made, so that the next claims' stamps follow it.
        /// </summary>
        internal void SetLastClaimStamp(int stamp)
        {
            Interlocked.Exchange(ref _lastClaimStamp, stamp);
        }

        /// <summary>
        /// Reserves the next free node for the caller to write one item into, in place.
        /// </summary>
        /// <param name="claim">The node, for <see cref="CircularBufferStatus.Ok"/>: write the item into its bytes, then call
        /// <see cref="CircularBufferWriteClaim.Commit"/> with the item's length, or <see cref="CircularBufferWriteClaim.Abort"/>.
        /// Otherwise a claim that was never made.</param>
        /// <param name="timeout">How long to wait for a free node, for the whole call: <see cref="TimeSpan.Zero"/> to look once,
        /// <c>Timeout.InfiniteTimeSpan</c> (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds,
        /// truncated to whole milliseconds.</param>
        /// <param name="cancellationToken">Cancels the wait for a free node.</param>
        /// <returns><see cref="CircularBufferStatus.Ok"/> with the node claimed; <see cref="CircularBufferStatus.TimedOut"/>
        /// if no node was free by the timeout; <see cref="CircularBufferStatus.Closed"/> if no node is free and the owner has shut
        /// the buffer down, or this instance was closed while the call waited.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is below zero and not
        /// <c>Timeout.InfiniteTimeSpan</c>, or over <see cref="int.MaxValue"/> milliseconds.</exception>
        /// <exception cref="NotSupportedException">This instance's type overrides <see cref="GetNodeForWriting"/>, which takes an
        /// <see cref="int"/> timeout and no token.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, or
        /// while it waited. Nothing was claimed.</exception>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>
        /// <para>The item is written straight into the buffer's memory, with no copy. The arguments are checked first, then the
        /// token, before anything waits, as <see cref="TryWrite{T}(T[], TimeSpan, CancellationToken)"/> does.</para>
        /// <para>Finish every claim, with <see cref="CircularBufferWriteClaim.Commit"/>,
        /// <see cref="CircularBufferWriteClaim.Abort"/> or <see cref="CircularBufferWriteClaim.Dispose"/>. Until then the node is
        /// the claim's: items written after it cannot be read, and once the buffer comes round to it writers find no room. An
        /// aborted claim leaves an empty item, which readers skip; a reader using a version before 2.4.0 returns 0 for one.</para>
        /// <para>A claim keeps the buffer's memory mapped until it is finished. <see cref="SharedBuffer.Close"/> on this instance
        /// returns at once meanwhile, the node's bytes stay valid, and <see cref="CircularBufferWriteClaim.Commit"/> still makes
        /// the item available to the other instances. A claim that is never finished keeps the memory mapped for the life of the
        /// process.</para>
        /// <para>A claim meets the one race the buffer's other calls meet. A buffer with one writer and one reader meets it only when
        /// the writer uses <see cref="CircularBufferFullMode.DropOldest"/>, since such a write takes items as a reader does. A call that has looked at the buffer and is paused before it takes its node, while the others go exactly once
        /// round the buffer, takes a node on a buffer that is no longer as it looked, and cannot tell. A write claim may then
        /// hold a node while the buffer is full, one a reader may still be reading. If two live claims are given the same node
        /// this way, the first is no longer live: its <see cref="CircularBufferWriteClaim.Commit"/> throws
        /// <see cref="InvalidOperationException"/>, its <see cref="CircularBufferWriteClaim.Abort"/> does nothing, and this
        /// instance's memory stays mapped until the process ends.</para>
        /// </remarks>
        public CircularBufferStatus TryClaimForWriting(out CircularBufferWriteClaim claim, TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
        {
            claim = default(CircularBufferWriteClaim);
            int milliseconds = WaitTimeout.ToMilliseconds(timeout);
            if (_overridesGetNodeForWriting)
                throw ReservesNodesItself("GetNodeForWriting", "TryClaimForWriting", "Write");
            cancellationToken.ThrowIfCancellationRequested();

            int index;
            Reservation reservation;
            Node* node = TakeNodeForWriting(milliseconds, cancellationToken, out index, out reservation);
            if (node == null)
                return (CircularBufferStatus)reservation;

            int stamp = 0;
            try
            {
                stamp = StampClaim(index);
            }
            finally
            {
                // Without a stamp there is no claim to finish: post the node empty
                if (stamp == 0)
                    PostAndExit(node, 0);
            }
            claim = new CircularBufferWriteClaim(this, index, stamp, NodeBufferSize);
            return CircularBufferStatus.Ok;
        }

        /// <summary>
        /// Takes the next item for the caller to read in place.
        /// </summary>
        /// <param name="claim">The item, for <see cref="CircularBufferStatus.Ok"/>: read its bytes,
        /// <see cref="CircularBufferReadClaim.Length"/> of them, then call <see cref="CircularBufferReadClaim.Release"/>.
        /// Otherwise a claim that was never made.</param>
        /// <param name="timeout">How long to wait for an item, for the whole call: <see cref="TimeSpan.Zero"/> to look once,
        /// <c>Timeout.InfiniteTimeSpan</c> (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds,
        /// truncated to whole milliseconds.</param>
        /// <param name="cancellationToken">Cancels the wait for an item.</param>
        /// <returns><see cref="CircularBufferStatus.Ok"/> with the item claimed, which is then gone from the buffer;
        /// <see cref="CircularBufferStatus.TimedOut"/> if nothing came to read by the timeout;
        /// <see cref="CircularBufferStatus.Closed"/> if nothing is left to read and the owner has shut the buffer down, or this
        /// instance was closed while the call waited. Never <see cref="CircularBufferStatus.TooSmall"/>: a claim takes an item
        /// of any size.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is below zero and not
        /// <c>Timeout.InfiniteTimeSpan</c>, or over <see cref="int.MaxValue"/> milliseconds.</exception>
        /// <exception cref="NotSupportedException">This instance's type overrides <see cref="GetNodeForReading"/>, which takes an
        /// <see cref="int"/> timeout and no token.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, or
        /// while it waited. Nothing was claimed, and an item waiting is still in the buffer.</exception>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>
        /// <para>The item is read where it lies in the buffer's memory, with no copy. The arguments are checked first, then the
        /// token, before anything waits, and empty items are skipped, as
        /// <see cref="TryRead{T}(T[], out int, TimeSpan, CancellationToken)"/> does.</para>
        /// <para>Finish every claim, with <see cref="CircularBufferReadClaim.Release"/> or
        /// <see cref="CircularBufferReadClaim.Dispose"/>. Until then the node is the claim's: it cannot be written again, and
        /// once the buffer comes round to it writers find no room. The item cannot be put back for another reader.</para>
        /// <para>A claim keeps the buffer's memory mapped until it is released. <see cref="SharedBuffer.Close"/> on this instance
        /// returns at once meanwhile, and the item's bytes stay readable. A claim that is never released keeps the memory mapped
        /// for the life of the process.</para>
        /// <para>A claim meets the one race the buffer's other calls meet. A buffer with one writer and one reader meets it only when
        /// the writer uses <see cref="CircularBufferFullMode.DropOldest"/>, since such a write takes items as a reader does. A call that has looked at the buffer and is paused before it takes its node, while the others go exactly once
        /// round the buffer, takes a node on a buffer that is no longer as it looked, and cannot tell. A read claim may then
        /// hold a node that no writer has finished, and gives what the node holds. If two live claims are given the same node
        /// this way, the first is no longer live: its <see cref="CircularBufferReadClaim.Release"/> does nothing, and this
        /// instance's memory stays mapped until the process ends.</para>
        /// </remarks>
        public CircularBufferStatus TryClaimForReading(out CircularBufferReadClaim claim, TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
        {
            claim = default(CircularBufferReadClaim);
            int milliseconds = WaitTimeout.ToMilliseconds(timeout);
            if (_overridesGetNodeForReading)
                throw ReservesNodesItself("GetNodeForReading", "TryClaimForReading", "Read");
            cancellationToken.ThrowIfCancellationRequested();

            int index, amount;
            Reservation reservation;
            Node* node = TakeNodeForReading(milliseconds, cancellationToken, AnySize, out index, out reservation, out amount);
            if (node == null)
                return (CircularBufferStatus)reservation;

            int stamp = 0;
            try
            {
                stamp = StampClaim(index);
            }
            finally
            {
                // Without a stamp there is no claim to finish: return the node
                if (stamp == 0)
                    ReturnAndExit(node);
            }
            claim = new CircularBufferReadClaim(this, index, stamp, amount);
            return CircularBufferStatus.Ok;
        }

        /// <summary>
        /// Marks node <paramref name="index"/>, which the caller has reserved and holds a lease for, as a live claim's.
        /// </summary>
        /// <returns>The claim's stamp, never 0.</returns>
        private int StampClaim(int index)
        {
            int[] stamps = _claimStamps;
            if (stamps == null)
            {
                // Two first claims agree on one array
                int[] made = new int[NodeCount];
                stamps = Interlocked.CompareExchange(ref _claimStamps, made, null) ?? made;
            }

            int stamp;
            do
                stamp = Interlocked.Increment(ref _lastClaimStamp);
            while (stamp == 0); // 0 is a node with no live claim, so the counter skips it when it wraps

            // The node is this claim's alone, so nothing else writes its stamp until the claim is finished
            Interlocked.Exchange(ref stamps[index], stamp);
            return stamp;
        }

        /// <summary>
        /// Whether the claim on node <paramref name="index"/> with this stamp is live: made, and not finished.
        /// </summary>
        private bool ClaimIsLive(int index, int stamp)
        {
            int[] stamps = _claimStamps;
            return stamp != 0 && stamps != null && index < stamps.Length && Interlocked.CompareExchange(ref stamps[index], stamp, stamp) == stamp;
        }

        /// <summary>
        /// Finishes the claim on node <paramref name="index"/> with this stamp, once: the caller then posts or returns the node
        /// and releases the claim's lease.
        /// </summary>
        /// <returns>false if the claim is not live, and there is nothing to do.</returns>
        private bool EndClaim(int index, int stamp)
        {
            int[] stamps = _claimStamps;
            return stamp != 0 && stamps != null && index < stamps.Length && Interlocked.CompareExchange(ref stamps[index], 0, stamp) == stamp;
        }

        /// <summary>
        /// Where a live claim's node's bytes start.
        /// </summary>
        /// <exception cref="InvalidOperationException">The claim is finished.</exception>
        internal IntPtr ClaimPointer(int index, int stamp)
        {
            if (!ClaimIsLive(index, stamp))
                throw ClaimFinished();
            return new IntPtr(BufferStartPtr + NodeBufferPosition(index));
        }

#if SPANS
        /// <summary>
        /// The first <paramref name="length"/> bytes of a live claim's node.
        /// </summary>
        /// <exception cref="InvalidOperationException">The claim is finished.</exception>
        internal Span<byte> ClaimSpan(int index, int stamp, int length)
        {
            if (!ClaimIsLive(index, stamp))
                throw ClaimFinished();
            return new Span<byte>(BufferStartPtr + NodeBufferPosition(index), length);
        }
#endif

        /// <summary>
        /// Posts a write claim's node with <paramref name="length"/> bytes, and releases the claim's lease.
        /// </summary>
        /// <exception cref="InvalidOperationException">The claim is finished.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is outside 0 to
        /// <see cref="NodeBufferSize"/>; the claim stays live.</exception>
        internal void CommitClaim(int index, int stamp, int length)
        {
            if (!ClaimIsLive(index, stamp))
                throw ClaimFinished();
            if (length < 0 || length > NodeBufferSize)
                throw CommitLengthOutOfRange(length);
            Node* node = this[index];
            if (!EndClaim(index, stamp))
                throw ClaimFinished();
            PostAndExit(node, length);
        }

        /// <summary>
        /// Posts a write claim's node empty and releases the claim's lease, unless the claim is finished.
        /// </summary>
        internal void AbortClaim(int index, int stamp)
        {
            if (!ClaimIsLive(index, stamp))
                return;
            Node* node = this[index];
            if (EndClaim(index, stamp))
                PostAndExit(node, 0);
        }

        /// <summary>
        /// Returns a read claim's node for writing and releases the claim's lease, unless the claim is finished.
        /// </summary>
        internal void ReleaseClaim(int index, int stamp)
        {
            if (!ClaimIsLive(index, stamp))
                return;
            Node* node = this[index];
            if (EndClaim(index, stamp))
                ReturnAndExit(node);
        }

        /// <summary>
        /// Reserves up to <paramref name="maxCount"/> free nodes in one step, at least one, for the caller to write an item into
        /// each, in place.
        /// </summary>
        /// <param name="maxCount">The most nodes to reserve, from 1 to <see cref="NodeCount"/> - 1.</param>
        /// <param name="batch">The nodes, for <see cref="CircularBufferStatus.Ok"/>: <see cref="CircularBufferWriteBatch.Count"/>
        /// of them, which is the free nodes there were when that is fewer than <paramref name="maxCount"/>. Write an item into
        /// each, give each its length with <see cref="CircularBufferWriteBatch.SetLength"/>, then call
        /// <see cref="CircularBufferWriteBatch.Commit"/> or <see cref="CircularBufferWriteBatch.Abort"/>. Otherwise a batch that
        /// was never made.</param>
        /// <param name="timeout">How long to wait for a free node, for the whole call: <see cref="TimeSpan.Zero"/> to look once,
        /// <c>Timeout.InfiniteTimeSpan</c> (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds,
        /// truncated to whole milliseconds. The call waits for the first free node only, never for <paramref name="maxCount"/>
        /// of them.</param>
        /// <param name="cancellationToken">Cancels the wait for a free node.</param>
        /// <returns><see cref="CircularBufferStatus.Ok"/> with the nodes reserved; <see cref="CircularBufferStatus.TimedOut"/>
        /// if no node was free by the timeout; <see cref="CircularBufferStatus.Closed"/> if no node is free and the owner has shut
        /// the buffer down, or this instance was closed while the call waited.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is below 1 or over
        /// <see cref="NodeCount"/> - 1. -or- <paramref name="timeout"/> is below zero and not <c>Timeout.InfiniteTimeSpan</c>, or
        /// over <see cref="int.MaxValue"/> milliseconds.</exception>
        /// <exception cref="NotSupportedException">This instance's type overrides <see cref="GetNodeForWriting"/>, which takes an
        /// <see cref="int"/> timeout and no token.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, or
        /// while it waited. Nothing was reserved.</exception>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>
        /// <para>The nodes are reserved together, and <see cref="CircularBufferWriteBatch.Commit"/> makes the items available
        /// in order and wakes a waiting reader once, where as many single writes reserve one by one and may each wake a
        /// reader. A second reader that is waiting finds its item when it next looks, within about 10 ms.</para>
        /// <para>Finish every batch, with <see cref="CircularBufferWriteBatch.Commit"/>,
        /// <see cref="CircularBufferWriteBatch.Abort"/> or <see cref="CircularBufferWriteBatch.Dispose"/>. Until then its nodes
        /// are the batch's, as a node is a claim's: see
        /// <see cref="TryClaimForWriting(out CircularBufferWriteClaim, TimeSpan, CancellationToken)"/>, whose remarks on
        /// <see cref="SharedBuffer.Close"/> and on an aborted claim hold for a batch too. An item that is never given a length
        /// is left empty, and readers skip it.</para>
        /// <para>A batch meets the one race the buffer's other calls meet. A buffer with one writer and one reader meets it only when
        /// the writer uses <see cref="CircularBufferFullMode.DropOldest"/>, since such a write takes items as a reader does. A call that has looked at the buffer and is paused before it takes its nodes, while the others go exactly once
        /// round the buffer, takes nodes on a buffer that is no longer as it looked, and cannot tell. Where a single call then
        /// holds one node it should not, a batch may hold up to <paramref name="maxCount"/>.</para>
        /// </remarks>
        public CircularBufferStatus TryClaimBatchForWriting(int maxCount, out CircularBufferWriteBatch batch, TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
        {
            batch = default(CircularBufferWriteBatch);
            if (maxCount < 1 || maxCount > NodeCount - 1)
                throw MaxCountOutOfRange(maxCount);
            int milliseconds = WaitTimeout.ToMilliseconds(timeout);
            if (_overridesGetNodeForWriting)
                throw ReservesNodesItself("GetNodeForWriting", "TryClaimBatchForWriting", "Write");
            cancellationToken.ThrowIfCancellationRequested();

            int index, count;
            Reservation reservation;
            Node* node = TakeNodesForWriting(milliseconds, cancellationToken, maxCount, out index, out count, out reservation);
            if (node == null)
                return (CircularBufferStatus)reservation;

            int stamp = 0;
            try
            {
                // An item that is never given a length is empty
                for (int i = 0; i < count; i++)
                    this[After(index, i)]->AmountWritten = 0;
                stamp = StampClaim(index);
            }
            finally
            {
                // Without a stamp there is no batch to finish: post the nodes empty
                if (stamp == 0)
                    PostNodesAndExit(index, count, true);
            }
            batch = new CircularBufferWriteBatch(this, index, count, stamp, NodeBufferSize);
            return CircularBufferStatus.Ok;
        }

        /// <summary>
        /// Takes up to <paramref name="maxCount"/> items in one step, at least one, for the caller to read in place.
        /// </summary>
        /// <param name="maxCount">The most items to take, from 1 to <see cref="NodeCount"/> - 1.</param>
        /// <param name="batch">The items, for <see cref="CircularBufferStatus.Ok"/>: <see cref="CircularBufferReadBatch.Count"/>
        /// of them, in the order they were written. Read each where it lies, then call
        /// <see cref="CircularBufferReadBatch.Release"/>. Otherwise a batch that was never made.</param>
        /// <param name="timeout">How long to wait for an item, for the whole call: <see cref="TimeSpan.Zero"/> to look once,
        /// <c>Timeout.InfiniteTimeSpan</c> (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds,
        /// truncated to whole milliseconds. The call waits for the first item only, never for <paramref name="maxCount"/> of
        /// them.</param>
        /// <param name="cancellationToken">Cancels the wait for an item.</param>
        /// <returns><see cref="CircularBufferStatus.Ok"/> with the items taken, which are then gone from the buffer;
        /// <see cref="CircularBufferStatus.TimedOut"/> if nothing came to read by the timeout;
        /// <see cref="CircularBufferStatus.Closed"/> if nothing is left to read and the owner has shut the buffer down, or this
        /// instance was closed while the call waited. Never <see cref="CircularBufferStatus.TooSmall"/>: a batch takes items
        /// of any size.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is below 1 or over
        /// <see cref="NodeCount"/> - 1. -or- <paramref name="timeout"/> is below zero and not <c>Timeout.InfiniteTimeSpan</c>, or
        /// over <see cref="int.MaxValue"/> milliseconds.</exception>
        /// <exception cref="NotSupportedException">This instance's type overrides <see cref="GetNodeForReading"/>, which takes an
        /// <see cref="int"/> timeout and no token.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, or
        /// while it waited. Nothing was taken, and an item waiting is still in the buffer.</exception>
        /// <exception cref="ObjectDisposedException">This instance was closed before the call.</exception>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the node list.</exception>
        /// <remarks>
        /// <para>The batch holds the items that were there when the call looked, up to <paramref name="maxCount"/>, and stops
        /// before an empty item, which the next call skips. So every item in a batch has at least one byte.
        /// <see cref="CircularBufferReadBatch.Release"/> returns the nodes together and wakes a waiting writer once.</para>
        /// <para>Finish every batch, with <see cref="CircularBufferReadBatch.Release"/> or
        /// <see cref="CircularBufferReadBatch.Dispose"/>. Until then its nodes are the batch's, as a node is a claim's: see
        /// <see cref="TryClaimForReading(out CircularBufferReadClaim, TimeSpan, CancellationToken)"/>, whose remarks on
        /// <see cref="SharedBuffer.Close"/> hold for a batch too. The items cannot be put back for another reader.</para>
        /// <para>A batch meets the one race the buffer's other calls meet. A buffer with one writer and one reader meets it only when
        /// the writer uses <see cref="CircularBufferFullMode.DropOldest"/>, since such a write takes items as a reader does. A call that has looked at the buffer and is paused before it takes its items, while the others go exactly once
        /// round the buffer, takes nodes on a buffer that is no longer as it looked, and cannot tell. A batch may then hold up
        /// to <paramref name="maxCount"/> nodes that no writer has finished, and gives what each holds, which can be nothing:
        /// <see cref="CircularBufferReadBatch.GetLength"/> is then 0.</para>
        /// </remarks>
        public CircularBufferStatus TryClaimBatchForReading(int maxCount, out CircularBufferReadBatch batch, TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
        {
            batch = default(CircularBufferReadBatch);
            if (maxCount < 1 || maxCount > NodeCount - 1)
                throw MaxCountOutOfRange(maxCount);
            int milliseconds = WaitTimeout.ToMilliseconds(timeout);
            if (_overridesGetNodeForReading)
                throw ReservesNodesItself("GetNodeForReading", "TryClaimBatchForReading", "Read");
            cancellationToken.ThrowIfCancellationRequested();

            int index, count, amount;
            Reservation reservation;
            Node* node = TakeNodesForReading(milliseconds, cancellationToken, AnySize, maxCount, out index, out count, out reservation, out amount);
            if (node == null)
                return (CircularBufferStatus)reservation;

            int stamp = 0;
            try
            {
                stamp = StampClaim(index);
            }
            finally
            {
                // Without a stamp there is no batch to finish: return the nodes
                if (stamp == 0)
                    ReturnNodesAndExit(index, count);
            }
            batch = new CircularBufferReadBatch(this, index, count, stamp);
            return CircularBufferStatus.Ok;
        }

        /// <summary>
        /// The node of item <paramref name="item"/> of a live batch of <paramref name="count"/> nodes from node
        /// <paramref name="first"/>.
        /// </summary>
        /// <exception cref="InvalidOperationException">The batch is finished.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="item"/> is outside the batch.</exception>
        private int BatchNode(int first, int count, int stamp, int item)
        {
            if (!ClaimIsLive(first, stamp))
                throw ClaimFinished();
            if (item < 0 || item >= count)
                throw BatchIndexOutOfRange(item, count);
            return After(first, item);
        }

        /// <summary>
        /// Where the bytes of a live batch's item <paramref name="item"/> start.
        /// </summary>
        internal IntPtr BatchPointer(int first, int count, int stamp, int item)
        {
            return new IntPtr(BufferStartPtr + NodeBufferPosition(BatchNode(first, count, stamp, item)));
        }

        /// <summary>
        /// The bytes that item <paramref name="item"/> of a live read batch holds, as its node says now.
        /// </summary>
        internal int BatchLength(int first, int count, int stamp, int item)
        {
            return Clamp(this[BatchNode(first, count, stamp, item)]->AmountWritten);
        }

        /// <summary>
        /// Gives item <paramref name="item"/> of a live write batch its length, which the node holds until the batch is posted.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is outside 0 to <see cref="NodeBufferSize"/>.</exception>
        internal void SetBatchLength(int first, int count, int stamp, int item, int length)
        {
            Node* node = this[BatchNode(first, count, stamp, item)];
            if (length < 0 || length > NodeBufferSize)
                throw CommitLengthOutOfRange(length);
            node->AmountWritten = length;
        }

#if SPANS
        /// <summary>
        /// The whole node of a live write batch's item <paramref name="item"/>.
        /// </summary>
        internal Span<byte> WriteBatchSpan(int first, int count, int stamp, int item)
        {
            return new Span<byte>(BufferStartPtr + NodeBufferPosition(BatchNode(first, count, stamp, item)), NodeBufferSize);
        }

        /// <summary>
        /// The bytes of a live read batch's item <paramref name="item"/>.
        /// </summary>
        internal ReadOnlySpan<byte> ReadBatchSpan(int first, int count, int stamp, int item)
        {
            int index = BatchNode(first, count, stamp, item);
            return new ReadOnlySpan<byte>(BufferStartPtr + NodeBufferPosition(index), Clamp(this[index]->AmountWritten));
        }
#endif

        /// <summary>
        /// Posts a write batch's nodes, each with the length it was given, and releases the batch's lease.
        /// </summary>
        /// <exception cref="InvalidOperationException">The batch is finished.</exception>
        internal void CommitBatch(int first, int count, int stamp)
        {
            if (!EndClaim(first, stamp))
                throw ClaimFinished();
            PostNodesAndExit(first, count, false);
        }

        /// <summary>
        /// Posts a write batch's nodes empty and releases the batch's lease, unless the batch is finished.
        /// </summary>
        internal void AbortBatch(int first, int count, int stamp)
        {
            if (EndClaim(first, stamp))
                PostNodesAndExit(first, count, true);
        }

        /// <summary>
        /// Returns a read batch's nodes for writing and releases the batch's lease, unless the batch is finished.
        /// </summary>
        internal void ReleaseBatch(int first, int count, int stamp)
        {
            if (EndClaim(first, stamp))
                ReturnNodesAndExit(first, count);
        }

        /// <summary>
        /// Posts the <paramref name="count"/> nodes from node <paramref name="first"/>, which a batch reserved, and releases the
        /// batch's lease on the mapping. Each node holds the length the batch gave it, or nothing for <paramref name="empty"/>.
        /// </summary>
        /// <remarks>A subclass that overrides <see cref="PostNode"/> is given each node in order, as it is given the node of a
        /// single write.</remarks>
        private void PostNodesAndExit(int first, int count, bool empty)
        {
            try
            {
                if (empty)
                {
                    for (int i = 0; i < count; i++)
                        this[After(first, i)]->AmountWritten = 0;
                }
                if (Overrides(ref _overridesPostNode, "PostNode"))
                {
                    for (int i = 0; i < count; i++)
                        PostNode(this[After(first, i)]);
                }
                else
                    PostNodes(first, count);
            }
            finally
            {
                Exit();
            }
        }

        /// <summary>
        /// Returns the <paramref name="count"/> nodes from node <paramref name="first"/>, which a batch took, for writing, and
        /// releases the batch's lease on the mapping.
        /// </summary>
        /// <remarks>A subclass that overrides <see cref="ReturnNode"/> is given each node in order, as it is given the node of a
        /// single read.</remarks>
        private void ReturnNodesAndExit(int first, int count)
        {
            try
            {
                if (Overrides(ref _overridesReturnNode, "ReturnNode"))
                {
                    for (int i = 0; i < count; i++)
                        ReturnNode(this[After(first, i)]);
                }
                else
                    ReturnNodes(first, count);
            }
            finally
            {
                Exit();
            }
        }

        /// <summary>
        /// <see cref="PostNode"/> for the nodes of a batch: makes them available for reading, in order, and sets the "data
        /// exists" event at most once.
        /// </summary>
        /// <remarks>Every node's flag is set before the walk, the last with a full fence, so that each node's data and
        /// AmountWritten are visible before its flag, and every flag before the loads of WriteEnd. The walk is
        /// <see cref="PostNode"/>'s: another writer's walk may move WriteEnd over any of these nodes first, and this one may
        /// move it over another writer's. One set is all a batch can rely on: on Linux and macOS a second set that comes before
        /// the woken reader has run adds nothing. A second waiting reader looks again within its slice.</remarks>
        private void PostNodes(int first, int count)
        {
            for (int i = 0; i < count - 1; i++)
                this[After(first, i)]->DoneWrite = 1;
#pragma warning disable 0420 // ignore ref to volatile warning - Interlocked API
            Interlocked.Exchange(ref this[After(first, count - 1)]->DoneWrite, 1);

            bool readerAtTheBoundary = false;
            for (; ; )
            {
                int blockIndex = HeaderIndex(_nodeHeader->WriteEnd, "WriteEnd");
                Node* node = this[blockIndex];
                if (Interlocked.CompareExchange(ref node->DoneWrite, 0, 1) != 1)
                    break;

                if (Interlocked.CompareExchange(ref _nodeHeader->WriteEnd, Next(blockIndex), blockIndex) != blockIndex)
                {
                    // WriteEnd moved on between its read and the flag's swap, so the flag was not for that pass: it is the node's
                    // next post, made before WriteEnd came round to it. Give it back, or WriteEnd would stop there for good
                    Interlocked.Exchange(ref node->DoneWrite, 1);
                    continue;
                }

                // A reader may be waiting for this node
                if (blockIndex == HeaderIndex(_nodeHeader->ReadStart, "ReadStart"))
                    readerAtTheBoundary = true;
            }
#pragma warning restore 0420

            if (readerAtTheBoundary)
            {
                Stepped(RingStep.SetEvent);
                _dataExists.Set();
            }
        }

        /// <summary>
        /// <see cref="ReturnNode"/> for the nodes of a batch: makes them available for writing, in order, and sets the "node
        /// available" event at most once.
        /// </summary>
        private void ReturnNodes(int first, int count)
        {
            // Each node is emptied while it is still this reader's, and its flag set after
            for (int i = 0; i < count; i++)
                this[After(first, i)]->AmountWritten = 0;
            for (int i = 0; i < count - 1; i++)
                this[After(first, i)]->DoneRead = 1;
#pragma warning disable 0420 // ignore ref to volatile warning - Interlocked API
            Interlocked.Exchange(ref this[After(first, count - 1)]->DoneRead, 1);

            bool writerAtTheBoundary = false;
            for (; ; )
            {
                int blockIndex = HeaderIndex(_nodeHeader->ReadEnd, "ReadEnd");
                Node* node = this[blockIndex];
                if (Interlocked.CompareExchange(ref node->DoneRead, 0, 1) != 1)
                    break;

                if (Interlocked.CompareExchange(ref _nodeHeader->ReadEnd, Next(blockIndex), blockIndex) != blockIndex)
                {
                    // As in PostNodes: the flag was the node's next return, made before ReadEnd came round to it
                    Interlocked.Exchange(ref node->DoneRead, 1);
                    continue;
                }

                // A writer may be waiting for this node
                if (Prev(blockIndex) == HeaderIndex(_nodeHeader->WriteStart, "WriteStart"))
                    writerAtTheBoundary = true;
            }
#pragma warning restore 0420

            if (writerAtTheBoundary)
            {
                Stepped(RingStep.SetEvent);
                _nodeAvailable.Set();
            }
        }

        // Whether this instance's type overrides PostNode, as _overridesReturnNode is for ReturnNode
        private int _overridesPostNode;

        // The claims' exceptions, built out of line as the Try calls' are
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private ArgumentOutOfRangeException MaxCountOutOfRange(int maxCount)
        {
            return new ArgumentOutOfRangeException("maxCount", maxCount, String.Format("A batch on the circular buffer \"{0}\" takes from 1 to {1} nodes, one fewer than the buffer has.", Name, NodeCount - 1));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private ArgumentOutOfRangeException BatchIndexOutOfRange(int index, int count)
        {
            return new ArgumentOutOfRangeException("index", index, String.Format("This batch on the circular buffer \"{0}\" holds items 0 to {1}.", Name, count - 1));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private InvalidOperationException ClaimFinished()
        {
            return new InvalidOperationException(String.Format("This claim on the circular buffer \"{0}\" is finished: it was committed, aborted or released.", Name));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static InvalidOperationException ClaimNeverMade()
        {
            return new InvalidOperationException("This claim was never made: the call that gives a claim did not return Ok.");
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private ArgumentOutOfRangeException CommitLengthOutOfRange(int length)
        {
            return new ArgumentOutOfRangeException("length", length, String.Format("The length of an item in the circular buffer \"{0}\" must be from 0 to {1}, the size of a node.", Name, NodeBufferSize));
        }

        #endregion
#endif
    }
}

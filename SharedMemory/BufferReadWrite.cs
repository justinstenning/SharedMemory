// SharedMemory (File: SharedMemory\bufferreadwrite.cs)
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
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Permissions;
using System.Text;

namespace SharedMemory
{
    /// <summary>
    /// Read/Write buffer with support for simple inter-process read/write synchronisation.
    /// </summary>
#if NETFULL
    [PermissionSet(SecurityAction.LinkDemand)]
#endif
    public unsafe class BufferReadWrite : BufferWithLocks
    {
        #region Constructors

        /// <summary>
        /// Creates a new shared memory buffer with the specified name and size
        /// </summary>
        /// <param name="name">The name of the shared memory to create</param>
        /// <param name="bufferSize">The size of the buffer</param>
        public BufferReadWrite(string name, int bufferSize)
            : this(name, bufferSize, SharedMemoryOptions.Defaults)
        {
        }

        /// <summary>
        /// Creates a new shared memory buffer with the specified name and size, as <paramref name="options"/> say.
        /// </summary>
        /// <param name="name">The name of the shared memory to create</param>
        /// <param name="bufferSize">The size of the buffer</param>
        /// <param name="options">The open mode, the waits of an open, and on Linux and macOS the folder of the buffer's files.
        /// With the default options, this creates the buffer as
        /// <see cref="BufferReadWrite(string, int)"/> does.</param>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentException"><see cref="SharedMemoryOptions.UnixDirectory"/> is not an absolute path: it is empty, does not
        /// start with <c>/</c>, or holds a NUL character.</exception>
        /// <exception cref="System.IO.DirectoryNotFoundException">On Linux and macOS, the folder that <see cref="SharedMemoryOptions.UnixDirectory"/>
        /// names does not exist or is not a folder, even with an open timeout.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferSize"/> is not larger than zero. -or- An option is out of
        /// range: see <see cref="SharedMemoryOptions"/>.</exception>
        /// <remarks>With <see cref="SharedMemoryOpenMode.CreateOrOpen"/>, if the name is already in use, this opens the buffer there,
        /// which must be a BufferReadWrite with the same size, waiting for its owner to finish creating it. <see cref="SharedBuffer.CreatedSharedMemory"/>
        /// is then false. If its owner had closed it, this instance takes it over and becomes its owner
        /// (<see cref="SharedBuffer.IsOwnerOfSharedMemory"/>); its contents are kept.</remarks>
        /// <exception cref="System.IO.IOException">With <see cref="SharedMemoryOpenMode.CreateNew"/>, the name is already in use.</exception>
        /// <exception cref="InvalidOperationException">With <see cref="SharedMemoryOpenMode.CreateOrOpen"/>, the buffer already there is
        /// another kind of buffer, or has other sizes; or it is not ready: its owner had not finished creating it within the open
        /// timeout, or 1 s without one, or closed it first; or it was created by a later version of SharedMemory, with a layout this
        /// version cannot read.</exception>
        /// <exception cref="OperationCanceledException">The options' <c>OpenCancellationToken</c>, in every build but .NET Framework 3.5, is already cancelled, or
        /// is cancelled while create-or-open waits.</exception>
        public BufferReadWrite(string name, int bufferSize, SharedMemoryOptions options)
            : base(name, bufferSize, true, options)
        {
            try
            {
                Open();
            }
            catch
            {
                // Nobody can dispose an instance whose constructor threw
                DisposeEvents();
                throw;
            }
        }

        /// <summary>
        /// Opens an existing shared memory buffer with the specified name
        /// </summary>
        /// <param name="name">The name of the shared memory to open</param>
        /// <remarks>If the owner is still creating the buffer, this waits up to 1 s for it to finish.</remarks>
        /// <exception cref="InvalidOperationException">The buffer is not ready: its owner had not finished creating it after 1 s, or closed
        /// it first. -or- It was created by a later version of SharedMemory, with a layout this version cannot read. -or- Its header is
        /// damaged.</exception>
        public BufferReadWrite(string name)
            : this(name, SharedMemoryOptions.Defaults)
        {
        }

        /// <summary>
        /// Opens an existing shared memory buffer with the specified name, waiting for it as <paramref name="options"/> say.
        /// </summary>
        /// <param name="name">The name of the shared memory to open</param>
        /// <param name="options">The waits of the open: <see cref="SharedMemoryOptions.OpenTimeout"/>, and on .NET Framework 4 and later
        /// <c>OpenCancellationToken</c>; and on Linux and macOS the folder it looks in, <see cref="SharedMemoryOptions.UnixDirectory"/>.
        /// <see cref="SharedMemoryOptions.OpenMode"/> is ignored. With the
        /// default options, this opens the buffer as <see cref="BufferReadWrite(string)"/> does.</param>
        /// <remarks>With an <see cref="SharedMemoryOptions.OpenTimeout"/>, this waits within it for the name to appear and for the owner
        /// to finish creating the buffer; without one, a missing name throws at once, and the owner is waited for up to 1 s.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentException"><see cref="SharedMemoryOptions.UnixDirectory"/> is not an absolute path: it is empty, does not
        /// start with <c>/</c>, or holds a NUL character.</exception>
        /// <exception cref="System.IO.DirectoryNotFoundException">On Linux and macOS, the folder that <see cref="SharedMemoryOptions.UnixDirectory"/>
        /// names does not exist or is not a folder, even with an open timeout.</exception>
        /// <exception cref="ArgumentOutOfRangeException">An option is out of range: see <see cref="SharedMemoryOptions"/>.</exception>
        /// <exception cref="System.IO.FileNotFoundException">The name does not exist, or did not appear within the open timeout.</exception>
        /// <exception cref="InvalidOperationException">The buffer is not ready: its owner had not finished creating it after 1 s, or within
        /// the open timeout, or closed it first. -or- It was created by a later version of SharedMemory, with a layout this version cannot
        /// read. -or- Its header is damaged.</exception>
        /// <exception cref="OperationCanceledException">The options' <c>OpenCancellationToken</c>, in every build but .NET Framework 3.5, was cancelled before or
        /// during the open.</exception>
        public BufferReadWrite(string name, SharedMemoryOptions options)
            : base(name, 0, false, options)
        {
            try
            {
                Open();
            }
            catch
            {
                // Nobody can dispose an instance whose constructor threw
                DisposeEvents();
                throw;
            }
        }

        #endregion

        internal override int BufferKind
        {
            get { return LayoutMarker.KindBufferReadWrite; }
        }

        #region Writing

        /// <summary>
        /// Writes an instance of <typeparamref name="T"/> into the buffer
        /// </summary>
        /// <typeparam name="T">A structure type</typeparam>
        /// <param name="data">A reference to an instance of <typeparamref name="T"/> to be written</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to write to.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferPosition"/> is outside the buffer: less than 0, or at or past <see cref="SharedBuffer.BufferSize"/>.</exception>
        /// <exception cref="ArgumentException">The structure runs past the end of the buffer. The .NET Framework 3.5 build throws <see cref="ArgumentOutOfRangeException"/> for this.</exception>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Design", "CA1061:DoNotHideBaseClassMethods")]
        new public void Write<T>(ref T data, long bufferPosition = 0)
            where T : struct
        {
            base.Write(ref data, bufferPosition);
        }

        /// <summary>
        /// Writes an array of <typeparamref name="T"/> into the buffer
        /// </summary>
        /// <typeparam name="T">A structure type</typeparam>
        /// <param name="buffer">An array of <typeparamref name="T"/> to be written. The length of this array controls the number of elements to be written.</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to write to.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferPosition"/> is outside the buffer: less than 0, or at or past <see cref="SharedBuffer.BufferSize"/>.</exception>
        /// <exception cref="ArgumentException">The array's elements run past the end of the buffer.</exception>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Design", "CA1061:DoNotHideBaseClassMethods")]
        new public void Write<T>(T[] buffer, long bufferPosition = 0)
            where T : struct
        {
            base.Write(buffer, bufferPosition);
        }

        /// <summary>
        /// Writes <paramref name="length"/> bytes from the <paramref name="ptr"/> into the shared memory buffer.
        /// </summary>
        /// <param name="ptr">A managed pointer to the memory location to be copied into the buffer</param>
        /// <param name="length">The number of bytes to be copied</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to write to.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferPosition"/> is outside the buffer: less than 0, or at or past <see cref="SharedBuffer.BufferSize"/> -or- <paramref name="length"/> is negative.</exception>
        /// <exception cref="ArgumentException"><paramref name="length"/> bytes run past the end of the buffer.</exception>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Design", "CA1061:DoNotHideBaseClassMethods")]
        new public void Write(IntPtr ptr, int length, long bufferPosition = 0)
        {
            base.Write(ptr, length, bufferPosition);
        }

        /// <summary>
        /// Prepares an IntPtr to the buffer position and calls <paramref name="writeFunc"/> to perform the writing.
        /// </summary>
        /// <param name="writeFunc">A function used to write to the buffer. The IntPtr parameter is a pointer to the buffer offset by <paramref name="bufferPosition"/>.</param>
        /// <param name="bufferPosition">The offset within the buffer region to start writing from.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferPosition"/> is outside the buffer: less than 0, or at or past <see cref="SharedBuffer.BufferSize"/>.</exception>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Design", "CA1061:DoNotHideBaseClassMethods")]
        new public void Write(Action<IntPtr> writeFunc, long bufferPosition = 0)
        {
            base.Write(writeFunc, bufferPosition);
        }

#if NET40Plus
        /// <summary>
        /// Writes the elements of a segment into the buffer, as <see cref="Write{T}(T[], long)"/> writes an array's.
        /// </summary>
        /// <typeparam name="T">A structure type</typeparam>
        /// <param name="source">The elements to write: <see cref="ArraySegment{T}.Count"/> of them, from <see cref="ArraySegment{T}.Offset"/> on.</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to write to.</param>
        /// <exception cref="ArgumentNullException"><paramref name="source"/>'s array is null, as in a default segment.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferPosition"/> is outside the buffer: less than 0, or at or past <see cref="SharedBuffer.BufferSize"/>.</exception>
        /// <exception cref="ArgumentException">The segment's elements run past the end of the buffer.</exception>
        /// <exception cref="TimeoutException">A read lock, from <see cref="BufferWithLocks.AcquireReadLock"/> or <see cref="BufferWithLocks.TryAcquireReadLock"/> in any process, kept the write waiting for longer than <see cref="BufferWithLocks.ReadWriteTimeout"/>.</exception>
        /// <exception cref="ObjectDisposedException">This instance is closed.</exception>
        public void Write<T>(ArraySegment<T> source, long bufferPosition = 0)
            where T : struct
        {
            if (source.Array == null)
                throw new ArgumentNullException("source");
            WriteWait();
            WriteSegment(source, bufferPosition);
        }
#endif

#if SPANS
        /// <summary>
        /// Writes the bytes of a span into the buffer, as <see cref="Write{T}(ReadOnlySpan{T}, long)"/> does.
        /// </summary>
        /// <param name="source">The bytes to write.</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to write to.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferPosition"/> is outside the buffer: less than 0, or at or past <see cref="SharedBuffer.BufferSize"/>.</exception>
        /// <exception cref="ArgumentException">The bytes run past the end of the buffer.</exception>
        /// <exception cref="TimeoutException">A read lock, from <see cref="BufferWithLocks.AcquireReadLock"/> or <see cref="BufferWithLocks.TryAcquireReadLock"/> in any process, kept the write waiting for longer than <see cref="BufferWithLocks.ReadWriteTimeout"/>.</exception>
        /// <exception cref="ObjectDisposedException">This instance is closed.</exception>
        /// <remarks>Spans of bytes bind to this call under every C# version: before C# 14, a <see cref="Span{T}"/> argument cannot infer
        /// <c>T</c> for <see cref="Write{T}(ReadOnlySpan{T}, long)"/>.</remarks>
        public void Write(ReadOnlySpan<byte> source, long bufferPosition = 0)
        {
            WriteWait();
            WriteSpan(source, bufferPosition);
        }

        /// <summary>
        /// Writes the elements of a span into the buffer, as <see cref="Write{T}(T[], long)"/> writes an array's.
        /// </summary>
        /// <typeparam name="T">A structure type</typeparam>
        /// <param name="source">The elements to write.</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to write to.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferPosition"/> is outside the buffer: less than 0, or at or past <see cref="SharedBuffer.BufferSize"/>.</exception>
        /// <exception cref="ArgumentException">The span's elements run past the end of the buffer.</exception>
        /// <exception cref="TimeoutException">A read lock, from <see cref="BufferWithLocks.AcquireReadLock"/> or <see cref="BufferWithLocks.TryAcquireReadLock"/> in any process, kept the write waiting for longer than <see cref="BufferWithLocks.ReadWriteTimeout"/>.</exception>
        /// <exception cref="ObjectDisposedException">This instance is closed.</exception>
        /// <remarks>Each element is copied in the layout shared memory gives <typeparamref name="T"/>, as the array calls copy it, so that
        /// a process on another runtime reads the same values. Before C# 14, a <see cref="Span{T}"/> argument does not infer
        /// <typeparamref name="T"/> here: pass a <see cref="ReadOnlySpan{T}"/>, or name <typeparamref name="T"/>, as in
        /// <c>Write&lt;int&gt;(span)</c>.</remarks>
        public void Write<T>(ReadOnlySpan<T> source, long bufferPosition = 0)
            where T : struct
        {
            WriteWait();
            WriteSpan(source, bufferPosition);
        }
#endif

        #endregion

        #region Reading

        /// <summary>
        /// Reads an instance of <typeparamref name="T"/> from the buffer
        /// </summary>
        /// <typeparam name="T">A structure type</typeparam>
        /// <param name="data">Output parameter that will contain the value read from the buffer</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to read from.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferPosition"/> is outside the buffer: less than 0, or at or past <see cref="SharedBuffer.BufferSize"/>.</exception>
        /// <exception cref="ArgumentException">The structure runs past the end of the buffer. The .NET Framework 3.5 build throws <see cref="ArgumentOutOfRangeException"/> for this.</exception>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Design", "CA1061:DoNotHideBaseClassMethods")]
        new public void Read<T>(out T data, long bufferPosition = 0)
            where T : struct
        {
            base.Read(out data, bufferPosition);
        }

        /// <summary>
        /// Reads an array of <typeparamref name="T"/> from the buffer
        /// </summary>
        /// <typeparam name="T">A structure type</typeparam>
        /// <param name="buffer">Array that will contain the values read from the buffer. The length of this array controls the number of elements to read.</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to read from.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferPosition"/> is outside the buffer: less than 0, or at or past <see cref="SharedBuffer.BufferSize"/>.</exception>
        /// <exception cref="ArgumentException">The array's elements run past the end of the buffer.</exception>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Design", "CA1061:DoNotHideBaseClassMethods")]
        new public void Read<T>(T[] buffer, long bufferPosition = 0)
            where T : struct
        {
            base.Read(buffer, bufferPosition);
        }

        /// <summary>
        /// Reads <paramref name="length"/> bytes into the memory location <paramref name="destination"/> from the shared memory buffer.
        /// </summary>
        /// <param name="destination">A managed pointer to the memory location to copy data into from the buffer</param>
        /// <param name="length">The number of bytes to be copied</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to read from.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferPosition"/> is outside the buffer: less than 0, or at or past <see cref="SharedBuffer.BufferSize"/> -or- <paramref name="length"/> is negative.</exception>
        /// <exception cref="ArgumentException"><paramref name="length"/> bytes run past the end of the buffer.</exception>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Design", "CA1061:DoNotHideBaseClassMethods")]
        new public void Read(IntPtr destination, int length, long bufferPosition = 0)
        {
            base.Read(destination, length, bufferPosition);
        }

        /// <summary>
        /// Prepares an IntPtr to the buffer position and calls <paramref name="readFunc"/> to perform the reading.
        /// </summary>
        /// <param name="readFunc">A function used to read from the buffer. The IntPtr parameter is a pointer to the buffer offset by <paramref name="bufferPosition"/>.</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to read from.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferPosition"/> is outside the buffer: less than 0, or at or past <see cref="SharedBuffer.BufferSize"/>.</exception>
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Design", "CA1061:DoNotHideBaseClassMethods")]
        new public void Read(Action<IntPtr> readFunc, long bufferPosition = 0)
        {
            base.Read(readFunc, bufferPosition);
        }

#if NET40Plus
        /// <summary>
        /// Reads elements from the buffer into a segment, as <see cref="Read{T}(T[], long)"/> reads into an array.
        /// </summary>
        /// <typeparam name="T">A structure type</typeparam>
        /// <param name="destination">Where to put the elements: <see cref="ArraySegment{T}.Count"/> of them, from <see cref="ArraySegment{T}.Offset"/> on.
        /// The elements of its array outside the segment are left as they were.</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to read from.</param>
        /// <exception cref="ArgumentNullException"><paramref name="destination"/>'s array is null, as in a default segment.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferPosition"/> is outside the buffer: less than 0, or at or past <see cref="SharedBuffer.BufferSize"/>.</exception>
        /// <exception cref="ArgumentException">The segment's elements run past the end of the buffer.</exception>
        /// <exception cref="TimeoutException">A write lock, from <see cref="BufferWithLocks.AcquireWriteLock"/> or <see cref="BufferWithLocks.TryAcquireWriteLock"/> in any process, kept the read waiting for longer than <see cref="BufferWithLocks.ReadWriteTimeout"/>.</exception>
        /// <exception cref="ObjectDisposedException">This instance is closed.</exception>
        public void Read<T>(ArraySegment<T> destination, long bufferPosition = 0)
            where T : struct
        {
            if (destination.Array == null)
                throw new ArgumentNullException("destination");
            ReadWait();
            ReadSegment(destination, bufferPosition);
        }
#endif

#if SPANS
        /// <summary>
        /// Reads bytes from the buffer into a span, as <see cref="Read{T}(Span{T}, long)"/> does.
        /// </summary>
        /// <param name="destination">Where to put the bytes: as many as it holds.</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to read from.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferPosition"/> is outside the buffer: less than 0, or at or past <see cref="SharedBuffer.BufferSize"/>.</exception>
        /// <exception cref="ArgumentException">The bytes run past the end of the buffer.</exception>
        /// <exception cref="TimeoutException">A write lock, from <see cref="BufferWithLocks.AcquireWriteLock"/> or <see cref="BufferWithLocks.TryAcquireWriteLock"/> in any process, kept the read waiting for longer than <see cref="BufferWithLocks.ReadWriteTimeout"/>.</exception>
        /// <exception cref="ObjectDisposedException">This instance is closed.</exception>
        /// <remarks>Spans of bytes bind to this call under every C# version, as they do to <see cref="Write(ReadOnlySpan{byte}, long)"/>.</remarks>
        public void Read(Span<byte> destination, long bufferPosition = 0)
        {
            ReadWait();
            ReadSpan(destination, bufferPosition);
        }

        /// <summary>
        /// Reads elements from the buffer into a span, as <see cref="Read{T}(T[], long)"/> reads into an array.
        /// </summary>
        /// <typeparam name="T">A structure type</typeparam>
        /// <param name="destination">Where to put the elements: as many as it holds.</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to read from.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferPosition"/> is outside the buffer: less than 0, or at or past <see cref="SharedBuffer.BufferSize"/>.</exception>
        /// <exception cref="ArgumentException">The span's elements run past the end of the buffer.</exception>
        /// <exception cref="TimeoutException">A write lock, from <see cref="BufferWithLocks.AcquireWriteLock"/> or <see cref="BufferWithLocks.TryAcquireWriteLock"/> in any process, kept the read waiting for longer than <see cref="BufferWithLocks.ReadWriteTimeout"/>.</exception>
        /// <exception cref="ObjectDisposedException">This instance is closed.</exception>
        /// <remarks>Each element is copied from the layout shared memory gives <typeparamref name="T"/>, as the array calls copy it, so that
        /// it reads the values a process on another runtime wrote.</remarks>
        public void Read<T>(Span<T> destination, long bufferPosition = 0)
            where T : struct
        {
            ReadWait();
            ReadSpan(destination, bufferPosition);
        }
#endif

        #endregion
    }
}

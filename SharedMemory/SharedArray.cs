// SharedMemory (File: SharedMemory\SharedArray.cs)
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
using System.Runtime.InteropServices;
using System.Security.Permissions;

namespace SharedMemory
{
    /// <summary>
    /// A generic fixed-length shared memory array of structures with support for simple inter-process read/write synchronisation.
    /// </summary>
    /// <remarks>
    /// Shared memory holds each element in one layout in every process: the layout 64-bit .NET 10 gives it. So processes on
    /// .NET Framework, .NET Core and .NET 5 or later can share structures holding a <see cref="DateTime"/> or a <see cref="decimal"/>.
    /// Where the running runtime lays a structure out that way, it is copied as a block of memory; where it does not, as .NET
    /// Framework does for those structures, it is copied field by field, which is slower. Structures holding an
    /// <see cref="IntPtr"/>, a <see cref="UIntPtr"/>, a pointer, a generic structure, or a .NET structure other than
    /// <see cref="DateTime"/>, <see cref="TimeSpan"/>, <see cref="decimal"/> and <see cref="Guid"/> keep the runtime's own
    /// layout, which is not portable across bitness or runtimes.
    /// </remarks>
    /// <typeparam name="T">The structure type that will be stored in the elements of this fixed array buffer.</typeparam>
#if NETFULL
    [PermissionSet(SecurityAction.LinkDemand)]
    [PermissionSet(SecurityAction.InheritanceDemand)]
#endif
    public class SharedArray<T> : BufferWithLocks, IList<T>
            where T : struct
    {
        /// <summary>
        /// Gets a 32-bit integer that represents the total number of elements in the <see cref="SharedArray{T}"/>
        /// </summary>
        public int Length { get; private set; }
        
        /// <summary>
        /// Gets or sets the element at the specified index
        /// </summary>
        /// <param name="index">The zero-based index of the element to get or set.</param>
        /// <returns>The element at the specified index.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/> is less than 0 -or- index is equal to or greater than <see cref="Length"/>.</exception>
        public T this[int index]
        {
            get
            {
                T item;
                Read(out item, index);
                return item;
            }
            set
            {
                Write(ref value, index);
            }
        }

        private int _elementSize;

        #region Constructors

        /// <summary>
        /// Creates the shared memory array with the name specified by <paramref name="name"/>.
        /// </summary>
        /// <param name="name">The name of the shared memory array to be created.</param>
        /// <param name="length">The number of elements to make room for within the shared memory array.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> elements of <typeparamref name="T"/> take more than <see cref="Int32.MaxValue"/> bytes -or- <paramref name="length"/> is less than 1.</exception>
        public SharedArray(string name, int length)
            : this(name, length, SharedMemoryOptions.Defaults)
        {
        }

        /// <summary>
        /// Creates the shared memory array with the name specified by <paramref name="name"/>, as <paramref name="options"/> say.
        /// </summary>
        /// <param name="name">The name of the shared memory array to be created.</param>
        /// <param name="length">The number of elements to make room for within the shared memory array.</param>
        /// <param name="options">The open mode, the waits of an open, and on Linux and macOS the folder of the array's files.
        /// With the default options, this creates the array as
        /// <see cref="SharedArray{T}(string, int)"/> does.</param>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentException"><see cref="SharedMemoryOptions.UnixDirectory"/> is not an absolute path: it is empty, does not
        /// start with <c>/</c>, or holds a NUL character.</exception>
        /// <exception cref="System.IO.DirectoryNotFoundException">On Linux and macOS, the folder that <see cref="SharedMemoryOptions.UnixDirectory"/>
        /// names does not exist or is not a folder, even with an open timeout.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> elements of <typeparamref name="T"/> take more than
        /// <see cref="Int32.MaxValue"/> bytes -or- <paramref name="length"/> is less than 1. -or- An option is out of range: see
        /// <see cref="SharedMemoryOptions"/>.</exception>
        /// <remarks>With <see cref="SharedMemoryOpenMode.CreateOrOpen"/>, if the name is already in use, this opens the array there,
        /// which must be a SharedArray with the same length in bytes, waiting for its owner to finish creating it. <see cref="SharedBuffer.CreatedSharedMemory"/>
        /// is then false. If its owner had closed it, this instance takes it over and becomes its owner
        /// (<see cref="SharedBuffer.IsOwnerOfSharedMemory"/>); its contents are kept.</remarks>
        /// <exception cref="System.IO.IOException">With <see cref="SharedMemoryOpenMode.CreateNew"/>, the name is already in use.</exception>
        /// <exception cref="InvalidOperationException">With <see cref="SharedMemoryOpenMode.CreateOrOpen"/>, the array already there is
        /// another kind of buffer, or has other sizes; or it is not ready: its owner had not finished creating it within the open
        /// timeout, or 1 s without one, or closed it first; or it was created by a later version of SharedMemory, with a layout this
        /// version cannot read.</exception>
        /// <exception cref="OperationCanceledException">The options' <c>OpenCancellationToken</c>, in every build but .NET Framework 3.5, is already cancelled, or
        /// is cancelled while create-or-open waits.</exception>
        public SharedArray(string name, int length, SharedMemoryOptions options)
            : base(name, BufferSizeFor(length), true, options)
        {
            Length = length;
            _elementSize = FastStructure.SizeOf<T>();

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

        private static long BufferSizeFor(int length)
        {
            // Sizes beyond Int32.MaxValue bytes used to wrap around
            long size = (long)FastStructure.SizeOf<T>() * length;
            if (size > int.MaxValue)
                throw new ArgumentOutOfRangeException("length", length, "The shared memory array would take more than Int32.MaxValue bytes.");
            return size;
        }

        /// <summary>
        /// Opens an existing shared memory array with the name as specified by <paramref name="name"/>.
        /// </summary>
        /// <param name="name">The name of the shared memory array to open.</param>
        /// <remarks>If the owner is still creating the array, this waits up to 1 s for it to finish.</remarks>
        /// <exception cref="ArgumentOutOfRangeException">If the shared memory location specified by <paramref name="name"/> does not have a <see cref="SharedBuffer.BufferSize"/> that is evenly divisible by the size of <typeparamref name="T"/>.</exception>
        /// <exception cref="InvalidOperationException">The array is not ready: its owner had not finished creating it after 1 s, or closed
        /// it first. -or- It was created by a later version of SharedMemory, with a layout this version cannot read. -or- Its header is
        /// damaged.</exception>
        public SharedArray(string name)
            : this(name, SharedMemoryOptions.Defaults)
        {
        }

        /// <summary>
        /// Opens an existing shared memory array with the name as specified by <paramref name="name"/>, waiting for it as
        /// <paramref name="options"/> say.
        /// </summary>
        /// <param name="name">The name of the shared memory array to open.</param>
        /// <param name="options">The waits of the open: <see cref="SharedMemoryOptions.OpenTimeout"/>, and on .NET Framework 4 and later
        /// <c>OpenCancellationToken</c>; and on Linux and macOS the folder it looks in, <see cref="SharedMemoryOptions.UnixDirectory"/>.
        /// <see cref="SharedMemoryOptions.OpenMode"/> is ignored. With the
        /// default options, this opens the array as <see cref="SharedArray{T}(string)"/> does.</param>
        /// <remarks>With an <see cref="SharedMemoryOptions.OpenTimeout"/>, this waits within it for the name to appear and for the owner
        /// to finish creating the array; without one, a missing name throws at once, and the owner is waited for up to 1 s.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentException"><see cref="SharedMemoryOptions.UnixDirectory"/> is not an absolute path: it is empty, does not
        /// start with <c>/</c>, or holds a NUL character.</exception>
        /// <exception cref="System.IO.DirectoryNotFoundException">On Linux and macOS, the folder that <see cref="SharedMemoryOptions.UnixDirectory"/>
        /// names does not exist or is not a folder, even with an open timeout.</exception>
        /// <exception cref="ArgumentOutOfRangeException">If the shared memory location specified by <paramref name="name"/> does not have a
        /// <see cref="SharedBuffer.BufferSize"/> that is evenly divisible by the size of <typeparamref name="T"/>. -or- An option is out of
        /// range: see <see cref="SharedMemoryOptions"/>.</exception>
        /// <exception cref="System.IO.FileNotFoundException">The name does not exist, or did not appear within the open timeout.</exception>
        /// <exception cref="InvalidOperationException">The array is not ready: its owner had not finished creating it after 1 s, or within
        /// the open timeout, or closed it first. -or- It was created by a later version of SharedMemory, with a layout this version cannot
        /// read. -or- Its header is damaged.</exception>
        /// <exception cref="OperationCanceledException">The options' <c>OpenCancellationToken</c>, in every build but .NET Framework 3.5, was cancelled before or
        /// during the open.</exception>
        public SharedArray(string name, SharedMemoryOptions options)
            : base(name, 0, false, options)
        {
            try
            {
                _elementSize = FastStructure.SizeOf<T>();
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

        /// <summary>
        /// Create-or-open's check of the array it attached to: its size must be what <see cref="Length"/> elements of
        /// <typeparamref name="T"/> take. The element type itself is not recorded, so it cannot be checked.
        /// </summary>
        /// <exception cref="InvalidOperationException">The sizes differ.</exception>
        internal override void CheckAttachedSize(long requestedBufferSize)
        {
            if (BufferSize != requestedBufferSize)
                throw new InvalidOperationException(String.Format("The shared array \"{0}\" already exists with {1} bytes, not the {2} that {3} elements of {4} take.",
                    Name, BufferSize, requestedBufferSize, Length, typeof(T).Name));
        }

        /// <summary>
        /// Perform any initialisation required when opening the shared memory array
        /// </summary>
        /// <returns>true if successful</returns>
        protected override bool DoOpen()
        {
            if (!IsOwnerOfSharedMemory)
            {
                if (BufferSize % _elementSize != 0)
                    throw new ArgumentOutOfRangeException("name", "BufferSize is not evenly divisible by the size of " + typeof(T).Name);
                if (BufferSize / _elementSize > int.MaxValue)
                    throw new ArgumentOutOfRangeException("name", "BufferSize holds more than Int32.MaxValue elements of " + typeof(T).Name);

                Length = (int)(BufferSize / _elementSize);
            }
            return true;
        }

        internal override int BufferKind
        {
            get { return LayoutMarker.KindSharedArray; }
        }

        #region Writing

        /// <summary>
        /// Copy <paramref name="data"/> to the shared memory array element at index <paramref name="index"/>.
        /// </summary>
        /// <param name="data">The data to be written.</param>
        /// <param name="index">The zero-based index of the element to set.</param>
        public void Write(ref T data, int index)
        {
            if (index > Length - 1 || index < 0)
                throw new ArgumentOutOfRangeException("index");

            base.Write(ref data, (long)index * _elementSize);
        }

        /// <summary>
        /// Copy the elements of the array <paramref name="buffer"/> into the shared memory array starting at index <paramref name="startIndex"/>.
        /// </summary>
        /// <param name="buffer">The source array to copy elements from.</param>
        /// <param name="startIndex">The zero-based index of the shared memory array element to begin writing to.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="startIndex"/> is less than 0 -or- length of <paramref name="buffer"/> + <paramref name="startIndex"/> is greater than <see cref="Length"/>.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="buffer"/> must not be null</exception>
        /// <exception cref="TimeoutException">A read lock held through <see cref="BufferWithLocks.AcquireReadLock"/> kept the write waiting for longer than <see cref="BufferWithLocks.ReadWriteTimeout"/>.</exception>
        public void Write(T[] buffer, int startIndex = 0)
        {
            if (buffer == null)
                throw new ArgumentNullException("buffer");
            if (startIndex < 0 || startIndex > Length - buffer.Length)
                throw new ArgumentOutOfRangeException("startIndex");

            base.Write(buffer, PositionOf(startIndex, buffer.Length));
        }

#if NET40Plus
        /// <summary>
        /// Copy the elements of a segment into the shared memory array starting at index <paramref name="startIndex"/>, as
        /// <see cref="Write(T[], int)"/> copies an array's.
        /// </summary>
        /// <param name="source">The elements to copy: <see cref="ArraySegment{T}.Count"/> of them, from <see cref="ArraySegment{T}.Offset"/> on.</param>
        /// <param name="startIndex">The zero-based index of the shared memory array element to begin writing to.</param>
        /// <exception cref="ArgumentNullException"><paramref name="source"/>'s array is null, as in a default segment.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="startIndex"/> is less than 0 -or- the segment's count + <paramref name="startIndex"/> is greater than <see cref="Length"/>.</exception>
        /// <exception cref="TimeoutException">A read lock, from <see cref="BufferWithLocks.AcquireReadLock"/> or <see cref="BufferWithLocks.TryAcquireReadLock"/> in any process, kept the write waiting for longer than <see cref="BufferWithLocks.ReadWriteTimeout"/>.</exception>
        /// <exception cref="ObjectDisposedException">This instance is closed.</exception>
        public void Write(ArraySegment<T> source, int startIndex = 0)
        {
            if (source.Array == null)
                throw new ArgumentNullException("source");
            if (startIndex < 0 || startIndex > Length - source.Count)
                throw new ArgumentOutOfRangeException("startIndex");

            WriteWait();
            WriteSegment(source, PositionOf(startIndex, source.Count));
        }
#endif

#if SPANS
        /// <summary>
        /// Copy the elements of a span into the shared memory array starting at index <paramref name="startIndex"/>, as
        /// <see cref="Write(T[], int)"/> copies an array's.
        /// </summary>
        /// <param name="source">The elements to copy.</param>
        /// <param name="startIndex">The zero-based index of the shared memory array element to begin writing to.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="startIndex"/> is less than 0 -or- the span's length + <paramref name="startIndex"/> is greater than <see cref="Length"/>.</exception>
        /// <exception cref="TimeoutException">A read lock, from <see cref="BufferWithLocks.AcquireReadLock"/> or <see cref="BufferWithLocks.TryAcquireReadLock"/> in any process, kept the write waiting for longer than <see cref="BufferWithLocks.ReadWriteTimeout"/>.</exception>
        /// <exception cref="ObjectDisposedException">This instance is closed.</exception>
        public void Write(ReadOnlySpan<T> source, int startIndex = 0)
        {
            if (startIndex < 0 || startIndex > Length - source.Length)
                throw new ArgumentOutOfRangeException("startIndex");

            WriteWait();
            WriteSpan(source, PositionOf(startIndex, source.Length));
        }
#endif

        #endregion

        #region Reading

        /// <summary>
        /// Reads a single element from the shared memory array into <paramref name="data"/> located at <paramref name="index"/>.
        /// </summary>
        /// <param name="data">The element at the specified index.</param>
        /// <param name="index">The zero-based index of the element to get.</param>
        /// <returns>The element at the specified index.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/> is less than 0 -or- index is equal to or greater than <see cref="Length"/>.</exception>
        public void Read(out T data, int index)
        {
            if (index > Length - 1 || index < 0)
                throw new ArgumentOutOfRangeException("index");

            base.Read(out data, (long)index * _elementSize);
        }

        /// <summary>
        /// Reads buffer.Length elements from the shared memory array into <paramref name="buffer"/> starting at the shared memory array element located at <paramref name="startIndex"/>.
        /// </summary>
        /// <param name="buffer">The destination array to copy the elements into.</param>
        /// <param name="startIndex">The zero-based index of the shared memory array element to begin reading from.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="startIndex"/> is less than 0 -or- length of <paramref name="buffer"/> + <paramref name="startIndex"/> is greater than <see cref="Length"/>.</exception>
        /// <exception cref="ArgumentNullException"><paramref name="buffer"/> must not be null</exception>
        /// <remarks>Called through <see cref="ICollection{T}"/>, <c>CopyTo(array, arrayIndex)</c> follows that interface instead: it copies every element into <c>array</c>, starting at <c>arrayIndex</c> within <c>array</c>.</remarks>
        public void CopyTo(T[] buffer, int startIndex = 0)
        {
            if (buffer == null)
                throw new ArgumentNullException("buffer");
            if (startIndex < 0 || startIndex > Length - buffer.Length)
                throw new ArgumentOutOfRangeException("startIndex");

            base.Read(buffer, PositionOf(startIndex, buffer.Length));
        }

#if NET40Plus
        /// <summary>
        /// Reads destination.Count elements from the shared memory array into a segment, starting at the shared memory array element
        /// located at <paramref name="startIndex"/>, as <see cref="CopyTo(T[], int)"/> reads into an array.
        /// </summary>
        /// <param name="destination">Where to put the elements: <see cref="ArraySegment{T}.Count"/> of them, from <see cref="ArraySegment{T}.Offset"/> on.
        /// The elements of its array outside the segment are left as they were.</param>
        /// <param name="startIndex">The zero-based index of the shared memory array element to begin reading from.</param>
        /// <exception cref="ArgumentNullException"><paramref name="destination"/>'s array is null, as in a default segment.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="startIndex"/> is less than 0 -or- the segment's count + <paramref name="startIndex"/> is greater than <see cref="Length"/>.</exception>
        /// <exception cref="TimeoutException">A write lock, from <see cref="BufferWithLocks.AcquireWriteLock"/> or <see cref="BufferWithLocks.TryAcquireWriteLock"/> in any process, kept the read waiting for longer than <see cref="BufferWithLocks.ReadWriteTimeout"/>.</exception>
        /// <exception cref="ObjectDisposedException">This instance is closed.</exception>
        /// <remarks><paramref name="startIndex"/> is the shared memory array's index, as in <see cref="CopyTo(T[], int)"/>.</remarks>
        public void CopyTo(ArraySegment<T> destination, int startIndex = 0)
        {
            if (destination.Array == null)
                throw new ArgumentNullException("destination");
            if (startIndex < 0 || startIndex > Length - destination.Count)
                throw new ArgumentOutOfRangeException("startIndex");

            ReadWait();
            ReadSegment(destination, PositionOf(startIndex, destination.Count));
        }
#endif

#if SPANS
        /// <summary>
        /// Reads destination.Length elements from the shared memory array into a span, starting at the shared memory array element
        /// located at <paramref name="startIndex"/>, as <see cref="CopyTo(T[], int)"/> reads into an array.
        /// </summary>
        /// <param name="destination">Where to put the elements: as many as it holds.</param>
        /// <param name="startIndex">The zero-based index of the shared memory array element to begin reading from.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="startIndex"/> is less than 0 -or- the span's length + <paramref name="startIndex"/> is greater than <see cref="Length"/>.</exception>
        /// <exception cref="TimeoutException">A write lock, from <see cref="BufferWithLocks.AcquireWriteLock"/> or <see cref="BufferWithLocks.TryAcquireWriteLock"/> in any process, kept the read waiting for longer than <see cref="BufferWithLocks.ReadWriteTimeout"/>.</exception>
        /// <exception cref="ObjectDisposedException">This instance is closed.</exception>
        /// <remarks><paramref name="startIndex"/> is the shared memory array's index, as in <see cref="CopyTo(T[], int)"/>.</remarks>
        public void CopyTo(Span<T> destination, int startIndex = 0)
        {
            if (startIndex < 0 || startIndex > Length - destination.Length)
                throw new ArgumentOutOfRangeException("startIndex");

            ReadWait();
            ReadSpan(destination, PositionOf(startIndex, destination.Length));
        }
#endif

        // Where a copy of count elements from startIndex starts in the buffer. An empty copy may start at Length, which is past
        // the buffer's last byte, so it starts at 0 instead: it copies nothing either way.
        private long PositionOf(int startIndex, int count)
        {
            return count == 0 ? 0 : (long)startIndex * _elementSize;
        }

        /// <summary>
        /// Copies every element of the shared memory array into <paramref name="array"/>, starting at <paramref name="arrayIndex"/> within <paramref name="array"/>, as <see cref="ICollection{T}.CopyTo"/> requires.
        /// </summary>
        /// <param name="array">The destination array.</param>
        /// <param name="arrayIndex">The zero-based index within <paramref name="array"/> at which copying begins.</param>
        void ICollection<T>.CopyTo(T[] array, int arrayIndex)
        {
            if (array == null)
                throw new ArgumentNullException("array");
            if (arrayIndex < 0)
                throw new ArgumentOutOfRangeException("arrayIndex");
            if (array.Length - arrayIndex < Length)
                throw new ArgumentException("The destination array is too small to hold every element from arrayIndex on.", "array");

            int count = Length;
            base.Read(source => FastStructure.ReadArray(array, source, arrayIndex, count));
        }

        #endregion

        #region IEnumerable<T>

        /// <summary>
        /// Returns an enumerator that iterates through the collection.
        /// </summary>
        /// <returns>An <see cref="System.Collections.Generic.IEnumerator{T}"/> instance that can be used to iterate through the collection</returns>
        public IEnumerator<T> GetEnumerator()
        {
            for (int i = 0; i < Length; i++)
            {
                yield return this[i];
            }
        }

        /// <summary>
        /// Returns an enumerator that iterates through a collection.
        /// </summary>
        /// <returns>An <see cref="System.Collections.IEnumerator"/> object that can be used to iterate through the collection.</returns>
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
        {
            return this.GetEnumerator();
        }

        #endregion

        #region IList<T>
        /// <summary>
        /// Operation not supported. Throws <see cref="System.NotImplementedException"/>
        /// </summary>
        /// <param name="item"></param>
        public void Add(T item)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// Operation not supported. Throws <see cref="System.NotImplementedException"/>
        /// </summary>
        public void Clear()
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// Checks if the list contains the specified item.
        /// </summary>
        /// <param name="item"></param>
        /// <returns>True if found</returns>
        public bool Contains(T item)
        {
            return IndexOf(item) >= 0;
        }

        /// <summary>
        /// Operation not supported. Throws <see cref="System.NotImplementedException"/>
        /// </summary>
        /// <param name="item"></param>
        /// <returns></returns>
        public bool Remove(T item)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// The number of elements in the array
        /// </summary>
        public int Count
        {
            get { return Length; }
        }


        /// <summary>
        /// Always true: the array's length is fixed, so <see cref="Add"/>, <see cref="Clear"/>, <see cref="Insert"/>, <see cref="Remove"/> and <see cref="RemoveAt"/> are not supported. The elements themselves can still be written, through the indexer and <see cref="Write(T[], int)"/>.
        /// </summary>
        public bool IsReadOnly
        {
            get { return true; }
        }

        /// <summary>
        /// Return the index of the specified item.
        /// </summary>
        /// <param name="item"></param>
        /// <returns>The index of the item if found, otherwise -1.</returns>
        public int IndexOf(T item)
        {
            for (var i = 0; i < Count; i++)
            {
                if (this[i].Equals(item)) return i;
            }
            return -1;
        }

        /// <summary>
        /// Operation not supported. Throws <see cref="System.NotImplementedException"/>
        /// </summary>
        /// <param name="index"></param>
        /// <param name="item"></param>
        public void Insert(int index, T item)
        {
            throw new NotImplementedException();
        }

        /// <summary>
        /// Operation not supported. Throws <see cref="System.NotImplementedException"/>
        /// </summary>
        /// <param name="index"></param>
        public void RemoveAt(int index)
        {
            throw new NotImplementedException();
        }

        #endregion

    }
}

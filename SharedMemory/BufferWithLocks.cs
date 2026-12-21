// SharedMemory (File: SharedMemory\BufferWithLocks.cs)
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
using System.Threading;

namespace SharedMemory
{
    /// <summary>
    /// <para>Extends <see cref="SharedBuffer"/> to support simple thread-synchronisation for read/write 
    /// to the buffer by allowing callers to acquire and release read/write locks.</para>
    /// <para>All buffer read/write operations have been overloaded to wait first until reads or writes, respectively, are let through.</para>
    /// <para>By default all read/write operations will not block, it is necessary to first acquire locks 
    /// through calls to <see cref="AcquireReadLock"/> and <see cref="AcquireWriteLock"/> as appropriate, with corresponding 
    /// calls to <see cref="ReleaseReadLock"/> and <see cref="ReleaseWriteLock"/> to release the locks.</para>
    /// <para>The locks are gates, not exclusive locks. <see cref="AcquireWriteLock"/> closes the gate that reads wait at, and
    /// <see cref="AcquireReadLock"/> the gate that writes wait at, but neither stops a caller of its own kind: two writers can
    /// hold the write lock at once, and readers are not counted, so the first <see cref="ReleaseReadLock"/> lets writes in
    /// while other readers still read. A reader and a writer that acquire at the same moment can both get in. Any process can
    /// release a lock it does not hold. To exclude other writers, coordinate them outside this class, for example with a
    /// named <see cref="System.Threading.Mutex"/>.</para>
    /// </summary>
#if NETFULL
    [PermissionSet(SecurityAction.LinkDemand)]
    [PermissionSet(SecurityAction.InheritanceDemand)]
#endif
    public abstract class BufferWithLocks : SharedBuffer
    {
        /// <summary>
        /// An event handle used for blocking write operations.
        /// </summary>
        /// <remarks>Obsolete: to hold writes back, use <see cref="AcquireReadLock"/> and <see cref="ReleaseReadLock"/>. Null on Linux and macOS, where the
        /// named events are not <see cref="EventWaitHandle"/>s; writes still block there. Using it is a compile error from SharedMemory 2.5.0, and it is removed in 3.0.</remarks>
        [Obsolete("Set on Windows only, and null on Linux and macOS. To hold writes back, use AcquireReadLock and ReleaseReadLock. Using it is a compile error from SharedMemory 2.5.0, and it is removed in 3.0.", error: true)]
        protected EventWaitHandle WriteWaitEvent
        {
            get { return _writeEvent.WaitHandle; }
        }
        
        /// <summary>
        /// An event handle used for blocking read operations.
        /// </summary>
        /// <remarks>Obsolete: to hold reads back, use <see cref="AcquireWriteLock"/> and <see cref="ReleaseWriteLock"/>. Null on Linux and macOS, where the
        /// named events are not <see cref="EventWaitHandle"/>s; reads still block there. Using it is a compile error from SharedMemory 2.5.0, and it is removed in 3.0.</remarks>
        [Obsolete("Set on Windows only, and null on Linux and macOS. To hold reads back, use AcquireWriteLock and ReleaseWriteLock. Using it is a compile error from SharedMemory 2.5.0, and it is removed in 3.0.", error: true)]
        protected EventWaitHandle ReadWaitEvent
        {
            get { return _readEvent.WaitHandle; }
        }

        private readonly NamedEvent _writeEvent;
        private readonly NamedEvent _readEvent;

        #region Constructors

        /// <summary>
        /// Create a new <see cref="BufferWithLocks"/> instance with the specified name and buffer size.
        /// </summary>
        /// <param name="name">The name of the shared memory</param>
        /// <param name="bufferSize">The buffer size in bytes.</param>
        /// <param name="ownsSharedMemory">Whether or not the current instance owns the shared memory. If true a new shared memory will be created and initialised otherwise an existing one is opened.</param>
        protected BufferWithLocks(string name, long bufferSize, bool ownsSharedMemory)
            : this(name, bufferSize, ownsSharedMemory, SharedMemoryOptions.Defaults)
        {
        }

        /// <summary>
        /// Create a new <see cref="BufferWithLocks"/> instance with the specified name, buffer size and options for opening it.
        /// </summary>
        /// <param name="name">The name of the shared memory</param>
        /// <param name="bufferSize">The buffer size in bytes, when creating it.</param>
        /// <param name="ownsSharedMemory">true to create the shared memory, which with <see cref="SharedMemoryOpenMode.CreateOrOpen"/>
        /// may open the buffer already there instead; false to open an existing one, which ignores <see cref="SharedMemoryOptions.OpenMode"/>.</param>
        /// <param name="options">How <see cref="SharedBuffer.Open"/> creates or opens the buffer: the open mode, how long it waits, and on
        /// .NET Framework 4 and later the token that cancels the wait; and on Linux and macOS the folder of its files. Read once, here.</param>
        /// <remarks>The constructor checks the options, and on Linux and macOS looks at the folder that <see cref="SharedMemoryOptions.UnixDirectory"/>
        /// names, before it makes the buffer's two events. It creates and opens no shared memory; the subclass calls <see cref="SharedBuffer.Open"/>.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentException"><see cref="SharedMemoryOptions.UnixDirectory"/> is not an absolute path: it is empty, does not
        /// start with <c>/</c>, or holds a NUL character.</exception>
        /// <exception cref="System.IO.DirectoryNotFoundException">On Linux and macOS, the folder that <see cref="SharedMemoryOptions.UnixDirectory"/>
        /// names does not exist or is not a folder.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="ownsSharedMemory"/> is true and <paramref name="bufferSize"/> is
        /// not larger than zero. -or- <see cref="SharedMemoryOptions.OpenMode"/> is not a <see cref="SharedMemoryOpenMode"/> value, or
        /// <see cref="SharedMemoryOptions.OpenTimeout"/> is below zero other than <c>Timeout.InfiniteTimeSpan</c>, or above
        /// <see cref="int.MaxValue"/> milliseconds.</exception>
        /// <exception cref="OperationCanceledException">The options' <c>OpenCancellationToken</c>, in every build but .NET Framework 3.5, is already cancelled.</exception>
        protected BufferWithLocks(string name, long bufferSize, bool ownsSharedMemory, SharedMemoryOptions options)
            : base(name, bufferSize, ownsSharedMemory, options)
        {
            // In the buffer's folder, which the base constructor read from the options, looked at first so that a missing one names the buffer
            NamedMapping.CheckFolder(Name, UnixFolder);
            _writeEvent = NamedEvent.CreateOrOpen(Name + "_evt_write", true, EventResetMode.ManualReset, UnixFolder);
            try
            {
                _readEvent = NamedEvent.CreateOrOpen(Name + "_evt_read", true, EventResetMode.ManualReset, UnixFolder);
            }
            catch
            {
                _writeEvent.Dispose();
                throw;
            }
        }

        #endregion

        #region Synchronisation

        private int _readWriteTimeout = 100;

        /// <summary>
        /// The Read/Write operation timeout in milliseconds (to prevent deadlocks). Defaults to 100ms and must be larger than -1.
        /// If a Read or Write operation's WaitEvent does not complete within this timeframe a <see cref="TimeoutException"/> will be thrown.
        /// If using AcquireReadLock/ReleaseReadLock and AcquireWriteLock/ReleaseWriteLock correctly this timeout will never occur.
        /// </summary>
        public virtual int ReadWriteTimeout
        {
            get { return _readWriteTimeout; }
            set
            {
                if (value < 0)
                    throw new ArgumentOutOfRangeException("ReadWriteTimeout", "Must be larger than -1.");
                _readWriteTimeout = value;
            }
        }

        /// <summary>
        /// Blocks the current thread until it is able to acquire a read lock. If successful all subsequent writes will be blocked until after a call to <see cref="ReleaseReadLock"/>.
        /// </summary>
        /// <param name="millisecondsTimeout">The number of milliseconds to wait, or <see cref="System.Threading.Timeout.Infinite" /> (-1) to wait indefinitely.</param>
        /// <returns>true if the read lock was able to be acquired, otherwise false.</returns>
        /// <exception cref="System.ArgumentOutOfRangeException"><paramref name="millisecondsTimeout"/> is a negative number other than -1, which represents an infinite time-out.</exception>
        /// <remarks>If <paramref name="millisecondsTimeout"/> is <see cref="System.Threading.Timeout.Infinite" /> (-1), then attempting to acquire a read lock after acquiring a write lock on the same thread will result in a deadlock.</remarks>
        public bool AcquireReadLock(int millisecondsTimeout = System.Threading.Timeout.Infinite)
        {
            if (!_readEvent.WaitOne(millisecondsTimeout))
                return false;
            _writeEvent.Reset();
            return true;
        }

        /// <summary>
        /// Releases the current read lock, allowing all blocked writes to continue.
        /// </summary>
        public void ReleaseReadLock()
        {
            _writeEvent.Set();
        }

        /// <summary>
        /// Blocks the current thread until it is able to acquire a write lock. If successful all subsequent reads will be blocked until after a call to <see cref="ReleaseWriteLock"/>.
        /// </summary>
        /// <param name="millisecondsTimeout">The number of milliseconds to wait, or System.Threading.Timeout.Infinite (-1) to wait indefinitely.</param>
        /// <returns>true if the write lock was able to be acquired, otherwise false.</returns>
        /// <exception cref="System.ArgumentOutOfRangeException"><paramref name="millisecondsTimeout"/> is a negative number other than -1, which represents an infinite time-out.</exception>
        /// <remarks>If <paramref name="millisecondsTimeout"/> is <see cref="System.Threading.Timeout.Infinite" /> (-1), then attempting to acquire a write lock after acquiring a read lock on the same thread will result in a deadlock.</remarks>
        public bool AcquireWriteLock(int millisecondsTimeout = System.Threading.Timeout.Infinite)
        {
            if (!_writeEvent.WaitOne(millisecondsTimeout))
                return false;
            _readEvent.Reset();
            return true;
        }

        /// <summary>
        /// Releases the current write lock, allowing all blocked reads to continue.
        /// </summary>
        public void ReleaseWriteLock()
        {
            _readEvent.Set();
        }

#if NET40Plus
        /// <summary>
        /// Waits at the read gate for at most <paramref name="timeout"/>, as <see cref="AcquireReadLock"/> does, and once reads are let
        /// through, holds writes back until <see cref="ReleaseReadLock"/>. A token can cancel the wait.
        /// </summary>
        /// <param name="timeout">How long to wait at the gate: <see cref="TimeSpan.Zero"/> to look once, <c>Timeout.InfiniteTimeSpan</c>
        /// (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds, truncated to whole milliseconds.</param>
        /// <param name="cancellationToken">Cancels the wait. With a token that can be cancelled, the call waits in slices of at most
        /// 10 ms, and sees a cancel within one slice (on Windows a timer tick, about 15.6 ms).</param>
        /// <returns>true once the gate let the call through and it has closed the write gate; false if the gate stayed closed until the
        /// timeout.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is below zero other than <c>Timeout.InfiniteTimeSpan</c>,
        /// or above <see cref="int.MaxValue"/> milliseconds.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, even with the
        /// gate open, or while it waited. The write gate is left as it was.</exception>
        /// <exception cref="ObjectDisposedException">This instance is closed. With a token that can be cancelled, also when another thread
        /// closes it while the call waits. Without one, also when another thread disposes it while the call waits and a release then
        /// lets the call through, as with <see cref="AcquireReadLock"/> and <see cref="AcquireWriteLock"/>.</exception>
        /// <remarks>
        /// <para>Every instance of the buffer, in every process, shares the two gates, and the locks are gates, not exclusive locks: see
        /// <see cref="BufferWithLocks"/>.</para>
        /// <para>Unlike <see cref="AcquireReadLock"/>, which works until Dispose, this refuses an instance after <see cref="SharedBuffer.Close"/>.
        /// Without a token that can be cancelled, the call waits once, as <see cref="AcquireReadLock"/> does, and a Close or Dispose on
        /// another thread does not end that wait: a release or the timeout does.</para>
        /// </remarks>
        public bool TryAcquireReadLock(TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
        {
            return TryAcquire(_readEvent, _writeEvent, timeout, cancellationToken);
        }

        /// <summary>
        /// Waits at the write gate for at most <paramref name="timeout"/>, as <see cref="AcquireWriteLock"/> does, and once writes are let
        /// through, holds reads back until <see cref="ReleaseWriteLock"/>. A token can cancel the wait.
        /// </summary>
        /// <param name="timeout">How long to wait at the gate: <see cref="TimeSpan.Zero"/> to look once, <c>Timeout.InfiniteTimeSpan</c>
        /// (-1 ms) to wait without limit, or up to <see cref="int.MaxValue"/> milliseconds, truncated to whole milliseconds.</param>
        /// <param name="cancellationToken">Cancels the wait. With a token that can be cancelled, the call waits in slices of at most
        /// 10 ms, and sees a cancel within one slice (on Windows a timer tick, about 15.6 ms).</param>
        /// <returns>true once the gate let the call through and it has closed the read gate; false if the gate stayed closed until the
        /// timeout.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is below zero other than <c>Timeout.InfiniteTimeSpan</c>,
        /// or above <see cref="int.MaxValue"/> milliseconds.</exception>
        /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled before the call, even with the
        /// gate open, or while it waited. The read gate is left as it was.</exception>
        /// <exception cref="ObjectDisposedException">This instance is closed. With a token that can be cancelled, also when another thread
        /// closes it while the call waits. Without one, also when another thread disposes it while the call waits and a release then
        /// lets the call through, as with <see cref="AcquireReadLock"/> and <see cref="AcquireWriteLock"/>.</exception>
        /// <remarks>
        /// <para>Every instance of the buffer, in every process, shares the two gates, and the locks are gates, not exclusive locks: a
        /// second writer still gets through (see <see cref="BufferWithLocks"/>).</para>
        /// <para>Unlike <see cref="AcquireWriteLock"/>, which works until Dispose, this refuses an instance after <see cref="SharedBuffer.Close"/>.
        /// Without a token that can be cancelled, the call waits once, as <see cref="AcquireWriteLock"/> does, and a Close or Dispose on
        /// another thread does not end that wait: a release or the timeout does.</para>
        /// </remarks>
        public bool TryAcquireWriteLock(TimeSpan timeout, CancellationToken cancellationToken = default(CancellationToken))
        {
            return TryAcquire(_writeEvent, _readEvent, timeout, cancellationToken);
        }

        /// <summary>
        /// The two TryAcquire calls: waits at <paramref name="gate"/>, then closes <paramref name="other"/>. The timeout and the token
        /// are checked first, as the ring's Try calls check them, then whether this instance is open.
        /// </summary>
        private bool TryAcquire(NamedEvent gate, NamedEvent other, TimeSpan timeout, CancellationToken cancellationToken)
        {
            int milliseconds = WaitTimeout.ToMilliseconds(timeout);
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsOpen)
                throw new ObjectDisposedException(Name);

            // Without a token that can be cancelled, one wait, as AcquireReadLock and AcquireWriteLock wait
            if (!cancellationToken.CanBeCanceled)
            {
                if (!gate.WaitOne(milliseconds))
                    return false;
                other.Reset();
                return true;
            }

            if (!WaitInSlices(gate, milliseconds, cancellationToken))
                return false;
            try
            {
                other.Reset();
            }
            catch (ObjectDisposedException)
            {
                throw new ObjectDisposedException(Name);
            }
            return true;
        }

        /// <summary>
        /// Waits at <paramref name="gate"/> for at most <see cref="WaitSlice"/> ms at a time until the deadline, with a last look at
        /// it, so that a cancel or a Close on another thread is seen within one slice: a cancel cannot wake the gate's sleepers, which
        /// on Linux and macOS are every process's waiters on one shared word.
        /// </summary>
        /// <returns>true once the gate let the call through; false at the deadline.</returns>
        /// <exception cref="OperationCanceledException">The token was cancelled by the end of a slice.</exception>
        /// <exception cref="ObjectDisposedException">This instance was closed by the end of a slice, or disposed during one.</exception>
        private bool WaitInSlices(NamedEvent gate, int timeout, CancellationToken cancellationToken)
        {
            long deadline = timeout > 0 ? System.Diagnostics.Stopwatch.GetTimestamp() + timeout * System.Diagnostics.Stopwatch.Frequency / 1000 : 0;
            for (; ; )
            {
                int wait;
                if (timeout == Timeout.Infinite)
                    wait = WaitSlice;
                else if (timeout == 0)
                    wait = 0;
                else
                {
                    long left = deadline - System.Diagnostics.Stopwatch.GetTimestamp();
                    // Rounded up, so that the last slice ends at the deadline, not before it; after it, the last look
                    long leftMs = left <= 0 ? 0 : (left * 1000 + System.Diagnostics.Stopwatch.Frequency - 1) / System.Diagnostics.Stopwatch.Frequency;
                    wait = leftMs < WaitSlice ? (int)leftMs : WaitSlice;
                }

                bool through;
                try
                {
                    through = gate.WaitOne(wait);
                }
                catch (ObjectDisposedException)
                {
                    // Dispose on another thread disposed the event
                    throw new ObjectDisposedException(Name);
                }
                // After every slice, the gate open or not: the wait changed neither gate, so a cancel or a Close that came before
                // the gate opened still ends the call
                cancellationToken.ThrowIfCancellationRequested();
                if (!IsOpen)
                    throw new ObjectDisposedException(Name);
                if (through)
                    return true;
                if (wait == 0)
                    return false;
            }
        }

        // The longest wait a TryAcquire call with a token asks for before it looks at the token again, the ring's slice. Where the
        // system timer is coarser, as on Windows (about 15.6 ms by default), the wait lasts a tick.
        private const int WaitSlice = 10;
#endif

        #endregion

        #region Writing

        /// <summary>
        /// Waits up to <see cref="ReadWriteTimeout"/> at a gate. Dispose on another thread may dispose the event meanwhile: the read or
        /// write then throws <see cref="ObjectDisposedException"/> naming the buffer, as one after Dispose does.
        /// </summary>
        private bool WaitOn(NamedEvent gate)
        {
            try
            {
                return gate.WaitOne(ReadWriteTimeout);
            }
            catch (ObjectDisposedException)
            {
                throw new ObjectDisposedException(Name);
            }
        }

        /// <summary>
        /// Prevents write operations from deadlocking by throwing a TimeoutException if writes are not let through within <see cref="ReadWriteTimeout"/> milliseconds
        /// </summary>
        /// <remarks>Internal for the segment and span writes, which <see cref="SharedBuffer"/>'s protected writes do not carry.</remarks>
        internal void WriteWait()
        {
            // A closed buffer's write throws ObjectDisposedException rather than wait, as its events may be disposed
            if (!IsOpen)
                throw new ObjectDisposedException(Name);
            if (!WaitOn(_writeEvent))
                throw new TimeoutException("The write operation timed out waiting for the write lock WaitEvent. Check your usage of AcquireWriteLock/ReleaseWriteLock and AcquireReadLock/ReleaseReadLock.");
        }

        /// <summary>
        /// Writes an instance of <typeparamref name="T"/> into the buffer
        /// </summary>
        /// <typeparam name="T">A structure type</typeparam>
        /// <param name="data">A reference to an instance of <typeparamref name="T"/> to be written</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to write to.</param>
        protected override void Write<T>(ref T data, long bufferPosition = 0)
        {
            WriteWait();
            base.Write<T>(ref data, bufferPosition);
        }

        /// <summary>
        /// Writes an array of <typeparamref name="T"/> into the buffer
        /// </summary>
        /// <typeparam name="T">A structure type</typeparam>
        /// <param name="buffer">An array of <typeparamref name="T"/> to be written. The length of this array controls the number of elements to be written.</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to write to.</param>
        protected override void Write<T>(T[] buffer, long bufferPosition = 0)
        {
            WriteWait();
            base.Write<T>(buffer, bufferPosition);
        }

        /// <summary>
        /// Writes <paramref name="length"/> bytes from the <paramref name="ptr"/> into the shared memory buffer.
        /// </summary>
        /// <param name="ptr">A managed pointer to the memory location to be copied into the buffer</param>
        /// <param name="length">The number of bytes to be copied</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to write to.</param>
        protected override void Write(IntPtr ptr, int length, long bufferPosition = 0)
        {
            WriteWait();
            base.Write(ptr, length, bufferPosition);
        }

        /// <summary>
        /// Prepares an IntPtr to the buffer position and calls <paramref name="writeFunc"/> to perform the writing.
        /// </summary>
        /// <param name="writeFunc">A function used to write to the buffer. The IntPtr parameter is a pointer to the buffer offset by <paramref name="bufferPosition"/>.</param>
        /// <param name="bufferPosition">The offset within the buffer region to start writing from.</param>
        protected override void Write(Action<IntPtr> writeFunc, long bufferPosition = 0)
        {
            WriteWait();
            base.Write(writeFunc, bufferPosition);
        }

        #endregion

        #region Reading

        /// <summary>
        /// Prevents read operations from deadlocking by throwing a TimeoutException if reads are not let through within <see cref="ReadWriteTimeout"/> milliseconds
        /// </summary>
        /// <remarks>Internal for the segment and span reads, which <see cref="SharedBuffer"/>'s protected reads do not carry.</remarks>
        internal void ReadWait()
        {
            // A closed buffer's read throws ObjectDisposedException rather than wait, as its events may be disposed
            if (!IsOpen)
                throw new ObjectDisposedException(Name);
            if (!WaitOn(_readEvent))
                throw new TimeoutException("The read operation timed out waiting for the read lock WaitEvent. Check your usage of AcquireWriteLock/ReleaseWriteLock and AcquireReadLock/ReleaseReadLock.");
        }

        /// <summary>
        /// Reads an instance of <typeparamref name="T"/> from the buffer
        /// </summary>
        /// <typeparam name="T">A structure type</typeparam>
        /// <param name="data">Output parameter that will contain the value read from the buffer</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to read from.</param>
        protected override void Read<T>(out T data, long bufferPosition = 0)
        {
            ReadWait();
            base.Read<T>(out data, bufferPosition);
        }

        /// <summary>
        /// Reads an array of <typeparamref name="T"/> from the buffer
        /// </summary>
        /// <typeparam name="T">A structure type</typeparam>
        /// <param name="buffer">Array that will contain the values read from the buffer. The length of this array controls the number of elements to read.</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to read from.</param>
        protected override void Read<T>(T[] buffer, long bufferPosition = 0)
        {
            ReadWait();
            base.Read<T>(buffer, bufferPosition);
        }

        /// <summary>
        /// Reads <paramref name="length"/> bytes into the memory location <paramref name="destination"/> from the shared memory buffer.
        /// </summary>
        /// <param name="destination">A managed pointer to the memory location to copy data into from the buffer</param>
        /// <param name="length">The number of bytes to be copied</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to read from.</param>
        protected override void Read(IntPtr destination, int length, long bufferPosition = 0)
        {
            ReadWait();
            base.Read(destination, length, bufferPosition);
        }

        /// <summary>
        /// Prepares an IntPtr to the buffer position and calls <paramref name="readFunc"/> to perform the reading.
        /// </summary>
        /// <param name="readFunc">A function used to read from the buffer. The IntPtr parameter is a pointer to the buffer offset by <paramref name="bufferPosition"/>.</param>
        /// <param name="bufferPosition">The offset within the buffer region of the shared memory to read from.</param>
        protected override void Read(Action<IntPtr> readFunc, long bufferPosition = 0)
        {
            ReadWait();
            base.Read(readFunc, bufferPosition);
        }

        #endregion

        #region IDisposable

        /// <summary>
        /// IDisposable pattern
        /// </summary>
        /// <param name="disposeManagedResources">true to release managed resources</param>
        protected override void Dispose(bool disposeManagedResources)
        {
            if (disposeManagedResources)
            {
                _writeEvent.Dispose();
                _readEvent.Dispose();
            }
            base.Dispose(disposeManagedResources);
        }

        /// <summary>
        /// Disposes the two events, for a constructor whose <see cref="SharedBuffer.Open"/> threw: nobody can dispose the instance, so
        /// the events would otherwise stay until they are finalised. <see cref="SharedBuffer.Open"/> has already released the mapping.
        /// </summary>
        internal void DisposeEvents()
        {
            _writeEvent.Dispose();
            _readEvent.Dispose();
        }

        #endregion
    }
}

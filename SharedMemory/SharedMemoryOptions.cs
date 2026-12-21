// SharedMemory (File: SharedMemory\SharedMemoryOptions.cs)
// Copyright (c) 2026 Justin Stenning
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
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;

namespace SharedMemory
{
    /// <summary>
    /// How a constructor that takes sizes treats a name that is already in use: <see cref="SharedMemoryOptions.OpenMode"/>.
    /// </summary>
    public enum SharedMemoryOpenMode
    {
        /// <summary>
        /// Create the buffer. If the name is already in use, the constructor throws <see cref="System.IO.IOException"/>, as the
        /// constructors without options do.
        /// </summary>
        CreateNew = 0,

        /// <summary>
        /// Create the buffer, or if the name is already in use, open the buffer that has it, provided it is of the same kind and
        /// sizes.
        /// </summary>
        CreateOrOpen = 1,
    }

    /// <summary>
    /// Options for creating and opening a <see cref="BufferReadWrite"/>, a <see cref="SharedArray{T}"/>, or another subclass of
    /// <see cref="SharedBuffer"/>, passed to their constructors that take options. A <see cref="CircularBuffer"/> takes
    /// <see cref="CircularBufferOptions"/>.
    /// </summary>
    /// <remarks>
    /// <para>A constructor reads the options once, when it runs, and checks them before it creates or opens anything. Changing an
    /// options object afterwards changes nothing about the instances already made with it, so one object can serve several
    /// constructors.</para>
    /// <para>The defaults give what the constructors without options do: <see cref="OpenMode"/> is
    /// <see cref="SharedMemoryOpenMode.CreateNew"/>, and <see cref="OpenTimeout"/> and <see cref="UnixDirectory"/> are null.</para>
    /// </remarks>
    public class SharedMemoryOptions
    {
        /// <summary>
        /// The options of the constructors without options. Never changed.
        /// </summary>
        internal static readonly SharedMemoryOptions Defaults = new SharedMemoryOptions();

        /// <summary>
        /// How a constructor that takes sizes treats a name that is already in use. The default,
        /// <see cref="SharedMemoryOpenMode.CreateNew"/>, throws <see cref="System.IO.IOException"/> for it. The constructors that
        /// take only a name open an existing buffer whatever this says.
        /// </summary>
        /// <remarks>A value that <see cref="SharedMemoryOpenMode"/> does not define makes the constructor throw
        /// <see cref="ArgumentOutOfRangeException"/>.</remarks>
        public SharedMemoryOpenMode OpenMode { get; set; }

        /// <summary>
        /// How long an open may wait, in all, for the buffer's name to appear and for its owner to finish creating it. The default,
        /// null, waits as the constructors without options do: a name that does not exist throws
        /// <see cref="System.IO.FileNotFoundException"/> at once, and a buffer whose owner is still creating it is waited for up to
        /// 1 s.
        /// </summary>
        /// <remarks>
        /// <para>With a value, the open waits until it runs out: <see cref="TimeSpan.Zero"/> waits for nothing, and
        /// <c>Timeout.InfiniteTimeSpan</c>, -1 ms, waits without limit. Nothing tells a process that a name has appeared, so the
        /// open looks for it again after 1 ms, then after twice as long each time, up to 16 ms between looks. On Linux and macOS
        /// a look that finds a buffer whose last holder died without closing it removes it, as any open does, and the wait goes
        /// on.</para>
        /// <para>When the time runs out, the open throws what an open without a wait throws at that point:
        /// <see cref="System.IO.FileNotFoundException"/> if the name never appeared, or <see cref="InvalidOperationException"/>
        /// saying that the buffer is not ready if its owner had not finished creating it. A buffer the open refuses, such as one
        /// whose owner closed it before it was ready, is refused at once.</para>
        /// <para>A value below zero other than <c>Timeout.InfiniteTimeSpan</c>, or above <see cref="int.MaxValue"/>
        /// milliseconds, makes the constructor throw <see cref="ArgumentOutOfRangeException"/>.</para>
        /// </remarks>
        public TimeSpan? OpenTimeout { get; set; }

#if NET40Plus
        /// <summary>
        /// Cancels the waits of an open: when it is cancelled, the open throws <see cref="OperationCanceledException"/> at its next
        /// look, within 16 ms, and releases what the constructor made. A token already cancelled when the constructor starts makes
        /// it throw before it creates or opens anything. Only the opens of the instance it was passed to observe the token, and the
        /// library's classes open only in their constructors. The default is <see cref="CancellationToken.None"/>. Not in the .NET
        /// Framework 3.5 build.
        /// </summary>
        public CancellationToken OpenCancellationToken { get; set; }
#endif

        /// <summary>
        /// The folder that holds the buffer's files on Linux, in place of /dev/shm: the buffer's own file, the temporary file a
        /// create writes first, and its events' files, under the names they have in /dev/shm. On macOS it holds the lock folders,
        /// in place of /var/tmp: the lock files that name the buffer's and its events' memory go in its .SharedMemory-uid{uid}
        /// or .SharedMemory-global folder. The default, null, keeps /dev/shm and /var/tmp. On Linux and macOS, two processes share a
        /// buffer only when both give the same folder, or both give none.
        /// </summary>
        /// <remarks>
        /// <para>The value must be an absolute path: it starts with <c>/</c> and holds no NUL character. Anything else, the empty
        /// string included, makes the constructor throw <see cref="ArgumentException"/>, on every OS and build. A trailing
        /// <c>/</c> is optional, and the path is used as given, symbolic links included.</para>
        /// <para>The library never creates the folder. On Linux and macOS a folder that does not exist, or a path that is not a
        /// folder, makes the constructor throw <see cref="System.IO.DirectoryNotFoundException"/> at once, whatever
        /// <see cref="OpenTimeout"/> says. The folder is looked at each time a buffer or an event is created or opened, so one
        /// mounted after a failed attempt is used by the next constructor. On macOS the lock folders inside it are made, and
        /// checked, as under /var/tmp. On Linux the files are the buffers' memory, so a memory-backed file system (tmpfs) keeps them
        /// off disk. The file system must support hard links, <c>flock</c> and shared mappings.</para>
        /// <para>Windows checks the value and otherwise ignores it.</para>
        /// </remarks>
        public string UnixDirectory { get; set; }

#if NET46Plus
        /// <summary>
        /// Whether the constructor touches every page of the buffer before it returns, so that this process has all of the
        /// buffer's memory from the start and its first reads and writes do not wait for it. The default is false.
        /// </summary>
        /// <remarks>
        /// <para>An operating system gives a process a buffer's memory one page at a time, the first time the process uses each
        /// page, and that first use takes longer than the ones after it. With this set, the constructor uses every page once
        /// itself. It changes nothing in the buffer, so it is safe on a buffer that other processes are already reading and
        /// writing.</para>
        /// <para>It applies to the instance it is passed to, whether that instance creates the buffer or opens it. Each process
        /// that opens a buffer gets its pages separately, so set it in every process whose first reads and writes matter.</para>
        /// <para>The constructor takes longer, in proportion to the buffer's size, and <see cref="OpenTimeout"/> and
        /// <see cref="OpenCancellationToken"/> do not cut it short. The buffer's whole size then counts as memory in use from
        /// the start, where otherwise only the pages a process has used do.</para>
        /// <para>In the .NET Framework 4.6 and later, .NET Standard and .NET 10 builds. Not in the .NET Framework 3.5, 4.0 and
        /// 4.5 builds.</para>
        /// </remarks>
        public bool PreTouchPages { get; set; }
#endif
    }

    /// <summary>
    /// Options for creating and opening a <see cref="CircularBuffer"/>, passed to its constructors that take options. It has the
    /// options of <see cref="SharedMemoryOptions"/>.
    /// </summary>
    public class CircularBufferOptions : SharedMemoryOptions
    {
        /// <summary>
        /// The options of the constructors without options. Never changed.
        /// </summary>
        internal static new readonly CircularBufferOptions Defaults = new CircularBufferOptions();

        /// <summary>
        /// The options of <paramref name="folder"/> alone, a folder <see cref="UnixFiles.Folder"/> has checked, for an <c>RpcBuffer</c>'s
        /// rings, which take nothing else from its options: <see cref="Defaults"/> for null.
        /// </summary>
        internal static CircularBufferOptions InFolder(string folder)
        {
            return folder == null ? Defaults : new CircularBufferOptions { UnixDirectory = folder };
        }

        /// <summary>
        /// What this instance's writes do when the buffer has no free node. The default is
        /// <see cref="CircularBufferFullMode.Wait"/>, which waits for a reader up to the call's timeout.
        /// </summary>
        /// <remarks>
        /// <para>The setting is the instance's own: it is read when the instance is constructed, nothing is recorded in shared
        /// memory, and two instances of one buffer can differ. Every write of the instance follows it: <c>Write</c>,
        /// <c>TryWrite</c>, and in every build but .NET Framework 3.5 the claim and batch calls. A subclass that overrides
        /// <c>GetNodeForWriting</c> reserves for the <c>Write</c> calls itself, and the setting applies when it calls the base
        /// method.</para>
        /// <para>With <see cref="CircularBufferFullMode.Fail"/>, a write that finds no free node returns at once what a timeout
        /// of zero returns: 0 from <c>Write</c>, and <c>CircularBufferStatus.TimedOut</c> from <c>TryWrite</c> and the claim
        /// calls.</para>
        /// <para>With <see cref="CircularBufferFullMode.DropOldest"/>, such a write removes the oldest unread item and then
        /// writes, so that the buffer keeps the newest items. <see cref="CircularBuffer.DroppedItemCount"/> counts the items
        /// removed. The write takes the item as a reader would, so an item a reader took first is the reader's; and it removes
        /// one only while no read is in progress, since a node behind an item that is still being read cannot be written yet.
        /// Behind such a read it waits, within its timeout, and writes without removing anything once that read is finished.
        /// It waits in the same way when every node is held by a writer that has not finished, so that nothing is unread.
        /// A claim or batch call removes the item when it takes the node, so aborting the claim does not bring the item back.
        /// One call removes at most as many items as the buffer has nodes, which only another writer taking each freed node can
        /// bring about; it then returns as at its timeout.</para>
        /// <para>Whatever the setting, a write that finds no free node after the owner has shut the buffer down returns at
        /// once, and nothing is removed.</para>
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">Thrown by the constructor the options are passed to, before it creates
        /// or opens anything, if the value is not a <see cref="CircularBufferFullMode"/> value.</exception>
        public CircularBufferFullMode FullMode { get; set; }

        /// <summary>
        /// How many times a read or write that finds nothing to take looks at the buffer again, pausing briefly between looks,
        /// before its first wait. The default, 0, waits at once.
        /// </summary>
        /// <remarks>
        /// <para>A wait hands the thread to the operating system, and being woken from one costs far more than a look. Where
        /// the next item usually arrives within microseconds, a few looks first save that cost, at the price of a processor
        /// kept busy meanwhile. The pauses between looks double, up to 64 spin iterations each.</para>
        /// <para>The count is for the whole call: once a call has waited it does not spin again, so a call that waits for
        /// seconds spins once. A call with a timeout of zero never waits, so it never spins; nor does any call on a machine
        /// with one processor, or once its timeout has run out. A cancellation token is looked at after the last of these
        /// looks, not between them, so a very large count delays a cancel. The setting is read when the instance is
        /// constructed.</para>
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException">Thrown by the constructor the options are passed to, before it creates
        /// or opens anything, if the value is below zero.</exception>
        public int SpinCount { get; set; }
    }

    /// <summary>
    /// What a constructor read from its <see cref="SharedMemoryOptions"/>, checked: the one place every constructor's options
    /// are read and checked.
    /// </summary>
    internal sealed class OpenOptions
    {
        /// <summary>
        /// The open mode.
        /// </summary>
        internal readonly SharedMemoryOpenMode Mode;

        /// <summary>
        /// <see cref="SharedMemoryOptions.OpenTimeout"/> in milliseconds, <see cref="Timeout.Infinite"/> for no limit, or null for
        /// the waits of the constructors without options.
        /// </summary>
        internal readonly int? TimeoutMilliseconds;

#if NET40Plus
        /// <summary>
        /// The token that cancels the open's waits.
        /// </summary>
        internal readonly CancellationToken Token;
#endif

        /// <summary>
        /// The folder <see cref="SharedMemoryOptions.UnixDirectory"/> names, ending in <c>/</c> (<see cref="UnixFiles.Folder"/>), or
        /// null for the backends' own.
        /// </summary>
        internal readonly string Folder;

#if NET46Plus
        /// <summary>
        /// Whether the open touches every page of its view before it returns: <see cref="SharedMemoryOptions.PreTouchPages"/>.
        /// </summary>
        internal readonly bool PreTouch;

        private OpenOptions(SharedMemoryOpenMode mode, int? timeout, CancellationToken token, string folder, bool preTouch)
        {
            Mode = mode;
            TimeoutMilliseconds = timeout;
            Token = token;
            Folder = folder;
            PreTouch = preTouch;
        }
#elif NET40Plus
        private OpenOptions(SharedMemoryOpenMode mode, int? timeout, CancellationToken token, string folder)
        {
            Mode = mode;
            TimeoutMilliseconds = timeout;
            Token = token;
            Folder = folder;
        }
#else
        private OpenOptions(SharedMemoryOpenMode mode, int? timeout, string folder)
        {
            Mode = mode;
            TimeoutMilliseconds = timeout;
            Folder = folder;
        }
#endif

        /// <summary>
        /// Reads <paramref name="options"/> once and checks them, and the token, before the constructor makes anything.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException">The open mode is not defined, or the open timeout is out of range.</exception>
        /// <exception cref="ArgumentException">The Unix directory is not an absolute path.</exception>
        /// <exception cref="OperationCanceledException">The token is already cancelled.</exception>
        internal static OpenOptions Read(SharedMemoryOptions options)
        {
            if (options == null)
                throw new ArgumentNullException("options");

            SharedMemoryOpenMode mode = options.OpenMode;
            if (mode != SharedMemoryOpenMode.CreateNew && mode != SharedMemoryOpenMode.CreateOrOpen)
                throw new ArgumentOutOfRangeException("options", mode, "OpenMode is not a SharedMemoryOpenMode value.");

            // Each property read once: the value checked is the value the open uses
            TimeSpan? openTimeout = options.OpenTimeout;
            int? timeout = null;
            if (openTimeout.HasValue)
            {
                // Checked in ticks, before rounding to whole milliseconds, so that no value out of range rounds into it
                long ticks = openTimeout.Value.Ticks;
                if (ticks == -TimeSpan.TicksPerMillisecond)
                    timeout = Timeout.Infinite;
                else if (ticks < 0 || ticks > int.MaxValue * TimeSpan.TicksPerMillisecond)
                    throw new ArgumentOutOfRangeException("options", openTimeout.Value, "OpenTimeout must be from zero to Int32.MaxValue milliseconds, or Timeout.InfiniteTimeSpan to wait without limit.");
                else
                    timeout = (int)(ticks / TimeSpan.TicksPerMillisecond);
            }

            // Only checked here: the folder itself is looked at by the backend that uses it, each time it makes or opens a file
            string folder = UnixFiles.Folder(options.UnixDirectory);

#if NET46Plus
            bool preTouch = options.PreTouchPages;
            CancellationToken token = options.OpenCancellationToken;
            token.ThrowIfCancellationRequested();
            return new OpenOptions(mode, timeout, token, folder, preTouch);
#elif NET40Plus
            CancellationToken token = options.OpenCancellationToken;
            token.ThrowIfCancellationRequested();
            return new OpenOptions(mode, timeout, token, folder);
#else
            return new OpenOptions(mode, timeout, folder);
#endif
        }

        /// <summary>
        /// The options of the constructors without options.
        /// </summary>
#if NET46Plus
        internal static readonly OpenOptions Defaults = new OpenOptions(SharedMemoryOpenMode.CreateNew, null, CancellationToken.None, null, false);
#elif NET40Plus
        internal static readonly OpenOptions Defaults = new OpenOptions(SharedMemoryOpenMode.CreateNew, null, CancellationToken.None, null);
#else
        internal static readonly OpenOptions Defaults = new OpenOptions(SharedMemoryOpenMode.CreateNew, null, null);
#endif
    }

    /// <summary>
    /// The waits of one open: how long it may still wait, from <see cref="OpenOptions.TimeoutMilliseconds"/> or else the fixed waits of the
    /// constructors without options, and the token that cancels it.
    /// </summary>
    internal sealed class OpenWait
    {
        private readonly OpenOptions _options;
        private readonly Stopwatch _clock;

        /// <summary>
        /// Starts the open's clock.
        /// </summary>
        internal OpenWait(OpenOptions options)
        {
            _options = options;
            _clock = Stopwatch.StartNew();
        }

        /// <summary>
        /// Whether the open has a timeout of its own. Without one, a missing name is not waited for, and each wait for the owner
        /// has its fixed time.
        /// </summary>
        internal bool HasTimeout
        {
            get { return _options.TimeoutMilliseconds.HasValue; }
        }

        /// <summary>
        /// The milliseconds left of the open's timeout, 0 once it has run out, or <see cref="Timeout.Infinite"/> for no limit.
        /// Only with <see cref="HasTimeout"/>.
        /// </summary>
        internal int Left
        {
            get
            {
                int timeout = _options.TimeoutMilliseconds.Value;
                if (timeout == Timeout.Infinite)
                    return Timeout.Infinite;
                long left = timeout - _clock.ElapsedMilliseconds;
                return left > 0 ? (int)left : 0;
            }
        }

        /// <summary>
        /// The milliseconds left of the open's whole budget, counted from its start: the timeout, or without one
        /// <paramref name="fixedMilliseconds"/>. 0 once it has run out, or <see cref="Timeout.Infinite"/> for no limit.
        /// </summary>
        internal int LeftOf(int fixedMilliseconds)
        {
            if (HasTimeout)
                return Left;
            long left = fixedMilliseconds - _clock.ElapsedMilliseconds;
            return left > 0 ? (int)left : 0;
        }

        /// <summary>
        /// Whether a wait for the owner is over: with a timeout, once it has run out since the open started; without one, once
        /// <paramref name="waited"/> has run for <paramref name="fixedMilliseconds"/>.
        /// </summary>
        internal bool IsOver(Stopwatch waited, int fixedMilliseconds)
        {
            if (!HasTimeout)
                return waited.ElapsedMilliseconds >= fixedMilliseconds;
            return Left == 0;
        }

        /// <summary>
        /// How long the open waited, for a message: the timeout, or else <paramref name="fixedMilliseconds"/>.
        /// </summary>
        internal string Waited(int fixedMilliseconds)
        {
            int milliseconds = HasTimeout ? _options.TimeoutMilliseconds.Value : fixedMilliseconds;
            return milliseconds >= 1000 && milliseconds % 1000 == 0 ? milliseconds / 1000 + " s" : milliseconds + " ms";
        }

        /// <summary>
        /// Throws if the open's token is cancelled.
        /// </summary>
        /// <exception cref="OperationCanceledException">The token is cancelled.</exception>
        internal void ThrowIfCancelled()
        {
#if NET40Plus
            _options.Token.ThrowIfCancellationRequested();
#endif
        }

        /// <summary>
        /// Waits <paramref name="milliseconds"/> before the next look, and throws if the token is cancelled meanwhile, as soon as
        /// it is.
        /// </summary>
        /// <exception cref="OperationCanceledException">The token is cancelled.</exception>
        internal void Pause(int milliseconds)
        {
#if NET40Plus
            CancellationToken token = _options.Token;
            if (token.CanBeCanceled)
            {
                // Waits on the token's handle, which wakes at the cancel; a source disposed before or during the wait leaves a
                // token that can still be read but not waited on, so the wait sleeps instead
                bool slept = false;
                try
                {
                    token.WaitHandle.WaitOne(milliseconds);
                    slept = true;
                }
                catch (ObjectDisposedException)
                {
                }
                if (!slept)
                    Thread.Sleep(milliseconds);
                token.ThrowIfCancellationRequested();
                return;
            }
#endif
            Thread.Sleep(milliseconds);
        }
    }

#if NET40Plus
    /// <summary>
    /// The timeout rule of the calls that take a <see cref="TimeSpan"/>, which <see cref="OpenOptions.Read"/> applies to
    /// <see cref="SharedMemoryOptions.OpenTimeout"/> and <see cref="WaitHandle.WaitOne(TimeSpan)"/> applies to its timeout.
    /// </summary>
    internal static class WaitTimeout
    {
        /// <summary>
        /// <paramref name="timeout"/> in whole milliseconds, truncated: <see cref="Timeout.Infinite"/> for
        /// <c>Timeout.InfiniteTimeSpan</c>, and 0 to <see cref="int.MaxValue"/> otherwise. The range is checked in ticks,
        /// before truncating, so that no value outside it truncates into it.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeout"/> is below zero and not
        /// <c>Timeout.InfiniteTimeSpan</c>, or over <see cref="int.MaxValue"/> milliseconds.</exception>
        internal static int ToMilliseconds(TimeSpan timeout)
        {
            long ticks = timeout.Ticks;
            if (ticks == -TimeSpan.TicksPerMillisecond)
                return Timeout.Infinite;
            if (ticks < 0 || ticks > int.MaxValue * TimeSpan.TicksPerMillisecond)
                throw OutOfRange(timeout);
            return (int)(ticks / TimeSpan.TicksPerMillisecond);
        }

        // Out of line, so that a caller that inlines the check does not take in building the exception
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ArgumentOutOfRangeException OutOfRange(TimeSpan timeout)
        {
            return new ArgumentOutOfRangeException("timeout", timeout, "The timeout must be from zero to Int32.MaxValue milliseconds, or Timeout.InfiniteTimeSpan to wait without limit.");
        }
    }
#endif
}

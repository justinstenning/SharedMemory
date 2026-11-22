// SharedMemory (File: SharedMemory\RpcBufferOptions.cs)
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

namespace SharedMemory
{
    /// <summary>
    /// Options for an <see cref="RpcBuffer"/> channel, passed to its constructors that take options: the sizes of the channel's two
    /// circular buffers, and on Linux and macOS the folder of its files.
    /// </summary>
    /// <remarks>
    /// <para>A constructor reads the options once, when it runs, and checks them before it creates or opens anything. Changing an
    /// options object afterwards changes nothing about the instances already made with it, so one object can serve several
    /// constructors. The defaults give what the constructors without options do.</para>
    /// <para>Only the channel's owner, the first instance on it, uses <see cref="BufferCapacity"/> and <see cref="BufferNodeCount"/>:
    /// an opener takes its owner's sizes. Both ends use <see cref="UnixDirectory"/>, and they meet only when both give the same
    /// folder.</para>
    /// </remarks>
    public class RpcBufferOptions
    {
        /// <summary>
        /// Owner only: the size in bytes of each node of the channel's two circular buffers, from 256 bytes to 1 MB (1,048,576
        /// bytes). Messages are split into packets that fit it, each with a header of 32 bytes. The default is 50,000. An opener
        /// takes its owner's.
        /// </summary>
        public int BufferCapacity
        {
            get { throw new NotImplementedException(); }
            set { throw new NotImplementedException(); }
        }

        /// <summary>
        /// Owner only: the number of nodes in each of the channel's two circular buffers. The default is 10. An owner given fewer
        /// than 2 throws <see cref="ArgumentOutOfRangeException"/>, as its circular buffers refuse them. An opener takes its owner's.
        /// </summary>
        public int BufferNodeCount
        {
            get { throw new NotImplementedException(); }
            set { throw new NotImplementedException(); }
        }

        /// <summary>
        /// The folder that holds the channel's files on Linux, in place of /dev/shm: its election file, and its two circular
        /// buffers' files and their events', under the names they have in /dev/shm. On macOS it holds the lock folders, in place
        /// of /var/tmp. The default, null, keeps /dev/shm and /var/tmp. The two ends of a channel meet only when both give the
        /// same folder, or both give none: an end with a folder and an end without one are on two channels, and each is the
        /// owner of its own.
        /// </summary>
        /// <remarks>
        /// <para>The rules of <see cref="SharedMemoryOptions.UnixDirectory"/>. The value must be an absolute path: it starts with
        /// <c>/</c> and holds no NUL character. Anything else, the empty string included, makes the constructor throw
        /// <see cref="ArgumentException"/>, on every OS and build. A trailing <c>/</c> is optional, and the path is used as given,
        /// symbolic links included.</para>
        /// <para>The library never creates the folder. On Linux and macOS a folder that does not exist, or a path that is not a
        /// folder, makes the constructor throw <see cref="System.IO.DirectoryNotFoundException"/> at once, before the election.
        /// The folder is looked at each time a constructor runs, so one mounted after a failed attempt is used by the next
        /// constructor.</para>
        /// <para>Windows checks the value and otherwise ignores it.</para>
        /// </remarks>
        public string UnixDirectory
        {
            get { throw new NotImplementedException(); }
            set { throw new NotImplementedException(); }
        }
    }
}

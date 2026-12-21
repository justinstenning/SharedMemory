// SharedMemory (File: SharedMemory\CircularBufferFullMode.cs)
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


namespace SharedMemory
{
    /// <summary>
    /// What a write does when a <see cref="CircularBuffer"/> has no free node: the value of
    /// <see cref="CircularBufferOptions.FullMode"/>.
    /// </summary>
    public enum CircularBufferFullMode
    {
        /// <summary>
        /// Wait for a reader to free a node, up to the call's timeout. The default.
        /// </summary>
        Wait = 0,

        /// <summary>
        /// Don't wait: the call returns at once, as it does with a timeout of zero.
        /// </summary>
        Fail = 1,

        /// <summary>
        /// Remove the oldest unread item to make room, then write. The call waits only while there is nothing it can remove:
        /// a reader is part-way through an older item, or every node is held by a writer that has not finished.
        /// </summary>
        DropOldest = 2,
    }
}

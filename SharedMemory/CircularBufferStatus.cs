// SharedMemory (File: SharedMemory\CircularBufferStatus.cs)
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
#if NET40Plus
    /// <summary>
    /// What a <see cref="CircularBuffer"/> TryRead or TryWrite call did.
    /// </summary>
    public enum CircularBufferStatus
    {
        /// <summary>
        /// The call read one item, or wrote one.
        /// </summary>
        Ok = 0,

        /// <summary>
        /// The timeout ran out with nothing to read, or with no free node to write to.
        /// </summary>
        TimedOut = 1,

        /// <summary>
        /// Nothing more can come through this call: the owner has shut the buffer down (<see cref="SharedBuffer.ShuttingDown"/>) and
        /// the buffer holds nothing to read, or has no free node to write to; or this instance was closed while the call waited.
        /// </summary>
        Closed = 2,

        /// <summary>
        /// A read only: the next item is bigger than the destination. Nothing was copied, the item is still in the buffer for the
        /// next read, and the call's length gives the item's size. With more than one reader there is one race in which the call
        /// took the item instead, copied what fits and lost the rest, as the TryRead calls' remarks say.
        /// </summary>
        TooSmall = 3,
    }
#endif
}

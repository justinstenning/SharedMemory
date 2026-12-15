// SharedMemory (File: SharedMemory\CircularBufferClaims.cs)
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


#if NET40Plus
using System;

namespace SharedMemory
{
    /// <summary>
    /// A node of a <see cref="CircularBuffer"/> reserved for writing, from
    /// <see cref="CircularBuffer.TryClaimForWriting(out CircularBufferWriteClaim, TimeSpan, System.Threading.CancellationToken)"/>.
    /// Write the item into the node's bytes, then call <see cref="Commit"/> or <see cref="Abort"/>.
    /// </summary>
    /// <remarks>
    /// <para>Finish every claim. A claim that is never finished keeps its node, so that once the buffer comes round to it
    /// writers find no room, and keeps the buffer's memory mapped for the life of the process. Where the language allows
    /// it (C# 8 and later), put the claim in a <c>using</c> statement; otherwise call <see cref="Dispose"/> in a
    /// <c>finally</c> block.</para>
    /// <para>The claim keeps the buffer's memory mapped until it is finished, also after
    /// <see cref="SharedBuffer.Close"/>, which returns at once: the node's bytes stay valid, and <see cref="Commit"/>
    /// still makes the item available to the other instances. A subclass cannot open the instance again until the claim
    /// is finished.</para>
    /// <para>A claim can be copied, and its copies are the same claim: it finishes once, whichever copy finishes it. Once
    /// it is finished the node's bytes belong to the next writer, and must not be used.</para>
    /// </remarks>
    public readonly ref struct CircularBufferWriteClaim
    {
        private readonly CircularBuffer _buffer;
        private readonly int _index;
        private readonly int _stamp;
        private readonly int _capacity;

        internal CircularBufferWriteClaim(CircularBuffer buffer, int index, int stamp, int capacity)
        {
            _buffer = buffer;
            _index = index;
            _stamp = stamp;
            _capacity = capacity;
        }

        /// <summary>
        /// The node's size in bytes, <see cref="CircularBuffer.NodeBufferSize"/>: the most an item can hold. 0 for a claim
        /// that was never made.
        /// </summary>
        public int Capacity
        {
            get { return _capacity; }
        }

        /// <summary>
        /// Where the node's bytes start. <see cref="Capacity"/> bytes from here are the claim's to write.
        /// </summary>
        /// <exception cref="InvalidOperationException">The claim is finished, or was never made.</exception>
        public IntPtr Pointer
        {
            get
            {
                if (_buffer == null)
                    throw CircularBuffer.ClaimNeverMade();
                return _buffer.ClaimPointer(_index, _stamp);
            }
        }

#if SPANS
        /// <summary>
        /// The node's bytes, <see cref="Capacity"/> of them, for the item to be written into.
        /// </summary>
        /// <exception cref="InvalidOperationException">The claim is finished, or was never made.</exception>
        /// <remarks>A span taken before the claim is finished must not be used after it.</remarks>
        public Span<byte> Span
        {
            get
            {
                if (_buffer == null)
                    throw CircularBuffer.ClaimNeverMade();
                return _buffer.ClaimSpan(_index, _stamp, _capacity);
            }
        }
#endif

        /// <summary>
        /// Makes the node's first <paramref name="length"/> bytes one item, for readers to take, and finishes the claim.
        /// </summary>
        /// <param name="length">The item's size in bytes, from 0 to <see cref="Capacity"/>. 0 leaves an empty item, which
        /// readers skip.</param>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is below 0 or over <see cref="Capacity"/>.
        /// The claim is not finished, and can still be committed or aborted.</exception>
        /// <exception cref="InvalidOperationException">The claim is already finished, through this value or a copy of it,
        /// or was never made. Nothing is written. Or the buffer is damaged: an index in its node header is outside the
        /// node list.</exception>
        public void Commit(int length)
        {
            if (_buffer == null)
                throw CircularBuffer.ClaimNeverMade();
            _buffer.CommitClaim(_index, _stamp, length);
        }

        /// <summary>
        /// Gives the node up without writing an item, and finishes the claim. Does nothing if the claim is already
        /// finished or was never made.
        /// </summary>
        /// <remarks>The node cannot be taken back out of the buffer's order, so it is left as an empty item. Readers skip
        /// an empty item; a reader using a version before 2.4.0 returns 0 for one.</remarks>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the
        /// node list.</exception>
        public void Abort()
        {
            if (_buffer != null)
                _buffer.AbortClaim(_index, _stamp);
        }

        /// <summary>
        /// <see cref="Abort"/>, unless the claim is already finished: after <see cref="Commit"/> it does nothing.
        /// </summary>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the
        /// node list.</exception>
        public void Dispose()
        {
            Abort();
        }
    }

    /// <summary>
    /// An item of a <see cref="CircularBuffer"/> taken for reading, from
    /// <see cref="CircularBuffer.TryClaimForReading(out CircularBufferReadClaim, TimeSpan, System.Threading.CancellationToken)"/>.
    /// Read the item where it lies, then call <see cref="Release"/>.
    /// </summary>
    /// <remarks>
    /// <para>Finish every claim. A claim that is never released keeps its node, so that readers get the items after it
    /// but writers run out of room once the buffer comes round to it, and keeps the buffer's memory mapped for the life
    /// of the process. Where the language allows it (C# 8 and later), put the claim in a <c>using</c> statement; otherwise
    /// call <see cref="Dispose"/> in a <c>finally</c> block.</para>
    /// <para>The item is gone from the buffer once it is claimed: no other reader gets it, and it cannot be put back.</para>
    /// <para>The claim keeps the buffer's memory mapped until it is released, also after
    /// <see cref="SharedBuffer.Close"/>, which returns at once: the item's bytes stay readable. A subclass cannot open
    /// the instance again until the claim is released.</para>
    /// <para>A claim can be copied, and its copies are the same claim. Once it is released the node's bytes belong to
    /// the next writer, and must not be used.</para>
    /// </remarks>
    public readonly ref struct CircularBufferReadClaim
    {
        private readonly CircularBuffer _buffer;
        private readonly int _index;
        private readonly int _stamp;
        private readonly int _length;

        internal CircularBufferReadClaim(CircularBuffer buffer, int index, int stamp, int length)
        {
            _buffer = buffer;
            _index = index;
            _stamp = stamp;
            _length = length;
        }

        /// <summary>
        /// The item's size in bytes, at least 1. 0 for a claim that was never made.
        /// </summary>
        public int Length
        {
            get { return _length; }
        }

        /// <summary>
        /// Where the item's bytes start. <see cref="Length"/> bytes from here are the item.
        /// </summary>
        /// <exception cref="InvalidOperationException">The claim is finished, or was never made.</exception>
        public IntPtr Pointer
        {
            get
            {
                if (_buffer == null)
                    throw CircularBuffer.ClaimNeverMade();
                return _buffer.ClaimPointer(_index, _stamp);
            }
        }

#if SPANS
        /// <summary>
        /// The item's bytes, <see cref="Length"/> of them.
        /// </summary>
        /// <exception cref="InvalidOperationException">The claim is finished, or was never made.</exception>
        /// <remarks>A span taken before the claim is released must not be used after it.</remarks>
        public ReadOnlySpan<byte> Span
        {
            get
            {
                if (_buffer == null)
                    throw CircularBuffer.ClaimNeverMade();
                return _buffer.ClaimSpan(_index, _stamp, _length);
            }
        }
#endif

        /// <summary>
        /// Returns the node for writing, and finishes the claim. Does nothing if the claim is already finished or was
        /// never made.
        /// </summary>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the
        /// node list.</exception>
        public void Release()
        {
            if (_buffer != null)
                _buffer.ReleaseClaim(_index, _stamp);
        }

        /// <summary>
        /// <see cref="Release"/>, unless the claim is already finished.
        /// </summary>
        /// <exception cref="InvalidOperationException">The buffer is damaged: an index in its node header is outside the
        /// node list.</exception>
        public void Dispose()
        {
            Release();
        }
    }
}
#endif

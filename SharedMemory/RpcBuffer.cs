// SharedMemory (File: SharedMemory\RpcBuffer.cs)
// Copyright (c) 2020 Justin Stenning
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

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SharedMemory
{
    // Only supported in .NET 4.5+ and .NET Standard 2.0

    using System.Collections.Concurrent;
    using System.Threading;
    using System.Threading.Tasks;

    internal enum InstanceType
    {
        Owner,
        Opener
    }

    /// <summary>
    /// The available RPC protocols
    /// </summary>
    public enum RpcProtocol
    {
        /// <summary>
        /// Ignored since SharedMemory 2.4.0, which has one protocol; this value runs it. Code compiled against 2.3 or earlier passes it.
        /// </summary>
        [Obsolete("Ignored since SharedMemory 2.4.0: RpcBuffer has one protocol. Leave the argument out.")]
        V1 = 1,
        /// <summary>
        /// The protocol from SharedMemory 2.4.0: messages are split into packets that fit the buffer capacity, each with a 32-byte header
        /// </summary>
        V2 = 2
    }

    /// <summary>
    /// Extension methods for adorning RPC tasks
    /// </summary>
    [Obsolete("RemoteRequestAsync takes a timeout and a cancellation token. It will be removed in 3.0.")]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static class ResponseTaskHelper
    {
        static readonly RpcResponse CancelledRpcResponse = new RpcResponse(false, null);
        static readonly Task<RpcResponse> CancelledRpcResponseTask = Task.FromResult(CancelledRpcResponse);

        /// <summary>
        /// Adds timeout and manual cancellation capabilities to an existing Task
        /// </summary>
        /// <param name="task"></param>
        /// <param name="millisecondsTimeout"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        [Obsolete("RemoteRequestAsync takes a timeout and a cancellation token. It will be removed in 3.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public static async Task<RpcResponse> TimeoutOrCancel(this Task<RpcResponse> task, int millisecondsTimeout, CancellationToken cancellationToken = default)
        {
            if (task.IsCompleted)
            {
                // the task has already completed
                // No proxy necessary.
                return await task.ConfigureAwait(false);
            }

            // Short-circuit #2: zero timeout
            if (millisecondsTimeout == 0)
            {
                // We've already timed out.
                return new RpcResponse(false, null);
            }

            // WaitAsync is called as a static method, not as task.WaitAsync: in a build for .NET 6 or later, task.WaitAsync
            // binds to Task<T>.WaitAsync, which throws TaskCanceledException where this one returns an unsuccessful response.
            if (millisecondsTimeout == Timeout.Infinite)
            {
                return await WaitAsync(task, cancellationToken).ConfigureAwait(false);
            }

            using (var cts = new CancellationTokenSource(millisecondsTimeout))
            {
                var timeoutToken = cts.Token;
                return await WaitAsync(WaitAsync(task, cancellationToken), timeoutToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Asynchronously waits for the task to complete, or for the cancellation token to be canceled.
        /// </summary>
        /// <param name="this">The task to wait for. May not be <c>null</c>.</param>
        /// <param name="cancellationToken">The cancellation token that cancels the wait.</param>
        private static Task<RpcResponse> WaitAsync(this Task<RpcResponse> @this, CancellationToken cancellationToken)
        {
            if (@this == null)
                throw new ArgumentNullException(nameof(@this));

            if (!cancellationToken.CanBeCanceled)
                return @this;
            if (cancellationToken.IsCancellationRequested)
                return CancelledRpcResponseTask;
            return DoWaitAsync(@this, cancellationToken);
        }

        private static async Task<RpcResponse> DoWaitAsync(Task<RpcResponse> task, CancellationToken cancellationToken)
        {
            using (var cancelTaskSource = new RpcResponseCancellationTokenTaskSource(cancellationToken))
                return await (await Task.WhenAny(task, cancelTaskSource.Task).ConfigureAwait(false)).ConfigureAwait(false);
        }
        
        /// <summary>
        /// Holds the task for a cancellation token, as well as the token registration. The registration is disposed when this instance is disposed.
        /// </summary>
        public sealed class RpcResponseCancellationTokenTaskSource : IDisposable
        {
            /// <summary>
            /// The cancellation token registration, if any. This is <c>null</c> if the registration was not necessary.
            /// </summary>
            private readonly IDisposable _registration;

            /// <summary>
            /// Creates a task for the specified cancellation token, registering with the token if necessary.
            /// </summary>
            /// <param name="cancellationToken">The cancellation token to observe.</param>
            public RpcResponseCancellationTokenTaskSource(CancellationToken cancellationToken)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    Task = CancelledRpcResponseTask;
                    return;
                }
                var tcs = new TaskCompletionSource<RpcResponse>();
                _registration = cancellationToken.Register(() => tcs.TrySetResult(CancelledRpcResponse), useSynchronizationContext: false);
                Task = tcs.Task;
            }

            /// <summary>
            /// Gets the task for the source cancellation token.
            /// </summary>
            public Task<RpcResponse> Task { get; private set; }

            /// <summary>
            /// Disposes the cancellation token registration, if any. Note that this may cause <see cref="Task"/> to never complete.
            /// </summary>
            public void Dispose()
            {
                _registration?.Dispose();
            }
        }
    }

    /// <summary>
    /// The RPC message type
    /// </summary>
    public enum MessageType : byte
    {
        /// <summary>
        /// A request message
        /// </summary>
        RpcRequest = 1,
        /// <summary>
        /// A response message
        /// </summary>
        RpcResponse = 2,
        /// <summary>
        /// An error message
        /// </summary>
        ErrorInRpc = 3,
        /// <summary>
        /// Tells the other end that the caller of a request has stopped waiting for it (<see cref="RpcBufferOptions.RemoteCancel"/>)
        /// </summary>
        Cancel = 4,
    }

    /// <summary>
    /// The V1 protocol header
    /// </summary>
    [Obsolete("RpcBuffer does not use this header since SharedMemory 2.4.0. It will be removed in 3.0.")]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public struct RpcProtocolHeaderV1
    {
        /// <summary>
        /// Message Type
        /// </summary>
        public MessageType MsgType;
        /// <summary>
        /// Message Id
        /// </summary>
        public ulong MsgId;
        /// <summary>
        /// Total message size
        /// </summary>
        public int PayloadSize;
        /// <summary>
        /// The current packet number
        /// </summary>
        public ushort CurrentPacket;
        /// <summary>
        /// The total number of packets in the message
        /// </summary>
        public ushort TotalPackets;
        /// <summary>
        /// If a response, the Id of the remote message this is a response to
        /// </summary>
        public ulong ResponseId;
    }

    // The header at the start of every RpcBuffer packet, followed by PacketLength bytes of the message's payload from byte
    // HeaderLength. Every byte belongs to a field, so none is left undefined. A field added later goes after byte 32, with
    // HeaderLength raised to cover it, and a reader that does not know it skips it; a meaning that a reader must not miss is a
    // flag, or a message type of its own.
    [StructLayout(LayoutKind.Explicit, Size = Size)]
    internal struct RpcPacketHeader
    {
        internal const int Size = 32; // and the HeaderLength this version writes, but for a packet with hints

        // The flags this version knows, both only on an error. Any other bit, or one of these on a request or a response, is
        // not understood.
        // NotUnderstood: the end that sent the error did not understand the message it answers, of a type that end does not
        // know, or a request or a cancel with a flag
        internal const ushort NotUnderstood = 1;
        // ErrorDetail: the error's payload is the text of the exception its sender's handler threw, in UTF-8. A reader that
        // does not know the flag fails the request without reading the payload, so the text never goes without it
        internal const ushort ErrorDetail = 2;

        // The four bytes after the header, when HeaderLength is 36 or more: hints, bits that a reader may ignore, as one
        // that does not know them does. A packet with no hint leaves them out
        internal const int HintsOffset = Size;
        internal const int SizeWithHints = Size + 4;

        // The one hint this version knows, on a request: its sender wants no reply. A reader that does not know it answers as
        // it answers any request
        internal const int NoReply = 1;

        [FieldOffset(0)] public byte HeaderLength; // bytes from the start of the packet to its payload
        [FieldOffset(1)] public MessageType MsgType;
        [FieldOffset(2)] public ushort Flags; // bits a reader must understand
        [FieldOffset(4)] public int PayloadSize; // the whole message's payload, the same in each of its packets
        [FieldOffset(8)] public ulong MsgId;
        [FieldOffset(16)] public ulong ResponseId; // the MsgId of the request that a response or an error answers, or a cancel is for
        [FieldOffset(24)] public int PayloadOffset; // where this packet's bytes go in the message's payload
        [FieldOffset(28)] public int PacketLength; // this packet's payload bytes: the ring does not tell its reader how much was written
    }

    /// <summary>
    /// Represents a request to be sent on the channel
    /// </summary>
    [Obsolete("RpcBuffer's own record of a message. Use RpcStatistics.PendingRequests and RpcBufferOptions.MessageSent. It will be removed in 3.0.")]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public class RpcRequest
    {
        internal RpcRequest() : this(true) { }

        internal RpcRequest(bool continuesOnThreadPool)
        {
            ContinuesOnThreadPool = continuesOnThreadPool;
#if NET46_OR_GREATER || NETSTANDARD || NETCOREAPP
            ResponseReady = continuesOnThreadPool
                ? new TaskCompletionSource<RpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously)
                : new TaskCompletionSource<RpcResponse>();
#else
            ResponseReady = new TaskCompletionSource<RpcResponse>();
#endif
        }

        /// <summary>
        /// The message Id
        /// </summary>
        public ulong MsgId { get; set; }
        /// <summary>
        /// The message type
        /// </summary>
        public MessageType MsgType { get; set; }
        /// <summary>
        /// The message payload (if any)
        /// </summary>
        public byte[] Data { get; set; }
        /// <summary>
        /// A wait event that is signaled when a response is ready
        /// </summary>
        public TaskCompletionSource<RpcResponse> ResponseReady { get; }
        /// <summary>
        /// Was the request successful
        /// </summary>
        public bool IsSuccess { get; internal set; }
        /// <summary>
        /// When the request was created
        /// </summary>
        public DateTime Created { get { return created.ToLocalTime(); } }
        readonly DateTime created = DateTime.UtcNow; // turned into local time when read, rather than for every request
        /// <summary>
        /// The bytes of the message received so far
        /// </summary>
        internal int BytesReceived { get; set; }
        /// <summary>
        /// The size of the whole message, as its first packet gave it. <see cref="Data"/> grows towards it as packets arrive
        /// </summary>
        internal int PayloadSize { get; set; }
        /// <summary>
        /// Whether the sender of this incoming request wants no reply to it, as its first packet said
        /// </summary>
        internal bool NoReply { get; set; }
        /// <summary>
        /// The token source of this incoming request's handler, if the handler takes a token
        /// </summary>
        internal RpcBuffer.HandlerCancellation Cancellation { get; set; }
        /// <summary>
        /// Whether code awaiting the response must run on the thread pool, rather than on the read thread that completes it
        /// </summary>
        internal bool ContinuesOnThreadPool { get; }
    }

    /// <summary>
    /// Why a call ended as it did.
    /// </summary>
    public enum RpcResponseStatus
    {
        /// <summary>
        /// The other end's handler ran and its response arrived.
        /// </summary>
        Ok = 0,
        /// <summary>
        /// The call failed and no reason was recorded: the reply arrived damaged, or the response was made with
        /// <see cref="RpcResponse"/>'s public constructor.
        /// </summary>
        Failed = 1,
        /// <summary>
        /// The other end's handler threw. <see cref="RpcResponse.ErrorMessage"/> holds its text when that end sends error
        /// detail (<see cref="RpcBufferOptions.ErrorDetail"/>).
        /// </summary>
        RemoteError = 2,
        /// <summary>
        /// The other end did not understand the message, which a later version of SharedMemory can send.
        /// </summary>
        NotUnderstood = 3,
        /// <summary>
        /// The request could not be sent, or no response came, within the call's timeout.
        /// </summary>
        TimedOut = 4,
        /// <summary>
        /// The call's cancellation token was cancelled.
        /// </summary>
        Cancelled = 5,
        /// <summary>
        /// The request was sent with a timeout of 0, so the call did not wait for its response.
        /// </summary>
        NotAwaited = 6,
        /// <summary>
        /// This RpcBuffer was disposed while the call waited, or the channel was already closed when the request was to be sent.
        /// </summary>
        Closed = 7,
    }

    /// <summary>
    /// Represents the result of a remote request.
    /// </summary>
    public class RpcResponse
    {
        /// <summary>
        /// Constructs an RpcResponse, whose <see cref="Status"/> is <see cref="RpcResponseStatus.Ok"/> if
        /// <paramref name="success"/> is true and <see cref="RpcResponseStatus.Failed"/> otherwise
        /// </summary>
        /// <param name="success">was it a success</param>
        /// <param name="data">the message data (if any)</param>
        public RpcResponse(bool success, byte[] data)
        {
            this.Success = success;
            this.Data = data;
            this.Status = success ? RpcResponseStatus.Ok : RpcResponseStatus.Failed;
        }

        internal RpcResponse(RpcResponseStatus status, byte[] data, string errorMessage = null)
        {
            this.Success = status == RpcResponseStatus.Ok;
            this.Data = data;
            this.Status = status;
            this.ErrorMessage = errorMessage;
        }

        /// <summary>
        /// If the request was successful
        /// </summary>
        public bool Success { get; }

        /// <summary>
        /// Why the call ended as it did. <see cref="RpcResponseStatus.Ok"/> exactly when <see cref="Success"/> is true.
        /// </summary>
        public RpcResponseStatus Status { get; }

        /// <summary>
        /// The text of the exception the other end's handler threw, when that end sends error detail
        /// (<see cref="RpcBufferOptions.ErrorDetail"/>); otherwise null.
        /// </summary>
        public string ErrorMessage { get; }

        /// <summary>
        /// The returned result (if applicable)
        /// </summary>
        public byte[] Data { get; }
    }

    /// <summary>
    /// Represents the channel statistics of an <see cref="RpcBuffer"/> instance
    /// </summary>
    public class RpcStatistics
    {
        /// <summary>
        /// The protocol overhead per packet, in bytes. The packets of a message sent by <see cref="RpcBuffer.Post"/> carry four
        /// bytes more.
        /// </summary>
        public int ProtocolOverheadPerPacket { get; internal set; }

        /// <summary>
        /// Bytes read from channel (excluding protocol overhead)
        /// </summary>
        public ulong BytesRead { get { return (ulong)Interlocked.Read(ref bytesRead); } }
        /// <summary>
        /// Number of packets read from channel
        /// </summary>
        public ulong PacketsRead { get { return (ulong)Interlocked.Read(ref packetsRead); } }
        /// <summary>
        /// The largest packet read from channel (excluding protocol overhead)
        /// </summary>
        public int ReadingMaxPacketSize { get; private set; }
        /// <summary>
        /// The size of last packet read from channel (excluding protocol overhead)
        /// </summary>
        public int ReadingLastPacketSize { get; private set; } = -1;
        /// <summary>
        /// The size of last message read from channel (excluding protocol overhead)
        /// </summary>
        public int ReadingLastMessageSize { get; private set; } = -1;

        /// <summary>
        /// The total number of messages received: requests, responses, errors and cancels
        /// </summary>
        public ulong MessagesReceived { get { return RequestsReceived + ResponsesReceived + ErrorsReceived + CancelsReceived; } }

        /// <summary>
        /// The number of request messages received
        /// </summary>
        public ulong RequestsReceived { get { return (ulong)Interlocked.Read(ref requestsReceived); } }

        /// <summary>
        /// The number of response messages received
        /// </summary>
        public ulong ResponsesReceived { get { return (ulong)Interlocked.Read(ref responsesReceived); } }

        /// <summary>
        /// The number of error message received
        /// </summary>
        public ulong ErrorsReceived { get { return (ulong)Interlocked.Read(ref errorsReceived); } }

        /// <summary>
        /// The number of requests received that asked for no reply, sent by <see cref="RpcBuffer.Post"/> at the other end. Each is also
        /// counted in <see cref="RequestsReceived"/>.
        /// </summary>
        public ulong PostsReceived { get { return (ulong)Interlocked.Read(ref postsReceived); } }

        /// <summary>
        /// The number of cancels received: calls of the other end's that stopped waiting (<see cref="RpcBufferOptions.RemoteCancel"/>)
        /// </summary>
        public ulong CancelsReceived { get { return (ulong)Interlocked.Read(ref cancelsReceived); } }

        /// <summary>
        /// The number of bytes written to channel (excluding protocol overhead)
        /// </summary>
        public ulong BytesWritten { get { return (ulong)Interlocked.Read(ref bytesWritten); } }
        /// <summary>
        /// The number of packets written to channel
        /// </summary>
        public ulong PacketsWritten { get { return (ulong)Interlocked.Read(ref packetsWritten); } }
        /// <summary>
        /// The largest packet written to channel (excluding protocol overhead)
        /// </summary>
        public int WritingMaxPacketSize { get; private set; }

        /// <summary>
        /// The size of last packet written to channel (excluding protocol overhead)
        /// </summary>
        public int WritingLastPacketSize { get; private set; } = -1;

        /// <summary>
        /// The size of last message written to channel (excluding protocol overhead)
        /// </summary>
        public int WritingLastMessageSize { get; private set; } = -1;

        /// <summary>
        /// Number of response messages received that were discarded (provided a non-existent message Id)
        /// </summary>
        public ulong DiscardedResponses { get { return (ulong)Interlocked.Read(ref discardedResponses); } }
        /// <summary>
        /// The response message Id that was last discarded
        /// </summary>
        public ulong LastDiscardedResponseId { get { return unchecked((ulong)Interlocked.Read(ref lastDiscardedResponseId)); } }

        /// <summary>
        /// The number of replies received to messages that need none: those sent by <see cref="RpcBuffer.Post"/>, and cancels. An
        /// other end running SharedMemory 2.4.0 sends one for each. They are dropped, and not counted in
        /// <see cref="DiscardedResponses"/>.
        /// </summary>
        public ulong IgnoredReplies { get { return (ulong)Interlocked.Read(ref ignoredReplies); } }

        /// <summary>
        /// The total number of messages sent: requests, responses, errors and cancels
        /// </summary>
        public ulong MessagesSent { get { return RequestsSent + ResponsesSent + ErrorsSent + CancelsSent; } }

        /// <summary>
        /// The number of request messages sent
        /// </summary>
        public ulong RequestsSent { get { return (ulong)Interlocked.Read(ref requestsSent); } }

        /// <summary>
        /// The number of response messages sent
        /// </summary>
        public ulong ResponsesSent { get { return (ulong)Interlocked.Read(ref responsesSent); } }

        /// <summary>
        /// The number of error messages sent
        /// </summary>
        public ulong ErrorsSent { get { return (ulong)Interlocked.Read(ref errorsSent); } }

        /// <summary>
        /// The number of messages sent by <see cref="RpcBuffer.Post"/>. Each is also counted in <see cref="RequestsSent"/>.
        /// </summary>
        public ulong PostsSent { get { return (ulong)Interlocked.Read(ref postsSent); } }

        /// <summary>
        /// The number of cancels sent: calls of this end's that stopped waiting, when <see cref="RpcBufferOptions.RemoteCancel"/> is set
        /// </summary>
        public ulong CancelsSent { get { return (ulong)Interlocked.Read(ref cancelsSent); } }

        /// <summary>
        /// Number of timeouts
        /// </summary>
        public ulong Timeouts { get { return (ulong)Interlocked.Read(ref timeouts); } }
        /// <summary>
        /// DateTime of last timeout
        /// </summary>
        public DateTime LastTimeout { get { return DateTime.FromBinary(Interlocked.Read(ref lastTimeout)); } }
        DateTime StartWaitWriteTimestamp { get; set; }
        DateTime EndWaitWriteTimestamp { get; set; }
        /// <summary>
        /// Maximum Ticks waited for available write slot
        /// </summary>
        public long MaxWaitWriteTicks { get { return Interlocked.Read(ref maxWaitWriteTicks); } }
        DateTime StartWaitReadTimestamp { get; set; }
        DateTime EndWaitReadTimestamp { get; set; }
        /// <summary>
        /// Maximum Ticks waiting for read slot (cannot exceed 1sec)
        /// </summary>
        public long MaxWaitReadTicks { get { return Interlocked.Read(ref maxWaitReadTicks); } }

        // The instance whose tables the four counts below read; null for an RpcStatistics that a program made itself. Weak, so
        // that a program that keeps the statistics does not keep the RpcBuffer and its handler too. One that has been collected
        // was disposed and has no handler running, so its counts are all 0
        internal WeakReference<RpcBuffer> rpcBufferReference;

        RpcBuffer Instance
        {
            get
            {
                RpcBuffer rpcBuffer = null;
                rpcBufferReference?.TryGetTarget(out rpcBuffer);
                return rpcBuffer;
            }
        }

        /// <summary>
        /// The number of this end's requests that are being sent or are waiting for a response, now
        /// </summary>
        public int PendingRequests { get { return Instance?.PendingRequestCount ?? 0; } }

        /// <summary>
        /// The number of requests this end is receiving that are still missing packets, now. 0 once the RpcBuffer is disposed.
        /// </summary>
        public int PartialRequests { get { return Instance?.PartialRequestCount ?? 0; } }

        /// <summary>
        /// The number of requests this end has received that are waiting for their handler to start, now. Always 0 unless
        /// <see cref="RpcBufferOptions.Dispatch"/> is <see cref="RpcDispatch.Ordered"/>.
        /// </summary>
        public int QueuedRequests { get { var rpcBuffer = Instance; return rpcBuffer == null ? 0 : Volatile.Read(ref rpcBuffer.queuedRequests); } }

        /// <summary>
        /// The number of handlers running now. One that was running when its RpcBuffer was disposed counts until it returns.
        /// </summary>
        public int RunningHandlers { get { var rpcBuffer = Instance; return rpcBuffer == null ? 0 : Volatile.Read(ref rpcBuffer.runningHandlers); } }

        // Messages are sent, and time out, on several threads at once, so the 64-bit values change only through Interlocked
        long bytesRead, packetsRead, requestsReceived, responsesReceived, errorsReceived;
        long bytesWritten, packetsWritten, discardedResponses, lastDiscardedResponseId;
        long requestsSent, responsesSent, errorsSent, timeouts, lastTimeout;
        long postsSent, postsReceived, cancelsSent, cancelsReceived, ignoredReplies;
        long maxWaitWriteTicks = -1, maxWaitReadTicks = -1;

        // The wait timings keep only differences, so they read UtcNow, which skips Now's time zone lookup
        internal void StartWaitRead()
        {
            StartWaitReadTimestamp = DateTime.UtcNow;
        }

        internal void ReadPacket(int bytes)
        {
            EndWaitReadTimestamp = DateTime.UtcNow;

            var ticks = EndWaitReadTimestamp.Ticks - StartWaitReadTimestamp.Ticks;
            if (ticks > maxWaitReadTicks) // only the read thread sets it
            {
                Interlocked.Exchange(ref maxWaitReadTicks, ticks);
            }

            Interlocked.Increment(ref packetsRead);
            Interlocked.Add(ref bytesRead, bytes);
            ReadingLastPacketSize = bytes;
            if (bytes > ReadingMaxPacketSize)
            {
                ReadingMaxPacketSize = bytes;
            }
        }

        internal void StartWaitWrite()
        {
            StartWaitWriteTimestamp = DateTime.UtcNow;
        }

        internal void WritePacket(int bytes)
        {
            EndWaitWriteTimestamp = DateTime.UtcNow;

            var ticks = EndWaitWriteTimestamp.Ticks - StartWaitWriteTimestamp.Ticks;
            if (ticks > maxWaitWriteTicks) // set only under the send lock
            {
                Interlocked.Exchange(ref maxWaitWriteTicks, ticks);
            }

            Interlocked.Increment(ref packetsWritten);
            Interlocked.Add(ref bytesWritten, bytes);
            WritingLastPacketSize = bytes;
            if (bytes > WritingMaxPacketSize)
            {
                WritingMaxPacketSize = bytes;
            }
        }

        internal void MessageReceived(MessageType msgType, int size)
        {
            ReadingLastMessageSize = size;
            switch (msgType)
            {
                case MessageType.RpcRequest:
                    Interlocked.Increment(ref requestsReceived);
                    break;
                case MessageType.RpcResponse:
                    Interlocked.Increment(ref responsesReceived);
                    break;
                case MessageType.ErrorInRpc:
                    Interlocked.Increment(ref errorsReceived);
                    break;
                case MessageType.Cancel:
                    Interlocked.Increment(ref cancelsReceived);
                    break;
            }
        }

        internal void MessageSent(MessageType msgType, int size)
        {
            WritingLastMessageSize = size;
            switch (msgType)
            {
                case MessageType.RpcRequest:
                    Interlocked.Increment(ref requestsSent);
                    break;
                case MessageType.RpcResponse:
                    Interlocked.Increment(ref responsesSent);
                    break;
                case MessageType.ErrorInRpc:
                    Interlocked.Increment(ref errorsSent);
                    break;
                case MessageType.Cancel:
                    Interlocked.Increment(ref cancelsSent);
                    break;
            }
        }

        internal void Timeout()
        {
            Interlocked.Increment(ref timeouts);
            Interlocked.Exchange(ref lastTimeout, DateTime.Now.ToBinary());
        }

        internal void PostSent()
        {
            Interlocked.Increment(ref postsSent);
        }

        internal void PostReceived()
        {
            Interlocked.Increment(ref postsReceived);
        }

        internal void IgnoreReply()
        {
            Interlocked.Increment(ref ignoredReplies);
        }

        internal void DiscardResponse(ulong msgId)
        {
            Interlocked.Increment(ref discardedResponses);
            Interlocked.Exchange(ref lastDiscardedResponseId, unchecked((long)msgId));
        }

        /// <summary>
        /// Reset all statistics, but for <see cref="ProtocolOverheadPerPacket"/>, which does not change, and
        /// <see cref="PendingRequests"/>, <see cref="PartialRequests"/>, <see cref="QueuedRequests"/> and
        /// <see cref="RunningHandlers"/>, which count what is under way now
        /// </summary>
        public void Reset()
        {
            Interlocked.Exchange(ref timeouts, 0);
            Interlocked.Exchange(ref lastTimeout, DateTime.MinValue.ToBinary());
            Interlocked.Exchange(ref packetsRead, 0);
            Interlocked.Exchange(ref bytesRead, 0);
            Interlocked.Exchange(ref maxWaitReadTicks, -1);
            ReadingMaxPacketSize = 0;
            ReadingLastMessageSize = -1;
            ReadingLastPacketSize = -1;
            Interlocked.Exchange(ref requestsReceived, 0);
            Interlocked.Exchange(ref responsesReceived, 0);
            Interlocked.Exchange(ref errorsReceived, 0);
            Interlocked.Exchange(ref packetsWritten, 0);
            Interlocked.Exchange(ref bytesWritten, 0);
            Interlocked.Exchange(ref maxWaitWriteTicks, -1);
            WritingMaxPacketSize = 0;
            WritingLastMessageSize = -1;
            WritingLastPacketSize = -1;
            Interlocked.Exchange(ref requestsSent, 0);
            Interlocked.Exchange(ref responsesSent, 0);
            Interlocked.Exchange(ref errorsSent, 0);
            Interlocked.Exchange(ref discardedResponses, 0);
            Interlocked.Exchange(ref lastDiscardedResponseId, 0);
            Interlocked.Exchange(ref postsSent, 0);
            Interlocked.Exchange(ref postsReceived, 0);
            Interlocked.Exchange(ref cancelsSent, 0);
            Interlocked.Exchange(ref cancelsReceived, 0);
            Interlocked.Exchange(ref ignoredReplies, 0);
        }
    }

    /// <summary>
    /// A simple RPC channel with two ends: the owner, which creates it, and the opener, which joins it
    /// </summary>
    /// <remarks>
    /// <para>A third instance on a channel joins as a second opener, and the two openers compete for each packet the owner sends:
    /// a request from the owner that fits in one packet is answered by one opener or the other, but any other call on the channel
    /// can fail.</para>
    /// <para>On Linux and macOS the two ends of a channel meet only when both give the same <see cref="RpcBufferOptions.UnixDirectory"/>,
    /// or both give none.</para>
    /// </remarks>
    public class RpcBuffer : IDisposable
    {
        // The objects an RpcBuffer finds its other end by. Changing any of them stops this version pairing with the one before it.
        const string ElectionMutexSuffix = "SharedMemory_OwnerMutex";
        const string OwnerReadsSuffix = "_Owner_SharedMemory_MMF";
        const string OwnerWritesSuffix = "_Opener_SharedMemory_MMF";
        // The name 2.3 and earlier elect with. On Windows the owner holds it, so that an older RpcBuffer fails instead of joining.
        const string PreviousElectionMutexSuffix = "SharedMemory_MasterMutex";

        private Mutex electionMutex;
        private Mutex previousElectionMutex;
#if NET10_0_OR_GREATER
        // On Linux and macOS the owner holds the channel's election file instead of a mutex
        private IDisposable electionFile;
#endif
        private long _disposed = 0;

        /// <summary>
        /// Whether the RpcBuffer has been disposed
        /// </summary>
        protected bool Disposed
        {
            get
            {
                return Interlocked.Read(ref _disposed) != 0;
            }
        }

        /// <summary>
        /// Whether <see cref="Dispose()"/> has closed the buffers. It usually has by the time it returns. If the thread that reads the
        /// buffer, or a send under way, has not let go of them within about 1 s, they close in the background once they are free,
        /// and this turns true then.
        /// </summary>
        public bool DisposeFinished
        {
            get
            {
                return Interlocked.Read(ref _disposed) == 2;
            }
        }

        /// <summary>
        /// Whether this instance was first on the channel: it created both buffers and set their capacity and node count.
        /// False when it opened the buffers another instance created, and took their capacity and node count.
        /// </summary>
        /// <remarks>Set by the constructor, and still readable after <see cref="Dispose()"/>.</remarks>
        public bool IsChannelOwner
        {
            get
            {
                return instanceType == InstanceType.Owner;
            }
        }

        private readonly InstanceType instanceType;
        private readonly int protocolLength;
        private readonly int bufferCapacity;
        private readonly int bufferNodeCount;
        private readonly int msgBufferLength; // The amount of room left in a node of the write buffer after protocol header
        private readonly bool sendMessageOverridden;
        private readonly RpcErrorDetail errorDetail; // what this end tells the other when its handler throws
        private readonly Action<RpcMessageInfo> messageSent; // the program's, called for each message sent; null if it gave none

        // The send loop's packet, which writePacket writes into a node of the write buffer: its header, which says where its
        // bytes are in the message, its hints, which go in only if the header has room for them, and the message. Only the holder of the send lock sets or reads them, and writePacket runs
        // only inside the ring's Write, under that lock
        private readonly Func<IntPtr, int> writePacket;
        private RpcPacketHeader sendHeader;
        private int sendHints;
        private byte[] sendPayload;

        /// <summary>
        /// The buffer used to send messages to remote channel endpoint
        /// </summary>
        protected CircularBuffer WriteBuffer { get; private set; }
        /// <summary>
        /// The buffer used to receive message from the remote channel endpoint
        /// </summary>
        protected CircularBuffer ReadBuffer { get; private set; }

        /// <summary>
        /// Channel endpoint statistics
        /// </summary>
        public RpcStatistics Statistics { get; private set; }

        const int defaultTimeoutMs = 30000;
        const int disposeWaitMs = 1000; // how long Dispose waits for the read thread and for a send under way
        const int readWaitMs = 100; // the read thread looks for Dispose this often
        const int roomWaitSliceMs = 50; // a send waiting for room looks for Dispose this often
        const int firstAllocationLimit = 1 << 20; // the most a message's first packet allocates, whatever size it claims
        object lock_sendQ = new object();
        readonly ManualResetEventSlim readStopped = new ManualResetEventSlim();
        int buffersInUse; // calls in ThrowIfDisposedOrShutdown, which look at the buffers outside the send lock

        /// <summary>
        /// Outgoing requests waiting for responses
        /// </summary>
        [Obsolete("Use Statistics.PendingRequests. It will be removed in 3.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        protected ConcurrentDictionary<ulong, RpcRequest> Requests { get; } = new ConcurrentDictionary<ulong, RpcRequest>();
        /// <summary>
        /// Incoming requests waiting for more packets
        /// </summary>
        [Obsolete("Use Statistics.PartialRequests. It will be removed in 3.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        protected ConcurrentDictionary<ulong, RpcRequest> IncomingRequests { get; } = new ConcurrentDictionary<ulong, RpcRequest>();

#pragma warning disable CS0618 // RpcRequest and the members that take it are obsolete for callers, and still RpcBuffer's own
        // For Statistics. A message cut off by Dispose stays in its table, and none of its packets can come any more
        internal int PendingRequestCount { get { return Requests.Count; } }
        internal int PartialRequestCount { get { return Disposed ? 0 : IncomingRequests.Count; } }
#pragma warning restore CS0618

        Action<ulong, byte[]> RemoteCallHandler = null;
        Func<ulong, byte[], Task> AsyncRemoteCallHandler = null;
        Func<ulong, byte[], byte[]> RemoteCallHandlerWithResult = null;
        Func<ulong, byte[], Task<byte[]>> AsyncRemoteCallHandlerWithResult = null;

        // The same four, of handlers that take a cancellation token
        Action<ulong, byte[], CancellationToken> cancellableHandler = null;
        Func<ulong, byte[], CancellationToken, Task> asyncCancellableHandler = null;
        Func<ulong, byte[], CancellationToken, byte[]> cancellableHandlerWithResult = null;
        Func<ulong, byte[], CancellationToken, Task<byte[]>> asyncCancellableHandlerWithResult = null;

        // The token source of each request that is being handled or is queued for its handler, by the request's id, which is what
        // a cancel names. It is its own lock, empty once this instance is disposed, and null unless the handler takes a token, so
        // that other handlers cost no source. A source is not disposed: a handler may keep its token, and the one thing that a
        // source with no timer can hold, the event behind a WaitHandle that the handler asked for, has a finaliser
        readonly Dictionary<ulong, HandlerCancellation> handlerCancellations;
        internal int? CancellableHandlers // for the tests
        {
            get
            {
                if (handlerCancellations == null)
                {
                    return null;
                }
                lock (handlerCancellations)
                {
                    return handlerCancellations.Count;
                }
            }
        }

        internal sealed class HandlerCancellation : CancellationTokenSource
        {
            // How many unfinished requests it is for: more than one only if the sender used an id again, as a subclass that sends
            // a request twice does. They share it, since a cancel for the id is for them all. Used under the table's lock
            public int Requests;

            // Cancelled once the request's caller has stopped waiting, so that it needs no handler and no reply. The read thread
            // cancels it, before the thread pool cancels the handler's token, and a reply that waits for room ends its wait on it.
            // No program code sees it, so nothing runs inside its Cancel. With no timer it holds nothing to dispose of
            public readonly CancellationTokenSource CallerGone = new CancellationTokenSource();
        }

        // The ids of this end's requests whose callers have stopped waiting and whose cancels are still to be sent, in order, and
        // whether a thread-pool thread is sending them. The queue is its own lock, and null unless RemoteCancel is set
        readonly Queue<ulong> cancelsToSend;
        bool sendingCancels;

#pragma warning disable CS0618 // RpcRequest and the members that take it are obsolete for callers, and still RpcBuffer's own
        // Ordered dispatch: the complete requests waiting for their handler, in the order they arrived, the method that runs
        // them, and whether it is under way. The queue and the method are null with concurrent dispatch. The queue is its own
        // lock: the read thread adds to it, the pump takes from it, and Dispose empties it
        readonly Queue<RpcRequest> handlerQueue;
#pragma warning restore CS0618
        readonly Func<Task> pumpHandlers;
        bool handlerPumpRunning;
        internal int queuedRequests; // the queue's length, for a reader that does not take the lock
        internal int runningHandlers; // handlers that have started and not yet returned, with either dispatch

        /// <summary>
        /// For the tests alone: a constructor calls it with its instance once the instance has started reading the channel. Null outside the tests.
        /// </summary>
        internal static Action<RpcBuffer> ReadStarted;

        /// <summary>
        /// Construct a new RpcBuffer
        /// </summary>
        /// <param name="name">The channel name. This is the name the owner and the opener share. Each channel must have a unique value.</param>
        /// <param name="remoteCallHandler">Action to handle requests with no response.</param>
        /// <param name="bufferCapacity">Owner only: Maximum buffer capacity. Messages will be split into packets that fit this capacity (including a packet header of 32 bytes). The opener will use the same size as defined by the owner</param>
        /// <param name="protocolVersion">Ignored: every value of <see cref="RpcProtocol"/> runs the one protocol. Each packet carries a 32-byte header, and those of a <see cref="Post"/> 4 bytes more.</param>
        /// <param name="bufferNodeCount">Owner only: The number of nodes in the underlying circular buffers, each with a size of <paramref name="bufferCapacity"/></param>
        /// <remarks>The first instance on a channel is its owner and creates the two circular buffers, one after the other; the second
        /// is its opener and opens them. An opener waits up to about 1 s for each buffer its owner has created but not finished, and
        /// fails if its owner has not created a buffer yet.</remarks>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferCapacity"/> is less than 256 bytes or more than 1 MB, or
        /// <paramref name="protocolVersion"/> is not a value of <see cref="RpcProtocol"/>.</exception>
        /// <exception cref="System.IO.FileNotFoundException">This instance is the opener, and its owner has not created a buffer yet.</exception>
        /// <exception cref="InvalidOperationException">This instance is the opener, and its owner had not finished creating a buffer
        /// after about 1 s. Or, on Windows, an RpcBuffer from SharedMemory 2.3 or earlier holds the channel, which this version
        /// cannot share.</exception>
        /// <exception cref="System.IO.IOException">This instance is the owner, and a buffer of the channel's name still exists, held
        /// open by an earlier opener.</exception>
        public RpcBuffer(string name, Action<ulong, byte[]> remoteCallHandler, int bufferCapacity = 50000, RpcProtocol protocolVersion = RpcProtocol.V2, int bufferNodeCount = 10) :
            this(name, unixFolder: null, bufferCapacity, protocolVersion, bufferNodeCount, RpcDispatch.Concurrent, RpcErrorDetail.None, handlerTakesToken: false, remoteCancel: false, messageSent: null, remoteCallHandler: remoteCallHandler)
        {
        }

        /// <summary>
        /// Construct a new RpcBuffer
        /// </summary>
        /// <param name="name">The unique channel name. This is the name the owner and the opener share. Each channel must have a unique value.</param>
        /// <param name="asyncRemoteCallHandler">Asynchronous action to handle requests with no response.</param>
        /// <param name="bufferCapacity">Owner only: Maximum buffer capacity. Messages will be split into packets that fit this capacity (including a packet header of 32 bytes). The opener will use the same size as defined by the owner</param>
        /// <param name="protocolVersion">Ignored: every value of <see cref="RpcProtocol"/> runs the one protocol. Each packet carries a 32-byte header, and those of a <see cref="Post"/> 4 bytes more.</param>
        /// <param name="bufferNodeCount">Owner only: The number of nodes in the underlying circular buffers, each with a size of <paramref name="bufferCapacity"/></param>
        /// <remarks>The first instance on a channel is its owner and creates the two circular buffers, one after the other; the second
        /// is its opener and opens them. An opener waits up to about 1 s for each buffer its owner has created but not finished, and
        /// fails if its owner has not created a buffer yet.</remarks>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferCapacity"/> is less than 256 bytes or more than 1 MB, or
        /// <paramref name="protocolVersion"/> is not a value of <see cref="RpcProtocol"/>.</exception>
        /// <exception cref="System.IO.FileNotFoundException">This instance is the opener, and its owner has not created a buffer yet.</exception>
        /// <exception cref="InvalidOperationException">This instance is the opener, and its owner had not finished creating a buffer
        /// after about 1 s. Or, on Windows, an RpcBuffer from SharedMemory 2.3 or earlier holds the channel, which this version
        /// cannot share.</exception>
        /// <exception cref="System.IO.IOException">This instance is the owner, and a buffer of the channel's name still exists, held
        /// open by an earlier opener.</exception>
        public RpcBuffer(string name, Func<ulong, byte[], Task> asyncRemoteCallHandler, int bufferCapacity = 50000, RpcProtocol protocolVersion = RpcProtocol.V2, int bufferNodeCount = 10) :
            this(name, unixFolder: null, bufferCapacity, protocolVersion, bufferNodeCount, RpcDispatch.Concurrent, RpcErrorDetail.None, handlerTakesToken: false, remoteCancel: false, messageSent: null, asyncRemoteCallHandler: asyncRemoteCallHandler)
        {
        }

        /// <summary>
        /// Construct a new RpcBuffer
        /// </summary>
        /// <param name="name">The unique channel name. This is the name the owner and the opener share. Each channel must have a unique value.</param>
        /// <param name="remoteCallHandlerWithResult">Function to handle requests with a response.</param>
        /// <param name="bufferCapacity">Owner only: Maximum buffer capacity. Messages will be split into packets that fit this capacity (including a packet header of 32 bytes). The opener will use the same size as defined by the owner</param>
        /// <param name="protocolVersion">Ignored: every value of <see cref="RpcProtocol"/> runs the one protocol. Each packet carries a 32-byte header, and those of a <see cref="Post"/> 4 bytes more.</param>
        /// <param name="bufferNodeCount">Owner only: The number of nodes in the underlying circular buffers, each with a size of <paramref name="bufferCapacity"/></param>
        /// <remarks>The first instance on a channel is its owner and creates the two circular buffers, one after the other; the second
        /// is its opener and opens them. An opener waits up to about 1 s for each buffer its owner has created but not finished, and
        /// fails if its owner has not created a buffer yet.</remarks>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferCapacity"/> is less than 256 bytes or more than 1 MB, or
        /// <paramref name="protocolVersion"/> is not a value of <see cref="RpcProtocol"/>.</exception>
        /// <exception cref="System.IO.FileNotFoundException">This instance is the opener, and its owner has not created a buffer yet.</exception>
        /// <exception cref="InvalidOperationException">This instance is the opener, and its owner had not finished creating a buffer
        /// after about 1 s. Or, on Windows, an RpcBuffer from SharedMemory 2.3 or earlier holds the channel, which this version
        /// cannot share.</exception>
        /// <exception cref="System.IO.IOException">This instance is the owner, and a buffer of the channel's name still exists, held
        /// open by an earlier opener.</exception>
        public RpcBuffer(string name, Func<ulong, byte[], byte[]> remoteCallHandlerWithResult, int bufferCapacity = 50000, RpcProtocol protocolVersion = RpcProtocol.V2, int bufferNodeCount = 10) :
            this(name, unixFolder: null, bufferCapacity, protocolVersion, bufferNodeCount, RpcDispatch.Concurrent, RpcErrorDetail.None, handlerTakesToken: false, remoteCancel: false, messageSent: null, remoteCallHandlerWithResult: remoteCallHandlerWithResult)
        {
        }

        /// <summary>
        /// Construct a new RpcBuffer
        /// </summary>
        /// <param name="name">The unique channel name. This is the name the owner and the opener share. Each channel must have a unique value.</param>
        /// <param name="asyncRemoteCallHandlerWithResult">Function to asynchronously handle requests with a response.</param>
        /// <param name="bufferCapacity">Owner only: Maximum buffer capacity. Messages will be split into packets that fit this capacity (including a packet header of 32 bytes). The opener will use the same size as defined by the owner</param>
        /// <param name="protocolVersion">Ignored: every value of <see cref="RpcProtocol"/> runs the one protocol. Each packet carries a 32-byte header, and those of a <see cref="Post"/> 4 bytes more.</param>
        /// <param name="bufferNodeCount">Owner only: The number of nodes in the underlying circular buffers, each with a size of <paramref name="bufferCapacity"/></param>
        /// <remarks>The first instance on a channel is its owner and creates the two circular buffers, one after the other; the second
        /// is its opener and opens them. An opener waits up to about 1 s for each buffer its owner has created but not finished, and
        /// fails if its owner has not created a buffer yet.</remarks>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferCapacity"/> is less than 256 bytes or more than 1 MB, or
        /// <paramref name="protocolVersion"/> is not a value of <see cref="RpcProtocol"/>.</exception>
        /// <exception cref="System.IO.FileNotFoundException">This instance is the opener, and its owner has not created a buffer yet.</exception>
        /// <exception cref="InvalidOperationException">This instance is the opener, and its owner had not finished creating a buffer
        /// after about 1 s. Or, on Windows, an RpcBuffer from SharedMemory 2.3 or earlier holds the channel, which this version
        /// cannot share.</exception>
        /// <exception cref="System.IO.IOException">This instance is the owner, and a buffer of the channel's name still exists, held
        /// open by an earlier opener.</exception>
        public RpcBuffer(string name, Func<ulong, byte[], Task<byte[]>> asyncRemoteCallHandlerWithResult, int bufferCapacity = 50000, RpcProtocol protocolVersion = RpcProtocol.V2, int bufferNodeCount = 10) :
            this(name, unixFolder: null, bufferCapacity, protocolVersion, bufferNodeCount, RpcDispatch.Concurrent, RpcErrorDetail.None, handlerTakesToken: false, remoteCancel: false, messageSent: null, asyncRemoteCallHandlerWithResult: asyncRemoteCallHandlerWithResult)
        {
        }

        /// <summary>
        /// Construct a new RpcBuffer with the settings in <paramref name="options"/>
        /// </summary>
        /// <param name="name">The channel name. This is the name the owner and the opener share. Each channel must have a unique value.</param>
        /// <param name="remoteCallHandler">Action to handle requests with no response.</param>
        /// <param name="options">The sizes of the channel's two circular buffers, which the owner uses and an opener takes from its owner,
        /// on Linux and macOS the folder of the channel's files, which both ends must give, how this end runs its handler, and what it
        /// tells the other end when its handler throws or its own calls stop waiting. Read once, and checked before anything is made, but for
        /// <see cref="RpcBufferOptions.BufferNodeCount"/>, which the owner's circular buffers check.</param>
        /// <remarks>Runs <see cref="RpcProtocol.V2"/>, the one protocol. The first instance on a channel is its owner and creates the two
        /// circular buffers, one after the other; the second is its opener and opens them. An opener waits up to about 1 s for each buffer
        /// its owner has created but not finished, and fails if its owner has not created a buffer yet. Either end can be made with options
        /// or without them.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentException"><see cref="RpcBufferOptions.UnixDirectory"/> is not an absolute path: it is empty, does not start
        /// with <c>/</c>, or holds a NUL character.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><see cref="RpcBufferOptions.BufferCapacity"/> is less than 256 bytes or more than 1 MB.
        /// -or- <see cref="RpcBufferOptions.Dispatch"/> is not a value of <see cref="RpcDispatch"/>, or
        /// <see cref="RpcBufferOptions.ErrorDetail"/> is not a value of <see cref="RpcErrorDetail"/>.
        /// -or- This instance is the owner, and <see cref="RpcBufferOptions.BufferNodeCount"/> is less than 2.</exception>
        /// <exception cref="System.IO.DirectoryNotFoundException">On Linux and macOS, the folder that <see cref="RpcBufferOptions.UnixDirectory"/>
        /// names does not exist or is not a folder.</exception>
        /// <exception cref="System.IO.FileNotFoundException">This instance is the opener, and its owner has not created a buffer yet.</exception>
        /// <exception cref="InvalidOperationException">This instance is the opener, and its owner had not finished creating a buffer
        /// after about 1 s. Or, on Windows, an RpcBuffer from SharedMemory 2.3 or earlier holds the channel, which this version
        /// cannot share.</exception>
        /// <exception cref="System.IO.IOException">This instance is the owner, and a buffer of the channel's name still exists, held
        /// open by an earlier opener.</exception>
        public RpcBuffer(string name, Action<ulong, byte[]> remoteCallHandler, RpcBufferOptions options) :
            this(name, options, handlerTakesToken: false, remoteCallHandler: remoteCallHandler)
        {
        }

        /// <summary>
        /// Construct a new RpcBuffer with the settings in <paramref name="options"/>
        /// </summary>
        /// <param name="name">The channel name. This is the name the owner and the opener share. Each channel must have a unique value.</param>
        /// <param name="asyncRemoteCallHandler">Asynchronous action to handle requests with no response.</param>
        /// <param name="options">The sizes of the channel's two circular buffers, which the owner uses and an opener takes from its owner,
        /// on Linux and macOS the folder of the channel's files, which both ends must give, how this end runs its handler, and what it
        /// tells the other end when its handler throws or its own calls stop waiting. Read once, and checked before anything is made, but for
        /// <see cref="RpcBufferOptions.BufferNodeCount"/>, which the owner's circular buffers check.</param>
        /// <remarks>Runs <see cref="RpcProtocol.V2"/>, the one protocol. The first instance on a channel is its owner and creates the two
        /// circular buffers, one after the other; the second is its opener and opens them. An opener waits up to about 1 s for each buffer
        /// its owner has created but not finished, and fails if its owner has not created a buffer yet. Either end can be made with options
        /// or without them.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentException"><see cref="RpcBufferOptions.UnixDirectory"/> is not an absolute path: it is empty, does not start
        /// with <c>/</c>, or holds a NUL character.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><see cref="RpcBufferOptions.BufferCapacity"/> is less than 256 bytes or more than 1 MB.
        /// -or- <see cref="RpcBufferOptions.Dispatch"/> is not a value of <see cref="RpcDispatch"/>, or
        /// <see cref="RpcBufferOptions.ErrorDetail"/> is not a value of <see cref="RpcErrorDetail"/>.
        /// -or- This instance is the owner, and <see cref="RpcBufferOptions.BufferNodeCount"/> is less than 2.</exception>
        /// <exception cref="System.IO.DirectoryNotFoundException">On Linux and macOS, the folder that <see cref="RpcBufferOptions.UnixDirectory"/>
        /// names does not exist or is not a folder.</exception>
        /// <exception cref="System.IO.FileNotFoundException">This instance is the opener, and its owner has not created a buffer yet.</exception>
        /// <exception cref="InvalidOperationException">This instance is the opener, and its owner had not finished creating a buffer
        /// after about 1 s. Or, on Windows, an RpcBuffer from SharedMemory 2.3 or earlier holds the channel, which this version
        /// cannot share.</exception>
        /// <exception cref="System.IO.IOException">This instance is the owner, and a buffer of the channel's name still exists, held
        /// open by an earlier opener.</exception>
        public RpcBuffer(string name, Func<ulong, byte[], Task> asyncRemoteCallHandler, RpcBufferOptions options) :
            this(name, options, handlerTakesToken: false, asyncRemoteCallHandler: asyncRemoteCallHandler)
        {
        }

        /// <summary>
        /// Construct a new RpcBuffer with the settings in <paramref name="options"/>
        /// </summary>
        /// <param name="name">The channel name. This is the name the owner and the opener share. Each channel must have a unique value.</param>
        /// <param name="remoteCallHandlerWithResult">Function to handle requests with a response.</param>
        /// <param name="options">The sizes of the channel's two circular buffers, which the owner uses and an opener takes from its owner,
        /// on Linux and macOS the folder of the channel's files, which both ends must give, how this end runs its handler, and what it
        /// tells the other end when its handler throws or its own calls stop waiting. Read once, and checked before anything is made, but for
        /// <see cref="RpcBufferOptions.BufferNodeCount"/>, which the owner's circular buffers check.</param>
        /// <remarks>Runs <see cref="RpcProtocol.V2"/>, the one protocol. The first instance on a channel is its owner and creates the two
        /// circular buffers, one after the other; the second is its opener and opens them. An opener waits up to about 1 s for each buffer
        /// its owner has created but not finished, and fails if its owner has not created a buffer yet. Either end can be made with options
        /// or without them.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentException"><see cref="RpcBufferOptions.UnixDirectory"/> is not an absolute path: it is empty, does not start
        /// with <c>/</c>, or holds a NUL character.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><see cref="RpcBufferOptions.BufferCapacity"/> is less than 256 bytes or more than 1 MB.
        /// -or- <see cref="RpcBufferOptions.Dispatch"/> is not a value of <see cref="RpcDispatch"/>, or
        /// <see cref="RpcBufferOptions.ErrorDetail"/> is not a value of <see cref="RpcErrorDetail"/>.
        /// -or- This instance is the owner, and <see cref="RpcBufferOptions.BufferNodeCount"/> is less than 2.</exception>
        /// <exception cref="System.IO.DirectoryNotFoundException">On Linux and macOS, the folder that <see cref="RpcBufferOptions.UnixDirectory"/>
        /// names does not exist or is not a folder.</exception>
        /// <exception cref="System.IO.FileNotFoundException">This instance is the opener, and its owner has not created a buffer yet.</exception>
        /// <exception cref="InvalidOperationException">This instance is the opener, and its owner had not finished creating a buffer
        /// after about 1 s. Or, on Windows, an RpcBuffer from SharedMemory 2.3 or earlier holds the channel, which this version
        /// cannot share.</exception>
        /// <exception cref="System.IO.IOException">This instance is the owner, and a buffer of the channel's name still exists, held
        /// open by an earlier opener.</exception>
        public RpcBuffer(string name, Func<ulong, byte[], byte[]> remoteCallHandlerWithResult, RpcBufferOptions options) :
            this(name, options, handlerTakesToken: false, remoteCallHandlerWithResult: remoteCallHandlerWithResult)
        {
        }

        /// <summary>
        /// Construct a new RpcBuffer with the settings in <paramref name="options"/>
        /// </summary>
        /// <param name="name">The channel name. This is the name the owner and the opener share. Each channel must have a unique value.</param>
        /// <param name="asyncRemoteCallHandlerWithResult">Function to asynchronously handle requests with a response.</param>
        /// <param name="options">The sizes of the channel's two circular buffers, which the owner uses and an opener takes from its owner,
        /// on Linux and macOS the folder of the channel's files, which both ends must give, how this end runs its handler, and what it
        /// tells the other end when its handler throws or its own calls stop waiting. Read once, and checked before anything is made, but for
        /// <see cref="RpcBufferOptions.BufferNodeCount"/>, which the owner's circular buffers check.</param>
        /// <remarks>Runs <see cref="RpcProtocol.V2"/>, the one protocol. The first instance on a channel is its owner and creates the two
        /// circular buffers, one after the other; the second is its opener and opens them. An opener waits up to about 1 s for each buffer
        /// its owner has created but not finished, and fails if its owner has not created a buffer yet. Either end can be made with options
        /// or without them.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentException"><see cref="RpcBufferOptions.UnixDirectory"/> is not an absolute path: it is empty, does not start
        /// with <c>/</c>, or holds a NUL character.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><see cref="RpcBufferOptions.BufferCapacity"/> is less than 256 bytes or more than 1 MB.
        /// -or- <see cref="RpcBufferOptions.Dispatch"/> is not a value of <see cref="RpcDispatch"/>, or
        /// <see cref="RpcBufferOptions.ErrorDetail"/> is not a value of <see cref="RpcErrorDetail"/>.
        /// -or- This instance is the owner, and <see cref="RpcBufferOptions.BufferNodeCount"/> is less than 2.</exception>
        /// <exception cref="System.IO.DirectoryNotFoundException">On Linux and macOS, the folder that <see cref="RpcBufferOptions.UnixDirectory"/>
        /// names does not exist or is not a folder.</exception>
        /// <exception cref="System.IO.FileNotFoundException">This instance is the opener, and its owner has not created a buffer yet.</exception>
        /// <exception cref="InvalidOperationException">This instance is the opener, and its owner had not finished creating a buffer
        /// after about 1 s. Or, on Windows, an RpcBuffer from SharedMemory 2.3 or earlier holds the channel, which this version
        /// cannot share.</exception>
        /// <exception cref="System.IO.IOException">This instance is the owner, and a buffer of the channel's name still exists, held
        /// open by an earlier opener.</exception>
        public RpcBuffer(string name, Func<ulong, byte[], Task<byte[]>> asyncRemoteCallHandlerWithResult, RpcBufferOptions options) :
            this(name, options, handlerTakesToken: false, asyncRemoteCallHandlerWithResult: asyncRemoteCallHandlerWithResult)
        {
        }

        /// <summary>
        /// Construct a new RpcBuffer with the settings in <paramref name="options"/>, whose handler takes a cancellation token
        /// </summary>
        /// <param name="name">The channel name. This is the name the owner and the opener share. Each channel must have a unique value.</param>
        /// <param name="remoteCallHandler">Action to handle requests with no response.</param>
        /// <param name="options">The sizes of the channel's two circular buffers, which the owner uses and an opener takes from its owner,
        /// on Linux and macOS the folder of the channel's files, which both ends must give, how this end runs its handler, and what it
        /// tells the other end when its handler throws or its own calls stop waiting. Read once, and checked before anything is made, but for
        /// <see cref="RpcBufferOptions.BufferNodeCount"/>, which the owner's circular buffers check.</param>
        /// <remarks><para>The handler's token is cancelled when its caller at the other end stops waiting, if that end sets
        /// <see cref="RpcBufferOptions.RemoteCancel"/>, and when this instance is disposed. It is cancelled on a thread-pool thread, and
        /// not when the handler finishes. Once the caller has stopped waiting, whatever the handler returns or throws is dropped, and
        /// a handler that has not started is not run.</para>
        /// <para>Runs <see cref="RpcProtocol.V2"/>, the one protocol. The first instance on a channel is its owner and creates the two
        /// circular buffers, one after the other; the second is its opener and opens them. An opener waits up to about 1 s for each buffer
        /// its owner has created but not finished, and fails if its owner has not created a buffer yet. Either end can be made with options
        /// or without them.</para></remarks>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentException"><see cref="RpcBufferOptions.UnixDirectory"/> is not an absolute path: it is empty, does not start
        /// with <c>/</c>, or holds a NUL character.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><see cref="RpcBufferOptions.BufferCapacity"/> is less than 256 bytes or more than 1 MB.
        /// -or- <see cref="RpcBufferOptions.Dispatch"/> is not a value of <see cref="RpcDispatch"/>, or
        /// <see cref="RpcBufferOptions.ErrorDetail"/> is not a value of <see cref="RpcErrorDetail"/>.
        /// -or- This instance is the owner, and <see cref="RpcBufferOptions.BufferNodeCount"/> is less than 2.</exception>
        /// <exception cref="System.IO.DirectoryNotFoundException">On Linux and macOS, the folder that <see cref="RpcBufferOptions.UnixDirectory"/>
        /// names does not exist or is not a folder.</exception>
        /// <exception cref="System.IO.FileNotFoundException">This instance is the opener, and its owner has not created a buffer yet.</exception>
        /// <exception cref="InvalidOperationException">This instance is the opener, and its owner had not finished creating a buffer
        /// after about 1 s. Or, on Windows, an RpcBuffer from SharedMemory 2.3 or earlier holds the channel, which this version
        /// cannot share.</exception>
        /// <exception cref="System.IO.IOException">This instance is the owner, and a buffer of the channel's name still exists, held
        /// open by an earlier opener.</exception>
        public RpcBuffer(string name, Action<ulong, byte[], CancellationToken> remoteCallHandler, RpcBufferOptions options) :
            this(name, options, handlerTakesToken: true, cancellableHandler: remoteCallHandler)
        {
        }

        /// <summary>
        /// Construct a new RpcBuffer with the settings in <paramref name="options"/>, whose handler takes a cancellation token
        /// </summary>
        /// <param name="name">The channel name. This is the name the owner and the opener share. Each channel must have a unique value.</param>
        /// <param name="asyncRemoteCallHandler">Asynchronous action to handle requests with no response.</param>
        /// <param name="options">The sizes of the channel's two circular buffers, which the owner uses and an opener takes from its owner,
        /// on Linux and macOS the folder of the channel's files, which both ends must give, how this end runs its handler, and what it
        /// tells the other end when its handler throws or its own calls stop waiting. Read once, and checked before anything is made, but for
        /// <see cref="RpcBufferOptions.BufferNodeCount"/>, which the owner's circular buffers check.</param>
        /// <remarks><para>The handler's token is cancelled when its caller at the other end stops waiting, if that end sets
        /// <see cref="RpcBufferOptions.RemoteCancel"/>, and when this instance is disposed. It is cancelled on a thread-pool thread, and
        /// not when the handler finishes. Once the caller has stopped waiting, whatever the handler returns or throws is dropped, and
        /// a handler that has not started is not run.</para>
        /// <para>Runs <see cref="RpcProtocol.V2"/>, the one protocol. The first instance on a channel is its owner and creates the two
        /// circular buffers, one after the other; the second is its opener and opens them. An opener waits up to about 1 s for each buffer
        /// its owner has created but not finished, and fails if its owner has not created a buffer yet. Either end can be made with options
        /// or without them.</para></remarks>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentException"><see cref="RpcBufferOptions.UnixDirectory"/> is not an absolute path: it is empty, does not start
        /// with <c>/</c>, or holds a NUL character.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><see cref="RpcBufferOptions.BufferCapacity"/> is less than 256 bytes or more than 1 MB.
        /// -or- <see cref="RpcBufferOptions.Dispatch"/> is not a value of <see cref="RpcDispatch"/>, or
        /// <see cref="RpcBufferOptions.ErrorDetail"/> is not a value of <see cref="RpcErrorDetail"/>.
        /// -or- This instance is the owner, and <see cref="RpcBufferOptions.BufferNodeCount"/> is less than 2.</exception>
        /// <exception cref="System.IO.DirectoryNotFoundException">On Linux and macOS, the folder that <see cref="RpcBufferOptions.UnixDirectory"/>
        /// names does not exist or is not a folder.</exception>
        /// <exception cref="System.IO.FileNotFoundException">This instance is the opener, and its owner has not created a buffer yet.</exception>
        /// <exception cref="InvalidOperationException">This instance is the opener, and its owner had not finished creating a buffer
        /// after about 1 s. Or, on Windows, an RpcBuffer from SharedMemory 2.3 or earlier holds the channel, which this version
        /// cannot share.</exception>
        /// <exception cref="System.IO.IOException">This instance is the owner, and a buffer of the channel's name still exists, held
        /// open by an earlier opener.</exception>
        public RpcBuffer(string name, Func<ulong, byte[], CancellationToken, Task> asyncRemoteCallHandler, RpcBufferOptions options) :
            this(name, options, handlerTakesToken: true, asyncCancellableHandler: asyncRemoteCallHandler)
        {
        }

        /// <summary>
        /// Construct a new RpcBuffer with the settings in <paramref name="options"/>, whose handler takes a cancellation token
        /// </summary>
        /// <param name="name">The channel name. This is the name the owner and the opener share. Each channel must have a unique value.</param>
        /// <param name="remoteCallHandlerWithResult">Function to handle requests with a response.</param>
        /// <param name="options">The sizes of the channel's two circular buffers, which the owner uses and an opener takes from its owner,
        /// on Linux and macOS the folder of the channel's files, which both ends must give, how this end runs its handler, and what it
        /// tells the other end when its handler throws or its own calls stop waiting. Read once, and checked before anything is made, but for
        /// <see cref="RpcBufferOptions.BufferNodeCount"/>, which the owner's circular buffers check.</param>
        /// <remarks><para>The handler's token is cancelled when its caller at the other end stops waiting, if that end sets
        /// <see cref="RpcBufferOptions.RemoteCancel"/>, and when this instance is disposed. It is cancelled on a thread-pool thread, and
        /// not when the handler finishes. Once the caller has stopped waiting, whatever the handler returns or throws is dropped, and
        /// a handler that has not started is not run.</para>
        /// <para>Runs <see cref="RpcProtocol.V2"/>, the one protocol. The first instance on a channel is its owner and creates the two
        /// circular buffers, one after the other; the second is its opener and opens them. An opener waits up to about 1 s for each buffer
        /// its owner has created but not finished, and fails if its owner has not created a buffer yet. Either end can be made with options
        /// or without them.</para></remarks>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentException"><see cref="RpcBufferOptions.UnixDirectory"/> is not an absolute path: it is empty, does not start
        /// with <c>/</c>, or holds a NUL character.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><see cref="RpcBufferOptions.BufferCapacity"/> is less than 256 bytes or more than 1 MB.
        /// -or- <see cref="RpcBufferOptions.Dispatch"/> is not a value of <see cref="RpcDispatch"/>, or
        /// <see cref="RpcBufferOptions.ErrorDetail"/> is not a value of <see cref="RpcErrorDetail"/>.
        /// -or- This instance is the owner, and <see cref="RpcBufferOptions.BufferNodeCount"/> is less than 2.</exception>
        /// <exception cref="System.IO.DirectoryNotFoundException">On Linux and macOS, the folder that <see cref="RpcBufferOptions.UnixDirectory"/>
        /// names does not exist or is not a folder.</exception>
        /// <exception cref="System.IO.FileNotFoundException">This instance is the opener, and its owner has not created a buffer yet.</exception>
        /// <exception cref="InvalidOperationException">This instance is the opener, and its owner had not finished creating a buffer
        /// after about 1 s. Or, on Windows, an RpcBuffer from SharedMemory 2.3 or earlier holds the channel, which this version
        /// cannot share.</exception>
        /// <exception cref="System.IO.IOException">This instance is the owner, and a buffer of the channel's name still exists, held
        /// open by an earlier opener.</exception>
        public RpcBuffer(string name, Func<ulong, byte[], CancellationToken, byte[]> remoteCallHandlerWithResult, RpcBufferOptions options) :
            this(name, options, handlerTakesToken: true, cancellableHandlerWithResult: remoteCallHandlerWithResult)
        {
        }

        /// <summary>
        /// Construct a new RpcBuffer with the settings in <paramref name="options"/>, whose handler takes a cancellation token
        /// </summary>
        /// <param name="name">The channel name. This is the name the owner and the opener share. Each channel must have a unique value.</param>
        /// <param name="asyncRemoteCallHandlerWithResult">Function to asynchronously handle requests with a response.</param>
        /// <param name="options">The sizes of the channel's two circular buffers, which the owner uses and an opener takes from its owner,
        /// on Linux and macOS the folder of the channel's files, which both ends must give, how this end runs its handler, and what it
        /// tells the other end when its handler throws or its own calls stop waiting. Read once, and checked before anything is made, but for
        /// <see cref="RpcBufferOptions.BufferNodeCount"/>, which the owner's circular buffers check.</param>
        /// <remarks><para>The handler's token is cancelled when its caller at the other end stops waiting, if that end sets
        /// <see cref="RpcBufferOptions.RemoteCancel"/>, and when this instance is disposed. It is cancelled on a thread-pool thread, and
        /// not when the handler finishes. Once the caller has stopped waiting, whatever the handler returns or throws is dropped, and
        /// a handler that has not started is not run.</para>
        /// <para>Runs <see cref="RpcProtocol.V2"/>, the one protocol. The first instance on a channel is its owner and creates the two
        /// circular buffers, one after the other; the second is its opener and opens them. An opener waits up to about 1 s for each buffer
        /// its owner has created but not finished, and fails if its owner has not created a buffer yet. Either end can be made with options
        /// or without them.</para></remarks>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentException"><see cref="RpcBufferOptions.UnixDirectory"/> is not an absolute path: it is empty, does not start
        /// with <c>/</c>, or holds a NUL character.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><see cref="RpcBufferOptions.BufferCapacity"/> is less than 256 bytes or more than 1 MB.
        /// -or- <see cref="RpcBufferOptions.Dispatch"/> is not a value of <see cref="RpcDispatch"/>, or
        /// <see cref="RpcBufferOptions.ErrorDetail"/> is not a value of <see cref="RpcErrorDetail"/>.
        /// -or- This instance is the owner, and <see cref="RpcBufferOptions.BufferNodeCount"/> is less than 2.</exception>
        /// <exception cref="System.IO.DirectoryNotFoundException">On Linux and macOS, the folder that <see cref="RpcBufferOptions.UnixDirectory"/>
        /// names does not exist or is not a folder.</exception>
        /// <exception cref="System.IO.FileNotFoundException">This instance is the opener, and its owner has not created a buffer yet.</exception>
        /// <exception cref="InvalidOperationException">This instance is the opener, and its owner had not finished creating a buffer
        /// after about 1 s. Or, on Windows, an RpcBuffer from SharedMemory 2.3 or earlier holds the channel, which this version
        /// cannot share.</exception>
        /// <exception cref="System.IO.IOException">This instance is the owner, and a buffer of the channel's name still exists, held
        /// open by an earlier opener.</exception>
        public RpcBuffer(string name, Func<ulong, byte[], CancellationToken, Task<byte[]>> asyncRemoteCallHandlerWithResult, RpcBufferOptions options) :
            this(name, options, handlerTakesToken: true, asyncCancellableHandlerWithResult: asyncRemoteCallHandlerWithResult)
        {
        }

        /// <summary>
        /// Construct a new RpcBuffer with the settings in <paramref name="options"/>
        /// </summary>
        /// <param name="name">The channel name. This is the name the owner and the opener share. Each channel must have a unique value.</param>
        /// <param name="options">The sizes of the channel's two circular buffers, which the owner uses and an opener takes from its owner,
        /// on Linux and macOS the folder of the channel's files, which both ends must give, how this end runs its handler, and what it
        /// tells the other end when its handler throws or its own calls stop waiting. Read once, and checked before anything is made, but for
        /// <see cref="RpcBufferOptions.BufferNodeCount"/>, which the owner's circular buffers check.</param>
        /// <remarks>Runs <see cref="RpcProtocol.V2"/>, the one protocol. The first instance on a channel is its owner and creates the two
        /// circular buffers, one after the other; the second is its opener and opens them. An opener waits up to about 1 s for each buffer
        /// its owner has created but not finished, and fails if its owner has not created a buffer yet. Either end can be made with options
        /// or without them.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="options"/> is null.</exception>
        /// <exception cref="ArgumentException"><see cref="RpcBufferOptions.UnixDirectory"/> is not an absolute path: it is empty, does not start
        /// with <c>/</c>, or holds a NUL character.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><see cref="RpcBufferOptions.BufferCapacity"/> is less than 256 bytes or more than 1 MB.
        /// -or- <see cref="RpcBufferOptions.Dispatch"/> is not a value of <see cref="RpcDispatch"/>, or
        /// <see cref="RpcBufferOptions.ErrorDetail"/> is not a value of <see cref="RpcErrorDetail"/>.
        /// -or- This instance is the owner, and <see cref="RpcBufferOptions.BufferNodeCount"/> is less than 2.</exception>
        /// <exception cref="System.IO.DirectoryNotFoundException">On Linux and macOS, the folder that <see cref="RpcBufferOptions.UnixDirectory"/>
        /// names does not exist or is not a folder.</exception>
        /// <exception cref="System.IO.FileNotFoundException">This instance is the opener, and its owner has not created a buffer yet.</exception>
        /// <exception cref="InvalidOperationException">This instance is the opener, and its owner had not finished creating a buffer
        /// after about 1 s. Or, on Windows, an RpcBuffer from SharedMemory 2.3 or earlier holds the channel, which this version
        /// cannot share.</exception>
        /// <exception cref="System.IO.IOException">This instance is the owner, and a buffer of the channel's name still exists, held
        /// open by an earlier opener.</exception>
        public RpcBuffer(string name, RpcBufferOptions options) :
            this(name, options, handlerTakesToken: false)
        {
        }

        /// <summary>
        /// The constructor that those with options share. Whether the handler takes a cancellation token is known here, and the
        /// handler is passed on, before the thread that reads requests starts.
        /// </summary>
        private RpcBuffer(string name, RpcBufferOptions options, bool handlerTakesToken,
            Action<ulong, byte[]> remoteCallHandler = null,
            Func<ulong, byte[], Task> asyncRemoteCallHandler = null,
            Func<ulong, byte[], byte[]> remoteCallHandlerWithResult = null,
            Func<ulong, byte[], Task<byte[]>> asyncRemoteCallHandlerWithResult = null,
            Action<ulong, byte[], CancellationToken> cancellableHandler = null,
            Func<ulong, byte[], CancellationToken, Task> asyncCancellableHandler = null,
            Func<ulong, byte[], CancellationToken, byte[]> cancellableHandlerWithResult = null,
            Func<ulong, byte[], CancellationToken, Task<byte[]>> asyncCancellableHandlerWithResult = null) :
            this(name, UnixFolderOf(options), BufferCapacityOf(options), RpcProtocol.V2, options.BufferNodeCount, DispatchOf(options), ErrorDetailOf(options), handlerTakesToken, options.RemoteCancel, options.MessageSent,
                remoteCallHandler: remoteCallHandler, asyncRemoteCallHandler: asyncRemoteCallHandler, remoteCallHandlerWithResult: remoteCallHandlerWithResult, asyncRemoteCallHandlerWithResult: asyncRemoteCallHandlerWithResult,
                cancellableHandler: cancellableHandler, asyncCancellableHandler: asyncCancellableHandler, cancellableHandlerWithResult: cancellableHandlerWithResult, asyncCancellableHandlerWithResult: asyncCancellableHandlerWithResult)
        {
        }

        /// <summary>
        /// The first of the checks of a constructor with options, which all run before anything is made: <paramref name="options"/>
        /// is not null, and <see cref="RpcBufferOptions.UnixDirectory"/>, read once, is an absolute path. Returns the folder it names,
        /// ending in <c>/</c> (<see cref="UnixFiles.Folder"/>), or null.
        /// </summary>
        static string UnixFolderOf(RpcBufferOptions options)
        {
            if (options == null)
                throw new ArgumentNullException(nameof(options));
            return UnixFiles.Folder(options.UnixDirectory);
        }

        /// <summary>
        /// The second: <see cref="RpcBufferOptions.BufferCapacity"/>, read once, within today's bounds. The node count is checked where
        /// today's is, by the owner's rings.
        /// </summary>
        static int BufferCapacityOf(RpcBufferOptions options)
        {
            int capacity = options.BufferCapacity;
            if (capacity < 256) // min 256 bytes
                throw new ArgumentOutOfRangeException(nameof(options), capacity, "BufferCapacity cannot be less than 256 bytes");
            if (capacity > 1024 * 1024) // max 1MB
                throw new ArgumentOutOfRangeException(nameof(options), capacity, "BufferCapacity cannot be larger than 1MB");
            return capacity;
        }

        /// <summary>
        /// The third: <see cref="RpcBufferOptions.Dispatch"/>, read once, a value that <see cref="RpcDispatch"/> defines.
        /// </summary>
        static RpcDispatch DispatchOf(RpcBufferOptions options)
        {
            RpcDispatch dispatch = options.Dispatch;
            if (dispatch != RpcDispatch.Concurrent && dispatch != RpcDispatch.Ordered)
                throw new ArgumentOutOfRangeException(nameof(options), dispatch, "Dispatch is not a value of RpcDispatch");
            return dispatch;
        }

        /// <summary>
        /// The fourth: <see cref="RpcBufferOptions.ErrorDetail"/>, read once, a value that <see cref="RpcErrorDetail"/> defines.
        /// </summary>
        static RpcErrorDetail ErrorDetailOf(RpcBufferOptions options)
        {
            RpcErrorDetail detail = options.ErrorDetail;
            if (detail != RpcErrorDetail.None && detail != RpcErrorDetail.Message && detail != RpcErrorDetail.Full)
                throw new ArgumentOutOfRangeException(nameof(options), detail, "ErrorDetail is not a value of RpcErrorDetail");
            return detail;
        }

        /// <summary>
        /// Construct a new RpcBuffer
        /// </summary>
        /// <param name="name">The unique channel name. This is the name the owner and the opener share. Each channel must have a unique value.</param>
        /// <param name="bufferCapacity">Owner only: Maximum buffer capacity. Messages will be split into packets that fit this capacity (including a packet header of 32 bytes). The opener will use the same size as defined by the owner</param>
        /// <param name="protocolVersion">Ignored: every value of <see cref="RpcProtocol"/> runs the one protocol. Each packet carries a 32-byte header, and those of a <see cref="Post"/> 4 bytes more.</param>
        /// <param name="bufferNodeCount">Owner only: The number of nodes in the underlying circular buffers, each with a size of <paramref name="bufferCapacity"/></param>
        /// <remarks>The first instance on a channel is its owner and creates the two circular buffers, one after the other; the second
        /// is its opener and opens them. An opener waits up to about 1 s for each buffer its owner has created but not finished, and
        /// fails if its owner has not created a buffer yet.</remarks>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="bufferCapacity"/> is less than 256 bytes or more than 1 MB, or
        /// <paramref name="protocolVersion"/> is not a value of <see cref="RpcProtocol"/>.</exception>
        /// <exception cref="System.IO.FileNotFoundException">This instance is the opener, and its owner has not created a buffer yet.</exception>
        /// <exception cref="InvalidOperationException">This instance is the opener, and its owner had not finished creating a buffer
        /// after about 1 s. Or, on Windows, an RpcBuffer from SharedMemory 2.3 or earlier holds the channel, which this version
        /// cannot share.</exception>
        /// <exception cref="System.IO.IOException">This instance is the owner, and a buffer of the channel's name still exists, held
        /// open by an earlier opener.</exception>
        public RpcBuffer(string name, int bufferCapacity = 50000, RpcProtocol protocolVersion = RpcProtocol.V2, int bufferNodeCount = 10) :
            this(name, unixFolder: null, bufferCapacity, protocolVersion, bufferNodeCount, RpcDispatch.Concurrent, RpcErrorDetail.None, handlerTakesToken: false, remoteCancel: false, messageSent: null)
        {
        }

        /// <summary>
        /// The constructor that today's and the constructors with options share. <paramref name="unixFolder"/> is the folder that
        /// <see cref="RpcBufferOptions.UnixDirectory"/> names, ending in <c>/</c>, or null for today's. <paramref name="dispatch"/>
        /// is <see cref="RpcBufferOptions.Dispatch"/> and <paramref name="errorDetail"/> <see cref="RpcBufferOptions.ErrorDetail"/>,
        /// or <see cref="RpcDispatch.Concurrent"/> and <see cref="RpcErrorDetail.None"/> for today's.
        /// <paramref name="handlerTakesToken"/> is whether the handler takes a cancellation token, and <paramref name="remoteCancel"/>
        /// <see cref="RpcBufferOptions.RemoteCancel"/>, or false for today's. <paramref name="messageSent"/> is
        /// <see cref="RpcBufferOptions.MessageSent"/>, or null for today's. A constructor that takes a handler passes it here,
        /// since a request can arrive as soon as this one starts reading the channel.
        /// </summary>
        private RpcBuffer(string name, string unixFolder, int bufferCapacity, RpcProtocol protocolVersion, int bufferNodeCount, RpcDispatch dispatch, RpcErrorDetail errorDetail, bool handlerTakesToken, bool remoteCancel, Action<RpcMessageInfo> messageSent,
            Action<ulong, byte[]> remoteCallHandler = null,
            Func<ulong, byte[], Task> asyncRemoteCallHandler = null,
            Func<ulong, byte[], byte[]> remoteCallHandlerWithResult = null,
            Func<ulong, byte[], Task<byte[]>> asyncRemoteCallHandlerWithResult = null,
            Action<ulong, byte[], CancellationToken> cancellableHandler = null,
            Func<ulong, byte[], CancellationToken, Task> asyncCancellableHandler = null,
            Func<ulong, byte[], CancellationToken, byte[]> cancellableHandlerWithResult = null,
            Func<ulong, byte[], CancellationToken, Task<byte[]>> asyncCancellableHandlerWithResult = null)
        {
            if (bufferCapacity < 256) // min 256 bytes
            {
                throw new ArgumentOutOfRangeException(nameof(bufferCapacity), "cannot be less than 256 bytes");
            }

            if (bufferCapacity > 1024 * 1024) // max 1MB
            {
                throw new ArgumentOutOfRangeException(nameof(bufferCapacity), "cannot be larger than 1MB");
            }

            // 1 is RpcProtocol.V1, which code compiled against 2.3 or earlier passes, and runs the one protocol as V2 does. It is
            // compared as a number, since naming V1 here would warn that it is obsolete
            if (protocolVersion != RpcProtocol.V2 && (int)protocolVersion != 1)
            {
                throw new ArgumentOutOfRangeException(nameof(protocolVersion), protocolVersion, "is not a value of RpcProtocol");
            }

            // The folder is looked at before the election file, the first thing made, so that a folder that is missing gives a message
            // naming the channel, not its election file. Nothing on Windows, which ignores the folder
            NamedMapping.CheckFolder(name, unixFolder);

            Statistics = new RpcStatistics { rpcBufferReference = new WeakReference<RpcBuffer>(this) };

            this.errorDetail = errorDetail;
            this.messageSent = messageSent;
            if (dispatch == RpcDispatch.Ordered)
            {
#pragma warning disable CS0618 // RpcRequest and the members that take it are obsolete for callers, and still RpcBuffer's own
                handlerQueue = new Queue<RpcRequest>();
#pragma warning restore CS0618
                pumpHandlers = PumpHandlers;
            }
            if (handlerTakesToken)
            {
                handlerCancellations = new Dictionary<ulong, HandlerCancellation>();
            }
            if (remoteCancel)
            {
                cancelsToSend = new Queue<ulong>();
            }

            // A subclass's SendMessage may run code after awaiting the base one, so its blocking requests take the
            // thread pool hop as well
#if NETCORE
            // Asked of a delegate, which names the override it would call. A trimmed or Native AOT app keeps a delegate's
            // method, but not a subclass's methods for reflection to find by name.
            sendMessageOverridden = GetType() != typeof(RpcBuffer)
#pragma warning disable CS0618 // RpcRequest and the members that take it are obsolete for callers, and still RpcBuffer's own
                && new Func<MessageType, RpcRequest, byte[], ulong, int, CancellationToken, Task<RpcResponse>>(SendMessage).Method.DeclaringType != typeof(RpcBuffer);
#pragma warning restore CS0618
#else
            sendMessageOverridden = GetType().GetMethod(nameof(SendMessage), BindingFlags.Instance | BindingFlags.NonPublic, null,
#pragma warning disable CS0618 // RpcRequest and the members that take it are obsolete for callers, and still RpcBuffer's own
                new[] { typeof(MessageType), typeof(RpcRequest), typeof(byte[]), typeof(ulong), typeof(int), typeof(CancellationToken) }, null)
#pragma warning restore CS0618
                .DeclaringType != typeof(RpcBuffer);
#endif

#if NET10_0_OR_GREATER
            // On Linux and macOS the owner is the instance that creates the channel's election file, as a buffer's file is created.
            // .NET keeps a named mutex there in a folder that depends on its patch and the process's environment, which the two
            // ends of a channel need not share.
            bool takeMutex = OperatingSystem.IsWindows();
            bool createdNew;
            if (takeMutex)
                electionMutex = new Mutex(true, name + ElectionMutexSuffix, out createdNew);
            else
                createdNew = CreateUnixElectionFile(name + ElectionMutexSuffix, unixFolder);

            if (createdNew && (!takeMutex || electionMutex.WaitOne(500)))
#else
            electionMutex = new Mutex(true, name + ElectionMutexSuffix, out bool createdNew);

            if (createdNew && electionMutex.WaitOne(500))
#endif
            {
                instanceType = InstanceType.Owner;
            }
            else
            {
                instanceType = InstanceType.Opener;
                if (electionMutex != null)
                {
                    electionMutex.Close();
                    electionMutex.Dispose();
                    electionMutex = null;
                }
            }

#if NET10_0_OR_GREATER
            bool onWindows = OperatingSystem.IsWindows();
#else
            bool onWindows = Environment.OSVersion.Platform == PlatformID.Win32NT;
#endif
            // 2.3 and earlier run RpcBuffer only on Windows, under other names. An older RpcBuffer that arrives after this owner finds
            // the name it elects with taken, becomes an opener and fails to open its rings. One that is already here holds that name,
            // and this owner closes its election mutex and stops before creating its rings.
            if (instanceType == InstanceType.Owner && onWindows)
            {
                previousElectionMutex = new Mutex(false, name + PreviousElectionMutexSuffix, out bool createdPrevious);
                if (!createdPrevious)
                {
                    previousElectionMutex.Close();
                    previousElectionMutex = null;
                    electionMutex.Close();
                    electionMutex = null;
                    throw new InvalidOperationException("Channel \"" + name + "\" is in use by an RpcBuffer from SharedMemory 2.3 or earlier, which cannot share a channel with this version. Upgrade both ends.");
                }
            }

            protocolLength = RpcPacketHeader.Size;
            Statistics.ProtocolOverheadPerPacket = protocolLength;
            writePacket = WritePacket;

            this.bufferCapacity = bufferCapacity;
            this.bufferNodeCount = bufferNodeCount;
            try
            {
                if (instanceType == InstanceType.Owner)
                {
                    // Kind 4 in each ring's layout marker
                    WriteBuffer = new CircularBuffer(name + OwnerWritesSuffix, bufferNodeCount, this.bufferCapacity, LayoutMarker.KindRpcBufferRing, unixFolder);
                    ReadBuffer = new CircularBuffer(name + OwnerReadsSuffix, bufferNodeCount, this.bufferCapacity, LayoutMarker.KindRpcBufferRing, unixFolder);
                }
                else
                {
                    // The folder and nothing else, so that the opener waits for its owner as today
                    ReadBuffer = new CircularBuffer(name + OwnerWritesSuffix, CircularBufferOptions.InFolder(unixFolder));
                    WriteBuffer = new CircularBuffer(name + OwnerReadsSuffix, CircularBufferOptions.InFolder(unixFolder));
                    this.bufferCapacity = ReadBuffer.NodeBufferSize;
                    this.bufferNodeCount = ReadBuffer.NodeCount;
                }
            }
            catch
            {
                // Free the names now, rather than when the garbage collector finalises what was made
                WriteBuffer?.Dispose();
                ReadBuffer?.Dispose();
                // 2.3's name before the election mutex, as in Dispose
                previousElectionMutex?.Close();
                electionMutex?.Close();
#if NET10_0_OR_GREATER
                electionFile?.Dispose();
#endif
                throw;
            }

            // From the ring this end writes: the two are alike in a channel that an RpcBuffer made, but need not be in one that
            // something else did
            this.msgBufferLength = WriteBuffer.NodeBufferSize - protocolLength;

            // Before the read thread starts: a request it reads finds its handler
            RemoteCallHandler = remoteCallHandler;
            AsyncRemoteCallHandler = asyncRemoteCallHandler;
            RemoteCallHandlerWithResult = remoteCallHandlerWithResult;
            AsyncRemoteCallHandlerWithResult = asyncRemoteCallHandlerWithResult;
            this.cancellableHandler = cancellableHandler;
            this.asyncCancellableHandler = asyncCancellableHandler;
            this.cancellableHandlerWithResult = cancellableHandlerWithResult;
            this.asyncCancellableHandlerWithResult = asyncCancellableHandlerWithResult;

            Task readTask = new Task(ReadThread, TaskCreationOptions.LongRunning);

            readTask.Start();

            Action<RpcBuffer> readStarted = ReadStarted;
            if (readStarted != null)
                readStarted(this);
        }

        object mutex = new object();
        // A restarted peer does not reuse the ids of the instance before it, so a late reply to that instance matches no request
        ulong messageId = RandomMessageId();

        static ulong RandomMessageId()
        {
            var bytes = new byte[8];
            using (var random = RandomNumberGenerator.Create())
            {
                ulong id;
                do
                {
                    random.GetBytes(bytes);
                    id = BitConverter.ToUInt64(bytes, 0);
                }
                while (id == 0);
                return id;
            }
        }

        /// <summary>
        /// Constructs a new request message, giving it a new unique MsgId
        /// </summary>
        /// <returns></returns>
        [Obsolete("Send with RemoteRequest, RemoteRequestAsync or Post. It will be removed in 3.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        protected RpcRequest CreateMessageRequest()
        {
            return CreateMessageRequest(true);
        }

#pragma warning disable CS0618 // RpcRequest and the members that take it are obsolete for callers, and still RpcBuffer's own
        RpcRequest CreateMessageRequest(bool continuesOnThreadPool)
        {
            RpcRequest request = new RpcRequest(continuesOnThreadPool);
            request.MsgId = NextMessageId();
            return request;
        }
#pragma warning restore CS0618

        // The ids of messages that no reply is wanted for have the top bit set, and all others have it clear. A reply that names
        // an id with it set, and matches no request, is told by that alone from a late response to a request. The bit means
        // nothing to the other end, which only repeats an id in its reply
        const ulong noReplyIdBit = 1UL << 63;

        // Both kinds of id come from the one counter, so that no two messages of this instance share one
        ulong NextMessageId(bool noReply = false)
        {
            lock (mutex)
            {
                ulong id;
                do
                {
                    id = messageId++ & ~noReplyIdBit;
                }
                while (id == 0);
                return noReply ? id | noReplyIdBit : id;
            }
        }

        /// <summary>
        /// Send a remote request on the channel, blocking until a result is returned
        /// </summary>
        /// <param name="args">Arguments (if any) as a byte array to be sent to the remote endpoint</param>
        /// <param name="timeoutMs">How long the whole call may take, in milliseconds (defaults to 30 s): the waits to send the request,
        /// for room in the buffer, and for the response share it. <see cref="Timeout.Infinite"/> waits without limit. 0 sends the
        /// request and returns without its response, with <see cref="RpcResponse.Success"/> false; that send waits for the send lock
        /// without limit, and up to about 1 s a packet for room.</param>
        /// <param name="cancellationToken">A cancellation token</param>
        /// <returns>The response. Its <see cref="RpcResponse.Success"/> is false if the request could not be sent, no response came
        /// within <paramref name="timeoutMs"/>, the call was cancelled, the remote handler threw, the response arrived damaged, or
        /// this instance was disposed while the request waited. Its <see cref="RpcResponse.Status"/> says which.</returns>
        /// <exception cref="ObjectDisposedException">Thrown if this object has been disposed</exception>
        /// <exception cref="InvalidOperationException">Thrown if the underlying buffers have been closed by the channel owner</exception>
        public RpcResponse RemoteRequest(byte[] args = null, int timeoutMs = defaultTimeoutMs, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposedOrShutdown();

            // The caller blocks for the response and has no code to run where it completes, so the read thread
            // completes it without a hop through the thread pool, unless a subclass's SendMessage has code to run
            var request = CreateMessageRequest(sendMessageOverridden);
            Task<RpcResponse> sendMessage = SendMessage(request, args, timeoutMs, cancellationToken);
            return sendMessage.Result;
        }

        /// <summary>
        /// Send a remote request on the channel (awaitable)
        /// </summary>
        /// <param name="args">Arguments (if any) as a byte array to be sent to the remote endpoint</param>
        /// <param name="timeoutMs">How long the whole call may take, in milliseconds (defaults to 30 s): the waits to send the request,
        /// for room in the buffer, and for the response share it. <see cref="Timeout.Infinite"/> waits without limit. 0 sends the
        /// request and returns without its response, with <see cref="RpcResponse.Success"/> false; that send waits for the send lock
        /// without limit, and up to about 1 s a packet for room.</param>
        /// <param name="cancellationToken">A cancellation token</param>
        /// <returns>A task for the response. Its <see cref="RpcResponse.Success"/> is false if the request could not be sent, no response came
        /// within <paramref name="timeoutMs"/>, the call was cancelled, the remote handler threw, the response arrived damaged, or
        /// this instance was disposed while the request waited. Its <see cref="RpcResponse.Status"/> says which.
        /// The request is sent, waits for the send lock and for room included, before the task is returned. Code after an await
        /// of the task does not run on the thread that reads the buffer.</returns>
        /// <exception cref="ObjectDisposedException">Thrown if this object has been disposed</exception>
        /// <exception cref="InvalidOperationException">Thrown if the underlying buffers have been closed by the channel owner</exception>
        public Task<RpcResponse> RemoteRequestAsync(byte[] args = null, int timeoutMs = defaultTimeoutMs, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposedOrShutdown();

#pragma warning disable CS0618 // RpcRequest and the members that take it are obsolete for callers, and still RpcBuffer's own
            var request = CreateMessageRequest();
#pragma warning restore CS0618
            return SendMessage(request, args, timeoutMs, cancellationToken);
        }

        /// <summary>
        /// Sends a message to the other end's handler without asking for a reply. Returns once the message is in the channel,
        /// without waiting for the handler.
        /// </summary>
        /// <param name="args">The message (if any) as a byte array, which the other end's handler is given as it is given a
        /// request's</param>
        /// <param name="timeoutMs">How long to wait to send the message, in milliseconds (defaults to 30 s): for other sends to
        /// finish and for room in the buffer, in all. <see cref="Timeout.Infinite"/> waits without limit. 0 does not wait: the
        /// message is sent only if it can be at once.</param>
        /// <returns>True if the whole message was written. False if it was not within <paramref name="timeoutMs"/>, or if this instance
        /// was disposed or the channel closed while it waited.</returns>
        /// <remarks>
        /// <para>Nothing tells the sender whether the handler ran or threw, and what the handler returns is dropped. Use
        /// <see cref="RemoteRequest"/> to know.</para>
        /// <para>An other end running SharedMemory 2.4.0 handles the message as an ordinary request and replies. This end drops
        /// the reply, and counts it in <see cref="RpcStatistics.IgnoredReplies"/>.</para>
        /// <para>A subclass's override of SendMessage is not called for a post.</para>
        /// </remarks>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="timeoutMs"/> is negative and not
        /// <see cref="Timeout.Infinite"/>.</exception>
        /// <exception cref="ObjectDisposedException">Thrown if this object has been disposed</exception>
        /// <exception cref="InvalidOperationException">Thrown if the underlying buffers have been closed by the channel owner</exception>
        public bool Post(byte[] args = null, int timeoutMs = defaultTimeoutMs)
        {
            if (timeoutMs < Timeout.Infinite)
            {
                throw new ArgumentOutOfRangeException(nameof(timeoutMs), timeoutMs, "cannot be negative, unless it is Timeout.Infinite");
            }
            ThrowIfDisposedOrShutdown();

            return WriteMessage(MessageType.RpcRequest, 0, RpcPacketHeader.NoReply, NextMessageId(noReply: true), args, 0, timeoutMs, Stopwatch.GetTimestamp()) == RpcResponseStatus.Ok;
        }

#pragma warning disable CS0618 // RpcRequest and the members that take it are obsolete for callers, and still RpcBuffer's own
        async Task<RpcResponse> SendMessage(RpcRequest request, byte[] payload, int timeout = defaultTimeoutMs, CancellationToken cancellationToken = default)
        {
            return await SendMessage(MessageType.RpcRequest, request, payload, timeout: timeout, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
#pragma warning restore CS0618

        /// <summary>
        /// Sends a message to the remote endpoint
        /// </summary>
        /// <param name="msgType"></param>
        /// <param name="request"></param>
        /// <param name="payload"></param>
        /// <param name="responseMsgId"></param>
        /// <param name="timeout"></param>
        /// <param name="cancellationToken"></param>
        /// <returns></returns>
        /// <exception cref="ObjectDisposedException">Thrown if this object has been disposed</exception>
        /// <exception cref="InvalidOperationException">Thrown if the underlying buffers have been closed by the channel owner</exception>
        [Obsolete("To see each message sent, set RpcBufferOptions.MessageSent. It will be removed in 3.0.")]
        [EditorBrowsable(EditorBrowsableState.Never)]
        protected virtual Task<RpcResponse> SendMessage(MessageType msgType, RpcRequest request, byte[] payload, ulong responseMsgId = 0, int timeout = defaultTimeoutMs, CancellationToken cancellationToken = default)
        {
            ThrowIfDisposedOrShutdown();

            var msgId = request.MsgId;
            var sending = Stopwatch.GetTimestamp();

            if (msgType == MessageType.RpcRequest)
            {
                Requests[request.MsgId] = request;
            }

            var success = false;
            var sent = RpcResponseStatus.Failed;
            try
            {
                sent = WriteMessage(msgType, 0, 0, msgId, payload, responseMsgId, timeout, sending, msgType == MessageType.RpcRequest ? null : request.Cancellation);
                success = sent == RpcResponseStatus.Ok;
            }
            finally
            {
                if (!success && msgType == MessageType.RpcRequest)
                {
                    // A request that was not sent gets no response
                    Requests.TryRemove(msgId, out RpcRequest unsent);
                }
            }

            if (success && msgType == MessageType.RpcRequest)
            {
                if (request != null)
                {
                    return WaitForResponse(request, RemainingTimeout(timeout, sending), timeout != 0, cancellationToken);
                }
                else
                {
                    return Task.FromResult(new RpcResponse(true, null));
                }

            }
            else
            {
                // Ok for a response or an error that was sent. Otherwise why the message was not sent: no room or no send lock
                // in time, or this instance disposed or the channel closed
                RpcResponse rpcResponse = new RpcResponse(sent, null);

                if (request != null)
                {
                    request.IsSuccess = success;
                    request.ResponseReady.TrySetResult(rpcResponse); // Dispose may have failed it already
                }
                return Task.FromResult(rpcResponse);
            }
        }

        // Completes a request whose response did not come; only WaitForResponse uses it
        static readonly RpcResponse NoResponse = new RpcResponse(false, null);

#pragma warning disable CS0618 // RpcRequest and the members that take it are obsolete for callers, and still RpcBuffer's own
        // Waits for the response, up to the request's remaining time or until the caller cancels. The timer and the
        // cancellation complete the request with NoResponse, so the caller waits on one task
        async Task<RpcResponse> WaitForResponse(RpcRequest request, int timeout, bool waitsForResponse, CancellationToken cancellationToken)
        {
            var ready = request.ResponseReady.Task;
            RpcResponse response;
            try
            {
                if (!ready.IsCompleted)
                {
                    Action stop = () => request.ResponseReady.TrySetResult(NoResponse);
                    if (timeout == 0 || (cancellationToken.IsCancellationRequested && timeout >= Timeout.Infinite))
                    {
                        stop();
                    }
                    else
                    {
                        Timer timer = null;
                        var cancellation = default(CancellationTokenRegistration);
                        try
                        {
                            if (timeout != Timeout.Infinite)
                            {
                                timer = new Timer(state => ((Action)state)(), stop, timeout, Timeout.Infinite);
                            }
                            cancellation = cancellationToken.Register(stop);
                            await ready.ConfigureAwait(false);
                        }
                        finally
                        {
                            timer?.Dispose();
                            cancellation.Dispose();
                        }
                    }
                }

                response = await ready.ConfigureAwait(false);
            }
            catch
            {
                Requests.TryRemove(request.MsgId, out RpcRequest failed);
                throw;
            }

            // NoResponse means that no response came: the request timed out, unless it was cancelled or did not wait
            // for its response (a timeout of 0). Removing it discards a late response. A response that won has
            // removed its request already. This runs before the caller resumes, so the caller sees both. The timer and
            // the cancellation complete the request with the one NoResponse, so which of them it was is worked out here
            if (ReferenceEquals(response, NoResponse))
            {
                Requests.TryRemove(request.MsgId, out RpcRequest unanswered);
                if (!waitsForResponse)
                {
                    return new RpcResponse(RpcResponseStatus.NotAwaited, null);
                }
                if (cancelsToSend != null)
                {
                    StartCancel(request.MsgId);
                }
                if (cancellationToken.IsCancellationRequested)
                {
                    return new RpcResponse(RpcResponseStatus.Cancelled, null);
                }
                Statistics.Timeout();
                return new RpcResponse(RpcResponseStatus.TimedOut, null);
            }

            return response;
        }
#pragma warning restore CS0618

        // Tells the other end that the caller of a request has stopped waiting for it. Called only once that is so, as the other end
        // sends no reply after it. The timer or the token's canceller may be running this, so it only queues the cancel: a
        // thread-pool thread waits for the send lock and for room
        void StartCancel(ulong requestId)
        {
            lock (cancelsToSend)
            {
                cancelsToSend.Enqueue(requestId);
                if (sendingCancels)
                {
                    return;
                }
                sendingCancels = true;
            }

            Task.Run(() => SendCancels());
        }

        // Sends the queued cancels, one after another, until there are none. One that finds no room within about 1 s is dropped,
        // and so are those queued behind it, which would each wait as long in turn and hold up this end's other sends
        // meanwhile: without its cancel a handler only runs on
        void SendCancels()
        {
            while (true)
            {
                ulong requestId;
                lock (cancelsToSend)
                {
                    if (cancelsToSend.Count == 0)
                    {
                        sendingCancels = false;
                        return;
                    }
                    requestId = cancelsToSend.Dequeue();
                }

                var sent = RpcResponseStatus.Failed;
                try
                {
                    sent = WriteMessage(MessageType.Cancel, 0, 0, NextMessageId(noReply: true), null, requestId, defaultTimeoutMs, Stopwatch.GetTimestamp());
                }
                catch (Exception)
                {
                    // The ring could not be written: no cancel can be sent, and none is waited for
                }

                if (sent != RpcResponseStatus.Ok)
                {
                    lock (cancelsToSend)
                    {
                        cancelsToSend.Clear();
                    }
                }
            }
        }

        // Sends a message: writes its packets, counts it if they were all written, and tells the program's MessageSent. Every
        // message this end sends passes here once, whatever sends it. Returns what WritePackets does
        RpcResponseStatus WriteMessage(MessageType msgType, ushort flags, int hints, ulong msgId, byte[] msg, ulong responseMsgId, int timeout, long sending, HandlerCancellation cancellation = null)
        {
            // Given up before the write is tried, so MessageSent is not told of it
            if (Disposed || ReadBuffer?.ShuttingDown != false || WriteBuffer?.ShuttingDown != false)
            {
                return RpcResponseStatus.Closed;
            }

            var sent = RpcResponseStatus.Failed; // if writing it throws
            var isPost = (hints & RpcPacketHeader.NoReply) != 0;
            try
            {
                sent = WritePackets(msgType, flags, hints, msgId, msg, responseMsgId, timeout, sending, cancellation);
                if (sent == RpcResponseStatus.Ok)
                {
                    Statistics.MessageSent(msgType, msg?.Length ?? 0);
                    if (isPost)
                    {
                        Statistics.PostSent();
                    }
                }
                return sent;
            }
            finally
            {
                // After the send lock is let go, so that a callback that takes long holds up no other send. Only a send made
                // inside another's wait for room, on an STA thread, still has the outer one's lock
                if (messageSent != null)
                {
                    try
                    {
                        messageSent(new RpcMessageInfo(msgType, msgId, responseMsgId, msg, isPost, sent == RpcResponseStatus.Ok));
                    }
                    catch (Exception)
                    {
                        // The message has gone, or has failed for a reason of its own, whatever its callback does
                    }
                }
            }
        }

        // Writes a message's packets. Returns Ok once the whole message is in the channel; TimedOut if the send lock or room
        // for a packet did not come in time; Closed if this instance is disposed or the channel's owner has closed it; Cancelled
        // if the message is a reply and its request's cancel, which sets cancellation, arrived while the reply waited. Hints go
        // in every packet, after a header that is longer for them; with none, the header is 32 bytes
        RpcResponseStatus WritePackets(MessageType msgType, ushort flags, int hints, ulong msgId, byte[] msg, ulong responseMsgId, int timeout, long sending, HandlerCancellation cancellation)
        {
            // Dispose sets the property to null, and closes the buffer only under the send lock
            var writeBuffer = WriteBuffer;
            if (Disposed || writeBuffer == null)
            {
                return RpcResponseStatus.Closed;
            }

            // A request waits for the send lock and for room up to the caller's timeout. A reply, a cancel, or a request
            // that does not wait for its response (a timeout of 0), waits for room up to 1 s a packet. A request that wants no
            // reply has nothing to wait for but these, so its timeout of 0 does not wait at all
            var waitsForCaller = msgType == MessageType.RpcRequest && (timeout > 0 || timeout == Timeout.Infinite || (hints & RpcPacketHeader.NoReply) != 0);

            // Send the request packets
            var locked = false;
            // The send fields as this send found them. Code that runs while a send waits for room can send again on the same
            // thread, as a wait on an STA thread runs COM calls, and the outer send gets its packet back when the inner one ends
            var outerHeader = default(RpcPacketHeader);
            var outerHints = 0;
            byte[] outerPayload = null;
            try
            {
                if (waitsForCaller)
                {
                    locked = Monitor.TryEnter(lock_sendQ) || Monitor.TryEnter(lock_sendQ, RemainingTimeout(timeout, sending));
                }
                else
                {
                    Monitor.Enter(lock_sendQ, ref locked);
                }

                if (!locked)
                {
                    if (!Disposed)
                    {
                        Statistics.Timeout();
                        return RpcResponseStatus.TimedOut;
                    }
                    return RpcResponseStatus.Closed;
                }

                outerHeader = sendHeader;
                outerHints = sendHints;
                outerPayload = sendPayload;

                // Nothing more is sent once Dispose has begun
                if (Disposed)
                {
                    return RpcResponseStatus.Closed;
                }

                // The packet for writePacket: the header, the hints, and msg. The message goes in packets of as many bytes as a node holds
                // after the header, each full but the last; an empty message is one packet with no bytes
                int payloadSize = msg?.Length ?? 0;
                int headerLength = hints == 0 ? RpcPacketHeader.Size : RpcPacketHeader.SizeWithHints;
                int packetRoom = msgBufferLength - (headerLength - protocolLength);
                sendHeader = new RpcPacketHeader
                {
                    HeaderLength = (byte)headerLength,
                    MsgType = msgType,
                    Flags = flags,
                    PayloadSize = payloadSize,
                    MsgId = msgId,
                    ResponseId = responseMsgId
                };
                sendHints = hints;
                sendPayload = msg;

                int offset = 0;
                while (true)
                {
                    if (writeBuffer.ShuttingDown || Disposed)
                    {
                        return RpcResponseStatus.Closed;
                    }
                    if (CallerGone(cancellation))
                    {
                        return RpcResponseStatus.Cancelled;
                    }

                    int left = payloadSize - offset;
                    int packetLength = left > packetRoom ? packetRoom : left;
                    if (packetLength < 0 || (packetLength == 0 && left > 0))
                    {
                        // A node with no room for the message after the header, in rings an opener found that no RpcBuffer
                        // owner made: fail before writing anything, with the error that copying the header into a node
                        // smaller than it gave
                        throw new ArgumentException("The structure does not fit in the buffer from startIndex.");
                    }
                    sendHeader.PayloadOffset = offset;
                    sendHeader.PacketLength = packetLength;

                    Statistics.StartWaitWrite();

                    // Write at once if there is room; otherwise wait for it in slices, so that a Dispose, the channel's owner
                    // closing it, or the cancel of the request that a reply answers, ends the wait
                    var bytes = writeBuffer.Write(writePacket, 0);
                    var waiting = bytes == 0 ? Stopwatch.GetTimestamp() : 0;
                    while (bytes == 0 && !Disposed && !writeBuffer.ShuttingDown)
                    {
                        var wait = waitsForCaller ? RemainingTimeout(timeout, sending) : RemainingTimeout(1000, waiting);
                        var lastSlice = wait >= 0 && wait <= roomWaitSliceMs;
                        var slice = lastSlice ? wait : roomWaitSliceMs;
                        if (cancellation == null)
                        {
                            bytes = writeBuffer.Write(writePacket, slice);
                        }
                        else
                        {
                            try
                            {
                                // Looks at the token after each wait, before it takes a node
                                writeBuffer.TryWrite((node, room) => WritePacket(node), out bytes, TimeSpan.FromMilliseconds(slice), cancellation.CallerGone.Token);
                            }
                            catch (OperationCanceledException)
                            {
                                return RpcResponseStatus.Cancelled;
                            }
                        }
                        if (lastSlice)
                        {
                            break;
                        }
                    }

                    if (bytes == 0)
                    {
                        // No room in time: fail the message rather than send the rest of it with a packet missing
                        if (!Disposed && !writeBuffer.ShuttingDown)
                        {
                            Statistics.Timeout();
                            return RpcResponseStatus.TimedOut;
                        }
                        return RpcResponseStatus.Closed;
                    }

                    Statistics.WritePacket(bytes - headerLength);

                    offset += packetLength;
                    if (offset >= payloadSize)
                    {
                        break;
                    }
                }
            }
            finally
            {
                if (locked)
                {
                    // An outer send on this thread gets its packet back. Otherwise the fields go back to holding no caller's
                    // array, so that none is kept once its send ends
                    sendHeader = outerHeader;
                    sendHints = outerHints;
                    sendPayload = outerPayload;
                    Monitor.Exit(lock_sendQ);
                }
            }

            return RpcResponseStatus.Ok;
        }

        // Writes the send loop's packet into a node of the write buffer: the header, its hints if it has any, then the packet's
        // bytes straight from the caller's array. Returns the bytes written. The ring calls it only once it has a node, under the send lock
        int WritePacket(IntPtr node)
        {
            FastStructure<RpcPacketHeader>.StructureToPtr(ref sendHeader, node);

            if (sendHeader.HeaderLength >= RpcPacketHeader.SizeWithHints)
            {
                Marshal.WriteInt32(node, RpcPacketHeader.HintsOffset, sendHints);
            }

            if (sendHeader.PacketLength > 0)
            {
                FastStructure.WriteBytes(node + sendHeader.HeaderLength, sendPayload, sendHeader.PayloadOffset, sendHeader.PacketLength);
            }

            return sendHeader.HeaderLength + sendHeader.PacketLength;
        }

        static int RemainingTimeout(int timeout, long started)
        {
            return timeout < 0 ? timeout : (int)Math.Max(0, timeout - (Stopwatch.GetTimestamp() - started) * 1000 / Stopwatch.Frequency);
        }

#pragma warning disable CS0618 // RpcRequest and the members that take it are obsolete for callers, and still RpcBuffer's own
        // Completes a request, from the read thread or Dispose, unless its timeout or cancellation came first. Code
        // awaiting the response runs on the thread pool: ResponseReady runs its continuations asynchronously, and on
        // .NET Framework 4.5, which cannot, the completion itself moves to the pool. A request from a blocking
        // RemoteRequest completes where it is, as its caller has no code to run there
        void CompleteRequest(RpcRequest request, RpcResponse response, bool countIfLate)
        {
            request.IsSuccess = response.Success;
#if !(NET46_OR_GREATER || NETSTANDARD || NETCOREAPP)
            if (request.ContinuesOnThreadPool)
            {
                Task.Run(() => TryCompleteRequest(request, response, countIfLate));
                return;
            }
#endif
            TryCompleteRequest(request, response, countIfLate);
        }

        void TryCompleteRequest(RpcRequest request, RpcResponse response, bool countIfLate)
        {
            if (!request.ResponseReady.TrySetResult(response) && countIfLate)
            {
                // Its request timed out or was cancelled meanwhile
                Statistics.DiscardResponse(request.MsgId);
            }
        }

        private RpcRequest partialRequest; // the incoming request still missing packets, used by the read thread only
#pragma warning restore CS0618

        void ReadThread()
        {
#pragma warning disable CS0618 // RpcRequest and the members that take it are obsolete for callers, and still RpcBuffer's own
            try
            {
                // Work with Local Variable to prevent NPE after dispose  
                CircularBuffer l_TempReadBuffer = ReadBuffer;
                int nodeSize = l_TempReadBuffer.NodeBufferSize; // a packet's header and bytes fit in its node
                var header = new RpcPacketHeader(); // the packet being read, whose message is dropped if handling it fails
                var handling = false; // whether a fault came from handling a packet, rather than from the ring itself

                // Made once: the delegate that handles a packet, and the one the ring calls, which clears handling after it
                Func<IntPtr, int> readPacket = (ptr) =>
                {
                    header = FastStructure<RpcPacketHeader>.PtrToStructure(ptr);
                    handling = true;

                    // A header that does not describe a packet in this node drops its message, with no reply. Each comparison
                    // is written so that it cannot overflow
                    if (header.HeaderLength < protocolLength || header.PacketLength < 0 || header.PacketLength > nodeSize - header.HeaderLength ||
                        header.PayloadSize < 0 || header.PayloadOffset < 0 || header.PacketLength > header.PayloadSize - header.PayloadOffset ||
                        (header.PacketLength == 0 && header.PayloadSize != 0))
                    {
                        DropMessage(header);
                        return protocolLength;
                    }

                    // The peer sends one message at a time, so the first packet of a message means
                    // that the request still missing packets will not get them
                    if (header.PayloadOffset == 0 && partialRequest != null)
                    {
                        IncomingRequests.TryRemove(partialRequest.MsgId, out RpcRequest abandoned);
                        partialRequest = null;
                    }

                    // A cancel names a request whose caller has stopped waiting. It is never answered, whatever it names
                    if (header.MsgType == MessageType.Cancel && header.Flags == 0)
                    {
                        if (header.PayloadOffset == 0)
                        {
                            Statistics.MessageReceived(MessageType.Cancel, 0);
                            CancelRequest(header.ResponseId);
                        }
                        Statistics.ReadPacket(header.PacketLength);
                        return header.HeaderLength + header.PacketLength;
                    }

                    // A message this version does not understand, of a type it does not know or a request or a cancel with a flag, runs no
                    // handler. Its first packet gets the not-understood reply; its other packets are skipped, as are all of one
                    // whose first packet was lost
                    var isReply = header.MsgType == MessageType.RpcResponse || header.MsgType == MessageType.ErrorInRpc;
                    if (!isReply && (header.MsgType != MessageType.RpcRequest || header.Flags != 0))
                    {
                        if (header.PayloadOffset == 0)
                        {
                            StartNotUnderstoodReply(header.MsgId);
                        }
                        Statistics.ReadPacket(header.PacketLength);
                        return header.HeaderLength + header.PacketLength;
                    }

                    RpcRequest request = null;
                    if (isReply)
                    {
                        if (!Requests.TryGetValue(header.ResponseId, out request))
                        {
                            if ((header.ResponseId & noReplyIdBit) != 0)
                            {
                                // It answers a message that wanted no reply, as SharedMemory 2.4.0 does. Counted once,
                                // whatever its packets
                                if (header.PayloadOffset == 0)
                                {
                                    Statistics.IgnoreReply();
                                }
                                return protocolLength;
                            }

                            // The response received does not have a  matching message that was sent
                            Statistics.DiscardResponse(header.ResponseId);
                            return protocolLength;
                        }

                        // A reply with a flag this version does not know fails its request. Like every reply, it is not
                        // answered, so that two ends never answer each other's replies
                        int knownFlags = header.MsgType == MessageType.ErrorInRpc ? RpcPacketHeader.NotUnderstood | RpcPacketHeader.ErrorDetail : 0;
                        if ((header.Flags & ~knownFlags) != 0)
                        {
                            DropMessage(header);
                            Statistics.ReadPacket(header.PacketLength);
                            return header.HeaderLength + header.PacketLength;
                        }
                    }
                    else if (header.PayloadOffset == 0)
                    {
                        request = IncomingRequests.GetOrAdd(header.MsgId, new RpcRequest
                        {
                            MsgId = header.MsgId
                        });
                    }
                    else if (!IncomingRequests.TryGetValue(header.MsgId, out request))
                    {
                        // The start of this message was lost or discarded
                        return protocolLength;
                    }

                    // Each packet starts where the one before it ended, and gives the size its message's first packet gave.
                    // Otherwise a packet was lost or the message is damaged: drop the message, and fail the request it answers.
                    // So is a message whose array is shorter than what arrived or longer than its size, which only a subclass
                    // that set Data itself makes
                    if (header.PayloadOffset != request.BytesReceived ||
                        (header.PayloadOffset > 0 && (header.PayloadSize != request.PayloadSize ||
                            request.Data.Length < header.PayloadOffset || request.Data.Length > request.PayloadSize)))
                    {
                        DropMessage(header);
                        Statistics.ReadPacket(header.PacketLength);
                        return header.HeaderLength + header.PacketLength;
                    }

                    // The first packet allocates the message's size, or 1 MiB if it claims more, so that one packet cannot make
                    // this end allocate what it claims. A packet that does not fit doubles the array, never past that size,
                    // so the last packet leaves it exactly that long
                    if (header.PayloadOffset == 0)
                    {
                        request.PayloadSize = header.PayloadSize;
                        // The hints count on a message's first packet. One this version does not know is ignored, as is any
                        // on a reply
                        request.NoReply = !isReply && header.HeaderLength >= RpcPacketHeader.SizeWithHints &&
                            (Marshal.ReadInt32(ptr, RpcPacketHeader.HintsOffset) & RpcPacketHeader.NoReply) != 0;
                        if (header.PayloadSize > 0)
                        {
                            request.Data = new byte[Math.Min(header.PayloadSize, firstAllocationLimit)];
                        }
                    }

                    if (header.PacketLength > 0)
                    {
                        var data = request.Data;
                        int end = header.PayloadOffset + header.PacketLength; // at most PayloadSize, as checked above
                        if (end > data.Length)
                        {
                            var grown = new byte[(int)Math.Min(request.PayloadSize, Math.Max(end, 2L * data.Length))];
                            Buffer.BlockCopy(data, 0, grown, 0, header.PayloadOffset);
                            request.Data = data = grown;
                        }
                        FastStructure.ReadBytes(data, ptr + header.HeaderLength, header.PayloadOffset, header.PacketLength);
                    }

                    request.BytesReceived += header.PacketLength;
                    var complete = request.BytesReceived == header.PayloadSize;
                    if (!isReply)
                    {
                        partialRequest = complete ? null : request;
                    }

                    if (complete)
                    {
                        if (isReply)
                        {
                            Requests.TryRemove(request.MsgId, out RpcRequest removed);
                        }
                        else
                        {
                            IncomingRequests.TryRemove(request.MsgId, out RpcRequest removed);
                        }

                        // Full message is ready

                        Statistics.MessageReceived(header.MsgType, request.Data?.Length ?? 0);

                        if (header.MsgType == MessageType.RpcResponse)
                        {
                            CompleteRequest(request, new RpcResponse(true, request.Data), true);
                        }
                        else if (header.MsgType == MessageType.ErrorInRpc)
                        {
                            // An error flagged as carrying its text gives the text, and no data. Any other error's payload,
                            // which only a subclass sends, is the response's data, as it was before the flag
                            var status = (header.Flags & RpcPacketHeader.NotUnderstood) != 0 ? RpcResponseStatus.NotUnderstood : RpcResponseStatus.RemoteError;
                            var failure = (header.Flags & RpcPacketHeader.ErrorDetail) != 0
                                ? new RpcResponse(status, null, request.Data == null ? string.Empty : Encoding.UTF8.GetString(request.Data))
                                : new RpcResponse(status, request.Data);
                            CompleteRequest(request, failure, true);
                        }
                        else if (header.MsgType == MessageType.RpcRequest)
                        {
                            if (request.NoReply)
                            {
                                Statistics.PostReceived();
                            }
                            StartHandling(request);
                        }
                    }

                    Statistics.ReadPacket(header.PacketLength);

                    return header.HeaderLength + header.PacketLength;
                };
                Func<IntPtr, int> readNode = (ptr) =>
                {
                    try
                    {
                        return readPacket(ptr);
                    }
                    finally
                    {
                        // A fault after this, in giving the node back, is the ring's
                        handling = false;
                    }
                };

                while (!Disposed && !l_TempReadBuffer.ShuttingDown)
                {
                    try
                    {
                        handling = false;
                        Statistics.StartWaitRead();
                        l_TempReadBuffer.Read(readNode, readWaitMs);
                    }
                    catch (Exception) when (handling)
                    {
                        // Handling the packet failed, as on a malformed header: drop its message and read on. A fault
                        // in the ring itself still ends the read thread, which would otherwise meet it again at once
                        DropMessage(header);
                    }
                }
            }
#pragma warning restore CS0618
            finally
            {
                // Dispose closes the buffers once the read thread has stopped
                readStopped.Set();
            }
        }

#pragma warning disable CS0618 // RpcRequest and the members that take it are obsolete for callers, and still RpcBuffer's own
        // Runs a complete request's handler on the thread pool, since it can take some time. A method of its own, so that
        // reading a packet makes no closure for it
        void StartHandling(RpcRequest request)
        {
            if (handlerCancellations != null)
            {
                AddHandlerCancellation(request);
            }

            if (handlerQueue != null)
            {
                EnqueueHandling(request);
                return;
            }

            Task.Run(async () =>
            {
                try
                {
                    await ProcessCallHandler(request).ConfigureAwait(false);
                }
                catch(Exception ex)
                {
                    // Ignore Object Disposed and Invalid Operation Exceptions
                    // because the other side of the rpc buffers may 
                    // not know if this Buffer is shutting down or disposed
                    if (!(ex is ObjectDisposedException || ex is InvalidOperationException))
                    {
                        throw;
                    }
                }
            });
        }

        // Gives a complete request its token source, before its handler can start
        void AddHandlerCancellation(RpcRequest request)
        {
            HandlerCancellation cancellation;
            bool disposed;
            lock (handlerCancellations)
            {
                // Dispose sets the flag and then empties the table, so a source added before that is cancelled there
                disposed = Disposed;
                if (!handlerCancellations.TryGetValue(request.MsgId, out cancellation))
                {
                    cancellation = new HandlerCancellation();
                    if (!disposed)
                    {
                        handlerCancellations.Add(request.MsgId, cancellation);
                    }
                }
                cancellation.Requests++;
            }
            request.Cancellation = cancellation;

            if (disposed)
            {
                CancelHandler(cancellation);
            }
        }

        // A request has been handled, or skipped: its id is forgotten, unless another request that has it is unfinished
        void RemoveHandlerCancellation(RpcRequest request)
        {
            lock (handlerCancellations)
            {
                if (--request.Cancellation.Requests == 0)
                {
                    handlerCancellations.Remove(request.MsgId);
                }
            }
        }
#pragma warning restore CS0618

        // A cancel has arrived for a request. Unless its handler takes a token and has not finished, there is nothing to do
        void CancelRequest(ulong msgId)
        {
            if (handlerCancellations == null)
            {
                return;
            }

            HandlerCancellation cancellation;
            lock (handlerCancellations)
            {
                if (!handlerCancellations.TryGetValue(msgId, out cancellation))
                {
                    return;
                }
            }
            cancellation.CallerGone.Cancel();
            CancelHandler(cancellation);
        }

        // Cancels a handler's token, on the thread pool: what waits on the token, the rest of the handler included, can run
        // inside the call, and neither the read thread nor the caller of Dispose is to run it
        static void CancelHandler(CancellationTokenSource cancellation)
        {
#if NET10_0_OR_GREATER
            // The token is cancelled when this returns, even if every thread of the pool is busy, as when handlers that wait for
            // their tokens hold them all. Reading the exception marks it as seen: what the program registered on the token threw
            cancellation.CancelAsync().ContinueWith(callbacks => callbacks.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
#else
            Task.Run(() =>
            {
                try
                {
                    cancellation.Cancel();
                }
                catch (AggregateException)
                {
                    // What the program registered on the token threw
                }
            });
#endif
        }

#pragma warning disable CS0618 // RpcRequest and the members that take it are obsolete for callers, and still RpcBuffer's own
        // Ordered dispatch: adds a complete request to the queue, and starts the pump if it is not running. The read thread
        // calls it and never waits here: the pump holds the lock only to take a request
        void EnqueueHandling(RpcRequest request)
        {
            bool start;
            lock (handlerQueue)
            {
                if (Disposed)
                {
                    return;
                }
                handlerQueue.Enqueue(request);
                Volatile.Write(ref queuedRequests, handlerQueue.Count);
                start = !handlerPumpRunning;
                handlerPumpRunning = true;
            }

            if (start)
            {
                Task.Run(pumpHandlers);
            }
        }
#pragma warning restore CS0618

        // Ordered dispatch: runs the queued requests one at a time on the thread pool, each handler and its reply before the
        // next, until the queue is empty. Whatever one request does, a handler that throws or a reply that cannot be sent, ends
        // that request only
        async Task PumpHandlers()
        {
#pragma warning disable CS0618 // RpcRequest and the members that take it are obsolete for callers, and still RpcBuffer's own
            while (true)
            {
                RpcRequest request;
                lock (handlerQueue)
                {
                    if (Disposed)
                    {
                        handlerQueue.Clear();
                    }
                    if (handlerQueue.Count == 0)
                    {
                        Volatile.Write(ref queuedRequests, 0);
                        handlerPumpRunning = false;
                        return;
                    }
                    request = handlerQueue.Dequeue();
                    Volatile.Write(ref queuedRequests, handlerQueue.Count);
                }

                try
                {
                    await ProcessCallHandler(request).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Its reply could not be sent, as when this instance is disposed or the channel is closed
                }

                // What follows the await of an asynchronous handler runs on the thread that completed the handler's task, and
                // that can be a thread of the program's own, inside its call to SetResult. The rest of the queue is not that
                // thread's to run: it goes back to the thread pool, and the pump stays marked as running
                if (!Thread.CurrentThread.IsThreadPoolThread)
                {
                    _ = Task.Run(pumpHandlers);
                    return;
                }
            }
#pragma warning restore CS0618
        }

        // Answers a message this version does not understand: an error flagged NotUnderstood, with no payload. It goes from the
        // thread pool, as a handler's reply does, since a read thread that waited for room in the other ring, while the peer's
        // read thread waited for room in this one, would stall both. A subclass's SendMessage, which cannot carry the flag, does
        // not see it
        void StartNotUnderstoodReply(ulong msgId)
        {
            Task.Run(() => WriteMessage(MessageType.ErrorInRpc, RpcPacketHeader.NotUnderstood, 0, NextMessageId(), null, msgId, defaultTimeoutMs, Stopwatch.GetTimestamp()));
        }

        // Drops the message of a packet that could not be handled, and fails the request that a dropped response answers
        void DropMessage(RpcPacketHeader header)
        {
#pragma warning disable CS0618 // RpcRequest and the members that take it are obsolete for callers, and still RpcBuffer's own
            if (partialRequest != null)
            {
                IncomingRequests.TryRemove(partialRequest.MsgId, out RpcRequest abandoned);
                partialRequest = null;
            }

            RpcRequest dropped;
            if (header.MsgType == MessageType.RpcResponse || header.MsgType == MessageType.ErrorInRpc)
            {
                if (Requests.TryRemove(header.ResponseId, out dropped))
                {
                    CompleteRequest(dropped, new RpcResponse(false, null), false);
                }
            }
            else
            {
                IncomingRequests.TryRemove(header.MsgId, out dropped);
            }
#pragma warning restore CS0618
        }

#pragma warning disable CS0618 // RpcRequest and the members that take it are obsolete for callers, and still RpcBuffer's own
        async Task ProcessCallHandler(RpcRequest request, CancellationToken cancellationToken = default)
        {
            var cancellation = request.Cancellation;
            var handlerToken = cancellation?.Token ?? CancellationToken.None;
            try
            {
                if (CallerGone(cancellation))
                {
                    // Cancelled while it waited for its turn
                    return;
                }

                byte[] result = null;
                var handled = true;
                Interlocked.Increment(ref runningHandlers);
                try
                {
                    if (RemoteCallHandler != null)
                    {
                        RemoteCallHandler(request.MsgId, request.Data);
                    }
                    else if (AsyncRemoteCallHandler != null)
                    {
                        await AsyncRemoteCallHandler(request.MsgId, request.Data).ConfigureAwait(false);
                    }
                    else if (RemoteCallHandlerWithResult != null)
                    {
                        result = RemoteCallHandlerWithResult(request.MsgId, request.Data);
                    }
                    else if (AsyncRemoteCallHandlerWithResult != null)
                    {
                        result = await AsyncRemoteCallHandlerWithResult(request.MsgId, request.Data)
                            .ConfigureAwait(false);
                    }
                    else if (cancellableHandler != null)
                    {
                        cancellableHandler(request.MsgId, request.Data, handlerToken);
                    }
                    else if (asyncCancellableHandler != null)
                    {
                        await asyncCancellableHandler(request.MsgId, request.Data, handlerToken).ConfigureAwait(false);
                    }
                    else if (cancellableHandlerWithResult != null)
                    {
                        result = cancellableHandlerWithResult(request.MsgId, request.Data, handlerToken);
                    }
                    else if (asyncCancellableHandlerWithResult != null)
                    {
                        result = await asyncCancellableHandlerWithResult(request.MsgId, request.Data, handlerToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        // An instance with no handler answers nothing
                        handled = false;
                    }
                }
                finally
                {
                    Interlocked.Decrement(ref runningHandlers);
                }

                if (handled && WantsReply(request, cancellation))
                {
                    await SendMessage(MessageType.RpcResponse, CreateReply(cancellation), result, request.MsgId, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                if (!WantsReply(request, cancellation))
                {
                    return;
                }

                if (errorDetail == RpcErrorDetail.None)
                {
                    await SendMessage(MessageType.ErrorInRpc, CreateReply(cancellation), null, request.MsgId)
                        .ConfigureAwait(false);
                }
                else
                {
                    SendErrorWithDetail(request.MsgId, ex, cancellation);
                }
            }
            finally
            {
                if (cancellation != null)
                {
                    RemoveHandlerCancellation(request);
                }
            }
        }

        // A response or an error, which is held back if its request's cancel arrives while it waits to be written
        RpcRequest CreateReply(HandlerCancellation cancellation)
        {
            var reply = CreateMessageRequest();
            reply.Cancellation = cancellation;
            return reply;
        }

        static bool CallerGone(HandlerCancellation cancellation)
        {
            return cancellation != null && cancellation.CallerGone.IsCancellationRequested;
        }

        // Whether the sender of a request waits for its response or error: not if it was posted, nor once its cancel has arrived
        static bool WantsReply(RpcRequest request, HandlerCancellation cancellation)
        {
            return !request.NoReply && !CallerGone(cancellation);
        }
#pragma warning restore CS0618

        // Answers a request whose handler threw with an error that carries the exception's text, flagged ErrorDetail. It is
        // written directly, as the not-understood reply is, and not through SendMessage, which cannot carry the flag: an
        // override that forwarded the payload in a message of its own would send the text unflagged, and a caller on an
        // earlier version would take it for the response's data
        void SendErrorWithDetail(ulong msgId, Exception exception, HandlerCancellation cancellation)
        {
            var text = ErrorText(exception, errorDetail == RpcErrorDetail.Full, msgBufferLength);
            WriteMessage(MessageType.ErrorInRpc, RpcPacketHeader.ErrorDetail, 0, NextMessageId(), text, msgId, defaultTimeoutMs, Stopwatch.GetTimestamp(), cancellation);
        }

        // An exception's text as UTF-8, with no byte-order mark: its type and message, or with full its ToString(). At most
        // maxBytes long, so that it fits one packet, and cut at the end of a character. It never throws: an error that could not
        // build its text would not be sent, and the caller would wait out its timeout
        internal static byte[] ErrorText(Exception exception, bool full, int maxBytes)
        {
            if (maxBytes <= 0)
            {
                // A packet with no room for a payload, as on rings whose nodes hold a header and nothing more
                return new byte[0];
            }

            string text;
            try
            {
                text = full ? exception.ToString() : exception.GetType().FullName + ": " + exception.Message;
            }
            catch (Exception)
            {
                // An exception whose own Message or ToString throws
                text = null;
            }
            if (text == null)
            {
                // Or whose ToString returns null
                text = exception.GetType().FullName ?? string.Empty;
            }

            // A character takes at least one byte, so no more than maxBytes characters can fit. This bounds the encoding of
            // a very long text; the cut does not split a surrogate pair
            if (text.Length > maxBytes)
            {
                text = text.Substring(0, char.IsHighSurrogate(text[maxBytes - 1]) ? maxBytes - 1 : maxBytes);
            }

            var bytes = Encoding.UTF8.GetBytes(text);
            if (bytes.Length <= maxBytes)
            {
                return bytes;
            }

            // Back to the start of the character that crosses the limit: its first byte is the one that is not 10xxxxxx
            int length = maxBytes;
            while (length > 0 && (bytes[length] & 0xC0) == 0x80)
            {
                length--;
            }
            var cut = new byte[length];
            Buffer.BlockCopy(bytes, 0, cut, 0, length);
            return cut;
        }

        #region IDisposable

        /// <summary>
        /// Checks that the object has not been disposed, and that the underlying buffers are not shutting down.
        /// </summary>
        /// <exception cref="ObjectDisposedException">Thrown if this object has been disposed</exception>
        /// <exception cref="InvalidOperationException">Thrown if the underlying buffers have been closed by the channel owner</exception>
        protected void ThrowIfDisposedOrShutdown()
        {
            // Dispose closes the buffers only once no call here is looking at them. The exception is thrown after
            // that, so that Dispose does not wait for the caller's handlers
            Exception failure = null;
            Interlocked.Increment(ref buffersInUse);
            try
            {
                if (Disposed)
                {
                    failure = new ObjectDisposedException("RpcBuffer");
                }
                else if (ReadBuffer.ShuttingDown || WriteBuffer.ShuttingDown)
                {
                    failure = new InvalidOperationException("Channel owner has closed buffers");
                }
            }
            finally
            {
                Interlocked.Decrement(ref buffersInUse);
            }

            if (failure != null)
            {
                throw failure;
            }
        }

        /// <summary>
        /// Closes the channel. Requests still waiting for a response complete at once, with <see cref="RpcResponse.Success"/> false
        /// and <see cref="RpcResponse.Status"/> <see cref="RpcResponseStatus.Closed"/>.
        /// Waits up to about 1 s in all for the thread that reads the buffer to stop and for a send under way to end, then closes the
        /// buffers; past that, they close in the background once they are free (see <see cref="DisposeFinished"/>). It does not wait
        /// for request handlers still running, so their replies may not be sent. Requests still waiting for their handler under
        /// <see cref="RpcDispatch.Ordered"/> are dropped. The token of each handler that takes one and is still running is cancelled,
        /// on a thread-pool thread.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
        }

        /// <summary>
        /// IDisposable pattern - dispose of managed/unmanaged resources
        /// </summary>
        /// <param name="disposeManagedResources">true to dispose of managed resources as well as unmanaged.</param>
        protected virtual void Dispose(bool disposeManagedResources)
        {
            if (!disposeManagedResources)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
            {
                // Another call is disposing: wait for it, as for this one
                SpinWait.SpinUntil(() => DisposeFinished, disposeWaitMs);
                return;
            }

            // Requests still waiting for their handler do not get it
            if (handlerQueue != null)
            {
                lock (handlerQueue)
                {
                    handlerQueue.Clear();
                    Volatile.Write(ref queuedRequests, 0);
                }
            }

            // The handlers still running that take a token are told
            if (handlerCancellations != null)
            {
                HandlerCancellation[] handling;
                lock (handlerCancellations)
                {
                    handling = new HandlerCancellation[handlerCancellations.Count];
                    handlerCancellations.Values.CopyTo(handling, 0);
                    handlerCancellations.Clear();
                }
                foreach (var cancellation in handling)
                {
                    CancelHandler(cancellation);
                }
            }

#pragma warning disable CS0618 // RpcRequest and the members that take it are obsolete for callers, and still RpcBuffer's own
            // Requests still waiting for a response get none now
            foreach (var pending in Requests)
            {
                if (Requests.TryRemove(pending.Key, out RpcRequest failed))
                {
                    CompleteRequest(failed, new RpcResponse(RpcResponseStatus.Closed, null), false);
                }
            }
#pragma warning restore CS0618

            // The read thread stops at its next wait for a packet, and a send at its next wait for room. Neither runs
            // user code, so this seldom takes long; if it does, the buffers close once both have let go
            if (!TryDisposeManagedResources(disposeWaitMs))
            {
                Task.Run(() => TryDisposeManagedResources(Timeout.Infinite));
            }
        }

        // Closes the buffers and the election mutexes, once the read thread has stopped, no send is under way and no caller
        // is checking them in ThrowIfDisposedOrShutdown. Disposed is set first, so no new caller looks at them
        private bool TryDisposeManagedResources(int timeout)
        {
            var started = Stopwatch.GetTimestamp();
            if (!readStopped.Wait(timeout))
            {
                return false;
            }

            var locked = false;
            try
            {
                Monitor.TryEnter(lock_sendQ, RemainingTimeout(timeout, started), ref locked);
                if (!locked || !SpinWait.SpinUntil(() => Volatile.Read(ref buffersInUse) == 0, RemainingTimeout(timeout, started)))
                {
                    return false;
                }

                // Disconnect handle to prevent processing
                RemoteCallHandler = null;
                AsyncRemoteCallHandler = null;
                RemoteCallHandlerWithResult = null;
                AsyncRemoteCallHandlerWithResult = null;
                cancellableHandler = null;
                asyncCancellableHandler = null;
                cancellableHandlerWithResult = null;
                asyncCancellableHandlerWithResult = null;

                if (WriteBuffer != null)
                {
                    WriteBuffer.Dispose();
                    WriteBuffer = null;
                }

                if (ReadBuffer != null)
                {
                    ReadBuffer.Dispose();
                    ReadBuffer = null;
                }

                // 2.3's name closes first: an instance elected once the election mutex is gone must find it free, or it takes
                // this channel for one that 2.3 holds
                if (previousElectionMutex != null)
                {
                    previousElectionMutex.Close();
                    previousElectionMutex = null;
                }

                if (electionMutex != null)
                {
                    electionMutex.Close();
                    electionMutex.Dispose();
                    electionMutex = null;
                }
#if NET10_0_OR_GREATER
                // On Linux and macOS the election file, after the buffers, as the mutex on Windows
                if (electionFile != null)
                {
                    electionFile.Dispose();
                    electionFile = null;
                }
#endif

                // Mark as DisposeFinished
                Interlocked.Exchange(ref _disposed, 2);
                return true;
            }
            finally
            {
                if (locked)
                {
                    Monitor.Exit(lock_sendQ);
                }
            }
        }

        #endregion

#if NET10_0_OR_GREATER
        /// <summary>
        /// The election on Linux and macOS: creates the channel's election file, <paramref name="electionName"/>, as a buffer's file is created,
        /// in <paramref name="folder"/>, and holds it if this instance published it.
        /// </summary>
        /// <param name="electionName">The file's name: the channel's, and the election mutex's suffix.</param>
        /// <param name="folder">The folder of <see cref="RpcBufferOptions.UnixDirectory"/>, ending in <c>/</c>, or null for /dev/shm and
        /// /var/tmp.</param>
        /// <returns>True if this instance published the file and is the owner; false if another instance holds it, and this one is the opener.</returns>
        /// <remarks>
        /// <para>The file is the one a buffer named <paramref name="electionName"/> would have: on Linux in /dev/shm or the folder, of 0 bytes, and
        /// on macOS a lock file under /var/tmp or the folder naming an object of 1 byte, since an object of 0 bytes cannot be mapped there. So the
        /// election follows the buffers' rules: <c>Local\X</c> and <c>X</c> are one channel, <c>Global\X</c> is the machine's, names that differ
        /// only in case are two channels, a long name is cut and hashed, and a file that nobody holds, left by an owner that was killed, is
        /// replaced. Nothing in it depends on the .NET runtime or on the process's environment, so the two ends of a channel find each other
        /// whatever their .NET 10 patch, <c>XDG_RUNTIME_DIR</c> or <c>TMPDIR</c>.</para>
        /// <para>Only the owner holds the file: <see cref="Dispose()"/> closes it after the buffers, or else its finaliser or the process's normal
        /// exit does. An opener lets go of it at once, as an opener on Windows closes its handle on the election mutex. The file belongs to the
        /// process rather than to a thread, so an owner disposed on any thread leaves the channel to the next RpcBuffer.</para>
        /// </remarks>
        bool CreateUnixElectionFile(string electionName, string folder)
        {
            if (LinuxSharedFile.IsSupported)
            {
                LinuxSharedFile linuxFile = LinuxSharedFile.TryCreate(electionName, 0, folder);
                if (linuxFile == null)
                    return false;
                linuxFile.CloseAtExit();
                electionFile = linuxFile;
                return true;
            }
            if (MacSharedObject.IsSupported)
            {
                MacSharedObject macObject = MacSharedObject.TryCreate(electionName, 1, folder);
                if (macObject == null)
                    return false;
                macObject.CloseAtExit();
                electionFile = macObject;
                return true;
            }
            throw PlatformSupport.NotSupported("named shared memory");
        }
#endif
    }
}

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
    /// How an <see cref="RpcBuffer"/> runs its handler for the requests it receives.
    /// </summary>
    public enum RpcDispatch
    {
        /// <summary>
        /// Each request's handler starts on the thread pool as soon as the request has arrived, so handlers can run at the same
        /// time and in any order. What every RpcBuffer did before SharedMemory 2.5.0.
        /// </summary>
        Concurrent = 0,
        /// <summary>
        /// One handler at a time, in the order the requests arrived. The next handler starts once the one before it has finished
        /// and its reply has been written.
        /// </summary>
        Ordered = 1,
    }

    /// <summary>
    /// What an <see cref="RpcBuffer"/> tells the other end when its handler throws.
    /// </summary>
    public enum RpcErrorDetail
    {
        /// <summary>
        /// That it failed, and nothing else.
        /// </summary>
        None = 0,
        /// <summary>
        /// The exception's type and message, as "System.InvalidOperationException: the message".
        /// </summary>
        Message = 1,
        /// <summary>
        /// The exception's ToString(): type, message, inner exceptions and stack trace.
        /// </summary>
        Full = 2,
    }

    /// <summary>
    /// One message an <see cref="RpcBuffer"/> sent, or tried to send, as its <see cref="RpcBufferOptions.MessageSent"/> callback
    /// sees it.
    /// </summary>
    public readonly struct RpcMessageInfo
    {
        internal RpcMessageInfo(MessageType type, ulong messageId, ulong responseId, byte[] payload, bool isPost, bool sent)
        {
            Type = type;
            MessageId = messageId;
            ResponseId = responseId;
            Payload = payload;
            IsPost = isPost;
            Sent = sent;
        }

        /// <summary>
        /// The message's type.
        /// </summary>
        public MessageType Type { get; }

        /// <summary>
        /// The message's id.
        /// </summary>
        public ulong MessageId { get; }

        /// <summary>
        /// For a response or an error, the id of the request it answers; for a cancel, the id of the request it cancels;
        /// otherwise 0.
        /// </summary>
        public ulong ResponseId { get; }

        /// <summary>
        /// The message's payload, or null if it has none. It is the array the sender was given: do not change it.
        /// </summary>
        public byte[] Payload { get; }

        /// <summary>
        /// Whether the message is a request sent by <see cref="RpcBuffer.Post"/>, which asks for no reply.
        /// </summary>
        public bool IsPost { get; }

        /// <summary>
        /// Whether the whole message was written to the channel.
        /// </summary>
        public bool Sent { get; }
    }

    /// <summary>
    /// Options for an <see cref="RpcBuffer"/> channel, passed to its constructors that take options: the sizes of the channel's two
    /// circular buffers, on Linux and macOS the folder of its files, how this end runs its handler, what it tells the other
    /// end when its handler throws or its own calls stop waiting, and a method to call for each message it sends.
    /// </summary>
    /// <remarks>
    /// <para>A constructor reads the options once, when it runs, and checks them before it creates or opens anything, but for
    /// <see cref="BufferNodeCount"/>, which the owner's circular buffers check as it creates them. Changing an options object afterwards changes nothing about the instances already made with it, so one object can serve several
    /// constructors. The defaults give what the constructors without options do.</para>
    /// <para>Only the channel's owner, the first instance on it, uses <see cref="BufferCapacity"/> and <see cref="BufferNodeCount"/>:
    /// an opener takes its owner's sizes. Both ends use <see cref="UnixDirectory"/>: on Linux and macOS they meet only when both
    /// give the same folder, or both give none. <see cref="Dispatch"/>, <see cref="ErrorDetail"/>,
    /// <see cref="RemoteCancel"/> and <see cref="MessageSent"/> apply to the end that sets them, owner or opener, and the two ends
    /// need not agree.</para>
    /// </remarks>
    public class RpcBufferOptions
    {
        /// <summary>
        /// The size in bytes of each node of the channel's two circular buffers, from 256 bytes to 1 MB (1,048,576 bytes). Messages
        /// are split into packets that fit it, each with a header of 32 bytes. The default is 50,000. Every end checks the range,
        /// but only the owner's value is used: an opener takes its owner's.
        /// </summary>
        public int BufferCapacity { get; set; } = 50000;

        /// <summary>
        /// Owner only: the number of nodes in each of the channel's two circular buffers. The default is 10. An owner given fewer
        /// than 2 throws <see cref="ArgumentOutOfRangeException"/>, as its circular buffers refuse them. An opener takes its owner's.
        /// </summary>
        public int BufferNodeCount { get; set; } = 10;

        /// <summary>
        /// The folder that holds the channel's files on Linux, in place of /dev/shm: its election file, and its two circular
        /// buffers' files and their events', under the names they have in /dev/shm. On macOS it holds the lock folders, in place
        /// of /var/tmp. The default, null, keeps /dev/shm and /var/tmp. On Linux and macOS, the two ends of a channel meet only when
        /// both give the same folder, or both give none: an end with a folder and an end without one are on two channels, and each is the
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
        public string UnixDirectory { get; set; }

        /// <summary>
        /// How this end runs its handler for the requests it receives. The default, <see cref="RpcDispatch.Concurrent"/>, starts
        /// each on the thread pool as it arrives. <see cref="RpcDispatch.Ordered"/> runs one at a time, in the order they arrived.
        /// </summary>
        /// <remarks>
        /// <para>With <see cref="RpcDispatch.Ordered"/>, the next handler starts once the one before it has returned, or the task
        /// of an asynchronous handler has completed, and its reply has been written or could not be. Requests that arrive
        /// meanwhile wait in a queue with no limit, and <see cref="RpcBuffer.Dispose()"/> drops the ones still waiting. This
        /// end's own calls are answered while a handler runs.</para>
        /// <para>A handler must not wait on a call whose answer needs this end's handler again: when it calls the other end,
        /// and that end's handler calls back, the call back waits behind the handler that is waiting for it, until one of the
        /// two calls times out. Use <see cref="RpcDispatch.Concurrent"/> for handlers that call each other.</para>
        /// <para>A value that <see cref="RpcDispatch"/> does not define makes the constructor throw
        /// <see cref="ArgumentOutOfRangeException"/>.</para>
        /// </remarks>
        public RpcDispatch Dispatch { get; set; } = RpcDispatch.Concurrent;

        /// <summary>
        /// What this end tells the other end when its handler throws. The default, <see cref="RpcErrorDetail.None"/>, sends only
        /// that the request failed. The text crosses to the other process, so leave it at <see cref="RpcErrorDetail.None"/> when
        /// the two ends do not trust each other.
        /// </summary>
        /// <remarks>
        /// <para>With <see cref="RpcErrorDetail.Message"/> or <see cref="RpcErrorDetail.Full"/>, the caller at the other end reads
        /// the text in <see cref="RpcResponse.ErrorMessage"/>. <see cref="RpcErrorDetail.Full"/> sends the exception's stack trace,
        /// with the method names and, where the build has them, the file paths in it.</para>
        /// <para>The text travels as UTF-8 in one packet. A text longer than a packet holds, 32 bytes less than the node size of
        /// the channel's circular buffers, is cut short at the end of a character.</para>
        /// <para>A caller running SharedMemory 2.4.0 does not read the text: its call fails as it does for an error without
        /// detail.</para>
        /// <para>A subclass's override of SendMessage is not called for an error that carries text.</para>
        /// <para>A value that <see cref="RpcErrorDetail"/> does not define makes the constructor throw
        /// <see cref="ArgumentOutOfRangeException"/>.</para>
        /// </remarks>
        public RpcErrorDetail ErrorDetail { get; set; } = RpcErrorDetail.None;

        /// <summary>
        /// Whether this end tells the other end when a call it made is cancelled or times out, so that a handler there that takes a
        /// <see cref="System.Threading.CancellationToken"/> can stop. The default is false.
        /// </summary>
        /// <remarks>
        /// <para>The call itself returns as it does without this. The cancel follows it, as one more message, when the call's token
        /// is cancelled or its timeout passes after its request was sent. A call with a timeout of 0 does not wait, and sends
        /// none. A cancel that finds no room in the channel within about 1 s is dropped, with any queued behind it, and the
        /// handlers they were for run on.</para>
        /// <para>At the other end, a handler that takes no token runs on, and its response is discarded when it arrives. An other
        /// end running SharedMemory 2.4.0 does not know the message: its handler runs on too, and this end drops the error it
        /// answers with, and counts it in <see cref="RpcStatistics.IgnoredReplies"/>.</para>
        /// </remarks>
        public bool RemoteCancel { get; set; }

        /// <summary>
        /// Called once for every message this end sends: requests, posts, responses, errors and cancels. The default is null.
        /// Do not give it an async lambda: nothing catches what one throws, and that ends the process.
        /// </summary>
        /// <remarks>
        /// <para>The call comes after the message's last packet is written, or once the message could not be sent
        /// (<see cref="RpcMessageInfo.Sent"/> is then false). It comes on the thread that sent the message, so calls for different
        /// messages can run at the same time. For a request, the response can arrive before or during the call.</para>
        /// <para>A message that this end gives up before trying to write it gets no call: a handler's reply once this instance is
        /// disposed or the channel closed, and a cancel dropped behind one that found no room.</para>
        /// <para>Keep it short. The call or <see cref="RpcBuffer.Post"/> that sent the message does not go on until it returns, and
        /// a call's timeout runs meanwhile. One thread sends all of an instance's cancels, so while the callback handles one, the
        /// cancels behind it wait. With <see cref="RpcDispatch.Ordered"/>, the next handler waits until the callback for the reply
        /// before it returns, so the callback must not wait for a call that needs this end's handler. Other sends go on
        /// meanwhile.</para>
        /// <para>An exception it throws is dropped, since the message has already gone. A message that the callback itself sends
        /// calls it again.</para>
        /// </remarks>
        public Action<RpcMessageInfo> MessageSent { get; set; }
    }
}

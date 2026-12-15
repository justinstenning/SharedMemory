// SharedMemory (File: SharedMemoryTests\RpcBufferCancelTests.cs)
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

#if HAS_RPC_BUFFER
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;
using static SharedMemoryTests.RpcPackets;

namespace SharedMemoryTests
{
    /// <summary>
    /// Handlers that take a cancellation token, and what cancels it.
    /// Several tests stand in for the peer at the ring level: the owner of channel "x" reads "x_Owner_SharedMemory_MMF" and
    /// writes "x_Opener_SharedMemory_MMF".
    /// </summary>
    [TestClass]
    public class RpcBufferCancelTests
    {
        static readonly string[] Shapes = { "action", "async action", "function", "async function" };

        string name;
        readonly List<IDisposable> owned = new List<IDisposable>();

        [TestInitialize]
        public void Initialise()
        {
            name = "RpcCancelTest" + Guid.NewGuid().ToString();
        }

        [TestCleanup]
        public void Cleanup()
        {
            for (int i = owned.Count - 1; i >= 0; i--)
            {
                owned[i].Dispose();
            }
            owned.Clear();
        }

        static RpcBufferOptions Options(RpcDispatch dispatch = RpcDispatch.Concurrent, RpcErrorDetail errorDetail = RpcErrorDetail.None)
        {
            return new RpcBufferOptions { BufferCapacity = Capacity, Dispatch = dispatch, ErrorDetail = errorDetail };
        }

        [TestMethod]
        public void TokenHandlers_AnswerAsTheOthersDo()
        {
            var outcomes = new List<string>();
            var expected = new List<string>();
            foreach (var shape in Shapes)
            {
                var channel = name + "-" + shape.Replace(' ', '-');
                var seen = new List<string>();
                var owner = Own(WithHandler(channel, shape, Options(), (id, payload, token) =>
                {
                    lock (seen)
                    {
                        seen.Add($"{BitConverter.ToString(payload)}, can be cancelled {token.CanBeCanceled}, cancelled {token.IsCancellationRequested}");
                    }
                }));
                var opener = Own(new RpcBuffer(channel));

                var first = opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);
                var second = opener.RemoteRequest(new byte[] { 2 }, timeoutMs: 5000);

                outcomes.Add($"{shape}: {first.Status} {first.Data?[0]}, {second.Status} {second.Data?[0]}; the handler got {string.Join("; ", seen)}");
                var results = shape.Contains("function") ? "Ok 9, Ok 9" : "Ok , Ok ";
                expected.Add($"{shape}: {results}; the handler got 01, can be cancelled True, cancelled False; 02, can be cancelled True, cancelled False");
            }

            Assert.AreEqual(string.Join("\n", expected), string.Join("\n", outcomes));
        }

        [TestMethod]
        public void Dispose_CancelsRunningHandlersTokens()
        {
            var outcomes = new List<string>();
            var expected = new List<string>();
            foreach (var shape in Shapes)
            {
                var channel = name + "-" + shape.Replace(' ', '-');
                int started = 0, cancelled = 0;
                var owner = Own(WithHandler(channel, shape, Options(), (id, payload, token) =>
                {
                    Interlocked.Increment(ref started);
                    if (token.WaitHandle.WaitOne(20000))
                    {
                        Interlocked.Increment(ref cancelled);
                    }
                }));
                var opener = Own(new RpcBuffer(channel));

                // A request and a post
                var call = opener.RemoteRequestAsync(new byte[] { 1 }, timeoutMs: 60000);
                opener.Post(new byte[] { 2 });
                var both = WaitUntil(() => Volatile.Read(ref started) == 2, 5000);
                int before = Volatile.Read(ref cancelled);

                var watch = Stopwatch.StartNew();
                owner.Dispose();
                var disposeMs = watch.ElapsedMilliseconds;
                var ended = WaitUntil(() => Volatile.Read(ref cancelled) == 2, 10000);

                outcomes.Add($"{shape}: started {both}, cancelled before Dispose {before}, after it {ended}, Dispose did not wait for them {disposeMs < 5000}");
                expected.Add($"{shape}: started True, cancelled before Dispose 0, after it True, Dispose did not wait for them True");
            }

            Assert.AreEqual(string.Join("\n", expected), string.Join("\n", outcomes));
        }

        [TestMethod]
        public void Dispose_RunsWhatWaitsOnTheTokenOnTheThreadPool()
        {
            // What the handler registered on its token blocks, throws, and notes its thread. Dispose neither waits for it nor
            // sees what it throws
            var started = Own(new ManualResetEventSlim());
            var release = Own(new ManualResetEventSlim());
            string ranOn = null;
            var owner = Own(new RpcBuffer(name, (Action<ulong, byte[], CancellationToken>)((id, payload, token) =>
            {
                token.Register(() =>
                {
                    var thread = Thread.CurrentThread;
                    release.Wait(10000);
                    Volatile.Write(ref ranOn, $"on the thread pool {thread.IsThreadPoolThread}");
                    throw new InvalidOperationException("boom");
                });
                started.Set();
                release.Wait(10000);
            }), Options()));
            var opener = Own(new RpcBuffer(name));
            opener.Post(new byte[] { 1 });
            started.Wait(5000);

            var watch = Stopwatch.StartNew();
            owner.Dispose();
            var disposeMs = watch.ElapsedMilliseconds;
            release.Set();
            WaitUntil(() => Volatile.Read(ref ranOn) != null, 5000);

            Assert.AreEqual("Dispose returned first True; ran on the thread pool True", $"Dispose returned first {disposeMs < 5000}; ran {ranOn ?? "never"}");
        }

        [TestMethod]
        public void TokenHandler_ThatThrowsOperationCanceledWithNoCancel_GetsAnErrorReply()
        {
            // The handler gives up on its own account: the caller is waiting, and is told
            Own(new RpcBuffer(name, (Func<ulong, byte[], CancellationToken, byte[]>)((id, payload, token) =>
            {
                throw new OperationCanceledException("gave up");
            }), Options(errorDetail: RpcErrorDetail.Message)));
            var opener = Own(new RpcBuffer(name));

            var response = opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);

            Assert.AreEqual("RemoteError: System.OperationCanceledException: gave up", $"{response.Status}: {response.ErrorMessage}");
        }

        [TestMethod]
        public void TokenHandlers_AreForgottenOnceTheyFinish()
        {
            var owner = Own(new RpcBuffer(name, (Func<ulong, byte[], CancellationToken, byte[]>)((id, payload, token) =>
            {
                if (payload[0] == 2)
                {
                    throw new InvalidOperationException("boom");
                }
                return payload;
            }), Options()));
            var other = Own(new RpcBuffer(name + "-other", (Func<ulong, byte[], byte[]>)((id, payload) => payload), Options()));
            var opener = Own(new RpcBuffer(name));

            for (int i = 0; i < 20; i++)
            {
                opener.RemoteRequest(new byte[] { 1 }, timeoutMs: 5000);
                opener.RemoteRequest(new byte[] { 2 }, timeoutMs: 5000);
                opener.Post(new byte[] { 1 });
                opener.Post(new byte[] { 2 });
            }
            var empty = WaitUntil(() => owner.Statistics.RequestsReceived == 80 && owner.CancellableHandlers == 0, 5000);

            Assert.AreEqual(
                "after 80 requests, none left True; an instance whose handler takes no token keeps no table True",
                $"after 80 requests, none left {empty}; an instance whose handler takes no token keeps no table {other.CancellableHandlers == null}",
                $"left {owner.CancellableHandlers}");
        }

        /// <summary>
        /// Handlers with a token bind to the constructors that take them, however they are written, and handlers without one, given
        /// options, to the constructors they bound to before. None is run: what is read is the constructor each call binds to.
        /// </summary>
        [TestMethod]
        public void TokenHandlers_BindToTheNewConstructors()
        {
            const string action = "(string, Action<ulong, byte[], CancellationToken>, RpcBufferOptions)";
            const string asyncAction = "(string, Func<ulong, byte[], CancellationToken, Task>, RpcBufferOptions)";
            const string function = "(string, Func<ulong, byte[], CancellationToken, byte[]>, RpcBufferOptions)";
            const string asyncFunction = "(string, Func<ulong, byte[], CancellationToken, Task<byte[]>>, RpcBufferOptions)";
            Action<ulong, byte[], CancellationToken> someDelegate = Take;
            var options = new RpcBufferOptions();

            var shapes = new[]
            {
                S("a block that returns nothing", n => new RpcBuffer(n, (id, payload, token) => { Take(id, payload, token); }, options), action),
                S("an expression of no value", n => new RpcBuffer(n, (id, payload, token) => Take(id, payload, token), options), action),
                S("a method that returns nothing", n => new RpcBuffer(n, Take, options), action),
                S("a delegate", n => new RpcBuffer(n, someDelegate, options), action),
                S("an async block that returns nothing", n => new RpcBuffer(n, async (id, payload, token) => { await Task.Delay(1, token); }, options), asyncAction),
                S("an expression that is a Task", n => new RpcBuffer(n, (id, payload, token) => Task.Delay(1, token), options), asyncAction),
                S("a method that returns a Task", n => new RpcBuffer(n, TakeAsync, options), asyncAction),
                S("a block that returns", n => new RpcBuffer(n, (id, payload, token) => { return payload; }, options), function),
                S("an expression", n => new RpcBuffer(n, (id, payload, token) => payload, options), function),
                S("a method that returns", n => new RpcBuffer(n, Answer, options), function),
                S("an async block that returns", n => new RpcBuffer(n, async (id, payload, token) => { await Task.Delay(1, token); return payload; }, options), asyncFunction),
                S("an expression that is a Task<byte[]>", n => new RpcBuffer(n, (id, payload, token) => AnswerAsync(id, payload, token), options), asyncFunction),
                S("a method that returns a Task<byte[]>", n => new RpcBuffer(n, AnswerAsync, options), asyncFunction),
                S("inline options", n => new RpcBuffer(n, async (id, payload, token) => await AnswerAsync(id, payload, token), new RpcBufferOptions()), asyncFunction),

                // Without a token
                S("no token, a block that returns nothing", n => new RpcBuffer(n, (id, payload) => { }, options), "(string, Action<ulong, byte[]>, RpcBufferOptions)"),
                S("no token, an async block that returns nothing", n => new RpcBuffer(n, async (id, payload) => { await Task.Yield(); }, options), "(string, Func<ulong, byte[], Task>, RpcBufferOptions)"),
                S("no token, an expression", n => new RpcBuffer(n, (id, payload) => payload, options), "(string, Func<ulong, byte[], byte[]>, RpcBufferOptions)"),
                S("no token, a method that returns", n => new RpcBuffer(n, AnswerWithoutToken, options), "(string, Func<ulong, byte[], byte[]>, RpcBufferOptions)"),
                S("no token, an async block that returns", n => new RpcBuffer(n, async (id, payload) => { await Task.Yield(); return payload; }, options), "(string, Func<ulong, byte[], Task<byte[]>>, RpcBufferOptions)"),
                S("no handler", n => new RpcBuffer(n, options), "(string, RpcBufferOptions)"),

                // A method with an overload of each kind, which a cast tells apart
                S("a cast of a method with both overloads, with the token", n => new RpcBuffer(n, (Func<ulong, byte[], CancellationToken, byte[]>)Both, options), function),
                S("a cast of a method with both overloads, without it", n => new RpcBuffer(n, (Func<ulong, byte[], byte[]>)Both, options), "(string, Func<ulong, byte[], byte[]>, RpcBufferOptions)"),
                S("a method with both overloads and no options", n => new RpcBuffer(n, Both), "(string, Func<ulong, byte[], byte[]>, int, RpcProtocol, int)"),
            };

            Assert.AreEqual(
                string.Join("\n", shapes.Select(s => s.Label + ": " + s.Expected)),
                string.Join("\n", shapes.Select(s => s.Label + ": " + RpcBufferCallShapes.BoundSignature(s.Make.Method))));
        }

        static RpcBufferCallShapes.Shape S(string label, Func<string, RpcBuffer> make, string expected)
        {
            return new RpcBufferCallShapes.Shape(label, make, expected);
        }

        static void Take(ulong msgId, byte[] payload, CancellationToken token)
        {
        }

        static Task TakeAsync(ulong msgId, byte[] payload, CancellationToken token)
        {
            return Task.FromResult(0);
        }

        static byte[] Answer(ulong msgId, byte[] payload, CancellationToken token)
        {
            return payload;
        }

        static Task<byte[]> AnswerAsync(ulong msgId, byte[] payload, CancellationToken token)
        {
            return Task.FromResult(payload);
        }

        static byte[] AnswerWithoutToken(ulong msgId, byte[] payload)
        {
            return payload;
        }

        static byte[] Both(ulong msgId, byte[] payload)
        {
            return payload;
        }

        static byte[] Both(ulong msgId, byte[] payload, CancellationToken token)
        {
            return payload;
        }

        /// <summary>
        /// An RpcBuffer whose handler, of one of the four <see cref="Shapes"/>, runs <paramref name="body"/>, and answers with a 9
        /// if its shape has a result.
        /// </summary>
        static RpcBuffer WithHandler(string channel, string shape, RpcBufferOptions options, Action<ulong, byte[], CancellationToken> body)
        {
            switch (shape)
            {
                case "action":
                    return new RpcBuffer(channel, body, options);
                case "async action":
                    return new RpcBuffer(channel, async (id, payload, token) => { await Task.Yield(); body(id, payload, token); }, options);
                case "function":
                    return new RpcBuffer(channel, (id, payload, token) => { body(id, payload, token); return new byte[] { 9 }; }, options);
                default:
                    return new RpcBuffer(channel, async (id, payload, token) => { await Task.Yield(); body(id, payload, token); return new byte[] { 9 }; }, options);
            }
        }

        T Own<T>(T item) where T : IDisposable
        {
            owned.Add(item);
            return item;
        }

        static bool WaitUntil(Func<bool> condition, int timeoutMs)
        {
            var watch = Stopwatch.StartNew();
            while (!condition())
            {
                if (watch.ElapsedMilliseconds > timeoutMs)
                {
                    return false;
                }
                Thread.Sleep(10);
            }
            return true;
        }
    }
}
#endif

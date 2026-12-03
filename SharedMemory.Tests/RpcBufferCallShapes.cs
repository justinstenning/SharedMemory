#if HAS_RPC_BUFFER
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// The shapes of the RpcBuffer constructor calls that the README and the tests make, with a lambda, a delegate or a method of
    /// each handler type, and the constructor that each binds to, read from the compiled IL. It names nothing that the constructors
    /// with options brought, so it also compiles against a library without them, where each shape binds to the same constructor.
    /// </summary>
    internal static class RpcBufferCallShapes
    {
        const string Today = "(string, int, RpcProtocol, int)";
        const string TodayAction = "(string, Action<ulong, byte[]>, int, RpcProtocol, int)";
        const string TodayAsync = "(string, Func<ulong, byte[], Task>, int, RpcProtocol, int)";
        const string TodayResult = "(string, Func<ulong, byte[], byte[]>, int, RpcProtocol, int)";
        const string TodayAsyncResult = "(string, Func<ulong, byte[], Task<byte[]>>, int, RpcProtocol, int)";

        static readonly Func<ulong, byte[], byte[]> Answers = (msgId, payload) => payload;

        static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.FieldType == typeof(OpCode)).Select(f => (OpCode)f.GetValue(null)).ToDictionary(o => o.Value);

        /// <summary>
        /// A call shape: <see cref="Make"/> makes an RpcBuffer through it from a channel name, and <see cref="Expected"/> is the parameter
        /// list of the constructor it binds to.
        /// </summary>
        internal sealed class Shape
        {
            public Shape(string label, Delegate make, string expected)
            {
                Label = label;
                Make = make;
                Expected = expected;
            }

            public string Label { get; }
            public Delegate Make { get; }
            public string Expected { get; }
        }

        /// <summary>
        /// Today's call shapes. None is run: what is read is the constructor each one's call binds to.
        /// </summary>
        internal static IEnumerable<Shape> TodaysShapes()
        {
            // The README's two programs
            yield return S("the README's owner: a block that returns", name => new RpcBuffer(name, (msgId, payload) =>
            {
                return BitConverter.GetBytes(payload[0] + payload[1]);
            }), TodayResult);
            yield return S("the README's caller: the name alone", name => new RpcBuffer(name), Today);

            // No handler
            yield return S("a capacity", name => new RpcBuffer(name, 255), Today);
            yield return S("a named capacity", name => new RpcBuffer(name, bufferCapacity: 4096), Today);
            yield return S("a named capacity and node count", name => new RpcBuffer(name, bufferCapacity: 4096, bufferNodeCount: 2), Today);
            yield return S("a capacity and a protocol", name => new RpcBuffer(name, 4096, (RpcProtocol)2), Today);
            yield return S("every argument", name => new RpcBuffer(name, 4096, RpcProtocol.V2, 10), Today);

            // A handler with no result
            yield return S("a block that returns nothing", name => new RpcBuffer(name, (msgId, payload) => { Take(msgId, payload); }), TodayAction);
            yield return S("an expression of no value", name => new RpcBuffer(name, (msgId, payload) => Take(msgId, payload)), TodayAction);
            yield return S("a block that returns nothing, a named capacity", name => new RpcBuffer(name, (msgId, payload) => { Take(msgId, payload); }, bufferCapacity: 4096), TodayAction);
            yield return S("a block that returns nothing, every argument", name => new RpcBuffer(name, (msgId, payload) => { Take(msgId, payload); }, 4096, RpcProtocol.V2, 10), TodayAction);
            yield return S("a method that returns nothing", name => new RpcBuffer(name, Take), TodayAction);

            // A handler with a result
            yield return S("a block that returns", name => new RpcBuffer(name, (msgId, payload) => { return payload; }), TodayResult);
            yield return S("an expression", name => new RpcBuffer(name, (id, payload) => payload), TodayResult);
            yield return S("an expression, a named capacity", name => new RpcBuffer(name, (msgId, payload) => new byte[] { 2 }, bufferCapacity: 4096), TodayResult);
            yield return S("a block that returns, a named capacity", name => new RpcBuffer(name, (msgId, payload) => { return payload; }, bufferCapacity: 4096), TodayResult);
            yield return S("a cast lambda", name => new RpcBuffer(name, (Func<ulong, byte[], byte[]>)((id, payload) => payload)), TodayResult);
            yield return S("a delegate", name => new RpcBuffer(name, Answers), TodayResult);
            yield return S("a delegate, a named protocol", name => new RpcBuffer(name, Answers, protocolVersion: (RpcProtocol)1), TodayResult);
            yield return S("a method that returns", name => new RpcBuffer(name, Answer), TodayResult);

            // An asynchronous handler with no result
            yield return S("an async block that returns nothing", name => new RpcBuffer(name, async (msgId, payload) => { await Task.Yield(); }), TodayAsync);
            yield return S("an empty async block, a named capacity", name => new RpcBuffer(name, async (msgId, payload) =>
            {
            }, bufferCapacity: 256), TodayAsync);
            yield return S("an async block that only throws", name => new RpcBuffer(name, async (msgId, payload) =>
            {
                throw new InvalidOperationException();
            }), TodayAsync);
            yield return S("a method that returns a Task", name => new RpcBuffer(name, TakeAsync), TodayAsync);

            // An asynchronous handler with a result
            yield return S("an async block that returns", name => new RpcBuffer(name, async (msgId, payload) => { await Task.Yield(); return payload; }), TodayAsyncResult);
            yield return S("an async block that returns, a named capacity", name => new RpcBuffer(name, async (msgId, payload) => { await Task.Yield(); return payload; }, bufferCapacity: 4096), TodayAsyncResult);
            yield return S("a method that returns a Task<byte[]>", name => new RpcBuffer(name, AnswerAsync), TodayAsyncResult);

            // The tests' subclasses, whose constructors call the base one
            yield return S("a subclass: base(name)", name => new NameOnly(name), Today);
            yield return S("a subclass: base(name, bufferCapacity)", name => new CapacityOnly(name, 1024), Today);
            yield return S("a subclass: base(name, bufferCapacity, bufferNodeCount: ...)", name => new CapacityAndNodes(name, 4096, 4), Today);
            yield return S("a subclass: base(name, handler, bufferCapacity, bufferNodeCount: ...)", name => new WithHandler(name, Answers, 4096, 4), TodayResult);
            yield return S("a subclass: base(name, (Func<...>)(lambda), bufferCapacity: ...)", name => new WithCastLambda(name, 1), TodayResult);
        }

        static Shape S(string label, Func<string, RpcBuffer> make, string expected)
        {
            return new Shape(label, make, expected);
        }

        static void Take(ulong msgId, byte[] payload)
        {
        }

        static byte[] Answer(ulong msgId, byte[] payload)
        {
            return payload;
        }

        static Task TakeAsync(ulong msgId, byte[] payload)
        {
            return Task.FromResult(0);
        }

        static Task<byte[]> AnswerAsync(ulong msgId, byte[] payload)
        {
            return Task.FromResult(payload);
        }

        sealed class NameOnly : RpcBuffer
        {
            public NameOnly(string name) : base(name) { }
        }

        sealed class CapacityOnly : RpcBuffer
        {
            public CapacityOnly(string name, int bufferCapacity) : base(name, bufferCapacity) { }
        }

        sealed class CapacityAndNodes : RpcBuffer
        {
            public CapacityAndNodes(string name, int bufferCapacity, int bufferNodeCount) : base(name, bufferCapacity, bufferNodeCount: bufferNodeCount) { }
        }

        sealed class WithHandler : RpcBuffer
        {
            public WithHandler(string name, Func<ulong, byte[], byte[]> handler, int bufferCapacity, int bufferNodeCount)
                : base(name, handler, bufferCapacity, bufferNodeCount: bufferNodeCount)
            {
            }
        }

        sealed class WithCastLambda : RpcBuffer
        {
            public WithCastLambda(string name, byte increment)
                : base(name, (Func<ulong, byte[], byte[]>)((id, payload) => payload.Select(b => (byte)(b + increment)).ToArray()), bufferCapacity: 4096)
            {
            }
        }

        /// <summary>
        /// The parameter list of the RpcBuffer constructor that <paramref name="method"/> calls, as in <see cref="Shape.Expected"/>:
        /// the one its <c>newobj</c> makes, or when that makes a subclass of RpcBuffer, the one the subclass's constructor calls in
        /// turn. "none", or "several: ..." with each one's, when it does not call exactly one.
        /// </summary>
        internal static string BoundSignature(MethodBase method)
        {
            List<ConstructorInfo> bound = Bound(method);
            if (bound.Count == 0)
                return "none";
            string[] signatures = bound.Select(Signature).ToArray();
            return bound.Count == 1 ? signatures[0] : "several: " + string.Join("; ", signatures);
        }

        static List<ConstructorInfo> Bound(MethodBase method)
        {
            var bound = new List<ConstructorInfo>();
            foreach (MethodBase called in CallsIn(method))
            {
                var constructor = called as ConstructorInfo;
                if (constructor == null)
                    continue;
                if (constructor.DeclaringType == typeof(RpcBuffer))
                    bound.Add(constructor);
                else if (constructor.DeclaringType.IsSubclassOf(typeof(RpcBuffer)) && constructor.DeclaringType != method.DeclaringType)
                    bound.AddRange(Bound(constructor));
            }
            return bound;
        }

        /// <summary>
        /// The methods and constructors that <paramref name="method"/>'s IL calls with <c>newobj</c>, <c>call</c> or <c>callvirt</c>, in
        /// order, read by walking the IL one instruction at a time.
        /// </summary>
        static List<MethodBase> CallsIn(MethodBase method)
        {
            byte[] il = method.GetMethodBody().GetILAsByteArray();
            Type[] typeArguments = method.DeclaringType.IsGenericType ? method.DeclaringType.GetGenericArguments() : null;
            Type[] methodArguments = method.IsGenericMethod ? method.GetGenericArguments() : null;
            var called = new List<MethodBase>();
            int at = 0;
            while (at < il.Length)
            {
                short value = il[at] == 0xFE ? unchecked((short)(0xFE00 | il[at + 1])) : il[at];
                at += il[at] == 0xFE ? 2 : 1;
                OpCode op = OpCodesByValue[value];
                if (op == OpCodes.Newobj || op == OpCodes.Call || op == OpCodes.Callvirt)
                    called.Add(method.Module.ResolveMethod(BitConverter.ToInt32(il, at), typeArguments, methodArguments));
                at += OperandSize(op.OperandType, il, at);
            }
            return called;
        }

        static int OperandSize(OperandType type, byte[] il, int at)
        {
            switch (type)
            {
                case OperandType.InlineNone:
                    return 0;
                case OperandType.ShortInlineBrTarget:
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar:
                    return 1;
                case OperandType.InlineVar:
                    return 2;
                case OperandType.InlineI8:
                case OperandType.InlineR:
                    return 8;
                case OperandType.InlineSwitch:
                    return 4 + 4 * BitConverter.ToInt32(il, at);
                default:
                    return 4;
            }
        }

        /// <summary>
        /// A constructor's parameter types, as C# writes them: "(string, Func&lt;ulong, byte[], Task&gt;, int, RpcProtocol, int)".
        /// </summary>
        internal static string Signature(ConstructorInfo constructor)
        {
            return "(" + string.Join(", ", constructor.GetParameters().Select(p => Describe(p.ParameterType))) + ")";
        }

        internal static string Describe(Type type)
        {
            if (type == typeof(string))
                return "string";
            if (type == typeof(int))
                return "int";
            if (type == typeof(ulong))
                return "ulong";
            if (type == typeof(byte))
                return "byte";
            if (type.IsArray)
                return Describe(type.GetElementType()) + "[]";
            if (type.IsGenericType)
                return type.Name.Substring(0, type.Name.IndexOf('`')) + "<" + string.Join(", ", type.GetGenericArguments().Select(Describe)) + ">";
            return type.Name;
        }
    }
}
#endif

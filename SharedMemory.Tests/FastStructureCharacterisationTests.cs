#if NET
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// What <see cref="FastStructure{T}"/> does on .NET with an element type it refuses or accepts as it is, and the pointer
    /// <see cref="FastStructure{T}.GetPtr"/> returns: written against 2.4.0, whose copies were emitted with
    /// System.Reflection.Emit, so that a build without emitted code can be held to it. In the .NET test build only: .NET
    /// Framework's <see cref="Marshal.SizeOf(Type)"/> refuses other types.
    /// </summary>
    [TestClass]
    public class FastStructureCharacterisationTests
    {
#pragma warning disable CS0649 // Never assigned: only the types are used
        private struct HoldsAString
        {
            public int Number;
            public string Text;
        }

        private struct HoldsAnObject
        {
            public object Anything;
        }

        private struct HoldsAStructureWithAString
        {
            public int Number;
            public HoldsAString Inner;
        }

        private struct Pair<TValue> where TValue : struct
        {
            public TValue First;
            public TValue Second;
        }

        [StructLayout(LayoutKind.Auto)]
        private struct AutoLayout
        {
            public byte Small;
            public long Large;
        }

        private struct HoldsAnAutoLayout
        {
            public int Number;
            public AutoLayout Inner;
        }

        private enum Colour : short
        {
            Red,
            Green,
        }

        private struct HoldsAnEnum
        {
            public byte Number;
            public Colour Colour;
        }
#pragma warning restore CS0649

        private static Exception WhyRefused<T>() where T : struct
        {
            TypeInitializationException thrown = Assert.ThrowsExactly<TypeInitializationException>(() => FastStructure.SizeOf<T>(), typeof(T).Name);
            // A failed type initialiser throws the same exception at every later use
            Assert.ThrowsExactly<TypeInitializationException>(() => FastStructure<T>.PtrToStructure(IntPtr.Zero), typeof(T).Name);
            return thrown.InnerException;
        }

        [TestMethod]
        public void StructureHoldingAReference_IsRefusedWithArgumentException()
        {
            Assert.IsInstanceOfType(WhyRefused<HoldsAString>(), typeof(ArgumentException), "a string");
            Assert.IsInstanceOfType(WhyRefused<HoldsAnObject>(), typeof(ArgumentException), "an object");
            Assert.IsInstanceOfType(WhyRefused<HoldsAStructureWithAString>(), typeof(ArgumentException), "a string in a nested structure");
        }

        [TestMethod]
        [DynamicCodeCondition]
        public void StructureHoldingAString_MessageNamesTheField()
        {
            Assert.AreEqual("Non-value types are not supported: field Text is of type String in structure HoldsAString", WhyRefused<HoldsAString>().Message);
            Assert.AreEqual("Non-value types are not supported: field Text is of type String in structure HoldsAString", WhyRefused<HoldsAStructureWithAString>().Message);
        }

        /// <summary>
        /// Where the process cannot emit code, as in an app published with Native AOT, the library cannot read a structure's
        /// fields, so the message names the structure and not the field.
        /// </summary>
        [TestMethod]
        [DynamicCodeCondition(ConditionMode.Exclude)]
        public void StructureHoldingAString_WithoutDynamicCode_MessageNamesTheStructure()
        {
            Assert.AreEqual("Non-value types are not supported: structure HoldsAString holds a reference", WhyRefused<HoldsAString>().Message);
            Assert.AreEqual("Non-value types are not supported: structure HoldsAStructureWithAString holds a reference", WhyRefused<HoldsAStructureWithAString>().Message);
        }

        [TestMethod]
        public void GenericStructure_IsRefusedWithArgumentException()
        {
            Assert.IsInstanceOfType(WhyRefused<KeyValuePair<int, int>>(), typeof(ArgumentException), "KeyValuePair<int, int>");
            Assert.IsInstanceOfType(WhyRefused<Pair<int>>(), typeof(ArgumentException), "Pair<int>");
        }

        [TestMethod]
        public void AutoLayoutStructure_IsRefusedWithArgumentException()
        {
            Assert.IsInstanceOfType(WhyRefused<AutoLayout>(), typeof(ArgumentException), "AutoLayout");
            Assert.IsInstanceOfType(WhyRefused<HoldsAnAutoLayout>(), typeof(ArgumentException), "a structure holding one");
            Assert.IsInstanceOfType(WhyRefused<DateTime>(), typeof(ArgumentException), "DateTime");
            Assert.IsInstanceOfType(WhyRefused<DateTimeOffset>(), typeof(ArgumentException), "DateTimeOffset");
        }

        /// <summary>
        /// An enum is refused as an element type of its own, though a structure may hold one.
        /// </summary>
        [TestMethod]
        public void Enum_IsRefusedWithArgumentException()
        {
            Assert.IsInstanceOfType(WhyRefused<Colour>(), typeof(ArgumentException));
        }

        [TestMethod]
        public void OtherElementTypes_AreAcceptedAtTheirDotNetSize()
        {
            Assert.AreEqual(1, FastStructure.SizeOf<byte>(), "byte");
            Assert.AreEqual(2, FastStructure.SizeOf<short>(), "short");
            Assert.AreEqual(4, FastStructure.SizeOf<int>(), "int");
            Assert.AreEqual(8, FastStructure.SizeOf<long>(), "long");
            Assert.AreEqual(4, FastStructure.SizeOf<float>(), "float");
            Assert.AreEqual(8, FastStructure.SizeOf<double>(), "double");
            Assert.AreEqual(16, FastStructure.SizeOf<decimal>(), "decimal");
            Assert.AreEqual(16, FastStructure.SizeOf<Guid>(), "Guid");
            Assert.AreEqual(8, FastStructure.SizeOf<TimeSpan>(), "TimeSpan");
            Assert.AreEqual(IntPtr.Size, FastStructure.SizeOf<IntPtr>(), "IntPtr");
            Assert.AreEqual(4, FastStructure.SizeOf<HoldsAnEnum>(), "a structure holding an enum");
        }

        [TestMethod]
        public unsafe void GetPtr_ReturnsTheAddressOfItsArgument()
        {
            int number = 7;
            Assert.IsTrue(FastStructure.GetPtr(ref number) == &number, "FastStructure.GetPtr");
            Assert.IsTrue(FastStructure<int>.GetPtr(ref number) == &number, "FastStructure<int>.GetPtr");
            *(int*)FastStructure.GetPtr(ref number) = 9;
            Assert.AreEqual(9, number);

            var guid = new Guid("00112233-4455-6677-8899-aabbccddeeff");
            Assert.IsTrue(FastStructure<Guid>.GetPtr(ref guid) == &guid, "FastStructure<Guid>.GetPtr");

            // An element of a pinned array
            var numbers = new long[4];
            fixed (long* first = numbers)
            {
                Assert.IsTrue(FastStructure.GetPtr(ref numbers[2]) == first + 2, "an array element");
            }
        }
    }
}
#endif

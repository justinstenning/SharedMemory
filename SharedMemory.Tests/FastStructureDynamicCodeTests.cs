#if NET
using System;
using System.Runtime.CompilerServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// How <see cref="FastStructure{T}"/> gets its copies in the .NET 10 and .NET Standard builds, and what it does in a process
    /// that cannot emit code, as in an app published with Native AOT. <c>dotnet test -p:DynamicCodeSupport=false</c> takes the
    /// library down that path, and <c>-p:LibraryTargetFramework=netstandard2.1</c> or <c>netstandard2.0</c> picks the build.
    /// </summary>
    [TestClass]
    public class FastStructureDynamicCodeTests
    {
#pragma warning disable CS0649 // Never assigned: only the types are used
        private struct Reading
        {
            public int Sensor;
            public DateTime At;
            public decimal Value;
            public bool Valid;
            public char Unit;
        }

        private struct Untouched
        {
            public int Sensor;
            public DateTime At;
        }

        private struct HoldsText
        {
            public int Number;
            public string Text;
        }

        private struct HoldsAStructureWithText
        {
            public long Number;
            public HoldsText Inner;
        }
#pragma warning restore CS0649

        /// <summary>
        /// The copies of a structure that the runtime lays out as shared memory holds it are the library's own methods, with
        /// nothing emitted for them.
        /// </summary>
        [TestMethod]
        public void BlockCopies_AreTheLibrarysOwnMethods_NotEmitted()
        {
            Assert.AreEqual(typeof(FastStructure<int>), FastStructure<int>.GetPtr.Method.DeclaringType, "GetPtr");
            Assert.AreEqual(typeof(FastStructure<int>), FastStructure<int>.PtrToStructure.Method.DeclaringType, "PtrToStructure");
            Assert.AreEqual(typeof(FastStructure<int>), FastStructure<int>.StructureToPtr.Method.DeclaringType, "StructureToPtr");
            Assert.AreEqual(typeof(FastStructure<int>), FastStructure<int>.CopyFromMemory.Method.DeclaringType, "the array copy from memory");
            Assert.AreEqual(typeof(FastStructure<int>), FastStructure<int>.CopyToMemory.Method.DeclaringType, "the array copy to memory");
            Assert.AreEqual(typeof(FastStructure<Reading>), FastStructure<Reading>.PtrToStructure.Method.DeclaringType, "PtrToStructure of a structure");
            Assert.AreEqual(typeof(FastStructure<Reading>), FastStructure<Reading>.StructureToPtr.Method.DeclaringType, "StructureToPtr of a structure");
        }

        [TestMethod]
        [DynamicCodeCondition(ConditionMode.Exclude)]
        public void WithoutDynamicCode_NothingIsEmitted()
        {
            // A type that no other test uses, so that this is its first use
            Assert.AreEqual(16, FastStructure.SizeOf<Untouched>());
            Assert.IsNull(FastStructure<Untouched>.Layout, "no layout is described");
            Assert.IsTrue(FastStructure<Untouched>.UsesNativeCopy, "copied as a block");

            var value = new Untouched { Sensor = 7, At = new DateTime(0x0102030405060708, DateTimeKind.Utc) };
            byte[] bytes = FastStructure.ToBytes(ref value);
            Assert.AreEqual("08-07-06-05-04-03-02-41", BitConverter.ToString(bytes, 8, 8), "the DateTime's bytes, at 8");
            Untouched read = FastStructure.FromBytes<Untouched>(bytes);
            Assert.AreEqual(7, read.Sensor);
            Assert.AreEqual(value.At, read.At);
            Assert.AreEqual(DateTimeKind.Utc, read.At.Kind);
        }

        [TestMethod]
        [DynamicCodeCondition(ConditionMode.Exclude)]
        public void WithoutDynamicCode_StructureHoldingAReference_IsRefused()
        {
            foreach (Action use in new Action[] { () => FastStructure.SizeOf<HoldsText>(), () => FastStructure.SizeOf<HoldsAStructureWithText>() })
            {
                Exception why = Assert.ThrowsExactly<TypeInitializationException>(use).InnerException;
                Assert.IsInstanceOfType(why, typeof(ArgumentException));
                StringAssert.EndsWith(why.Message, "holds a reference");
            }
        }

#if LIBRARY_NETSTANDARD2_0
        /// <summary>
        /// The .NET Standard 2.0 build cannot ask the runtime directly whether the process can emit code. It reads the
        /// runtime's answer where the runtime has one, as .NET 10 does, and otherwise tries: both must agree with the runtime here.
        /// </summary>
        [TestMethod]
        public void DynamicCode_IsSupported_FollowsTheRuntime()
        {
            Assert.AreEqual(RuntimeFeature.IsDynamicCodeSupported, DynamicCode.IsSupported, "what the runtime says");
            Assert.AreEqual(RuntimeFeature.IsDynamicCodeSupported, DynamicCode.CanEmit(), "the trial, for a runtime that does not say");
        }
#endif
    }
}
#endif

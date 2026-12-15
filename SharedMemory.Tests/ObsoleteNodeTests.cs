using System;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SharedMemory;

namespace SharedMemoryTests
{
    /// <summary>
    /// <c>CircularBuffer.Node</c> and its fields are obsolete: still there for existing subclasses, hidden from IntelliSense,
    /// and each with a message that names what replaces it. Against every library build.
    /// </summary>
    [TestClass]
    public class ObsoleteNodeTests
    {
        [TestMethod]
        public void Node_IsObsolete()
        {
            Type node = typeof(CircularBuffer).GetNestedType("Node", BindingFlags.Public);
            Assert.IsNotNull(node, "CircularBuffer.Node is still public");

            FieldInfo[] fields = node.GetFields(BindingFlags.Public | BindingFlags.Instance);
            CollectionAssert.AreEquivalent(
                new[] { "Next", "Prev", "DoneRead", "DoneWrite", "Offset", "Index", "AmountWritten" },
                fields.Select(f => f.Name).ToArray(), "Node's fields");

            foreach (MemberInfo member in new MemberInfo[] { node }.Concat(fields))
            {
                var obsolete = (ObsoleteAttribute)member.GetCustomAttributes(typeof(ObsoleteAttribute), false).SingleOrDefault();
                Assert.IsNotNull(obsolete, member.Name + " is marked obsolete");
                Assert.IsFalse(obsolete.IsError, member.Name + " warns, and still compiles");
#if LIBRARY_NET35
                StringAssert.Contains(obsolete.Message, "Write(Func<IntPtr, int>, int)", member.Name);
                StringAssert.Contains(obsolete.Message, "Read(Func<IntPtr, int>, int)", member.Name);
#else
                StringAssert.Contains(obsolete.Message, "TryClaimForWriting", member.Name);
                StringAssert.Contains(obsolete.Message, "TryClaimForReading", member.Name);
#endif
                StringAssert.Contains(obsolete.Message, "removed in 3.0", member.Name);

                var browsable = (EditorBrowsableAttribute)member.GetCustomAttributes(typeof(EditorBrowsableAttribute), false).SingleOrDefault();
                Assert.IsNotNull(browsable, member.Name + " is hidden from IntelliSense");
                Assert.AreEqual(EditorBrowsableState.Never, browsable.State, member.Name);
            }
        }
    }
}

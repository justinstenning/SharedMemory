using System;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SharedMemoryTests
{
    /// <summary>
    /// Runs a test only where the process can emit code, or with <see cref="ConditionMode.Exclude"/> only where it cannot.
    /// An app published with Native AOT cannot, and neither can these tests when run with
    /// <c>dotnet test -p:DynamicCodeSupport=false</c>, which takes the library down the same path.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, Inherited = false)]
    public sealed class DynamicCodeConditionAttribute : ConditionBaseAttribute
    {
        public DynamicCodeConditionAttribute()
            : this(ConditionMode.Include)
        {
        }

        public DynamicCodeConditionAttribute(ConditionMode mode)
            : base(mode)
        {
            IgnoreMessage = mode == ConditionMode.Include
                ? "Test needs a process that can emit code"
                : "Test is for a process that cannot emit code";
        }

        public override string GroupName
        {
            get { return nameof(DynamicCodeConditionAttribute); }
        }

        public override bool IsConditionMet
        {
            get
            {
#if NET
                return System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported;
#else
                return true;
#endif
            }
        }
    }
}

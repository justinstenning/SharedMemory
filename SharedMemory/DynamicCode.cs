// SharedMemory (File: SharedMemory\DynamicCode.cs)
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
#if NETCORE2_0
using System;
using System.Reflection;
using System.Reflection.Emit;

namespace SharedMemory
{
    /// <summary>
    /// Whether this process can emit code, for the .NET Standard 2.0 build, which cannot ask the runtime directly.
    /// </summary>
    internal static class DynamicCode
    {
        /// <summary>
        /// False where the runtime's own RuntimeFeature.IsDynamicCodeSupported says so (.NET Core 3.0 and later have it).
        /// Otherwise whether a one-instruction method could be emitted and run.
        /// </summary>
        internal static readonly bool IsSupported = Ask();

        private static bool Ask()
        {
            try
            {
                Type feature = typeof(object).Assembly.GetType("System.Runtime.CompilerServices.RuntimeFeature", false);
                PropertyInfo supported = feature == null ? null : feature.GetProperty("IsDynamicCodeSupported", BindingFlags.Public | BindingFlags.Static);
                if (supported != null && supported.PropertyType == typeof(bool) && !(bool)supported.GetValue(null, null))
                    return false;
            }
            catch (Exception)
            {
                return false;
            }
            return CanEmit();
        }

        /// <summary>
        /// Whether a method that returns 1 could be emitted and run. Any exception means it could not.
        /// </summary>
        internal static bool CanEmit()
        {
            try
            {
                var one = new DynamicMethod("One", typeof(int), Type.EmptyTypes, typeof(DynamicCode).Module);
                ILGenerator generator = one.GetILGenerator();
                generator.Emit(OpCodes.Ldc_I4_1);
                generator.Emit(OpCodes.Ret);
                return ((Func<int>)one.CreateDelegate(typeof(Func<int>)))() == 1;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
#endif

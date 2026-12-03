// SharedMemory (File: SharedMemory\NamedMapping.cs)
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
using System.IO;
using System.IO.MemoryMappedFiles;

namespace SharedMemory
{
    /// <summary>
    /// Shared memory with a name, which other processes open by that name: the library's own handle on the memory behind <see cref="SharedBuffer"/>.
    /// </summary>
    /// <remarks>
    /// <para>On Windows the memory is a named <see cref="MemoryMappedFile"/>. <see cref="SharedBuffer"/> assigns it to its protected
    /// <c>Mmf</c> field, maps its views from there, and disposes it, as it did before this type existed.</para>
    /// <para>On Linux x64 and arm64 the net10.0 build maps a file in /dev/shm, which this type holds open and removes when the last process
    /// lets go of it (<c>LinuxSharedFile</c>). <see cref="File"/> comes from <c>MemoryMappedFile.CreateFromFile</c>
    /// on a second descriptor of that file, so <see cref="SharedBuffer"/> maps its views as on Windows.</para>
    /// <para>On macOS the net10.0 build maps an <c>shm_open</c> object, which a lock file under /var/tmp, or under the options' folder, names (<c>MacSharedObject</c>).
    /// No <see cref="MemoryMappedFile"/> can be made from it, so <see cref="File"/> is null, and <see cref="SharedBuffer"/> works from
    /// <c>Memory</c> and <c>Pointer</c> instead (<c>MapsWithoutFile</c>).</para>
    /// <para>Elsewhere the net10.0 build throws <see cref="PlatformNotSupportedException"/>, naming the platform. The other builds leave it to
    /// <see cref="MemoryMappedFile"/>, which throws its own.</para>
    /// </remarks>
    internal sealed class NamedMapping : IDisposable
    {
#if NET10_0_OR_GREATER
        private LinuxSharedFile _linuxFile;
        private MacSharedObject _macObject;
#endif

        private NamedMapping(MemoryMappedFile file)
        {
            File = file;
        }

        /// <summary>
        /// Creates shared memory of <paramref name="size"/> bytes under <paramref name="name"/>.
        /// </summary>
        /// <param name="name">The name.</param>
        /// <param name="size">The size in bytes.</param>
        /// <param name="folder">The folder that holds the memory's file on Linux, and its lock folders on macOS, ending in <c>/</c>, or null for
        /// /dev/shm and /var/tmp (<see cref="OpenOptions.Folder"/>). Windows ignores it.</param>
        /// <exception cref="System.IO.IOException">The name is already in use.</exception>
        internal static NamedMapping CreateNew(string name, long size, string folder = null)
        {
#if NET10_0_OR_GREATER
            if (LinuxSharedFile.IsSupported)
                return Map(LinuxSharedFile.Create(name, size, folder), size);
            if (MacSharedObject.IsSupported)
                return Map(MacSharedObject.Create(name, size, folder));
            if (!OperatingSystem.IsWindows())
                throw PlatformSupport.NotSupported("named shared memory");
#endif
            return new NamedMapping(MemoryMappedFile.CreateNew(name, size));
        }

        /// <summary>
        /// Creates shared memory of <paramref name="size"/> bytes under <paramref name="name"/>, or returns null if the name is in use,
        /// keeping nothing of it: create-or-open's create, which then opens the name.
        /// </summary>
        /// <param name="name">The name.</param>
        /// <param name="size">The size in bytes.</param>
        /// <param name="folder">As <see cref="CreateNew"/>'s.</param>
        /// <exception cref="System.IO.IOException">The create failed other than for a name in use.</exception>
        internal static NamedMapping TryCreateNew(string name, long size, string folder = null)
        {
#if NET10_0_OR_GREATER
            if (LinuxSharedFile.IsSupported)
            {
                LinuxSharedFile linuxFile = LinuxSharedFile.TryCreate(name, size, folder);
                return linuxFile == null ? null : Map(linuxFile, size);
            }
            if (MacSharedObject.IsSupported)
            {
                MacSharedObject macObject = MacSharedObject.TryCreate(name, size, folder);
                return macObject == null ? null : Map(macObject);
            }
            if (!OperatingSystem.IsWindows())
                throw PlatformSupport.NotSupported("named shared memory");
#endif
#if NET40Plus
            try
            {
                return new NamedMapping(MemoryMappedFile.CreateNew(name, size));
            }
            catch (IOException e)
            {
                // The framework's create throws IOException for a name in use and for other failures alike; only its HResult tells them apart
                if (HResultOf(e) != ErrorAlreadyExists)
                    throw;
                return null;
            }
#else
            MemoryMappedFile file = MemoryMappedFile.TryCreateNew(name, size);
            return file == null ? null : new NamedMapping(file);
#endif
        }

#if NET40Plus
        /// <summary>
        /// ERROR_ALREADY_EXISTS as an HResult: what the framework's <see cref="MemoryMappedFile.CreateNew(string, long)"/> throws
        /// for a name in use, on every build that uses it.
        /// </summary>
        private const int ErrorAlreadyExists = unchecked((int)0x800700B7);

        private static int HResultOf(Exception e)
        {
#if NET40
            // Exception.HResult is protected before .NET Framework 4.5
            return System.Runtime.InteropServices.Marshal.GetHRForException(e);
#else
            return e.HResult;
#endif
        }

#endif
        /// <summary>
        /// Opens the shared memory another instance created under <paramref name="name"/>.
        /// </summary>
        /// <param name="name">The name.</param>
        /// <param name="folder">As <see cref="CreateNew"/>'s.</param>
        /// <exception cref="System.IO.FileNotFoundException">Nothing exists under the name.</exception>
        internal static NamedMapping OpenExisting(string name, string folder = null)
        {
#if NET10_0_OR_GREATER
            if (LinuxSharedFile.IsSupported)
                return Map(LinuxSharedFile.Open(name, folder), 0);
            if (MacSharedObject.IsSupported)
                return Map(MacSharedObject.Open(name, folder));
            if (!OperatingSystem.IsWindows())
                throw PlatformSupport.NotSupported("named shared memory");
#endif
            return new NamedMapping(MemoryMappedFile.OpenExisting(name));
        }

        /// <summary>
        /// Looks at <paramref name="folder"/> as a create or an open of <paramref name="name"/> in it would, so that a class that makes its events before
        /// its memory names itself when the folder is missing, rather than its first event. Does nothing for null, on Windows, which ignores the folder,
        /// or where there is no Unix backend, whose events then throw <see cref="PlatformNotSupportedException"/> as today.
        /// </summary>
        /// <param name="name">The buffer's name, for the message.</param>
        /// <param name="folder">As <see cref="CreateNew"/>'s.</param>
        /// <exception cref="DirectoryNotFoundException"><paramref name="folder"/> does not exist or is not a folder.</exception>
        /// <exception cref="UnauthorizedAccessException">The folder cannot be reached by this user.</exception>
        internal static void CheckFolder(string name, string folder)
        {
#if NET10_0_OR_GREATER
            if (folder == null)
                return;
            if (LinuxSharedFile.IsSupported)
                LinuxSharedFile.FolderFor(folder, name);
            else if (MacSharedObject.IsSupported)
                MacSharedObject.CheckRoot(folder, name);
#endif
        }

        /// <summary>
        /// The <see cref="MemoryMappedFile"/>, for <see cref="SharedBuffer"/> to assign to its protected <c>Mmf</c> field.
        /// </summary>
        internal MemoryMappedFile File { get; private set; }

#if NET10_0_OR_GREATER
        /// <summary>
        /// Whether the memory is mapped here without a <see cref="MemoryMappedFile"/>, as on macOS: <see cref="File"/> is null, and
        /// <see cref="Memory"/> and <see cref="Pointer"/> stand in for a view of it.
        /// </summary>
        internal static bool MapsWithoutFile
        {
            get { return MacSharedObject.IsSupported; }
        }

        /// <summary>
        /// Where <see cref="MapsWithoutFile"/>, the whole of the memory as mapped, which may run past the buffer to the end of a page; otherwise null.
        /// </summary>
        internal System.Runtime.InteropServices.SafeBuffer Memory
        {
            get { return _macObject != null ? _macObject.Memory : null; }
        }

        /// <summary>
        /// Where <see cref="MapsWithoutFile"/>, the start of <see cref="Memory"/>, valid until this instance is disposed; otherwise null.
        /// </summary>
        internal unsafe byte* Pointer { get; private set; }

        /// <summary>
        /// Takes over <paramref name="macObject"/>, holding a pointer into its mapping until <see cref="Dispose"/>.
        /// </summary>
        private static unsafe NamedMapping Map(MacSharedObject macObject)
        {
            try
            {
                byte* pointer = null;
                macObject.Memory.AcquirePointer(ref pointer);
                macObject.CloseAtExit();
                return new NamedMapping(null) { _macObject = macObject, Pointer = pointer };
            }
            catch
            {
                macObject.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Maps <paramref name="linuxFile"/>, all of it when <paramref name="capacity"/> is 0, and takes it over.
        /// </summary>
        private static NamedMapping Map(LinuxSharedFile linuxFile, long capacity)
        {
            Microsoft.Win32.SafeHandles.SafeFileHandle mapped = null;
            try
            {
                mapped = linuxFile.OpenForMapping();
                var file = MemoryMappedFile.CreateFromFile(mapped, null, capacity, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, false);
                linuxFile.CloseAtExit();
                return new NamedMapping(file) { _linuxFile = linuxFile };
            }
            catch
            {
                if (mapped != null)
                    mapped.Dispose();
                linuxFile.Dispose();
                throw;
            }
        }
#endif

        /// <summary>
        /// For the finaliser of a <see cref="SharedBuffer"/> nobody closed: gives up the pointer this instance holds into the mapping on macOS,
        /// so that the mapping's own finaliser unmaps it. Elsewhere it holds none. The object and its lock file are left to their own finaliser.
        /// </summary>
        internal unsafe void ReleasePointer()
        {
#if NET10_0_OR_GREATER
            if (_macObject != null && Pointer != null)
            {
                Pointer = null;
                _macObject.Memory.ReleasePointer();
            }
#endif
        }

        /// <summary>
        /// Releases what this instance holds besides <see cref="File"/>, which <see cref="SharedBuffer"/> disposes. On Windows that is nothing;
        /// on Linux it is the file, which is removed if no other process holds it; on macOS the mapping, and the object and its lock file,
        /// which are removed if no other process holds them.
        /// </summary>
        public unsafe void Dispose()
        {
#if NET10_0_OR_GREATER
            if (_linuxFile != null)
            {
                _linuxFile.Dispose();
                _linuxFile = null;
            }
            if (_macObject != null)
            {
                if (Pointer != null)
                    _macObject.Memory.ReleasePointer();
                Pointer = null;
                _macObject.Dispose();
                _macObject = null;
            }
#endif
        }
    }
}

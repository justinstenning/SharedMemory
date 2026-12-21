SharedMemory
============

C# shared memory classes for sharing data between processes (Array, Buffer, Circular Buffer and RPC)

[![CI](https://github.com/justinstenning/SharedMemory/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/justinstenning/SharedMemory/actions/workflows/ci.yml)

About
-----

SharedMemory is a set of C# classes for fast inter-process communication (IPC) between processes on the same machine: a shared array, a buffer you can read and write, a circular buffer for passing messages, and a simple RPC channel built on the circular buffer. The processes share the memory directly, with no socket or pipe in between.

On Windows the library uses .NET's named memory-mapped files and named events, with a wrapper of its own for .NET 3.5. .NET doesn't support those on Linux or macOS, so from 2.4.0 the `net10.0` build brings its own there: files in `/dev/shm` on Linux and POSIX shared memory on macOS, with events the library implements itself. [Platforms](#platforms) has the details.

Classes
-------

 * `SharedMemory.SharedBuffer` - an abstract base class that wraps a named block of shared memory, exposing the read/write operations and implementing a small header to allow clients to open the shared buffer without knowing the size beforehand.
 * `SharedMemory.BufferWithLocks` - an abstract class that extends SharedMemory.SharedBuffer with a read gate and a write gate, two named events that `AcquireReadLock`, `AcquireWriteLock` and their `Release` methods close and open. They are gates, not exclusive locks: see [Read and write locks](#read-and-write-locks).
 * `SharedMemory.SharedArray` - a simple generic array implementation utilising a shared memory buffer. Inherits from SharedMemory.BufferWithLocks, so its reads and writes wait at its gates.
 * `SharedMemory.BufferReadWrite` - provides read/write access to a shared memory buffer, with various overloads to support reading and writing structures, copying to and from IntPtr and so on. Inherits from SharedMemory.BufferWithLocks, so its reads and writes wait at its gates.
 * `SharedMemory.CircularBuffer` - lock-free FIFO circular buffer implementation (aka ring buffer). Supporting 2 or more nodes, this implementation supports multiple readers and writers, which compete for items: see [Circular buffer readers and capacity](#circular-buffer-readers-and-capacity). The lock-free approach is implemented using Interlocked.CompareExchange and named events.
 * `SharedMemory.RpcBuffer` - simple bi-directional RPC channel using `SharedMemory.CircularBuffer`. Each channel has two ends: the owner, which creates it, and the opener, which joins it. An `RpcBuffer` from 2.4.0 or later cannot share a channel with one from 2.3 or earlier, so upgrade both ends together. Every build has it except the .NET Framework 3.5 and 4.0 ones.

Example Usage
-------------

Each example is two programs. To try one, create two console projects, add the `SharedMemory` package to both, paste one program into each `Program.cs`, and run them from two terminals. The package's .NET Standard builds depend on `System.Runtime.CompilerServices.Unsafe`, and the .NET Standard 2.0 build on `System.Reflection.Emit.Lightweight` as well. The other builds have no dependencies.

The constructor that takes a size creates a buffer, and the one that takes only a name opens a buffer that another process created. Opening a name that no process has open throws `FileNotFoundException`. A buffer lasts for as long as a process has it open, so the first program in each example waits for you to press Enter before it closes.

`BufferReadWrite`, `SharedArray<T>` and `CircularBuffer` also have constructors that take options: a `SharedMemoryOptions`, or a `CircularBufferOptions` for a `CircularBuffer`. With `OpenMode` set to `SharedMemoryOpenMode.CreateOrOpen`, the constructor that takes a size creates the buffer if the name is free, and otherwise opens the one that's there, once it has checked that it's the same kind with the same sizes. If that buffer's owner had closed it, as when your producer restarts while your consumer still has it open, your instance takes it over and becomes its owner, and `ShuttingDown` turns false again in every process. A reader that gets 0 while `ShuttingDown` is true, or `Closed` from `TryRead`, should wait a little and read again. With `OpenTimeout` set, the constructor that takes only a name waits up to that long for the buffer to appear and be ready, so your consumer can start before your producer, and in every build but the .NET Framework 3.5 one `OpenCancellationToken` lets you stop waiting. `SharedBuffer.TryGetInfo` tells you a buffer's kind and sizes without opening it.

A process gets a buffer's memory one page at a time, the first time it uses each page, and that first use is slower than the ones after it. With `PreTouchPages` set, the constructor uses every page itself before it returns, so the first reads and writes of a large buffer don't stall. It changes nothing in the buffer, so it's safe on one that other processes are already reading and writing. It applies to the instance you pass it to, whether that creates the buffer or opens it, and each process gets its pages separately, so set it in every process whose first reads and writes matter. The constructor then takes longer, in proportion to the buffer's size, `OpenTimeout` and `OpenCancellationToken` don't cut that short, and the buffer's whole size counts as memory in use from the start. On Linux, if `UnixDirectory` names a folder on disk, the operating system also writes the whole file out once. `PreTouchPages` is in the .NET Framework 4.6 and later, .NET Standard and .NET 10 builds. An `RpcBuffer` doesn't have it.

In every build but the .NET Framework 3.5 one, `CircularBuffer.TryRead` and `TryWrite` take a `TimeSpan` timeout and an optional `CancellationToken`, and return a `CircularBufferStatus` that tells you whether the call timed out or found the buffer closed, as the `CircularBuffer` example shows. In those builds `BufferReadWrite` and `SharedArray<T>` also have `TryAcquireReadLock` and `TryAcquireWriteLock`, with the same timeout and token, and read and write an `ArraySegment<T>` as well as an array. In the .NET Standard 2.1 and .NET 10 builds, all three classes read and write spans too.

The examples use top-level statements and `using var`. A .NET Framework project defaults to C# 7.3, so there set `<LangVersion>9.0</LangVersion>` or later in the project file, or move the code into `Main` and use `using` blocks.

### SharedArray

The first program creates an array of 10 integers and sets two of them:

```csharp
using System;
using SharedMemory;

using var numbers = new SharedArray<int>("MySharedArray", length: 10);
numbers[0] = 123;
numbers[numbers.Length - 1] = 456;

Console.WriteLine("Start the second program, then press Enter here to close the array");
Console.ReadLine();
```

The second opens the array by name and reads them back. It gets the length from the buffer:

```csharp
using System;
using System.IO;
using SharedMemory;

try
{
    using var numbers = new SharedArray<int>("MySharedArray");
    Console.WriteLine(numbers.Length);
    Console.WriteLine(numbers[0]);
    Console.WriteLine(numbers[numbers.Length - 1]);
}
catch (FileNotFoundException)
{
    Console.WriteLine("No process has MySharedArray open. Start the first program before this one.");
}
```

The first program prints:

```text
Start the second program, then press Enter here to close the array
```

The second prints:

```text
10
123
456
```

If you start the second program while the first isn't running, it prints:

```text
No process has MySharedArray open. Start the first program before this one.
```

### BufferReadWrite

A `BufferReadWrite` is a block of bytes that you read and write at the positions you choose. The first program creates one of 1,024 bytes and writes two integers to it:

```csharp
using System;
using SharedMemory;

using var buffer = new BufferReadWrite("MySharedBuffer", bufferSize: 1024);

int first = 123;
buffer.Write(ref first);                                   // at the start of the buffer
int second = 456;
buffer.Write(ref second, bufferPosition: sizeof(int));     // straight after the first

Console.WriteLine("Start the second program, then press Enter here to close the buffer");
Console.ReadLine();
```

The second opens the buffer and reads them from the same positions:

```csharp
using System;
using SharedMemory;

// Throws FileNotFoundException if no process has MySharedBuffer open
using var buffer = new BufferReadWrite("MySharedBuffer");

buffer.Read(out int first);
buffer.Read(out int second, bufferPosition: sizeof(int));
Console.WriteLine(first);
Console.WriteLine(second);
```

The first program prints:

```text
Start the second program, then press Enter here to close the buffer
```

The second prints:

```text
123
456
```

### CircularBuffer

A `CircularBuffer` passes messages from its writers to its readers, in order. The producer creates one with 16 nodes of 1,024 bytes each and writes two messages:

```csharp
using System;
using System.Text;
using SharedMemory;

using var producer = new CircularBuffer("MyChannel", nodeCount: 16, nodeBufferSize: 1024);

foreach (string text in new[] { "hello", "world" })
{
    // TryWrite waits up to a second for a free node. It writes the whole message, or throws if the message
    // is bigger than a node.
    if (producer.TryWrite(Encoding.UTF8.GetBytes(text), TimeSpan.FromSeconds(1)) != CircularBufferStatus.Ok)
        Console.WriteLine("The buffer stayed full for a second");
}

Console.WriteLine("Start the consumer, then press Enter here to close the buffer");
Console.ReadLine();
```

The consumer opens the buffer and reads until the producer closes it:

```csharp
using System;
using System.Text;
using SharedMemory;

// Throws FileNotFoundException if no process has MyChannel open
using var consumer = new CircularBuffer("MyChannel");
var message = new byte[consumer.NodeBufferSize];

while (true)
{
    CircularBufferStatus status = consumer.TryRead(message, out int length, TimeSpan.FromSeconds(1));
    if (status == CircularBufferStatus.Ok)
        Console.WriteLine(Encoding.UTF8.GetString(message, 0, length));
    else if (status == CircularBufferStatus.Closed)
        break;   // the producer has closed the buffer, and nothing is left in it
    // TimedOut means nothing arrived within the second, so look again. TooSmall can't happen here,
    // because message holds a whole node.
}
```

The producer prints:

```text
Start the consumer, then press Enter here to close the buffer
```

The consumer prints the two messages, and ends when you press Enter in the producer:

```text
hello
world
```

To write an item straight into the buffer's memory, write or read several items in one step, or have a full buffer drop its oldest item, see [Claims, batches and a full buffer](#claims-batches-and-a-full-buffer).

### RpcBuffer

An `RpcBuffer` has no separate constructors for creating and opening. The first `RpcBuffer` on a channel becomes its owner and the second becomes its opener, and `IsChannelOwner` tells you which one you have. Start this program first. It owns the channel and answers each request with the sum of two numbers:

```csharp
using System;
using SharedMemory;

using var calculator = new RpcBuffer("MyCalculator", (msgId, payload) =>
{
    return BitConverter.GetBytes(payload[0] + payload[1]);
});
Console.WriteLine("Channel owner: " + calculator.IsChannelOwner);

Console.WriteLine("Start the caller, then press Enter here to close the channel");
Console.ReadLine();
```

The caller joins the channel as its opener and asks for 123 plus 10:

```csharp
using System;
using SharedMemory;

using var caller = new RpcBuffer("MyCalculator");
Console.WriteLine("Channel owner: " + caller.IsChannelOwner);

RpcResponse response = caller.RemoteRequest(new byte[] { 123, 10 }, timeoutMs: 5000);
// Success is false if no answer came within the timeout
if (response.Success)
    Console.WriteLine(BitConverter.ToInt32(response.Data, 0));
else
    Console.WriteLine("No answer within 5 seconds");
```

The first program prints:

```text
Channel owner: True
Start the caller, then press Enter here to close the channel
```

The caller prints:

```text
Channel owner: False
133
```

### RpcBufferOptions

An `RpcBuffer` can also take an `RpcBufferOptions`. This program keeps a running total. It handles one message at a time, in the order they arrive, so its handler can change the total without a lock:

```csharp
using System;
using SharedMemory;

int total = 0;
var options = new RpcBufferOptions
{
    Dispatch = RpcDispatch.Ordered,
    ErrorDetail = RpcErrorDetail.Message,
};
using var adder = new RpcBuffer("MyTotal", (msgId, payload, token) =>
{
    int number = payload[0];
    int seconds = payload[1];
    if (number > 100)
        throw new InvalidOperationException(number + " is too much to add");

    // Stands in for slow work, and stops early if the caller gives up
    if (token.WaitHandle.WaitOne(TimeSpan.FromSeconds(seconds)))
        return null;

    total += number;
    return BitConverter.GetBytes(total);
}, options);

Console.WriteLine("Start the caller, then press Enter here to close the channel");
Console.ReadLine();
```

The caller sends two numbers with `Post`, which asks for no answer, and then makes four requests. The second is refused, and the third gives up on a minute of work after half a second:

```csharp
using System;
using SharedMemory;

var options = new RpcBufferOptions { RemoteCancel = true };
using var caller = new RpcBuffer("MyTotal", options);

caller.Post(new byte[] { 1, 0 });
caller.Post(new byte[] { 2, 0 });

Print(caller.RemoteRequest(new byte[] { 3, 0 }, timeoutMs: 5000));
Print(caller.RemoteRequest(new byte[] { 200, 0 }, timeoutMs: 5000));
Print(caller.RemoteRequest(new byte[] { 50, 60 }, timeoutMs: 500));
Print(caller.RemoteRequest(new byte[] { 4, 0 }, timeoutMs: 5000));

static void Print(RpcResponse response)
{
    if (response.Success)
        Console.WriteLine("Total: " + BitConverter.ToInt32(response.Data, 0));
    else if (response.Status == RpcResponseStatus.RemoteError)
        Console.WriteLine("The handler threw " + response.ErrorMessage);
    else
        Console.WriteLine("Failed: " + response.Status);
}
```

The first program prints:

```text
Start the caller, then press Enter here to close the channel
```

The caller prints:

```text
Total: 6
The handler threw System.InvalidOperationException: 200 is too much to add
Failed: TimedOut
Total: 10
```

- `Dispatch` is set at the end with the handler. Without `RpcDispatch.Ordered`, handlers run at the same time and in any order. With it, a handler must not wait for a call that needs this end to answer another one, because that one is queued behind it.
- `Post` returns true once the message is in the channel, and false if it found no room within its timeout, which is 30 seconds unless you pass another. It doesn't tell you whether the handler ran or threw.
- `response.Status` says why a request failed. `response.ErrorMessage` has the exception's text if the handler's end sets `ErrorDetail`. That text goes to the other process, so leave `ErrorDetail` alone if that process shouldn't see it.
- `RemoteCancel` is set at the end that makes the requests. When one times out or you cancel it, the other end is told, and a handler that takes a `CancellationToken` as its third parameter can stop. Without `RemoteCancel`, the handler runs on.
- `MessageSent` takes a callback that is called for each message this end sends, for logging. `Statistics.PendingRequests` and `Statistics.RunningHandlers` tell you what is under way.

Everything in this example needs SharedMemory 2.5.0 at the end that uses it. The other end can still be running 2.4.0. Its handler runs for a message you `Post`, and the answer it sends back is ignored. It sends no error text, and it can't be told to stop a request you have given up on.

Platforms
---------

Version 2.4.0 adds Linux and macOS through a new `net10.0` build, so to use the library there your app needs to target .NET 10 or later. An app on an older .NET picks up the `netstandard2.0` or `netstandard2.1` build instead, and on Linux and macOS those throw `PlatformNotSupportedException`.

| Platform | What you get |
| -------- | ------------ |
| Windows | Every build, as before |
| Linux x64 and arm64 | The `net10.0` build, tested |
| macOS 14.4 or later on Apple silicon | The `net10.0` build, tested |
| macOS 14.4 or later on Intel | The `net10.0` build, but not tested |
| Anything else | `PlatformNotSupportedException` |

The Linux tests have run on glibc-based distributions such as Ubuntu, and on Alpine (x64), which uses musl.

macOS versions before 14.4 don't have the system calls the library waits with (`os_sync_wait_on_address` and the calls that go with it). There, every class that waits throws `PlatformNotSupportedException` naming the missing calls, and that's every class in the library except your own subclasses of `SharedBuffer`.

On any other platform, such as 32-bit Linux, FreeBSD, iOS or Android, the exception tells you the OS, its version and the process architecture.

SharedMemory 3.0 will need .NET Framework 4.7.2 or later. Apps on an older .NET Framework can stay on 2.x, which remains on NuGet.

### Names on Linux and macOS

On Linux and macOS, a name with no prefix, or with `Local\`, belongs to your user account. Each user has their own set of these names, so if two users each create a buffer called `TEST`, they get two separate buffers. Any of your own processes can open your names, whichever terminal, SSH login or session it was started from. On Windows these names belong to a session instead, but the terminals you open on your desktop all share one, so on every platform two programs started from two terminals find each other.

A `Global\` name is one name for the whole machine, as on Windows, but for now only the user who created a buffer can read or write it. Processes running as different users can't share memory through it, so on Linux and macOS a `Global\` name works like an unprefixed one, except that while you hold it, another user who tries to use the name gets an exception. It's there so that code written for Windows runs unchanged.

`RpcBuffer` channels follow these rules too. The two ends of a channel find each other from any terminal or session, whichever .NET 10 version each one runs on.

### Where the memory lives

On Linux, each buffer is a file in `/dev/shm`, so `ls /dev/shm` shows you what's in use. A name becomes `SharedMemory.u{uid}.{name}`, or `SharedMemory.global.{name}` for a `Global\` name, and only you can read or write the file (mode 0600). The events a buffer uses are small 64-byte files next to it, named as Windows names them: `{name}_evt_write`, `{name}_evt_read`, `{name}_evt_dataexists` and `{name}_evt_nodeavail`. The library escapes names to make valid file names (`a/b%c` becomes `a%2Fb%25c`), and shortens a very long name, adding a hash.

The library reserves a buffer's full size when it creates it, so if `/dev/shm` doesn't have room you get an `IOException` straight away, rather than a crash part-way through a write later on.

On macOS, each buffer and event is a POSIX shared memory object (`shm_open`). macOS has no way to list those, so the library keeps a small lock file for each one, in `/var/tmp/.SharedMemory-uid{uid}/` for your own names and in `/var/tmp/.SharedMemory-global/` for `Global\` names. A lock file is named after its buffer, followed by `~` and a hash. The hash is there because the macOS file system ignores case. Without it, `TEST` and `test` would collide, though on Windows and Linux they're two different buffers.

An `RpcBuffer` channel uses seven of these names. Its two buffers, `{name}_Owner_SharedMemory_MMF` and `{name}_Opener_SharedMemory_MMF`, have two events each. Only the channel's owner holds the seventh, `{name}SharedMemory_OwnerMutex`, and while it does, the next `RpcBuffer` on the channel becomes the opener. On Linux that one is an empty file, `SharedMemory.u{uid}.{name}SharedMemory_OwnerMutex`. On macOS each of the seven has a lock file, as any buffer does.

### Choosing the folder

`SharedMemoryOptions.UnixDirectory` moves a buffer's files to a folder you choose, and `CircularBufferOptions` has it too:

```csharp
var options = new SharedMemoryOptions { UnixDirectory = "/srv/shm" };
using var buffer = new BufferReadWrite("MyBuffer", 1024, options);
```

 * On Linux, the buffer's file and its events' files go in that folder instead of `/dev/shm`, under the same names.
 * On macOS, the lock folders go there instead of `/var/tmp`, as `/srv/shm/.SharedMemory-uid{uid}/` and `/srv/shm/.SharedMemory-global/`. The memory is still a POSIX shared memory object.
 * On Windows, the library checks the value and then ignores it, so the same code runs there.

On Linux and macOS, every process that uses a buffer has to give the same folder. A process that gives another folder, or none, won't find the buffer, and if it creates the name, it gets a separate buffer.

The value has to be an absolute path, one that starts with `/`. Anything else throws `ArgumentException`, on every OS. The library never creates the folder. If it doesn't exist, or isn't a folder, the constructor throws `DirectoryNotFoundException` straight away, even with `OpenTimeout` set. To look for a buffer in the folder, pass the same options to `SharedBuffer.TryGetInfo(name, options, out info)`.

On Linux the files in the folder are the buffers' memory, so put the folder on a memory-backed file system (tmpfs). On macOS, don't put it under `/tmp`. macOS deletes files there whose times are all more than 3 days old, even lock files that are in use.

The library doesn't check who owns the folder or who can write to it. Anyone who can write to it can remove or rename the files the library keeps there, and then other processes no longer find those buffers, so make it writable only by the users that share them.

An `RpcBuffer` takes the folder in an `RpcBufferOptions`, which also holds the channel's sizes, `BufferCapacity` and `BufferNodeCount`, and the options shown under [RpcBufferOptions](#rpcbufferoptions). Each kind of handler has a constructor that takes options, and so does an end with no handler:

```csharp
var options = new RpcBufferOptions { UnixDirectory = "/srv/shm" };
using var calculator = new RpcBuffer("MyCalculator", (msgId, payload) =>
{
    return BitConverter.GetBytes(payload[0] + payload[1]);
}, options);
```

The caller joins with `new RpcBuffer("MyCalculator", options)`. On Linux and macOS, both ends have to give the same folder. An end with a folder and an end without one are on two different channels, and each becomes the owner of its own.

### Sharing between containers

Two containers can share buffers through a folder that both of them mount. Make a folder on a tmpfs on the host, mount it into both containers at the same path, such as `/srv/shm`, and set `UnixDirectory` to that path in both programs. The buffers then stay out of each container's own `/dev/shm`, which Docker and Podman limit to 64 MB by default.

Each buffer belongs to a user, so the processes in both containers have to run as the same user: the same uid in the containers and on the host. A process with another uid can't open your buffers. Unprefixed and `Local\` names are its own, so it gets `FileNotFoundException` for yours, and a `Global\` name gives it `UnauthorizedAccessException`, because only the user who created a buffer can read or write its files.

### When a process ends

What a process leaves behind depends on how it ends:

 * When the last process using a buffer closes or disposes it, the library removes the buffer's files, just as Windows frees the memory when the last handle closes.
 * When a process returns from `Main` or calls `Environment.Exit`, the library cleans up every buffer the process still has open, whether you disposed it or not.
 * When a process is killed, crashes with an unhandled exception, or is stopped by a signal such as SIGTERM or Ctrl+C, nothing gets cleaned up. Its files stay until some process next creates or opens the same name, or looks at it with `TryGetInfo`. That removes them, so a create succeeds, an open throws `FileNotFoundException`, and `TryGetInfo` returns false. Until then, the files still take up memory. On Linux they last until the user logs out or the machine restarts. On macOS the shared memory objects last until logout or a restart, and the lock files in `/var/tmp` survive restarts.

If your app can be stopped with SIGTERM or Ctrl+C, catch those signals and return from `Main`, so that the cleanup runs. The .NET Generic Host already does this, so if your app runs through `Host.Run` or `RunAsync` there's nothing more to do. Otherwise, something like this works:

    using System.Runtime.InteropServices;

    var stopping = new CancellationTokenSource();
    void Stop(PosixSignalContext context)
    {
        context.Cancel = true;   // don't end the process here: return from Main instead
        stopping.Cancel();
    }
    using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
    using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);

    using var buffer = new SharedMemory.CircularBuffer("MyBuffer", nodeCount: 4, nodeBufferSize: 1024);
    while (!stopping.IsCancellationRequested)
    {
        // work with the buffer
    }

If an `RpcBuffer` channel's owner is killed, the next `RpcBuffer` you create on the channel becomes its owner straight away. If the old opener is still open, though, it still holds the channel's buffers, and every new `RpcBuffer` on the channel throws `IOException` until that opener is disposed or its process ends.

### When users log out

On Linux, systemd removes every file a user owns in `/dev/shm` when that user's last session ends, including buffers that are still in use. This is the `RemoveIPC=yes` setting, and it's on by default. It matters for anything that keeps running after you log out, such as a service running under an ordinary user account. The process can still use the buffers it has, but nothing else can open them, and creating the same name again makes a new, separate buffer. Any one of these avoids it:

 * run `loginctl enable-linger {user}`, so that systemd doesn't treat the user as logged out;
 * run the processes as a system user (uid 999 or below by default), which systemd leaves alone;
 * set `RemoveIPC=no` in `/etc/systemd/logind.conf`.

macOS 12 and later do something similar. There, launchd removes a user's shared memory objects when the user logs out - although this hasn't been tested here. After it happens, opening the name throws `FileNotFoundException`. If your processes need to keep sharing memory after a logout, run them under an account of their own, such as a launch daemon's.

### Another user's lock folder on macOS

The first time you create a buffer with an unprefixed or `Local\` name, the library creates the folder `/var/tmp/.SharedMemory-uid{uid}`, which only you can read. Anyone can write to `/var/tmp`, so another local user could create that folder before you do. The library won't use a folder that belongs to someone else, so from then on every unprefixed or `Local\` name you use throws `UnauthorizedAccessException`, until an administrator deletes the folder. Under a `UnixDirectory` that other users can't write to, no other user, short of an administrator, can create the folder before you do.

### Speed

A round trip between two processes passing a message back and forth through two `CircularBuffer`s takes:

 * about 3 µs on Linux x64 (AMD Ryzen 7 9800X3D);
 * about 6 µs on macOS on an M1 Pro when macOS runs both processes on the performance cores, and about 36 µs when it runs them on the efficiency cores, which it sometimes does;
 * the same on Windows as with 2.3.4.

### Members that are null on Linux and macOS

This only matters if you subclass the library's classes. The protected `BufferWithLocks.WriteWaitEvent` and `ReadWaitEvent`, and `CircularBuffer.DataExists` and `NodeAvailable`, are obsolete. They're `EventWaitHandle`s on Windows only and null on Linux and macOS, and the library waits on and signals its own events whatever a subclass assigns to them. To hold reads back, use `AcquireWriteLock` instead; to hold writes back, `AcquireReadLock`. From 2.5.0, code that uses them doesn't compile, though a subclass you built against 2.4.0 keeps running. They're removed in 3.0. `SharedBuffer.Mmf` and `View` are null on macOS, where there's no `MemoryMappedFile` behind a buffer. A subclass that uses any of them only works on Windows.

### Native AOT

From 2.5.0 you can use the package in an app published with Native AOT (`<PublishAot>true</PublishAot>`) or trimmed, and it adds no trim or AOT warnings to your publish. An app on .NET 10 or later gets the `net10.0` build. An app on .NET 8 or 9 gets the `netstandard2.1` build, which works under Native AOT in the same way and with the same two limits below. Like that build in any app, it has shared memory on Windows only.

A Native AOT app can't emit code, and it keeps no record of a structure's fields for the library to read. So there the library can't check how your process lays a structure out, or copy it field by field. It copies every structure as one block, in the layout your process gives it. In a 64-bit process that's the layout shared memory holds (see [Element sizes from 2.3.4](#element-sizes-from-234)), so a Native AOT app shares structures with other processes the same way as a regular 64-bit .NET 10 app. Two things differ:

 * The app has to be 64-bit. A 32-bit process lays some structures out differently, and without their fields the library can't tell which, so in a 32-bit Native AOT app the library's classes throw when you first use them: a `TypeInitializationException` holding a `PlatformNotSupportedException`.
 * A structure that holds a reference is refused, as in a regular app, but the exception's message names the structure and not the field.

A runtime that isn't .NET and can't emit code, such as Unity's IL2CPP, gets one of the .NET Standard builds, and they treat it the same way: every structure is copied as one block, in the layout that runtime gives it. The library can't check that layout there. Integers, floating-point numbers and structures made only of them are laid out the same everywhere. A structure that holds a `decimal` or a `DateTime`, or a `bool` or `char` in an explicit layout, may be laid out differently from the way a .NET process shares it, so don't share those with a .NET process from such a runtime. IL2CPP isn't tested.

Behaviour to know
-----------------

### Circular buffer readers and capacity

Readers of one `CircularBuffer` compete for items: each item goes to the one reader that claims its node first, not to every reader. For every reader to see every item, give each reader a buffer of its own.

Broadcasting, where every reader sees every item, is on the roadmap as a mode of a new buffer type. You can follow it on [#8](https://github.com/justinstenning/SharedMemory/issues/8).

A `CircularBuffer` created with `nodeCount` nodes holds at most `nodeCount - 1` unread items, because one node always stays free. A writer that finds no free node waits for a reader, up to its timeout, and then `Write` returns 0 and `TryWrite` returns `TimedOut`. `CircularBufferOptions.FullMode` can have the writer return at once instead, or remove the oldest unread item to make room: see [Claims, batches and a full buffer](#claims-batches-and-a-full-buffer).

`Read` into an array smaller than the next item copies what fits and drops the rest of the item. `TryRead` returns `TooSmall` instead, with the item's size in `length`, and leaves the item in the buffer for a read that has room for it, apart from one race between several readers that its documentation describes.

A write that writes nothing still takes a node: `Write(new byte[0])`, a `Write(Func)` callback that returns 0, or one that throws. Readers skip these empty nodes and go on to the next item, within their timeout, so `Read` never returns 0 for one and never calls your `Read(Func)` callback on one. Readers using a version before 2.4.0 don't skip empty nodes: `Read(byte[])`, `Read<T>(T[])` and `Read(IntPtr)` return 0 for one, `Read<T>(out T)` returns the bytes the node held before, and `Read(Func)` calls your callback on it.

When a `CircularBuffer`'s owner closes it, `ShuttingDown` turns true for every other instance that has it open. The owner is the instance that created the buffer, or one that took it over. Your readers still get the items left in the buffer, and your writers can still write while there's room. But once there's nothing to read, or no room, `Read` and `Write` return 0 straight away instead of waiting out their timeout. So a loop that reads or writes until the owner goes should check `ShuttingDown`, or it will spin. A `Read` or `Write` that's waiting when you close the instance it's called on returns 0 too. `TryRead` and `TryWrite` return `Closed` in both cases, so a loop of them needs no `ShuttingDown` check.

### Claims, batches and a full buffer

A claim lets you work on an item where it lies in the buffer, with no copy. `TryClaimForWriting` reserves the next free node and gives you its bytes: write the item into them, then call `Commit` with its length. `TryClaimForReading` takes the next item and gives you its bytes and its `Length`: read them, then call `Release`. Each program below is whole, and runs in one process to stay short. The same calls work between processes.

```csharp
using System;
using System.Text;
using SharedMemory;

using var ring = new CircularBuffer("MyClaims", nodeCount: 16, nodeBufferSize: 1024);

foreach (string text in new[] { "hello", "", "world" })
{
    if (ring.TryClaimForWriting(out var claim, TimeSpan.FromSeconds(1)) != CircularBufferStatus.Ok)
        continue;   // the buffer stayed full for a second

    using (claim)   // gives the node up if Commit is never reached
    {
        if (text.Length == 0)
            continue;   // leaves the block without a Commit, so the claim is aborted

        int length = Encoding.UTF8.GetBytes(text, claim.Span);   // straight into the buffer's memory
        claim.Commit(length);
    }
}

while (ring.TryClaimForReading(out var item, TimeSpan.Zero) == CircularBufferStatus.Ok)
{
    using (item)   // returns the node to the writers
        Console.WriteLine($"{item.Length} bytes: {Encoding.UTF8.GetString(item.Span)}");
}
```

It prints:

```text
5 bytes: hello
5 bytes: world
```

What to know about a claim:

 * Finish every claim. A write claim ends with `Commit` or `Abort`, a read claim with `Release`, and `Dispose` does the same for one you haven't finished, so `using` is the safe way to hold one. A claim that is never finished keeps its node for good: readers never get past an unfinished write claim, and writers run out of room once the buffer comes round to a claim of either kind.
 * `Abort` leaves an empty item in the buffer, which readers skip, as they skip any write that wrote nothing. `Commit(0)` does the same.
 * A read claim can't be put back. Once you have the item, no other reader gets it.
 * A claim keeps the buffer's memory mapped until it is finished. `Close` and `Dispose` on the buffer return at once while a claim is live, the claim's bytes stay usable, and `Commit` still delivers the item. A subclass can't open that instance again until the claim is finished.
 * Don't use a claim's `Span` or `Pointer` after finishing it. The node then belongs to the next writer. The claim's `Span` and `Pointer` throw `InvalidOperationException` once it is finished, and so does a second `Commit`, but a `Span` you took earlier still points at the node.
 * A claim is a `ref struct`: it can be a local variable, but not a field, and it can't cross an `await`. Disposing one with `using` needs C# 8 or later. A .NET Framework project that compiles as C# 7.3 calls `Dispose()` in a `finally` block instead.
 * `Span` is there on .NET and .NET Standard 2.1. On .NET Framework and .NET Standard 2.0 a claim gives `Pointer` and `Capacity` (or `Length`) in its place, for `Marshal.Copy` or unsafe code. The .NET Framework 3.5 build has no claims or batches. It does have the two options below.

#### Batches

`TryClaimBatchForWriting` reserves several nodes in one step, and `TryClaimBatchForReading` takes several items. A batch reserves all its nodes at once and wakes a waiting reader or writer at most once, so it costs less than a call per item. A reader sees none of the items until `Commit`, so a batch suits items that are ready together, not ones a reader is waiting for.

```csharp
using System;
using System.Buffers.Binary;
using SharedMemory;

using var ring = new CircularBuffer("MySamples", nodeCount: 64, nodeBufferSize: 8);

var samples = new long[40];
for (int i = 0; i < samples.Length; i++)
    samples[i] = i * i;

int written = 0;
while (written < samples.Length)
{
    // Up to 16 nodes. The batch holds fewer when fewer are free, and never none.
    if (ring.TryClaimBatchForWriting(16, out var batch, TimeSpan.FromSeconds(1)) != CircularBufferStatus.Ok)
        break;

    using (batch)
    {
        int count = Math.Min(batch.Count, samples.Length - written);
        for (int i = 0; i < count; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(batch.GetSpan(i), samples[written + i]);
            batch.SetLength(i, 8);
        }

        batch.Commit();   // a node never given a length is an empty item, which readers skip
        written += count;
        Console.WriteLine($"wrote {count}");
    }
}

long sum = 0;
while (ring.TryClaimBatchForReading(16, out var items, TimeSpan.Zero) == CircularBufferStatus.Ok)
{
    using (items)
    {
        for (int i = 0; i < items.Count; i++)
            sum += BinaryPrimitives.ReadInt64LittleEndian(items.GetSpan(i));
        Console.WriteLine($"read {items.Count}");
    }
}

Console.WriteLine($"sum {sum}");
```

It prints:

```text
wrote 16
wrote 16
wrote 8
read 16
read 16
read 8
sum 20540
```

What to know about a batch:

 * A batch holds between one node and the number you asked for: as many as are free, or as many items as are waiting, when the call looks. Always loop to `Count`. The most you can ask for is `NodeCount - 1`.
 * Everything said about a claim holds for a batch: finish it, `Abort` and `Dispose` leave empty items, and it keeps the buffer's memory until it is finished.
 * A read batch stops before an empty item, so every item in it has at least one byte.
 * A batch wakes at most one waiting reader or writer. Any others find their items the next time they look, which a waiting call does about every 10 ms, or 16 ms on Windows.
 * A batch can take longer to arrive than single calls, which let the other process start on the first item while you write the rest. Writing 16 eight-byte items and reading them back on one thread took between 0.56 and 0.88 of the time by batch that it took by single calls. Sending 16 to another process and getting them back took between 1.1 and 2.3 times as long. Measure both if the time to arrive matters.

#### A full buffer

`CircularBufferOptions.FullMode` says what a write does when the buffer has no free node. `Wait`, the default, waits for a reader up to the write's timeout. `Fail` returns at once: 0 from `Write`, and `TimedOut` from `TryWrite` and the claim calls. `DropOldest` removes the oldest unread item and then writes, so the buffer keeps the newest items:

```csharp
using System;
using SharedMemory;

var options = new CircularBufferOptions { FullMode = CircularBufferFullMode.DropOldest };
using var frames = new CircularBuffer("MyFrames", nodeCount: 4, nodeBufferSize: 4, options);

// Four nodes hold three items. Nobody is reading, so every write from the fourth on removes the oldest item first.
for (int frame = 1; frame <= 10; frame++)
    frames.TryWrite(BitConverter.GetBytes(frame), TimeSpan.FromSeconds(1));

Console.WriteLine($"dropped {frames.DroppedItemCount}");

var bytes = new byte[4];
while (frames.TryRead(bytes, out _, TimeSpan.Zero) == CircularBufferStatus.Ok)
    Console.WriteLine($"frame {BitConverter.ToInt32(bytes, 0)}");
```

It prints:

```text
dropped 7
frame 8
frame 9
frame 10
```

What to know about `FullMode`:

 * The setting belongs to the instance you construct with it. Nothing about it is stored in the buffer, so two instances of one buffer can differ, and every write of the instance follows it: `Write`, `TryWrite`, claims and batches.
 * A `DropOldest` write takes the oldest item as a reader would. If a reader gets to that item first, the reader has it and nothing is lost.
 * A `DropOldest` write still waits, up to its timeout, in two cases: while a reader is part-way through an older item, since the nodes behind that item can't be written yet, and while writers hold every node, so that there is nothing unread to remove. When the reader finishes, the write goes ahead and removes nothing. When a writer finishes instead, its item is the oldest unread one, and the write removes it.
 * A `DropOldest` batch that finds the buffer full removes one item and gets one node, however many it asked for.
 * A claim or a batch removes the item when it takes the node, not when you commit. If you then abort it, or dispose it without a `Commit`, the removed item is still gone and nothing takes its place.
 * A `DropOldest` writer takes items as a reader does, so even with a single reader there is one rare race. If the reader is paused between looking at the next item and taking it, while the writer goes exactly once round the buffer, it takes whatever is in that node by then. A `TryRead` whose destination is too small for that item returns `TooSmall` and loses it, and a batch can hold an item that isn't finished.
 * With several writers, one write can remove more than one item: another writer can take the node it freed, and it removes the next. After as many items as the buffer has nodes, it gives up and returns as it does at its timeout.
 * `DroppedItemCount` counts the items this instance has removed. Another instance, or another process, can't see it. A reader that must notice a gap needs a sequence number in its items.
 * Once the buffer's owner has closed it, a write that finds it full returns at once in every mode, and removes nothing.

#### Spinning before a wait

A read that finds the buffer empty, or a write that finds it full, normally waits on an event at once, and being woken from that wait costs far more than looking again. `CircularBufferOptions.SpinCount` has such a call look again that many times first, pausing briefly between looks. It helps where the next item usually arrives within microseconds:

```csharp
using System;
using System.Threading;
using SharedMemory;

var options = new CircularBufferOptions { SpinCount = 100 };
using var ring = new CircularBuffer("MyTicks", nodeCount: 16, nodeBufferSize: 8, options);

var writer = new Thread(() =>
{
    for (long tick = 1; tick <= 1000; tick++)
        ring.TryWrite(BitConverter.GetBytes(tick), TimeSpan.FromSeconds(1));
});
writer.Start();

// A read that finds the buffer empty looks again up to 100 times before it waits
var bytes = new byte[8];
long last = 0;
while (last < 1000 && ring.TryRead(bytes, out _, TimeSpan.FromSeconds(1)) == CircularBufferStatus.Ok)
    last = BitConverter.ToInt64(bytes, 0);

writer.Join();
Console.WriteLine($"read up to tick {last}");
```

It prints:

```text
read up to tick 1000
```

What to know about `SpinCount`:

 * Spinning keeps a processor busy. The count is not a time, because a spin's length differs between runtimes and processors: 100 looks on an empty buffer took about 260 microseconds on .NET 10 on Linux and Windows x64, between 200 and 1,200 on an Apple M1 Pro, and about 45 on .NET Framework 4.8. Measure on your own machine before settling on a count.
 * The count is for the whole call. A call that has started waiting does not spin again, so a reader blocked for seconds spins once.
 * A `Fail` write never waits, so it never spins. A call with a timeout of zero never spins, and neither does any call on a machine with one processor.
 * A cancellation token is looked at before the last look, not between the others, so a very large count delays a cancel.
 * The default is 0, which waits at once. Like `FullMode`, the setting belongs to the instance.

### Read and write locks

The read and write locks of `BufferWithLocks`, and so of `SharedArray<T>` and `BufferReadWrite`, are gates, not exclusive locks:

 * `AcquireWriteLock` waits for the write gate to open and then closes the read gate. `AcquireReadLock` waits for the read gate to open and then closes the write gate. Neither stops a caller of its own kind: a second writer's `AcquireWriteLock` succeeds while the first still holds the lock.
 * Readers are not counted, so the first `ReleaseReadLock` opens the write gate while other readers are still reading.
 * Acquiring is a wait followed by a close, so a reader and a writer that acquire at the same moment can both get in.
 * Any process can release a lock, whether it holds it or not. A process that ends while holding one leaves the gate closed until every process has closed the buffer: meanwhile the others' reads and writes time out, and an `AcquireReadLock` or `AcquireWriteLock` with no timeout waits for ever.
 * Ordinary reads and writes take no lock. They wait at the gate for up to `ReadWriteTimeout` (100 ms by default), then throw `TimeoutException`.

Give each buffer a single writer, or coordinate writers outside the library, for example with a named `Mutex`.

### Element sizes from 2.3.4

From 2.3.4, shared memory holds each element type in one layout, the same in every process whatever its runtime or bitness: the layout 64-bit .NET 10 gives the type. `SharedArray<T>`, `CircularBuffer`, `BufferReadWrite` and `FastStructure` read and write that layout, and `FastStructure.SizeOf<T>()` returns its size. So a .NET Framework process and a .NET 10 process can now share structures that hold a `DateTime` or a `decimal`, which the two runtimes lay out differently.

Where a process lays a structure out the same way, the library copies it as one block of memory, as before. Where it does not, the library copies it field by field, which is slower. The library checks each type when a process first uses it. Layouts measured on .NET Framework 3.5 and 4.8, .NET Core 2.1 and .NET 6, 7, 9 and 10, in 64-bit and 32-bit processes, differ from .NET 10's for:

 * most structures that hold a `DateTime`, on .NET Framework, .NET Core 2.1 and .NET 6, and in 32-bit .NET 7 and .NET 10 processes;
 * most structures that hold a `decimal`, with or without `[MarshalAs(UnmanagedType.Currency)]`, on .NET Framework and .NET Core 2.1;
 * some structures that hold a `bool` or a `char` and use an explicit layout, directly or in a nested structure, on .NET Framework;
 * some structures that hold another structure whose `Pack` is smaller than its fields' alignment, in 32-bit .NET Framework processes.

The library copies other blittable structures, and other structures that hold `bool` or `char`, as blocks. Where speed matters, store a `long` in place of a `DateTime` or `decimal` field, such as `DateTime.Ticks`, or `DateTime.ToBinary()` to keep the `Kind`.

On the field-by-field path, `FastStructure<T>.Size` is the size in shared memory, not the size of a `T` in the process's own memory. Code that copies `Size` bytes from `FastStructure.GetPtr`, or works out `BufferReadWrite` positions with `sizeof(T)`, does not match shared memory there, and `Marshal.SizeOf` does not always match either. Use `FastStructure.SizeOf<T>()` for positions.

Structures that hold an `IntPtr`, a `UIntPtr` or a pointer keep the process's own layout and are copied as before, so they are not portable across bitness or runtimes. The same goes for structures with a field of a generic structure type, such as `int?`, or of a structure from .NET itself other than `DateTime`, `decimal`, `Guid` and `TimeSpan`.

Up to 2.3.3, the library sized elements with `Marshal.SizeOf` and laid them out as each process did. These types change from 2.3.3:

 * `bool` (4 bytes before, 1 now), `char` (1 byte before, 2 now), and structures that hold them, unless declared as the first workaround below says;
 * structures that hold a Currency `decimal`, on every runtime: an `int`, a Currency `decimal` and an `int` took 24 bytes and now take 32;
 * the structures listed above, in the processes that copy them field by field: their fields move to the offsets .NET 10 gives them. Elsewhere they keep 2.3.3's layout;
 * structures the library keeps in the process's own layout, as described above, whose .NET size differs from their `Marshal.SizeOf` size: an `int`, a `DateTimeOffset` and an `int` took 24 bytes in a 32-bit .NET Framework process and now take 20.

2.3.3 copied many of these wrongly, but not all. On .NET Framework, for example, it read and wrote a structure of an `int`, a `DateTime` and an `int` correctly one at a time, as the `SharedArray<T>` indexer does, and arrays of the same structure with a Currency `decimal` in place of the `DateTime`. Even so, a process on 2.3.3 or earlier and one on 2.3.4 or later must not share a buffer of these types: upgrade every process that shares them together.

To share `bool` and `char` data with 2.3.3 or earlier:

 * declare structures with `bool` or `char` fields `[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]`, with the `bool` fields marked `[MarshalAs(UnmanagedType.I1)]`, which gives them the same size under both rules;
 * for plain `bool` or `char` elements, use `byte` or `ushort` and convert.

The library's own structures and blittable types are unchanged, in 32-bit and 64-bit processes, apart from the 32-bit .NET Framework case listed above.

Performance
-----------

### RPC Buffer

When an `RpcBuffer` is created, a buffer capacity can be specified along with the number of nodes to be created in the underlying `CircularBuffer` instances. A message is sent within one or more packets, where a single packet is made up of a 32-byte packet header (36 bytes for a message sent with `Post`) and the message payload. Ideally there should be enough room allocated within the underlying buffer to hold at least one message preferably a few (i.e. `(numberOfNodes - 1) * (bufferCapacity - 32) >= maxMessageSize`, since one node always stays free and each packet carries the header).

If the message payload exceeds the `bufferCapacity - packetHeaderSize`, then the message is split into multiple packets. Therefore the `RpcBuffer` message throughput depends not only upon the message size, but the relationship between the buffer capacity and the message size (i.e. how many packets are required for a single message).

For example, a message size of 512KB that fits in a single packet (i.e. with a `bufferCapacity >= 1024 * 512 + 32`) might achieve a throughput of around 2k messages/sec whereas with a buffer capacity of only 1KB it will achieve around 500 messages/sec. Larger buffer capacities do not necessarily mean greater message throughput, for example with the 512KB message size example, using a smaller buffer capacity of 256KB actually slightly improves performance.

A 1KB message can be sent as a single packet approximately 10k times/sec.

A channel has two ends. If you open it with a third `RpcBuffer`, that one joins as a second opener, and the two openers compete for each packet the owner sends: a request from the owner that fits in one packet is answered by one opener or the other, but any other call on the channel can fail.

### Circular Buffer

The maximum bandwidth achieved was approximately 20GB/s, using 20 nodes of 1MB each with 1 reader and 1 writer. The .NET 3.5 implementation is markedly slower (~14GB/s), probably due to framework level performance improvements.

The following chart shows the bandwidth achieved in MB/s using a variety of circular buffer configurations, ranging from 2 nodes to 50 nodes with a varying number of readers/writers, comparing a 1KB vs 1MB node buffer size on .NET 3.5 and .NET 4.

![Circular buffer bandwidth](https://raw.githubusercontent.com/justinstenning/SharedMemory/main/docs/SharedMemoryBandwidth.png)

All results are from a machine running Windows 10 64-bit, Intel Core i7-3770K @ 3.50GHz, 16GB DDR3@1200MHz on an ASUS P8Z77-V motherboard. The data transferred was selected randomly from an array of 256 buffers that had been populated with random bytes.

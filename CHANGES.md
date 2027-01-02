ENet-CSharp-FigNet 2.8.0
--------

- New: `Host.SetSendGroup(n)` lets up to n datagrams for one peer (32 at most) leave with one system call, on Linux 4.18 and newer (`UDP_SEGMENT`). A server that sends many datagrams to each peer spent most of a thread in `sendmsg`, once per datagram: in a hall where 500 players hear each other the thread was full at 99 % and 77 % of the voice arrived. With groups of 16 the same load takes 47 % and 99.9 % arrives (FigNetServer#817). Off until it is called, and it returns what the host uses: 1 where the system cannot do it, for example on Windows.
- The kernel cuts a group into pieces of equal length, so the shorter datagrams of a group get zero bytes at their end. A receiver stops reading a datagram at the command number 0, in every version of this library, so peers need no update. A datagram that is more than a quarter shorter or longer than the others starts a new group, which keeps the filling small.
- A path that refuses groups gets its datagrams one by one for 30 seconds, then groups are tried again. Nobody else is affected. When the send buffer is full, the host waits up to 2 ms, once per walk over its peers, before it gives a group up. On a host with a send group an error that is about one address no longer ends the walk for everybody.
- New counters: `Host.GroupsSent` and `Host.PacketsUnsent`. With a send group, `PacketsSent` counts only what the system took.
- A packet that the throttle drops is freed after the datagram has left, like a sent one. Before, its free callback ran in the middle of building a datagram, and a callback that flushed the host or ended a connection there could corrupt the queue.
- Hosts with a checksum callback and peers that are not connected yet always send single datagrams. For a host that does not call `SetSendGroup` nothing changes on the wire; free callbacks now see the counters with their datagram already in them.
- The NuGet package has no macOS library, as 2.7.2 and 2.7.3.
- Version bumped to 2.8.0 in lockstep (`ENET_VERSION`, managed `Library.version`, package, assembly and file versions); no wire-protocol change, interoperable with 2.7.x, 2.6.x and 2.5.3 peers.

ENet-CSharp-FigNet 2.7.3
--------

- The packet throttle drops about its share of the unreliable packets and not the rest of the queue. When it dropped a packet it also dropped every packet queued directly behind it that carried the same two sequence numbers, which the loop took for fragments of the same packet. All unsequenced packets carry 0 and 0, on every channel, also the ones that ask to be unthrottled, so a server that sends several packets a tick to one player lost far more than the throttle said: in a test with bursts of eight packets 45 % arrived at a throttle of 75 % (found with FigNetServer#766, noted in FigNetServer#784). Sequenced packets on two channels could meet the same way, and which of them the throttle drops can differ from before. A dropped packet still takes all its own fragments with it.
- Nothing changes for reliable packets, on the wire or in the interface. How the throttle counts is as before: at 75 % it lets 25 of 32 packets through. A peer on a line that is too slow gets more unreliable packets than before at the same throttle.
- The NuGet package has no macOS library, as 2.7.2.
- Version bumped to 2.7.3 in lockstep (`ENET_VERSION`, managed `Library.version`, package, assembly and file versions); no wire-protocol change, interoperable with 2.7.x, 2.6.x and 2.5.3 peers.

ENet-CSharp-FigNet 2.7.2
--------

- A host may ask for socket buffers of up to 16 MB (`ENET_HOST_BUFFER_SIZE_MAX`), before every size was cut to 1 MB without a word. A server that sends a tick at once to hundreds of peers filled the send buffer and lost packets while its processor was 25 % busy (FigNetServer#753). ENet still asks for 256 KB when no size is given, and nothing changes for a host that asks for 1 MB or less. A host that asked for more gets it now, for sending and for receiving, so the system may use more memory for it under load. The system has the last word: Linux cuts the number to `net.core.wmem_max` and `net.core.rmem_max` and then doubles it; where the system refuses a size, ENet asks for half of it until one is taken.
- A host walks its peers only when something was queued or received that can give it something to send, and once per millisecond for pings and timeouts, and only up to the highest peer in use. Before, every service call walked all places twice: with room for 4,095 peers that was most of the processor time of a server thread (FigNetServer#756). Nothing changes on the wire or in the interface.
- The Linux library is built on Debian 12 and checked to need nothing newer than glibc 2.36. Built on `ubuntu-latest` it needed glibc 2.42 and did not start in the FigNet server image.
- **The NuGet package has no macOS library in this version**, only Windows (x64) and Linux (x64): GitHub had no free Mac machine to build it. On a Mac stay on 2.7.1, or build `libenet.dylib` from this tag. `Library.Initialize()` needs a library of the same version. The libraries for iOS and Android were never in the package and are built as before.
- Version bumped to 2.7.2 in lockstep (`ENET_VERSION`, managed `Library.version`, package, assembly and file versions); no wire-protocol change, interoperable with 2.7.x, 2.6.x and 2.5.3 peers.

ENet-CSharp-FigNet 2.7.1
--------

- Keep each live native allocator callback rooted across rejected or partial initialization (F1).
- Apply the offset to caller-owned NoAllocate packet data without changing ownership (F2).
- Permanently retire Windows thread caches at DLL_THREAD_DETACH so later cleanup bypasses pooling (F5).
- Strengthen packet free-callback tests with cross-thread disposal after garbage collection and one invocation per packet (F9).
- Version bumped to 2.7.1 in lockstep (`ENET_VERSION`, managed `Library.version`, package, assembly and file versions); no wire-protocol change, interoperable with 2.7.0, 2.6.x and 2.5.3 peers.

ENet-CSharp-FigNet 2.7.0
--------

- **Fixed a native crash when hosts are serviced on more than one thread** (bragvr-gdd#351). The 2.6.x packet-buffer pool kept one process-wide free list with no synchronization, so two threads creating or destroying packets at once (for example FigNet's Entangle and FnVoice sockets, each on its own network thread) could hand the same block to two packets: heap corruption, or an access violation in `enet_packet_create`. The pool is now lock-free and thread-safe: every thread owns a cache, so the hot path takes no lock and performs no atomic read-modify-write (counts are published in batches). A packet may be destroyed on a different thread than the one that created it.
- Each thread cache is a fixed array of 128 block pointers used as a stack (an index move per create and destroy). The array replaced a per-thread linked free list after both were benchmarked: they measured the same in every cell, and pre-allocated contiguous slabs were no faster and could not return memory.
- Pool blocks are now 1288 bytes (payloads up to 1248 bytes on 64-bit), so every packet ENet sends unfragmented at the default 1280-byte MTU (payloads up to 1244 bytes) is pooled.
- Threads that exit park their cached blocks process-wide, and the next thread whose cache runs dry adopts them (a reconnect's new network thread reuses its predecessor's blocks). The exit hook is a pthread key destructor on POSIX and `DLL_THREAD_DETACH` in the Windows DLL built with MSVC or clang-cl; static Windows and MinGW builds should call `DrainPool()` before a thread exits.
- Pool semantics: the cap is 128 blocks per thread (2.6.x: 576 for the whole process); `DrainPool()` frees the calling thread's cache plus parked blocks; counters are process-lifetime totals and are no longer reset by `Initialize()`. Statistics are safe to read from any thread (threads publish in small batches).
- New native exports (additive; existing ones unchanged): `enet_pool_get_statistics_ex` (adds `freed`, `drained`, `threadRetained`, `orphaned`, `caches`) and `enet_pool_get_block_size` (0 when built with `ENET_NO_POOL`). Managed: `PoolStatistics` gains `Freed`, `Drained`, `ThreadRetained`, `Orphaned` and `Caches`; new `Library.PoolBlockSize`.
- Fixed a race in the managed wrapper: `Packet.SetFreeCallback`'s delegate registry was a plain `Dictionary` shared by all threads (and written from the thread that destroys the packet); it is now a `ConcurrentDictionary`.
- The managed free-callback thunk carries a `MonoPInvokeCallback` attribute, which IL2CPP requires before it can hand the callback to native code (`Packet.SetFreeCallback(PacketFreeCallback)`).
- Fixed a race in the Windows clock: `clock_gettime`'s lazily initialized statics could be read half-initialized by a second thread (divide by zero, garbage time). It is now stateless.
- CMake: new `ENET_NO_POOL` option; Unix builds link pthreads; `ENET_DLL` is now defined for the shared library only, so a static library configured alongside it no longer exports symbols or carries the DLL's `DllMain`.
- Tests: multi-threaded regression suite (the #351 repro, cross-thread create/destroy, two hosts serviced on two threads, thread exit and reconnect cycles, counter conservation, concurrent free callbacks); pool-counter tests skip against `ENET_NO_POOL` builds. New `Source/Managed.Benchmarks` (allocator benchmark, crash repro and multi-process stress test with telemetry) and `Source/Native/bench` (native benchmark and sanitizer stress harness).
- Version bumped to 2.7.0 in lockstep (`ENET_VERSION`, managed `Library.version`); no wire-protocol change, interoperable with 2.6.x and 2.5.3 peers.

ENet-CSharp-FigNet 2.6.1
--------

- Published to nuget.org as `ENet-CSharp-FigNet` (public, anonymous consumption; the `ENet-CSharp` id belongs to the original author). CI publishes via NuGet Trusted Publishing (OIDC) - no API key stored. The assembly name (`ENet-CSharp.dll`) and namespace (`ENet`) are unchanged, so it is a drop-in for the original `ENet-CSharp` package.
- Removed the upstream "Supporters" section from the README; README now documents nuget.org installation.
- Version bumped to 2.6.1 in lockstep (`ENET_VERSION`, managed `Library.version`); no wire-protocol change, interoperable with 2.6.0/2.5.3 peers.

ENet-CSharp 2.6.0
--------

- Fixed-size native packet-buffer pooling: packet blocks up to 1280 bytes (~1240-byte payloads on 64-bit, covering game/MTU-class packets) are recycled through a shared pool capped at 576 retained blocks, with transparent malloc fallback for larger packets; block size is the tunable `ENET_POOL_BLOCK_SIZE`; pool statistics via `Library.GetPoolStatistics()` / `enet_pool_get_statistics`, drain via `Library.DrainPool()` / `enet_pool_drain`, opt-out via the `ENET_NO_POOL` compile definition
- Managed project retargeted to `netstandard2.1` + `net10.0` (dropped EOL `netcoreapp3.1`/`net8.0`), packaging moved from the stale nuspec into the csproj, embedded PDBs
- Distribution moved to GitHub Packages under `Ahmed310` (nuget.org untouched); CI now tests on Windows/Linux/macOS against the built binaries, packs, and publishes on version tags; macOS native library is now universal (arm64 + x86_64)
- Wrapper stability fixes: native-callback delegates are rooted so the GC cannot collect them while native holds the function pointer (`Packet.SetFreeCallback`, `Host.SetInterceptCallback`/`SetChecksumCallback`, `Library.Initialize(Callbacks)`); `Packet.Create` validates `offset <= length` (prevented a native size_t underflow) and rejects `NoAllocate` with managed arrays (dangling pointer); `Packet.CopyTo` validates the destination size; packet creation failures now throw instead of yielding an unset packet; callback delegates carry `[UnmanagedFunctionPointer(Cdecl)]`
- Native fixes: `enet_packet_create_offset` rejects `dataOffset > dataLength`
- New test suite (`Source/Managed.Tests`) covering connect/disconnect, payload boundaries (984/985/1024), fragmentation, 10k-packet loops, pool exhaustion, burst sends over multiple peers, and shutdown with held buffers
- Version lockstep: managed `Library.version` and native `ENET_VERSION` both report 2.6.0; the wire protocol is unchanged and remains interoperable with 2.5.3 peers

The most notable changes that were made before 2.0.3 version
--------

- Added functionality for easier bindings
- Added monotonic time
- Improved connection-related calculations
- Improved compatibility with various compilers
- Improved transmission statistics
- Eliminated unnecessary memory allocations
- Removed/replaced legacy functionality
- Amalgamated code base into a single header
- Cleaned and reorganized code base

For other changes, check the [release section](https://github.com/nxrighthere/ENet-CSharp/releases).

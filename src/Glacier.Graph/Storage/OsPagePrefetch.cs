namespace Glacier.Graph.Storage;

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

/// <summary>
/// Cross-platform OS virtual-memory lookahead page prefetcher.
/// Calls <c>PrefetchVirtualMemory</c> on Windows (<c>kernel32.dll</c>) and <c>madvise(..., MADV_WILLNEED)</c>
/// on Linux (<c>libc.so.6</c>) to asynchronously fault cold memory-mapped CSR pages ahead of traversal.
/// </summary>
internal static unsafe class OsPagePrefetch
{
    private const int MADV_WILLNEED = 3;
    private const ulong PageSize = 4096UL;
    private const ulong PageMask = ~(PageSize - 1UL);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Win32MemoryRangeEntry
    {
        public IntPtr VirtualAddress;
        public nuint NumberOfBytes;
    }

    private static readonly IntPtr s_currentProcess = new IntPtr(-1);
    private static readonly delegate* unmanaged[Stdcall]<IntPtr, nuint, Win32MemoryRangeEntry*, uint, int> s_winPrefetchVirtualMemory;
    private static readonly delegate* unmanaged[Cdecl]<IntPtr, nuint, int, int> s_linuxMadvise;

    public static bool IsSupported => s_winPrefetchVirtualMemory != null || s_linuxMadvise != null;

    static OsPagePrefetch()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (NativeLibrary.TryLoad("kernel32.dll", out IntPtr k32) &&
                    NativeLibrary.TryGetExport(k32, "PrefetchVirtualMemory", out IntPtr pFn))
                {
                    s_winPrefetchVirtualMemory =
                        (delegate* unmanaged[Stdcall]<IntPtr, nuint, Win32MemoryRangeEntry*, uint, int>)pFn;
                }
            }
            else if (OperatingSystem.IsLinux())
            {
                IntPtr libc = IntPtr.Zero;
                if ((NativeLibrary.TryLoad("libc.so.6", out libc) || NativeLibrary.TryLoad("libc", out libc)) &&
                    NativeLibrary.TryGetExport(libc, "madvise", out IntPtr pFn))
                {
                    s_linuxMadvise = (delegate* unmanaged[Cdecl]<IntPtr, nuint, int, int>)pFn;
                }
            }
        }
        catch
        {
            s_winPrefetchVirtualMemory = null;
            s_linuxMadvise = null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PrefetchRange(byte* address, ulong byteLength)
    {
        if (address == null || byteLength == 0) return;

        if (s_winPrefetchVirtualMemory != null)
        {
            var entry = new Win32MemoryRangeEntry
            {
                VirtualAddress = (IntPtr)address,
                NumberOfBytes = (nuint)byteLength
            };
            s_winPrefetchVirtualMemory(s_currentProcess, 1, &entry, 0);
        }
        else if (s_linuxMadvise != null)
        {
            ulong raw = (ulong)address;
            ulong aligned = raw & PageMask;
            ulong len = ((raw + byteLength - aligned) + (PageSize - 1UL)) & PageMask;
            s_linuxMadvise((IntPtr)aligned, (nuint)len, MADV_WILLNEED);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PrefetchRanges(Win32MemoryRangeEntry* entries, int count)
    {
        if (entries == null || count <= 0) return;

        if (s_winPrefetchVirtualMemory != null)
        {
            s_winPrefetchVirtualMemory(s_currentProcess, (nuint)count, entries, 0);
        }
        else if (s_linuxMadvise != null)
        {
            for (int i = 0; i < count; i++)
            {
                ulong raw = (ulong)entries[i].VirtualAddress;
                ulong lenBytes = entries[i].NumberOfBytes;
                if (raw == 0 || lenBytes == 0) continue;
                ulong aligned = raw & PageMask;
                ulong len = ((raw + lenBytes - aligned) + (PageSize - 1UL)) & PageMask;
                s_linuxMadvise((IntPtr)aligned, (nuint)len, MADV_WILLNEED);
            }
        }
    }
}

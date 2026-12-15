using System.Runtime.InteropServices;

namespace PiSharp.Core.Providers;

internal static class ZstdCompression
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate UIntPtr CompressBoundDelegate(UIntPtr srcSize);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate UIntPtr CompressDelegate(IntPtr dst, UIntPtr dstCapacity, IntPtr src, UIntPtr srcSize, int compressionLevel);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate UIntPtr IsErrorDelegate(UIntPtr code);

    private static readonly object Sync = new();
    private static bool _initialized;
    private static IntPtr _lib;
    private static CompressBoundDelegate? _compressBound;
    private static CompressDelegate? _compress;
    private static IsErrorDelegate? _isError;

    private static void EnsureInitialized()
    {
        if (_initialized) return;
        lock (Sync)
        {
            if (_initialized) return;
            _initialized = true;
            foreach (var name in new[] { "libzstd.so.1", "libzstd.so", "libzstd.dylib", "zstd.dll" })
            {
                if (!NativeLibrary.TryLoad(name, typeof(ZstdCompression).Assembly, null, out var lib)) continue;
                if (!NativeLibrary.TryGetExport(lib, "ZSTD_compressBound", out var boundPtr) ||
                    !NativeLibrary.TryGetExport(lib, "ZSTD_compress", out var compressPtr) ||
                    !NativeLibrary.TryGetExport(lib, "ZSTD_isError", out var errorPtr))
                    continue;
                _lib = lib;
                _compressBound = Marshal.GetDelegateForFunctionPointer<CompressBoundDelegate>(boundPtr);
                _compress = Marshal.GetDelegateForFunctionPointer<CompressDelegate>(compressPtr);
                _isError = Marshal.GetDelegateForFunctionPointer<IsErrorDelegate>(errorPtr);
                return;
            }
        }
    }

    public static byte[]? TryCompress(byte[] source, int level)
    {
        EnsureInitialized();
        if (_compress is null || _compressBound is null || _isError is null) return null;
        var bound = _compressBound((UIntPtr)source.Length);
        if (bound == UIntPtr.Zero || bound > (UIntPtr)int.MaxValue) return null;
        var dst = Marshal.AllocHGlobal((int)bound);
        var src = Marshal.AllocHGlobal(source.Length == 0 ? 1 : source.Length);
        try
        {
            if (source.Length > 0) Marshal.Copy(source, 0, src, source.Length);
            var result = _compress(dst, bound, src, (UIntPtr)source.Length, level);
            if (_isError(result) != UIntPtr.Zero || result > (UIntPtr)int.MaxValue) return null;
            var output = new byte[(int)result];
            Marshal.Copy(dst, output, 0, output.Length);
            return output;
        }
        catch
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(dst);
            Marshal.FreeHGlobal(src);
        }
    }
}

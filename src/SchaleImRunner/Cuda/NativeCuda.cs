using System.Runtime.InteropServices;

namespace SchaleImRunner.Cuda;

public sealed class CudaUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);

public sealed class CudaCapacityException(string message) : Exception(message);

public sealed class CudaExecutionException(
    string message,
    int result = -1,
    Exception? inner = null
) : Exception(message, inner)
{
    public int Result { get; } = result;
}

internal static partial class NativeCuda
{
    private const string Driver = "nvcuda.dll";

    internal static void Check(int result, string operation, bool allocation = false)
    {
        if (result == 0)
            return;
        string name = $"CUDA error {result}";
        if (cuGetErrorName(result, out var pointer) == 0)
            name = Marshal.PtrToStringUTF8(pointer) ?? name;
        string message = $"{operation}: {name}.";
        if (allocation && result == 2)
            throw new CudaCapacityException(message);
        throw new CudaExecutionException(message, result);
    }

    [LibraryImport(Driver)]
    internal static partial int cuInit(uint flags);

    [LibraryImport(Driver)]
    internal static partial int cuDeviceGetCount(out int count);

    [LibraryImport(Driver)]
    internal static partial int cuDeviceGet(out int device, int ordinal);

    [LibraryImport(Driver)]
    internal static partial int cuDeviceGetName(nint name, int length, int device);

    [LibraryImport(Driver)]
    internal static partial int cuDriverGetVersion(out int version);

    [LibraryImport(Driver)]
    internal static partial int cuDeviceComputeCapability(out int major, out int minor, int device);

    [LibraryImport(Driver, EntryPoint = "cuCtxCreate_v2")]
    internal static partial int cuCtxCreate(out nint context, uint flags, int device);

    [LibraryImport(Driver, EntryPoint = "cuCtxDestroy_v2")]
    internal static partial int cuCtxDestroy(nint context);

    [LibraryImport(Driver)]
    internal static partial int cuModuleLoadData(out nint module, nint image);

    [LibraryImport(Driver)]
    internal static partial int cuModuleUnload(nint module);

    [LibraryImport(Driver, StringMarshalling = StringMarshalling.Custom, StringMarshallingCustomType = typeof(System.Runtime.InteropServices.Marshalling.AnsiStringMarshaller))]
    internal static partial int cuModuleGetFunction(out nint function, nint module, string name);

    [LibraryImport(Driver)]
    internal static partial int cuStreamCreate(out nint stream, uint flags);

    [LibraryImport(Driver, EntryPoint = "cuStreamDestroy_v2")]
    internal static partial int cuStreamDestroy(nint stream);

    [LibraryImport(Driver)]
    internal static partial int cuStreamSynchronize(nint stream);

    [LibraryImport(Driver, EntryPoint = "cuMemAlloc_v2")]
    internal static partial int cuMemAlloc(out ulong pointer, nuint bytes);

    [LibraryImport(Driver, EntryPoint = "cuMemFree_v2")]
    internal static partial int cuMemFree(ulong pointer);

    [LibraryImport(Driver, EntryPoint = "cuMemcpyHtoD_v2")]
    internal static partial int cuMemcpyHtoD(ulong device, nint host, nuint bytes);

    [LibraryImport(Driver, EntryPoint = "cuMemcpyDtoH_v2")]
    internal static partial int cuMemcpyDtoH(nint host, ulong device, nuint bytes);

    [LibraryImport(Driver)]
    internal static partial int cuMemsetD8Async(ulong device, byte value, nuint bytes, nint stream);

    [LibraryImport(Driver)]
    internal static partial int cuLaunchKernel(
        nint function,
        uint gridX,
        uint gridY,
        uint gridZ,
        uint blockX,
        uint blockY,
        uint blockZ,
        uint sharedBytes,
        nint stream,
        nint arguments,
        nint extra
    );

    [LibraryImport(Driver)]
    private static partial int cuGetErrorName(int result, out nint name);
}

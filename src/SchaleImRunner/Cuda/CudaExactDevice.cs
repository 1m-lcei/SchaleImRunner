using SchaleImRunner.Inference;
using SchaleImRunner.Model;

namespace SchaleImRunner.Cuda;

public sealed class CudaExactValues
{
    private readonly ulong[] masses,
        hits,
        hitRows,
        missRows;
    public ulong Total { get; }
    public ulong Epoch { get; }
    public uint Flags { get; }
    public ReadOnlySpan<ulong> Masses => masses;
    public ReadOnlySpan<ulong> Hits => hits;
    public ReadOnlySpan<ulong> HitRows => hitRows;
    public ReadOnlySpan<ulong> MissRows => missRows;

    internal CudaExactValues(
        ulong[] status,
        ulong[] masses,
        ulong[] hits,
        ulong[] hitRows,
        ulong[] missRows
    )
    {
        Total = status[0];
        Epoch = status[1];
        Flags = checked((uint)status[2]);
        this.masses = masses;
        this.hits = hits;
        this.hitRows = hitRows;
        this.missRows = missRows;
    }
}

internal enum CudaSlot
{
    Nodes,
    To,
    Placement,
    EdgeFrom,
    Incoming,
    From,
    IncomingPlacement,
    PlacementOffsets,
    PlacementEdges,
    Masks,
    Suffix,
    Prefix,
    SuffixFeatures,
    PrefixFeatures,
    Masses,
    Hits,
    HitRows,
    MissRows,
    Status,
}

public sealed class CudaExactGraph : IDisposable
{
    internal readonly CudaExactDevice Owner;
    private readonly ulong[] buffers;
    internal bool Disposed;
    public CudaGraph Graph { get; }

    /// <summary>Device payload plus explicit alignment/allocation allowance; excludes driver/context overhead.</summary>
    public long PayloadBytes { get; }
    internal ulong this[CudaSlot slot] => buffers[(int)slot];
    internal ReadOnlySpan<ulong> Buffers => buffers;

    internal CudaExactGraph(CudaExactDevice owner, CudaGraph graph, long bytes, ulong[] buffers)
    {
        Owner = owner;
        Graph = graph;
        PayloadBytes = bytes;
        this.buffers = buffers;
    }

    public void Dispose() => Owner.Release(this);
}

/// <summary>Synchronous driver owner; create, call, and dispose on one dedicated thread.</summary>
public sealed partial class CudaExactDevice : IDisposable
{
    private readonly int ownerThread = Environment.CurrentManagedThreadId;
    private readonly HashSet<CudaExactGraph> views = [];
    private readonly nint[] functions = new nint[12];
    private nint context,
        module,
        stream;
    private bool disposed,
        faulted;
    private readonly byte[] deviceName = [];
    public ReadOnlySpan<byte> DeviceName => deviceName;
    public int DriverVersion { get; }

    private enum Function
    {
        Suffix,
        Prefix,
        SuffixFeatures,
        PrefixFeatures,
        Masses,
        Joints,
        Hits,
        Misses,
        Finish,
        MixedSuffix,
        MixedPrefix,
        MixedJoint,
    }

    public static ReadOnlySpan<byte> BackendId => "cuda-driver-tile8-exact/v1"u8;

    public unsafe CudaExactDevice()
    {
        if (!OperatingSystem.IsWindows())
            throw new CudaUnavailableException("The native CUDA driver backend requires Windows.");
        try
        {
            int init = NativeCuda.cuInit(0);
            if (init == 100)
                throw new CudaUnavailableException("No CUDA device is available.");
            if (init is 803 or 804)
                throw new CudaUnavailableException(
                    "The CUDA driver and device are not compatible."
                );
            NativeCuda.Check(init, "cuInit");
            NativeCuda.Check(NativeCuda.cuDeviceGetCount(out int count), "cuDeviceGetCount");
            if (count == 0)
                throw new CudaUnavailableException("No CUDA device is available.");
            NativeCuda.Check(NativeCuda.cuDeviceGet(out int device, 0), "cuDeviceGet");
            NativeCuda.Check(NativeCuda.cuDriverGetVersion(out int version), "cuDriverGetVersion");
            DriverVersion = version;
            Span<byte> name = stackalloc byte[256];
            fixed (byte* destination = name)
                NativeCuda.Check(
                    NativeCuda.cuDeviceGetName((nint)destination, name.Length, device),
                    "cuDeviceGetName"
                );
            int terminator = name.IndexOf((byte)0);
            deviceName = name[..(terminator < 0 ? name.Length : terminator)].ToArray();
            NativeCuda.Check(
                NativeCuda.cuDeviceComputeCapability(out int major, out _, device),
                "cuDeviceComputeCapability"
            );
            if (major < 8)
                throw new CudaUnavailableException(
                    "The embedded PTX requires CUDA compute capability 8.0 or later."
                );
            NativeCuda.Check(
                NativeCuda.cuCtxCreate(out context, 4, device),
                "cuCtxCreate",
                allocation: true
            );
            using var resource =
                typeof(CudaExactDevice).Assembly.GetManifestResourceStream(
                    "SchaleImRunner.Cuda.exact.ptx"
                ) ?? throw new CudaExecutionException("Embedded exact CUDA PTX is missing.");
            byte[] ptx = new byte[checked((int)resource.Length + 1)];
            resource.ReadExactly(ptx.AsSpan(0, ptx.Length - 1));
            fixed (byte* image = ptx)
            {
                int loaded = NativeCuda.cuModuleLoadData(out module, (nint)image);
                if (loaded is 209 or 222)
                    throw new CudaUnavailableException(
                        $"The device or driver cannot load the embedded CUDA image (CUDA error {loaded})."
                    );
                NativeCuda.Check(loaded, "cuModuleLoadData", allocation: true);
            }
            string[] names =
            [
                "suffix_counts",
                "prefix_counts",
                "suffix_features",
                "prefix_features",
                "placement_masses",
                "joint_features",
                "cell_hits",
                "miss_features",
                "finish_values",
                "mixed_suffix",
                "mixed_prefix",
                "mixed_joint",
            ];
            for (int i = 0; i < names.Length; i++)
                NativeCuda.Check(
                    NativeCuda.cuModuleGetFunction(out functions[i], module, names[i]),
                    "cuModuleGetFunction"
                );
            NativeCuda.Check(
                NativeCuda.cuStreamCreate(out stream, 1),
                "cuStreamCreate",
                allocation: true
            );
        }
        catch (Exception error)
        {
            try
            {
                Dispose();
            }
            catch (Exception cleanupError)
            {
                throw new CudaExecutionException(
                    $"CUDA initialization failed ({error.Message}); cleanup also failed ({cleanupError.Message}).",
                    inner: new AggregateException(error, cleanupError)
                );
            }
            if (
                error
                is DllNotFoundException
                    or EntryPointNotFoundException
                    or BadImageFormatException
            )
                throw new CudaUnavailableException(
                    "The CUDA driver is unavailable or does not expose the required API.",
                    error
                );
            throw;
        }
    }

    public static long EstimateBytes(CudaGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        long bytes = 0;
        foreach (long payload in Sizes(graph))
            bytes = checked(bytes + ((Math.Max(payload, 1) + 255) & ~255L) + 65536);
        return bytes;
    }

    private static long[] Sizes(CudaGraph g) =>
        [
            (long)g.NodeOffsets.Length * 4,
            (long)g.To.Length * 4,
            (long)g.Placement.Length * 4,
            (long)g.OutgoingFrom.Length * 4,
            (long)g.IncomingOffsets.Length * 4,
            (long)g.From.Length * 4,
            (long)g.IncomingPlacement.Length * 4,
            (long)g.PlacementOffsets.Length * 4,
            (long)g.PlacementEdgeIds.Length * 4,
            (long)g.PlacementMasks.Length * 8,
            (long)g.NodeCount * 8,
            (long)g.NodeCount * 8,
            (long)g.NodeCount * 8 * 8,
            (long)g.NodeCount * 8 * 8,
            (long)g.PlacementCount * 8,
            45 * 8,
            (long)g.PlacementCount * 45 * 8,
            45 * 45 * 8,
            3 * 8,
        ];

    public CudaExactGraph Upload(CudaGraph graph, long maxBytes)
    {
        EnsureUsable();
        ArgumentNullException.ThrowIfNull(graph);
        long bytes = EstimateBytes(graph);
        if (!graph.IsDoubleExact)
            throw new CudaCapacityException(
                "The graph exceeds the certified exact CUDA integer range."
            );
        if (bytes > maxBytes)
            throw new CudaCapacityException(
                "The CUDA graph and scratch exceed the device reservation."
            );
        var buffers = new List<ulong>(19);
        try
        {
            Copy(graph.NodeOffsets, buffers);
            Copy(graph.To, buffers);
            Copy(graph.Placement, buffers);
            Copy(graph.OutgoingFrom, buffers);
            Copy(graph.IncomingOffsets, buffers);
            Copy(graph.From, buffers);
            Copy(graph.IncomingPlacement, buffers);
            Copy(graph.PlacementOffsets, buffers);
            Copy(graph.PlacementEdgeIds, buffers);
            Copy(graph.PlacementMasks, buffers);
            long[] sizes = Sizes(graph);
            for (int slot = (int)CudaSlot.Suffix; slot < sizes.Length; slot++)
                Allocate(sizes[slot], buffers);
            var view = new CudaExactGraph(this, graph, bytes, buffers.ToArray());
            views.Add(view);
            return view;
        }
        catch (Exception error)
        {
            int cleanup = Free(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(buffers));
            if (cleanup != 0)
            {
                faulted = true;
                NativeCuda.Check(cleanup, "cuMemFree after failed upload");
            }
            if (error is CudaExecutionException)
                faulted = true;
            throw;
        }
    }

    private static ulong Allocate(long bytes, List<ulong> buffers)
    {
        NativeCuda.Check(
            NativeCuda.cuMemAlloc(out ulong pointer, checked((nuint)Math.Max(bytes, 1))),
            "cuMemAlloc",
            allocation: true
        );
        buffers.Add(pointer);
        return pointer;
    }

    private static unsafe void Copy<T>(ReadOnlySpan<T> values, List<ulong> buffers)
        where T : unmanaged
    {
        long bytes = checked((long)values.Length * sizeof(T));
        ulong pointer = Allocate(bytes, buffers);
        if (bytes == 0)
            return;
        fixed (T* source = values)
            NativeCuda.Check(
                NativeCuda.cuMemcpyHtoD(pointer, (nint)source, checked((nuint)bytes)),
                "cuMemcpyHtoD"
            );
    }

    public CudaExactValues Evaluate(
        CudaExactGraph view,
        ulong unknown,
        ulong epoch,
        CancellationToken cancellationToken = default
    )
    {
        EnsureUsable();
        if (!ReferenceEquals(view.Owner, this) || view.Disposed)
            throw new ArgumentException("CUDA graph is not resident in this device.", nameof(view));
        Cells.Validate(unknown);
        cancellationToken.ThrowIfCancellationRequested();
        var g = view.Graph;
        var layers = g.LayerOffsets;
        ulong flags = view[CudaSlot.Status] + 16;
        bool pending = false;
        try
        {
            NativeCuda.Check(
                NativeCuda.cuMemsetD8Async(view[CudaSlot.Status], 0, 24, stream),
                "cuMemsetD8Async"
            );
            pending = true;
            for (int layer = 45; layer >= 0; layer--)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Launch(
                    Function.Suffix,
                    layers[layer + 1] - layers[layer],
                    [
                        (ulong)layers[layer],
                        (ulong)layers[layer + 1],
                        (ulong)g.Terminal,
                        view[CudaSlot.Nodes],
                        view[CudaSlot.To],
                        view[CudaSlot.Placement],
                        view[CudaSlot.Masks],
                        unknown,
                        view[CudaSlot.Suffix],
                        flags,
                    ]
                );
            }
            for (int layer = 0; layer <= 45; layer++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Launch(
                    Function.Prefix,
                    layers[layer + 1] - layers[layer],
                    [
                        (ulong)layers[layer],
                        (ulong)layers[layer + 1],
                        (ulong)CudaGraph.Root,
                        view[CudaSlot.Incoming],
                        view[CudaSlot.From],
                        view[CudaSlot.IncomingPlacement],
                        view[CudaSlot.Masks],
                        unknown,
                        view[CudaSlot.Prefix],
                        flags,
                    ]
                );
            }
            Launch(
                Function.Masses,
                g.PlacementCount,
                [
                    (ulong)g.PlacementCount,
                    view[CudaSlot.PlacementOffsets],
                    view[CudaSlot.PlacementEdges],
                    view[CudaSlot.EdgeFrom],
                    view[CudaSlot.To],
                    view[CudaSlot.Masks],
                    unknown,
                    view[CudaSlot.Prefix],
                    view[CudaSlot.Suffix],
                    view[CudaSlot.Masses],
                    flags,
                ]
            );
            for (int tile = 0; tile < 6; tile++)
            {
                for (int layer = 45; layer >= 0; layer--)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Launch(
                        Function.SuffixFeatures,
                        layers[layer + 1] - layers[layer],
                        [
                            (ulong)layers[layer],
                            (ulong)layers[layer + 1],
                            (ulong)g.Terminal,
                            (ulong)tile,
                            view[CudaSlot.Nodes],
                            view[CudaSlot.To],
                            view[CudaSlot.Placement],
                            view[CudaSlot.Masks],
                            unknown,
                            view[CudaSlot.Suffix],
                            view[CudaSlot.SuffixFeatures],
                            flags,
                        ]
                    );
                }
                for (int layer = 0; layer <= 45; layer++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Launch(
                        Function.PrefixFeatures,
                        layers[layer + 1] - layers[layer],
                        [
                            (ulong)layers[layer],
                            (ulong)layers[layer + 1],
                            (ulong)CudaGraph.Root,
                            (ulong)tile,
                            view[CudaSlot.Incoming],
                            view[CudaSlot.From],
                            view[CudaSlot.IncomingPlacement],
                            view[CudaSlot.Masks],
                            unknown,
                            view[CudaSlot.Prefix],
                            view[CudaSlot.PrefixFeatures],
                            flags,
                        ]
                    );
                }
                Launch(
                    Function.Joints,
                    g.PlacementCount,
                    [
                        (ulong)g.PlacementCount,
                        (ulong)tile,
                        view[CudaSlot.PlacementOffsets],
                        view[CudaSlot.PlacementEdges],
                        view[CudaSlot.EdgeFrom],
                        view[CudaSlot.To],
                        view[CudaSlot.Masks],
                        unknown,
                        view[CudaSlot.Prefix],
                        view[CudaSlot.Suffix],
                        view[CudaSlot.PrefixFeatures],
                        view[CudaSlot.SuffixFeatures],
                        view[CudaSlot.HitRows],
                        flags,
                    ]
                );
            }
            Launch(
                Function.Hits,
                45,
                [
                    (ulong)g.PlacementCount,
                    view[CudaSlot.Masks],
                    view[CudaSlot.Masses],
                    view[CudaSlot.Hits],
                    flags,
                ]
            );
            Launch(
                Function.Misses,
                45 * 45,
                [
                    (ulong)g.PlacementCount,
                    view[CudaSlot.Masks],
                    view[CudaSlot.Masses],
                    view[CudaSlot.Hits],
                    view[CudaSlot.HitRows],
                    view[CudaSlot.Suffix],
                    (ulong)CudaGraph.Root,
                    view[CudaSlot.MissRows],
                    flags,
                ]
            );
            Launch(
                Function.Finish,
                1,
                [
                    view[CudaSlot.Suffix],
                    view[CudaSlot.Prefix],
                    (ulong)CudaGraph.Root,
                    (ulong)g.Terminal,
                    epoch,
                    view[CudaSlot.Status],
                ]
            );
            NativeCuda.Check(NativeCuda.cuStreamSynchronize(stream), "cuStreamSynchronize");
            pending = false;
            cancellationToken.ThrowIfCancellationRequested();
            return new(
                Read(view[CudaSlot.Status], 3),
                Read(view[CudaSlot.Masses], g.PlacementCount),
                Read(view[CudaSlot.Hits], 45),
                Read(view[CudaSlot.HitRows], checked(g.PlacementCount * 45)),
                Read(view[CudaSlot.MissRows], 45 * 45)
            );
        }
        catch (CudaExecutionException)
        {
            faulted = true;
            throw;
        }
        finally
        {
            if (pending)
            {
                int result = NativeCuda.cuStreamSynchronize(stream);
                if (result != 0)
                {
                    faulted = true;
                    NativeCuda.Check(result, "cuStreamSynchronize while draining");
                }
            }
        }
    }

    private unsafe void Launch(Function function, int count, ReadOnlySpan<ulong> arguments)
    {
        if (count == 0)
            return;
        Span<nint> pointers = stackalloc nint[arguments.Length];
        fixed (ulong* values = arguments)
        fixed (nint* parameters = pointers)
        {
            for (int i = 0; i < arguments.Length; i++)
                pointers[i] = (nint)(values + i);
            NativeCuda.Check(
                NativeCuda.cuLaunchKernel(
                    functions[(int)function],
                    checked((uint)((count + 127) / 128)),
                    1,
                    1,
                    128,
                    1,
                    1,
                    0,
                    stream,
                    (nint)parameters,
                    0
                ),
                "cuLaunchKernel"
            );
        }
    }

    private static unsafe ulong[] Read(ulong pointer, int count)
    {
        var values = new ulong[count];
        fixed (ulong* destination = values)
            NativeCuda.Check(
                NativeCuda.cuMemcpyDtoH((nint)destination, pointer, checked((nuint)count * 8)),
                "cuMemcpyDtoH"
            );
        return values;
    }

    private void EnsureUsable()
    {
        CheckThread();
        ObjectDisposedException.ThrowIf(disposed, this);
        if (faulted)
            throw new CudaExecutionException("The CUDA device owner is faulted.");
    }

    private void CheckThread()
    {
        if (Environment.CurrentManagedThreadId != ownerThread)
            ThrowHelper.ThrowIfInvalidOperation(
                "CUDA driver operations require their dedicated owner thread."
            );
    }

    private static int Free(ReadOnlySpan<ulong> pointers)
    {
        int failure = 0;
        for (int i = pointers.Length - 1; i >= 0; i--)
        {
            int result = NativeCuda.cuMemFree(pointers[i]);
            if (failure == 0)
                failure = result;
        }
        return failure;
    }

    internal void Release(CudaExactGraph view)
    {
        CheckThread();
        if (view.Disposed)
            return;
        view.Disposed = true;
        views.Remove(view);
        int result = Free(view.Buffers);
        if (result != 0)
        {
            faulted = true;
            NativeCuda.Check(result, "cuMemFree");
        }
    }

    public void Dispose()
    {
        CheckThread();
        if (disposed)
            return;
        disposed = true;
        int failure = 0;
        var resident = new CudaExactGraph[views.Count];
        views.CopyTo(resident);
        foreach (var view in resident)
        {
            view.Disposed = true;
            int result = Free(view.Buffers);
            if (failure == 0)
                failure = result;
        }
        views.Clear();
        if (stream != 0)
        {
            int result = NativeCuda.cuStreamDestroy(stream);
            if (failure == 0)
                failure = result;
        }
        if (module != 0)
        {
            int result = NativeCuda.cuModuleUnload(module);
            if (failure == 0)
                failure = result;
        }
        if (context != 0)
        {
            int result = NativeCuda.cuCtxDestroy(context);
            if (failure == 0)
                failure = result;
        }
        NativeCuda.Check(failure, "CUDA owner cleanup");
    }
}

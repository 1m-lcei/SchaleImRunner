using SchaleImRunner.Inference;

namespace SchaleImRunner.Cuda;

public sealed partial class CudaExactDevice
{
    internal unsafe float[] EvaluateMixed(
        CudaMixedGraph graph,
        long maxBytes,
        CancellationToken token = default
    )
    {
        EnsureUsable();
        if (graph.DeviceBytes > maxBytes)
            throw new CudaCapacityException("Mixed CUDA graph exceeds the device reservation.");
        var buffers = new List<ulong>(15);
        bool pending = false;
        try
        {
            token.ThrowIfCancellationRequested();
            Copy<int>(graph.Offsets, buffers); // 0
            Copy<int>(graph.To, buffers);
            Copy<int>(graph.Placement, buffers);
            Copy<int>(graph.From, buffers);
            Copy<ulong>(graph.Completions, buffers);
            Copy<ulong>(graph.Ways, buffers);
            Copy<ulong>(graph.Masks, buffers);
            Copy<int>(graph.IncomingOffsets, buffers);
            Copy<int>(graph.IncomingEdges, buffers);
            Copy<int>(graph.PlacementOffsets, buffers);
            Copy<int>(graph.PlacementEdges, buffers);
            ulong suffix = Allocate((long)graph.NodeCount * 45 * 4, buffers);
            ulong prefix = Allocate((long)graph.NodeCount * 45 * 4, buffers);
            ulong rows = Allocate((long)graph.Masks.Length * 45 * 4, buffers);
            for (int layer = 44; layer >= 0; layer--)
            {
                token.ThrowIfCancellationRequested();
                int start = graph.Layers[layer],
                    end = graph.Layers[layer + 1];
                pending = true;
                Launch(
                    Function.MixedSuffix,
                    checked((end - start) * 45),
                    [
                        (ulong)start,
                        (ulong)end,
                        buffers[0],
                        buffers[1],
                        buffers[2],
                        buffers[6],
                        buffers[4],
                        suffix,
                    ]
                );
            }
            for (int layer = 0; layer < 45; layer++)
            {
                token.ThrowIfCancellationRequested();
                int start = graph.Layers[layer],
                    end = graph.Layers[layer + 1];
                Launch(
                    Function.MixedPrefix,
                    checked((end - start) * 45),
                    [
                        (ulong)start,
                        (ulong)end,
                        buffers[7],
                        buffers[8],
                        buffers[3],
                        buffers[2],
                        buffers[6],
                        buffers[5],
                        prefix,
                    ]
                );
            }
            Launch(
                Function.MixedJoint,
                checked(graph.Masks.Length * 45),
                [
                    (ulong)graph.Masks.Length,
                    buffers[9],
                    buffers[10],
                    buffers[3],
                    buffers[1],
                    buffers[4],
                    buffers[5],
                    prefix,
                    suffix,
                    rows,
                ]
            );
            NativeCuda.Check(NativeCuda.cuStreamSynchronize(stream), "mixed cuStreamSynchronize");
            pending = false;
            token.ThrowIfCancellationRequested();
            var result = new float[checked(graph.Masks.Length * 45)];
            fixed (float* destination = result)
                NativeCuda.Check(
                    NativeCuda.cuMemcpyDtoH(
                        (nint)destination,
                        rows,
                        checked((nuint)result.Length * 4)
                    ),
                    "mixed cuMemcpyDtoH"
                );
            return result;
        }
        catch (CudaExecutionException)
        {
            faulted = true;
            throw;
        }
        finally
        {
            // Cancelled requests retain all buffers until the stream has finished using them.
            int drain = pending ? NativeCuda.cuStreamSynchronize(stream) : 0;
            if (drain != 0)
                faulted = true;
            int freed = Free(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(buffers));
            if (freed != 0)
                faulted = true;
            NativeCuda.Check(drain, "mixed stream drain");
            NativeCuda.Check(freed, "mixed cuMemFree");
        }
    }
}

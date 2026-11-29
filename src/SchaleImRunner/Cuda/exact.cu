typedef unsigned long long u64;

__device__ u64 add_checked(u64 a, u64 b, unsigned* flags) {
    if (~0ULL - a < b) { atomicOr(flags, 1U); return 0; }
    return a + b;
}
__device__ u64 multiply_checked(u64 a, u64 b, unsigned* flags) {
    if (b && a > ~0ULL / b) { atomicOr(flags, 1U); return 0; }
    return a * b;
}
__device__ bool enabled(int p, const u64* masks, u64 unknown) {
    return p < 0 || (masks[p] & unknown) == masks[p];
}

extern "C" __global__ void suffix_counts(int start, int end, int terminal,
    const int* offsets, const int* to, const int* placement, const u64* masks,
    u64 unknown, u64* suffix, unsigned* flags) {
    int node = start + blockIdx.x * blockDim.x + threadIdx.x;
    if (node >= end) return;
    if (node == terminal) { suffix[node] = 1; return; }
    u64 sum = 0;
    for (int edge = offsets[node]; edge < offsets[node + 1]; ++edge)
        if (enabled(placement[edge], masks, unknown))
            sum = add_checked(sum, suffix[to[edge]], flags);
    suffix[node] = sum;
}

extern "C" __global__ void prefix_counts(int start, int end, int root,
    const int* offsets, const int* from, const int* placement, const u64* masks,
    u64 unknown, u64* prefix, unsigned* flags) {
    int node = start + blockIdx.x * blockDim.x + threadIdx.x;
    if (node >= end) return;
    if (node == root) { prefix[node] = 1; return; }
    u64 sum = 0;
    for (int edge = offsets[node]; edge < offsets[node + 1]; ++edge)
        if (enabled(placement[edge], masks, unknown))
            sum = add_checked(sum, prefix[from[edge]], flags);
    prefix[node] = sum;
}

extern "C" __global__ void suffix_features(int start, int end, int terminal, int tile,
    const int* offsets, const int* to, const int* placement, const u64* masks,
    u64 unknown, const u64* suffix, u64* features, unsigned* flags) {
    int node = start + blockIdx.x * blockDim.x + threadIdx.x;
    if (node >= end) return;
    for (int lane = 0; lane < 8; ++lane) {
        int cell = tile * 8 + lane;
        u64 sum = 0;
        if (node != terminal && cell < 45)
            for (int edge = offsets[node]; edge < offsets[node + 1]; ++edge) {
                int p = placement[edge];
                if (!enabled(p, masks, unknown)) continue;
                int child = to[edge];
                sum = add_checked(sum, features[(u64)child * 8 + lane], flags);
                if (p >= 0 && ((masks[p] >> cell) & 1ULL))
                    sum = add_checked(sum, suffix[child], flags);
            }
        features[(u64)node * 8 + lane] = sum;
    }
}

extern "C" __global__ void prefix_features(int start, int end, int root, int tile,
    const int* offsets, const int* from, const int* placement, const u64* masks,
    u64 unknown, const u64* prefix, u64* features, unsigned* flags) {
    int node = start + blockIdx.x * blockDim.x + threadIdx.x;
    if (node >= end) return;
    for (int lane = 0; lane < 8; ++lane) {
        int cell = tile * 8 + lane;
        u64 sum = 0;
        if (node != root && cell < 45)
            for (int edge = offsets[node]; edge < offsets[node + 1]; ++edge) {
                int p = placement[edge];
                if (!enabled(p, masks, unknown)) continue;
                int parent = from[edge];
                sum = add_checked(sum, features[(u64)parent * 8 + lane], flags);
                if (p >= 0 && ((masks[p] >> cell) & 1ULL))
                    sum = add_checked(sum, prefix[parent], flags);
            }
        features[(u64)node * 8 + lane] = sum;
    }
}

extern "C" __global__ void placement_masses(int count, const int* offsets, const int* edge_ids,
    const int* from, const int* to, const u64* masks, u64 unknown,
    const u64* prefix, const u64* suffix, u64* masses, unsigned* flags) {
    int p = blockIdx.x * blockDim.x + threadIdx.x;
    if (p >= count) return;
    u64 sum = 0;
    if (enabled(p, masks, unknown))
        for (int i = offsets[p]; i < offsets[p + 1]; ++i) {
            int edge = edge_ids[i];
            sum = add_checked(sum, multiply_checked(prefix[from[edge]], suffix[to[edge]], flags), flags);
        }
    masses[p] = sum;
}

extern "C" __global__ void joint_features(int count, int tile, const int* offsets, const int* edge_ids,
    const int* from, const int* to, const u64* masks, u64 unknown,
    const u64* prefix, const u64* suffix, const u64* before, const u64* after,
    u64* hit_rows, unsigned* flags) {
    int p = blockIdx.x * blockDim.x + threadIdx.x;
    if (p >= count) return;
    for (int lane = 0; lane < 8; ++lane) {
        int cell = tile * 8 + lane;
        if (cell >= 45) continue;
        u64 sum = 0;
        if (enabled(p, masks, unknown))
            for (int i = offsets[p]; i < offsets[p + 1]; ++i) {
                int edge = edge_ids[i];
                int parent = from[edge], child = to[edge];
                u64 left = multiply_checked(before[(u64)parent * 8 + lane], suffix[child], flags);
                u64 right = multiply_checked(prefix[parent], after[(u64)child * 8 + lane], flags);
                sum = add_checked(sum, add_checked(left, right, flags), flags);
            }
        hit_rows[(u64)p * 45 + cell] = sum;
    }
}

extern "C" __global__ void cell_hits(int count, const u64* masks,
    const u64* masses, u64* hits, unsigned* flags) {
    int cell = blockIdx.x * blockDim.x + threadIdx.x;
    if (cell >= 45) return;
    u64 sum = 0;
    for (int p = 0; p < count; ++p)
        if ((masks[p] >> cell) & 1ULL) sum = add_checked(sum, masses[p], flags);
    hits[cell] = sum;
}

extern "C" __global__ void miss_features(int count, const u64* masks,
    const u64* masses, const u64* hits, const u64* hit_rows,
    const u64* suffix, int root, u64* miss_rows, unsigned* flags) {
    int index = blockIdx.x * blockDim.x + threadIdx.x;
    if (index >= 45 * 45) return;
    int observation = index / 45, cell = index % 45;
    if (suffix[root] == hits[observation]) { miss_rows[index] = 0; return; }
    u64 sum = hits[cell];
    for (int p = 0; p < count; ++p) {
        if (!((masks[p] >> observation) & 1ULL)) continue;
        u64 removed = hit_rows[(u64)p * 45 + cell];
        if ((masks[p] >> cell) & 1ULL) removed = add_checked(removed, masses[p], flags);
        if (sum < removed) { atomicOr(flags, 2U); sum = 0; }
        else sum -= removed;
    }
    miss_rows[index] = sum;
}

extern "C" __global__ void finish_values(const u64* suffix, const u64* prefix,
    int root, int terminal, u64 epoch, u64* status) {
    if (blockIdx.x || threadIdx.x) return;
    status[0] = suffix[root];
    status[1] = epoch;
    if (suffix[root] != prefix[terminal]) atomicOr((unsigned*)(status + 2), 4U);
}

// State-specific CPU topology and stable gather order preserve mixed-fma-v1.
extern "C" __global__ void mixed_suffix(int start, int end,
    const int* offsets, const int* to, const int* placement, const u64* masks,
    const u64* completions, float* rows) {
    int index = blockIdx.x * blockDim.x + threadIdx.x;
    int node = start + index / 45, cell = index % 45;
    if (node >= end) return;
    float sum = 0;
    for (int edge = offsets[node]; edge < offsets[node + 1]; ++edge) {
        int child = to[edge], p = placement[edge];
        if (child >= 0) sum = __fmaf_rn(rows[(u64)child * 45 + cell], 1.0f, sum);
        if (p >= 0 && ((masks[p] >> cell) & 1ULL)) sum = __fadd_rn(sum, __ull2float_rn(completions[edge]));
    }
    rows[(u64)node * 45 + cell] = sum;
}

extern "C" __global__ void mixed_prefix(int start, int end,
    const int* offsets, const int* edge_ids, const int* from, const int* placement,
    const u64* masks, const u64* ways, float* rows) {
    int index = blockIdx.x * blockDim.x + threadIdx.x;
    int node = start + index / 45, cell = index % 45;
    if (node >= end) return;
    float sum = 0;
    for (int i = offsets[node]; i < offsets[node + 1]; ++i) {
        int edge = edge_ids[i], parent = from[edge], p = placement[edge];
        sum = __fmaf_rn(rows[(u64)parent * 45 + cell], 1.0f, sum);
        if (p >= 0 && ((masks[p] >> cell) & 1ULL)) sum = __fadd_rn(sum, __ull2float_rn(ways[parent]));
    }
    rows[(u64)node * 45 + cell] = sum;
}

extern "C" __global__ void mixed_joint(int count,
    const int* offsets, const int* edge_ids, const int* from, const int* to,
    const u64* completions, const u64* ways, const float* before, const float* after,
    float* rows) {
    int index = blockIdx.x * blockDim.x + threadIdx.x;
    int p = index / 45, cell = index % 45;
    if (p >= count) return;
    float sum = 0;
    for (int i = offsets[p]; i < offsets[p + 1]; ++i) {
        int edge = edge_ids[i], parent = from[edge], child = to[edge];
        sum = __fmaf_rn(before[(u64)parent * 45 + cell], __ull2float_rn(completions[edge]), sum);
        if (child >= 0) sum = __fmaf_rn(after[(u64)child * 45 + cell], __ull2float_rn(ways[parent]), sum);
    }
    rows[(u64)p * 45 + cell] = sum;
}

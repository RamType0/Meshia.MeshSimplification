using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Meshia.MeshSimplification
{
    [BurstCompile]
    struct FindSeamVertexPartnersJob : IJob
    {
        [ReadOnly] public NativeArray<float3> VertexPositionBuffer;
        [ReadOnly] public NativeBitArray VertexIsDiscardedBits;
        [ReadOnly] public NativeBitArray VertexIsBorderEdgeBits;
        // One entry per input vertex: -1 = ordinary, -2 = ambiguous/locked.
        public NativeList<int> SeamVertexPartners;

        public void Execute()
        {
            int count = VertexPositionBuffer.Length;
            SeamVertexPartners.ResizeUninitialized(count);
            using var first = new NativeHashMap<float3, int>(count, Allocator.Temp);
            for (int i = 0; i < count; ++i)
            {
                SeamVertexPartners[i] = -1;
                if (VertexIsDiscardedBits.IsSet(i) || !VertexIsBorderEdgeBits.IsSet(i))
                    continue;
                var position = VertexPositionBuffer[i];
                if (!math.all(math.isfinite(position)) || first.TryAdd(position, i))
                    continue;
                int j = first[position];
                int previous = SeamVertexPartners[j];
                if (previous == -1)
                {
                    SeamVertexPartners[j] = i;
                    SeamVertexPartners[i] = j;
                }
                else
                {
                    if (previous >= 0) SeamVertexPartners[previous] = -2;
                    SeamVertexPartners[j] = SeamVertexPartners[i] = -2;
                }
            }
        }
    }
}

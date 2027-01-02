using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
namespace Meshia.MeshSimplification
{
    [BurstCompile]
    struct ComputeMergesJob : IJobParallelForDefer
    {
        [ReadOnly]
        public NativeArray<float3> VertexPositionBuffer;
        [ReadOnly]
        public NativeArray<ErrorQuadric> VertexErrorQuadrics;
        [ReadOnly]
        public NativeArray<AppearanceQuadric> AppearanceQuadrics;
        public int AppearanceComponentCount;
        public FixedList512Bytes<float> AppearanceCostWeights;
        [ReadOnly]
        public NativeBitArray VertexIsBorderEdgeBits;
        [ReadOnly]
        public NativeArray<int2> Edges;
        [ReadOnly]
        public NativeArray<uint> VertexBlendIndicesBuffer;
        [ReadOnly]
        public NativeArray<float> VertexBlendWeightBuffer;
        [ReadOnly] public NativeReference<InputMeshCostScale> InputCostScale;
        public bool ScaleAttributeCostsByMeshBounds;
        public float BoneWeightDifferenceCost;

        [ReadOnly]
        public NativeBitArray PreserveBorderEdgesBoneIndices;
        [WriteOnly]
        public NativeArray<VertexMerge> UnorderedDirtyVertexMerges;
        public bool PreserveBorderEdges;
        public void Execute(int index)
        {
            var mergeFactory = new MergeFactory
            {
                VertexPositionBuffer = VertexPositionBuffer,
                VertexErrorQuadrics = VertexErrorQuadrics,
                AppearanceQuadrics = AppearanceQuadrics,
                AppearanceComponentCount = AppearanceComponentCount,
                AppearanceCostWeights = AppearanceCostWeights,
                AppearanceCostMultiplier = ScaleAttributeCostsByMeshBounds ? InputCostScale.Value.AttributeMultiplier : 1f,
                VertexIsBorderEdgeBits = VertexIsBorderEdgeBits,
                PreserveBorderEdges = PreserveBorderEdges,
                PreserveBorderEdgesBoneIndices = PreserveBorderEdgesBoneIndices,
                VertexBlendIndicesBuffer = VertexBlendIndicesBuffer,
                VertexBlendWeightBuffer = VertexBlendWeightBuffer,
                BoneWeightDifferenceCost = BoneWeightDifferenceCost *
                    (ScaleAttributeCostsByMeshBounds ? InputCostScale.Value.AttributeMultiplier : 1f),
            };
            var edge = Edges[index];
            mergeFactory.TryComputeMerge(edge, out var merge);
            UnorderedDirtyVertexMerges[index] = merge;

        }
    }
}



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
        public NativeArray<float3> TriangleNormals;
        [ReadOnly]
        public NativeParallelMultiHashMap<int, int> VertexContainingTriangles;
        [ReadOnly]
        public NativeBitArray VertexIsBorderEdgeBits;
        [ReadOnly]
        public NativeArray<int2> Edges;
        [ReadOnly]
        public NativeArray<uint> VertexBlendIndicesBuffer;
        [ReadOnly]
        public NativeArray<float> VertexBlendWeightBuffer;
        public float BoneWeightDifferenceCost;
        public bool SynchronizeSeamCollapses;
        [ReadOnly] public NativeList<int> SeamVertexPartners;
        [ReadOnly] public NativeArray<int3> Triangles;

        [ReadOnly]
        public NativeBitArray PreserveBorderEdgesBoneIndices;
        [WriteOnly]
        public NativeArray<VertexMerge> UnorderedDirtyVertexMerges;
        public bool PreserveBorderEdges;
        public bool PreserveSurfaceCurvature;
        public void Execute(int index)
        {
            var mergeFactory = new MergeFactory
            {
                VertexPositionBuffer = VertexPositionBuffer,
                VertexErrorQuadrics = VertexErrorQuadrics,
                VertexContainingTriangles = VertexContainingTriangles,
                VertexIsBorderEdgeBits = VertexIsBorderEdgeBits,
                TriangleNormals = TriangleNormals,
                PreserveBorderEdges = PreserveBorderEdges,
                PreserveSurfaceCurvature = PreserveSurfaceCurvature,
                PreserveBorderEdgesBoneIndices = PreserveBorderEdgesBoneIndices,
                VertexBlendIndicesBuffer = VertexBlendIndicesBuffer,
                VertexBlendWeightBuffer = VertexBlendWeightBuffer,
                BoneWeightDifferenceCost = BoneWeightDifferenceCost,
                SynchronizeSeamCollapses = SynchronizeSeamCollapses,
                SeamVertexPartners = SeamVertexPartners,
                Triangles = Triangles,
            };
            var edge = Edges[index];
            mergeFactory.TryComputeCandidate(edge, out var merge);
            // Both edges remain in the opponent lookup, but only the canonical one is queued.
            if (merge.IsSynchronizedSeamCollapse && merge.VertexAIndex != edge.x)
                merge.Cost = float.PositiveInfinity;
            UnorderedDirtyVertexMerges[index] = merge;

        }
    }
}



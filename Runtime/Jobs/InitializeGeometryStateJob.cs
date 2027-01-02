using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Meshia.MeshSimplification
{
    [BurstCompile(DisableSafetyChecks = true, OptimizeFor = OptimizeFor.Performance)]
    struct InitializeGeometryStateJob : IJob
    {
        [ReadOnly] public NativeArray<int3> Triangles;
        [ReadOnly] public NativeParallelMultiHashMap<int, int> VertexContainingTriangles;
        [ReadOnly] public NativeList<int> GeometryParents;
        public NativeList<int> GeometryVersions;
        public NativeBitArray GeometryLocked;
        public NativeParallelMultiHashMap<int, int> GeometryFaces;
        public NativeMinPriorityQueue<VertexMerge> VertexMerges;
        [ReadOnly] public NativeReference<bool> UsesSharedGeometry;
        [ReadOnly] public NativeBitArray DiscardedTriangle;
        [ReadOnly] public NativeBitArray VertexIsBorderEdgeBits;
        [ReadOnly] public NativeBitArray PreserveBorderEdgesBoneIndices;
        [ReadOnly] public NativeArray<float3> VertexPositionBuffer;
        [ReadOnly] public NativeArray<uint> VertexBlendIndicesBuffer;
        [ReadOnly] public NativeArray<float> VertexBlendWeightBuffer;
        public NativeArray<ErrorQuadric> VertexErrorQuadrics;
        [ReadOnly]
        public NativeArray<AppearanceQuadric> AppearanceQuadrics;
        public int AppearanceComponentCount;
        public FixedList512Bytes<float> AppearanceCostWeights;
        [ReadOnly] public NativeReference<InputMeshCostScale> InputCostScale;
        public MeshSimplifierOptions Options;

        readonly MergeFactory MergeFactory => new()
        {
            VertexPositionBuffer = VertexPositionBuffer,
            VertexBlendIndicesBuffer = VertexBlendIndicesBuffer,
            VertexErrorQuadrics = VertexErrorQuadrics,
            AppearanceQuadrics = AppearanceQuadrics,
            AppearanceComponentCount = AppearanceComponentCount,
            AppearanceCostWeights = AppearanceCostWeights,
            AppearanceCostMultiplier = Options.ScaleAttributeCostsByMeshBounds ? InputCostScale.Value.AttributeMultiplier : 1f,
            VertexIsBorderEdgeBits = VertexIsBorderEdgeBits,
            PreserveBorderEdgesBoneIndices = PreserveBorderEdgesBoneIndices,
            PreserveBorderEdges = Options.PreserveBorderEdges,
            VertexBlendWeightBuffer = VertexBlendWeightBuffer,
            BoneWeightDifferenceCost = Options.BoneWeightDifferenceCost *
                (Options.ScaleAttributeCostsByMeshBounds ? InputCostScale.Value.AttributeMultiplier : 1f),
        };

        public void Execute()
        {
            GeometryVersions.Clear();
            GeometryLocked.Resize(0);
            GeometryFaces.Clear();
            if (!UsesSharedGeometry.Value)
            {
                return;
            }

            int count = GeometryParents.Length;
            int faceCapacity = Triangles.Length * 3;
            if (GeometryFaces.Capacity < faceCapacity)
            {
                GeometryFaces.Capacity = faceCapacity;
            }

            GeometryVersions.Resize(count, NativeArrayOptions.ClearMemory);
            GeometryLocked.Resize(count, NativeArrayOptions.ClearMemory);
            BuildGeometry();
            // The ordinary edge list was empty, so its collector left the queue empty.
            var queue = new GeometryMergeQueue
            {
                Triangles = Triangles,
                VertexContainingTriangles = VertexContainingTriangles,
                GeometryParents = GeometryParents,
                GeometryVersions = GeometryVersions,
                GeometryLocked = GeometryLocked,
                GeometryFaces = GeometryFaces,
                VertexMerges = VertexMerges,
                Factory = MergeFactory,
            };
            using var neighbors = new NativeHashSet<int>(16, Allocator.Temp);
            var appearanceScratch = queue.Factory.HasAppearanceCosts ? new NativeHashSet<int>(16, Allocator.Temp) : default;
            for (int vertex = 0; vertex < count; vertex++)
            {
                if (GeometryParents[vertex] != vertex)
                {
                    continue;
                }

                queue.GetNeighbors(vertex, neighbors);
                foreach (int neighbor in neighbors)
                {
                    if (vertex < neighbor)
                    {
                        queue.Enqueue(vertex, neighbor, appearanceScratch);
                    }
                }
            }
            if (appearanceScratch.IsCreated)
            {
                appearanceScratch.Dispose();
            }
        }

        void BuildGeometry()
        {
            var factory = MergeFactory;
            for (int wedge = 0; wedge < GeometryParents.Length; wedge++)
            {
                int vertex = GeometryParents[wedge];
                if (vertex != wedge)
                {
                    VertexErrorQuadrics[vertex] += VertexErrorQuadrics[wedge];
                    VertexErrorQuadrics[wedge] = default;
                }
                if (factory.IsVertexPreserved(wedge))
                {
                    GeometryLocked.Set(vertex, true);
                }
            }
            for (int triangle = 0; triangle < Triangles.Length; triangle++)
            {
                if (DiscardedTriangle.IsSet(triangle))
                {
                    continue;
                }

                var vertices = WedgeMatcher.GetGeometryTriangle(Triangles[triangle], GeometryParents.AsArray().AsReadOnlySpan());
                GeometryFaces.Add(vertices.x, triangle);
                if (vertices.y != vertices.x)
                {
                    GeometryFaces.Add(vertices.y, triangle);
                }

                if (vertices.z != vertices.x && vertices.z != vertices.y)
                {
                    GeometryFaces.Add(vertices.z, triangle);
                }
            }
        }
    }
}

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
        public NativeList<int> GeometryParents;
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
        public MeshSimplifierOptions Options;

        readonly MergeFactory MergeFactory => new()
        {
            VertexPositionBuffer = VertexPositionBuffer,
            VertexBlendIndicesBuffer = VertexBlendIndicesBuffer,
            VertexErrorQuadrics = VertexErrorQuadrics,
            VertexIsBorderEdgeBits = VertexIsBorderEdgeBits,
            PreserveBorderEdgesBoneIndices = PreserveBorderEdgesBoneIndices,
            PreserveBorderEdges = Options.PreserveBorderEdges,
            VertexBlendWeightBuffer = VertexBlendWeightBuffer,
            BoneWeightDifferenceCost = Options.BoneWeightDifferenceCost,
        };

        public void Execute()
        {
            GeometryVersions.Clear();
            GeometryLocked.Resize(0);
            GeometryFaces.Clear();
            if (!UsesSharedGeometry.Value) return;

            int count = GeometryParents.Length;
            int faceCapacity = Triangles.Length * 3;
            if (GeometryFaces.Capacity < faceCapacity) GeometryFaces.Capacity = faceCapacity;
            GeometryVersions.Resize(count, NativeArrayOptions.ClearMemory);
            GeometryLocked.Resize(count);
            GeometryLocked.Clear();
            BuildGeometry();
            // The ordinary edge list was empty, so its collector left the queue empty.
            var queue = new GeometryMergeQueue
            {
                Triangles = Triangles,
                GeometryParents = GeometryParents,
                GeometryVersions = GeometryVersions,
                GeometryLocked = GeometryLocked,
                GeometryFaces = GeometryFaces,
                VertexMerges = VertexMerges,
                Factory = MergeFactory,
            };
            using var neighbors = new NativeHashSet<int>(16, Allocator.Temp);
            for (int vertex = 0; vertex < count; vertex++)
            {
                if (GeometryParents[vertex] != vertex) continue;
                queue.GetNeighbors(vertex, neighbors);
                foreach (int neighbor in neighbors)
                    if (vertex < neighbor) queue.Enqueue(vertex, neighbor);
            }
        }

        void BuildGeometry()
        {
            var factory = MergeFactory;
            for (int wedge = 0; wedge < GeometryParents.Length; wedge++)
            {
                int vertex = GeometryParents[wedge];
                while (vertex != GeometryParents[vertex]) vertex = GeometryParents[vertex];
                GeometryParents[wedge] = vertex;
                if (vertex != wedge)
                {
                    VertexErrorQuadrics[vertex] += VertexErrorQuadrics[wedge];
                    VertexErrorQuadrics[wedge] = default;
                }
                if (factory.IsVertexPreserved(wedge))
                    GeometryLocked.Set(vertex, true);
            }
            for (int triangle = 0; triangle < Triangles.Length; triangle++)
            {
                if (DiscardedTriangle.IsSet(triangle)) continue;
                var vertices = WedgeMatcher.GetGeometryTriangle(Triangles[triangle], GeometryParents.AsArray().AsReadOnlySpan());
                GeometryFaces.Add(vertices.x, triangle);
                if (vertices.y != vertices.x) GeometryFaces.Add(vertices.y, triangle);
                if (vertices.z != vertices.x && vertices.z != vertices.y) GeometryFaces.Add(vertices.z, triangle);
            }
        }
    }

    struct GeometryMergeQueue
    {
        public NativeArray<int3> Triangles;
        public NativeList<int> GeometryParents;
        public NativeList<int> GeometryVersions;
        public NativeBitArray GeometryLocked;
        public NativeParallelMultiHashMap<int, int> GeometryFaces;
        public NativeMinPriorityQueue<VertexMerge> VertexMerges;
        public MergeFactory Factory;

        readonly int3 GeometryTriangle(int t) =>
            WedgeMatcher.GetGeometryTriangle(Triangles[t], GeometryParents.AsArray().AsReadOnlySpan());

        public readonly void GetNeighbors(int a, NativeHashSet<int> neighbors)
        {
            neighbors.Clear();
            foreach (int t in GeometryFaces.GetValuesForKey(a))
            {
                var g = GeometryTriangle(t);
                for (int i = 0; i < 3; i++)
                    if (g[i] != a) neighbors.Add(g[i]);
            }
        }

        public void Enqueue(int vertexA, int vertexB)
        {
            bool cannotCollapseEdge = !GeometryFaces.ContainsKey(vertexA) || !GeometryFaces.ContainsKey(vertexB) ||
                (GeometryLocked.IsSet(vertexA) && GeometryLocked.IsSet(vertexB));
            if (cannotCollapseEdge) return;
            if (GeometryLocked.IsSet(vertexB)) (vertexA, vertexB) = (vertexB, vertexA);

            var quadric = Factory.VertexErrorQuadrics[vertexA] + Factory.VertexErrorQuadrics[vertexB];
            var position = Factory.VertexPositionBuffer[vertexA];
            float error = GeometryLocked.IsSet(vertexA)
                ? quadric.ComputeError(position)
                : MergeFactory.SolveQuadric(quadric, position, Factory.VertexPositionBuffer[vertexB], out position);
            float cost = math.max(0f, error) + Factory.ComputeBoneWeightCost(new int2(vertexA, vertexB));
            bool hasNonFiniteMergeData = !math.isfinite(error) || !math.all(math.isfinite(position)) || !math.isfinite(cost);
            if (hasNonFiniteMergeData) return;
            VertexMerges.Enqueue(new VertexMerge
            {
                VertexAIndex = vertexA, VertexBIndex = vertexB,
                VertexAVersion = GeometryVersions[vertexA], VertexBVersion = GeometryVersions[vertexB],
                Position = position, Cost = cost,
            });
        }
    }
}

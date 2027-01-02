using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;

namespace Meshia.MeshSimplification
{
    [BurstCompile]
    struct BuildSeamGeometryJob : IJob
    {
        [ReadOnly] public NativeArray<float3> VertexPositionBuffer;
        [ReadOnly] public NativeBitArray VertexIsDiscardedBits;
        [ReadOnly] public NativeList<uint> VertexBlendIndicesBuffer;
        [ReadOnly] public NativeList<float> VertexBlendWeightBuffer;
        [ReadOnly] public NativeHashSet<int2> Edges;
        [ReadOnly] public NativeArray<int3> Triangles;
        public NativeBitArray VertexIsBorderEdgeBits;
        public NativeHashSet<int2> OpenBoundaryEdges;
        public NativeList<int> GeometryParents;

        struct EdgeIncidence
        {
            public int FirstStart;
            public bool OppositeWinding;
            public int Count;
        }

        static int2 UndirectedEdgeKey(int vertexA, int vertexB) => new(math.min(vertexA, vertexB), math.max(vertexA, vertexB));

        public void Execute()
        {
            var vertexCount = VertexPositionBuffer.Length;
            GeometryParents.ResizeUninitialized(vertexCount);
            VertexIsBorderEdgeBits.Resize(vertexCount);
            VertexIsBorderEdgeBits.Clear();
            using var positionToParentVertexIdMap = new NativeParallelMultiHashMap<float3, int>(vertexCount, Allocator.Temp);
            int stride = vertexCount == 0 ? 0 : VertexBlendWeightBuffer.Length / vertexCount;
            for (int vertexId = 0; vertexId < vertexCount; vertexId++)
            {
                GeometryParents[vertexId] = vertexId;
                var position = VertexPositionBuffer[vertexId];

                bool cannotShare = VertexIsDiscardedBits.IsSet(vertexId) || !math.all(math.isfinite(position));
                if (cannotShare)
                {
                    continue;
                }

                foreach (int parentCandidate in positionToParentVertexIdMap.GetValuesForKey(position))
                {
                    if (BoneWeightsEqual(parentCandidate, vertexId, stride))
                    {
                        GeometryParents[vertexId] = parentCandidate;
                        break;
                    }
                }

                if (GeometryParents[vertexId] == vertexId)
                {
                    positionToParentVertexIdMap.Add(position, vertexId);
                }
            }

            using var ownedIncidence = new NativeHashMap<int2, EdgeIncidence>(Edges.Count, Allocator.Temp);
            var incidence = ownedIncidence;
            using var seenRawFaces = new NativeHashSet<int3>(Triangles.Length, Allocator.Temp);
            foreach (var triangle in Triangles)
            {
                var isDegeneratedTriangle = MeshDataHelpers.HasRepeatedTriangleVertex(triangle);
                if (isDegeneratedTriangle)
                {
                    continue;
                }

                var faceKey = triangle.x < triangle.y && triangle.x < triangle.z ? triangle
                    : triangle.y < triangle.z ? triangle.yzx : triangle.zxy;
                if (!seenRawFaces.Add(faceKey))
                {
                    continue;
                }

                for (int corner = 0; corner < 3; corner++)
                {
                    var vertexA = GeometryParents[triangle[corner]];
                    var vertexB = GeometryParents[triangle[(corner + 1) % 3]];
                    var key = UndirectedEdgeKey(vertexA, vertexB);
                    incidence.TryGetValue(key, out var edge);
                    switch (edge.Count)
                    {
                        case 0:
                            // First face: save the edge's start vertex.
                            edge.FirstStart = vertexA;
                            break;
                        case 1:
                            // Second face: check if its edge points the other way.
                            edge.OppositeWinding = edge.FirstStart != vertexA;
                            break;
                        default:
                            // Third face or later: count it only.
                            break;
                    }

                    edge.Count++;

                    incidence[key] = edge;
                }
            }

            foreach (var edge in Edges)
            {
                if (Edges.Contains(edge.yx))
                {
                    continue;
                }

                var vertexA = GeometryParents[edge.x];
                var vertexB = GeometryParents[edge.y];
                // A closed split edge needs exactly two faces with opposite edge directions.
                bool closesSplitEdge = vertexA != vertexB &&
                    incidence.TryGetValue(UndirectedEdgeKey(vertexA, vertexB), out var faces) &&
                    faces.Count == 2 && faces.OppositeWinding;
                if (!closesSplitEdge)
                {
                    MarkOpenEdge(edge);
                }
            }
        }

        void MarkOpenEdge(int2 edge)
        {
            OpenBoundaryEdges.Add(edge);
            VertexIsBorderEdgeBits.Set(edge.x, true);
            VertexIsBorderEdgeBits.Set(edge.y, true);
        }

        bool BoneWeightsEqual(int vertexA, int vertexB, int stride)
        {
            int positiveA = 0, positiveB = 0;
            for (int i = 0; i < stride; ++i)
            {
                int x = vertexA * stride + i;
                if (VertexBlendWeightBuffer[vertexB * stride + i] > 0f)
                {
                    ++positiveB;
                }

                float weight = VertexBlendWeightBuffer[x];
                // Only positive weights affect seam matching; ignore NaN.
                if (!(weight > 0f))
                {
                    continue;
                }
                ++positiveA;

                // Duplicate positive influences were combined before this job.
                uint bone = VertexBlendIndicesBuffer[x];
                bool matched = false;
                for (int j = vertexB * stride; j < (vertexB + 1) * stride; ++j)
                {
                    if (VertexBlendWeightBuffer[j] == weight && VertexBlendIndicesBuffer[j] == bone)
                    {
                        matched = true;
                        break;
                    }
                }
                if (!matched)
                {
                    return false;
                }
            }

            return positiveA == positiveB;
        }
    }
}

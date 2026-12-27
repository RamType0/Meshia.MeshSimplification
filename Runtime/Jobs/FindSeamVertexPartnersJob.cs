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
        [ReadOnly] public NativeList<uint> VertexBlendIndicesBuffer;
        [ReadOnly] public NativeList<float> VertexBlendWeightBuffer;
        [ReadOnly] public NativeHashSet<int2> Edges;
        [ReadOnly] public NativeArray<int3> Triangles;
        [ReadOnly] public NativeParallelMultiHashMap<int, int> VertexContainingTriangles;
        public NativeBitArray VertexIsBorderEdgeBits;
        public NativeHashSet<int2> OpenBoundaryEdges;
        // One entry per input vertex: -1 = ordinary, -2 = ambiguous/locked.
        public NativeList<int> SeamVertexPartners;
        public NativeList<int> GeometryParents;

        public void Execute()
        {
            int count = VertexPositionBuffer.Length;
            SeamVertexPartners.ResizeUninitialized(count);
            for (int i = 0; i < count; ++i)
                SeamVertexPartners[i] = -1;

            using var boundaryEdges = new NativeList<int2>(Allocator.Temp);
            using var seenVertices = new NativeBitArray(count, Allocator.Temp);
            using var groupsByPosition = new NativeParallelMultiHashMap<float3, int>(0, Allocator.Temp);
            int stride = count == 0 || !VertexBlendWeightBuffer.IsCreated ? 0 : VertexBlendWeightBuffer.Length / count;
            foreach (var edge in Edges)
            {
                if (Edges.Contains(edge.yx)) continue;
                boundaryEdges.Add(edge);
                RegisterEndpoint(edge.x, seenVertices, groupsByPosition, stride);
                RegisterEndpoint(edge.y, seenVertices, groupsByPosition, stride);
            }

            // Classify only after all endpoint matches are known. A seam endpoint
            // that also belongs to an unmatched edge stays marked as a border vertex.
            if (GeometryParents.IsCreated)
            {
                GeometryParents.ResizeUninitialized(count);
                for (int vertex = 0; vertex < count; vertex++) GeometryParents[vertex] = vertex;
            }
            VertexIsBorderEdgeBits.Resize(count);
            VertexIsBorderEdgeBits.Clear();
            foreach (var edge in boundaryEdges)
            {
                if (IsPairedSeamEdge(edge, out var opposite))
                {
                    if (GeometryParents.IsCreated)
                    {
                        GeometryParents[math.max(edge.x, opposite.y)] = math.min(edge.x, opposite.y);
                        GeometryParents[math.max(edge.y, opposite.x)] = math.min(edge.y, opposite.x);
                    }
                    continue;
                }
                OpenBoundaryEdges.Add(edge);
                VertexIsBorderEdgeBits.Set(edge.x, true);
                VertexIsBorderEdgeBits.Set(edge.y, true);
            }
        }

        void RegisterEndpoint(int vertex, NativeBitArray seenVertices, NativeParallelMultiHashMap<float3, int> groupsByPosition, int stride)
        {
            if (seenVertices.IsSet(vertex) || VertexIsDiscardedBits.IsSet(vertex)) return;
            seenVertices.Set(vertex, true);
            var position = VertexPositionBuffer[vertex];
            if (!math.all(math.isfinite(position))) return;

            foreach (int first in groupsByPosition.GetValuesForKey(position))
            {
                if (!BoneWeightsEqual(first, vertex, stride)) continue;
                int previous = SeamVertexPartners[first];
                if (previous == -1)
                {
                    SeamVertexPartners[first] = vertex;
                    SeamVertexPartners[vertex] = first;
                }
                else
                {
                    // Three or more vertices with the same position and skinning are ambiguous.
                    if (previous >= 0) SeamVertexPartners[previous] = -2;
                    SeamVertexPartners[first] = SeamVertexPartners[vertex] = -2;
                }
                return;
            }

            groupsByPosition.Add(position, vertex);
        }

        bool BoneWeightsEqual(int vertexA, int vertexB, int stride)
        {
            int positiveA = 0, positiveB = 0;
            for (int i = 0; i < stride; ++i)
            {
                int x = vertexA * stride + i;
                if (VertexBlendWeightBuffer[vertexB * stride + i] > 0f) ++positiveB;
                float weight = VertexBlendWeightBuffer[x];
                if (!(weight > 0f)) continue;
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
                if (!matched) return false;
            }

            return positiveA == positiveB;
        }

        bool IsPairedSeamEdge(int2 edge, out int2 opposite)
        {
            opposite = default;
            int a = edge.x, b = edge.y;
            int c = SeamVertexPartners[a], d = SeamVertexPartners[b];
            if (GeometryParents.IsCreated)
            {
                if (c == -1) c = a;
                if (d == -1) d = b;
            }
            if (c < 0 || d < 0 || c == b || d == a || (a == c && b == d)) return false;
            opposite = new(d, c);
            return Edges.Contains(opposite) && !Edges.Contains(new(c, d)) &&
                HasSingleIncidentFace(a, b) && HasSingleIncidentFace(d, c);
        }

        bool HasSingleIncidentFace(int vertexA, int vertexB)
        {
            bool found = false;
            foreach (int triangleIndex in VertexContainingTriangles.GetValuesForKey(vertexA))
            {
                if (!math.any(Triangles[triangleIndex] == vertexB)) continue;
                if (found) return false;
                found = true;
            }
            return found;
        }
    }
}

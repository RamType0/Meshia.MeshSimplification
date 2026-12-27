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
        [ReadOnly] public NativeHashSet<int2> Edges;
        [ReadOnly] public NativeArray<int3> Triangles;
        [ReadOnly] public NativeParallelMultiHashMap<int, int> VertexContainingTriangles;
        public NativeBitArray VertexIsBorderEdgeBits;
        public NativeHashSet<int2> OpenBoundaryEdges;
        // One entry per input vertex: -1 = ordinary, -2 = ambiguous/locked.
        public NativeList<int> SeamVertexPartners;

        public void Execute()
        {
            int count = VertexPositionBuffer.Length;
            SeamVertexPartners.ResizeUninitialized(count);
            for (int i = 0; i < count; ++i)
                SeamVertexPartners[i] = -1;

            using var boundaryEdges = new NativeList<int2>(Allocator.Temp);
            using var seenVertices = new NativeBitArray(count, Allocator.Temp);
            using var firstByPosition = new NativeHashMap<float3, int>(0, Allocator.Temp);
            foreach (var edge in Edges)
            {
                if (Edges.Contains(edge.yx)) continue;
                boundaryEdges.Add(edge);
                RegisterEndpoint(edge.x, seenVertices, firstByPosition);
                RegisterEndpoint(edge.y, seenVertices, firstByPosition);
            }

            // Classify only after all endpoint matches are known. A seam endpoint
            // that also belongs to an unmatched edge stays marked as a border vertex.
            VertexIsBorderEdgeBits.Resize(count);
            VertexIsBorderEdgeBits.Clear();
            foreach (var edge in boundaryEdges)
            {
                if (IsPairedSeamEdge(edge)) continue;
                OpenBoundaryEdges.Add(edge);
                VertexIsBorderEdgeBits.Set(edge.x, true);
                VertexIsBorderEdgeBits.Set(edge.y, true);
            }
        }

        void RegisterEndpoint(int vertex, NativeBitArray seenVertices, NativeHashMap<float3, int> firstByPosition)
        {
            if (seenVertices.IsSet(vertex) || VertexIsDiscardedBits.IsSet(vertex)) return;
            seenVertices.Set(vertex, true);
            var position = VertexPositionBuffer[vertex];
            if (!math.all(math.isfinite(position)) || firstByPosition.TryAdd(position, vertex)) return;

            int first = firstByPosition[position];
            int previous = SeamVertexPartners[first];
            if (previous == -1)
            {
                // No existing vertex partners at this position.
                SeamVertexPartners[first] = vertex;
                SeamVertexPartners[vertex] = first;
            }
            else
            {
                // Existing vertex partners at this position. Mark all vertices at this position as ambiguous.
                if (previous >= 0) SeamVertexPartners[previous] = -2;
                SeamVertexPartners[first] = SeamVertexPartners[vertex] = -2;
            }
        }

        bool IsPairedSeamEdge(int2 edge)
        {
            int a = edge.x, b = edge.y;
            int c = SeamVertexPartners[a], d = SeamVertexPartners[b];
            if (c < 0 || d < 0 || c == b || d == a) return false;
            return Edges.Contains(new(d, c)) && !Edges.Contains(new(c, d)) &&
                HasSingleIncidentFace(a, b) && HasSingleIncidentFace(d, c);
        }

        bool HasSingleIncidentFace(int a, int b)
        {
            bool found = false;
            foreach (int triangleIndex in VertexContainingTriangles.GetValuesForKey(a))
            {
                if (!math.any(Triangles[triangleIndex] == b)) continue;
                if (found) return false;
                found = true;
            }
            return found;
        }
    }
}

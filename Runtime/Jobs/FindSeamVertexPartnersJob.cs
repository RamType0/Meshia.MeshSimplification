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
            // Classify edges before rebuilding the vertex flags: a seam endpoint can
            // also belong to an unmatched boundary edge and must stay marked there.
            VertexIsBorderEdgeBits.Clear();
            foreach (var edge in Edges)
            {
                if (Edges.Contains(edge.yx) || IsPairedSeamEdge(edge)) continue;
                OpenBoundaryEdges.Add(edge);
                VertexIsBorderEdgeBits.Set(edge.x, true);
                VertexIsBorderEdgeBits.Set(edge.y, true);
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

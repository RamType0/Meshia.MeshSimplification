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

            if (GeometryParents.IsCreated)
            {
                BuildGeometryParents(count);
                return;
            }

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
            VertexIsBorderEdgeBits.Resize(count);
            VertexIsBorderEdgeBits.Clear();
            foreach (var edge in boundaryEdges)
            {
                if (IsPairedSeamEdge(edge)) continue;
                MarkOpenEdge(edge);
            }
        }

        struct EdgeIncidence
        {
            public int2 First, Second;
            public int Count;
        }

        static int2 EdgeKey(int vertexA, int vertexB) => new(math.min(vertexA, vertexB), math.max(vertexA, vertexB));

        void BuildGeometryParents(int count)
        {
            GeometryParents.ResizeUninitialized(count);
            VertexIsBorderEdgeBits.Resize(count);
            VertexIsBorderEdgeBits.Clear();
            using var positions = new NativeHashMap<float3, int>(count, Allocator.Temp);
            using var ownedPositionIds = new NativeArray<int>(count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            var positionIds = ownedPositionIds;
            using var ownedIncidence = new NativeHashMap<int2, EdgeIncidence>(Edges.Count, Allocator.Temp);
            var incidence = ownedIncidence;
            using var stitched = new NativeHashSet<int2>(0, Allocator.Temp);
            for (int wedge = 0; wedge < count; wedge++)
            {
                GeometryParents[wedge] = wedge;
                var position = VertexPositionBuffer[wedge];
                positionIds[wedge] = VertexIsDiscardedBits.IsSet(wedge) || !math.all(math.isfinite(position)) || positions.TryAdd(position, wedge)
                    ? wedge : positions[position];
            }
            foreach (var triangle in Triangles)
            {
                if (triangle.x == triangle.y || triangle.y == triangle.z || triangle.z == triangle.x) continue;
                for (int corner = 0; corner < 3; corner++)
                {
                    int a = triangle[corner], b = triangle[(corner + 1) % 3];
                    var key = EdgeKey(positionIds[a], positionIds[b]);
                    incidence.TryGetValue(key, out var edge);
                    if (edge.Count == 0) edge.First = new int2(a, b);
                    else if (edge.Count == 1) edge.Second = new int2(a, b);
                    edge.Count++;
                    incidence[key] = edge;
                }
            }

            int stride = count == 0 ? 0 : VertexBlendWeightBuffer.Length / count;
            foreach (var entry in incidence)
            {
                var edge = entry.Value;
                if (edge.Count != 2 || entry.Key.x == entry.Key.y) continue;
                int a = edge.First.x, b = edge.First.y, c = edge.Second.y, d = edge.Second.x;
                if (positionIds[a] != positionIds[c] || positionIds[b] != positionIds[d]) continue;
                if ((a == c && b == d) || !BoneWeightsEqual(a, c, stride) || !BoneWeightsEqual(b, d, stride)) continue;
                JoinGeometry(a, c);
                JoinGeometry(b, d);
                stitched.Add(edge.First);
                stitched.Add(edge.Second);
            }
            // Flatten only after all edges have joined their endpoints; a junction
            // can connect more than two wedges through distinct manifold edges.
            for (int wedge = 0; wedge < count; wedge++)
                GeometryParents[wedge] = GeometryRoot(wedge);
            foreach (var edge in Edges)
                if (!Edges.Contains(edge.yx) && !stitched.Contains(edge)) MarkOpenEdge(edge);
        }

        void MarkOpenEdge(int2 edge)
        {
            OpenBoundaryEdges.Add(edge);
            VertexIsBorderEdgeBits.Set(edge.x, true);
            VertexIsBorderEdgeBits.Set(edge.y, true);
        }

        int GeometryRoot(int wedge)
        {
            while (wedge != GeometryParents[wedge])
            {
                int parent = GeometryParents[wedge];
                GeometryParents[wedge] = GeometryParents[parent];
                wedge = parent;
            }
            return wedge;
        }

        void JoinGeometry(int a, int b)
        {
            a = GeometryRoot(a);
            b = GeometryRoot(b);
            GeometryParents[math.max(a, b)] = math.min(a, b);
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

        bool IsPairedSeamEdge(int2 edge)
        {
            int a = edge.x, b = edge.y;
            int c = SeamVertexPartners[a], d = SeamVertexPartners[b];
            if (c < 0 || d < 0 || c == b || d == a) return false;
            return Edges.Contains(new(d, c)) && !Edges.Contains(new(c, d)) &&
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

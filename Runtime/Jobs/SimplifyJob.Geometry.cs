using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace Meshia.MeshSimplification
{
    partial struct SimplifyJob
    {
        // Triangles contain wedge indices; the persistent forest maps them to
        // geometry vertices. A representative can outlive its original wedge.
        public NativeList<int> GeometryParents;
        private UnsafeList<int> GeometryVersions;
        private UnsafeList<byte> GeometryLocked;
        private UnsafeParallelMultiHashMap<int, int> GeometryFaces;

        readonly bool HasSharedGeometry()
        {
            for (int wedge = 0; wedge < GeometryParents.Length; ++wedge)
                if (GeometryParents[wedge] != wedge) return true;
            return false;
        }

        void ExecuteGeometry()
        {
            int count = GeometryParents.Length;
            using var versions = new UnsafeList<int>(count, Allocator.Temp);
            using var locked = new UnsafeList<byte>(count, Allocator.Temp);
            using var faces = new UnsafeParallelMultiHashMap<int, int>(Triangles.Length * 3, Allocator.Temp);
            GeometryVersions = versions;
            GeometryLocked = locked;
            GeometryFaces = faces;
            GeometryVersions.Resize(count, NativeArrayOptions.ClearMemory);
            GeometryLocked.Resize(count, NativeArrayOptions.ClearMemory);
            BuildGeometry();
            VertexMerges.Clear();
            using var neighbors = new NativeHashSet<int>(16, Allocator.Temp);
            for (int vertex = 0; vertex < count; vertex++)
            {
                if (GeometryParents[vertex] != vertex) continue;
                GeometryNeighbors(vertex, neighbors);
                foreach (int neighbor in neighbors)
                    if (vertex < neighbor) QueueGeometryEdge(vertex, neighbor);
            }
            Simplify();
            GeometryFaces = default;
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
                    GeometryLocked[vertex] = 1;
            }
            for (int triangle = 0; triangle < Triangles.Length; triangle++)
            {
                if (IsDiscardedTriangle(triangle)) continue;
                var vertices = GeometryTriangle(triangle);
                GeometryFaces.Add(vertices.x, triangle);
                if (vertices.y != vertices.x) GeometryFaces.Add(vertices.y, triangle);
                if (vertices.z != vertices.x && vertices.z != vertices.y) GeometryFaces.Add(vertices.z, triangle);
            }
        }

        readonly int3 GeometryTriangle(int t) =>
            WedgeMatcher.GetGeometryTriangle(Triangles[t], GeometryParents.AsArray().AsReadOnlySpan());

        readonly void GeometryNeighbors(int a, NativeHashSet<int> neighbors)
        {
            neighbors.Clear();
            foreach (int t in GeometryFaces.GetValuesForKey(a))
            {
                var g = GeometryTriangle(t);
                for (int i = 0; i < 3; i++)
                    if (g[i] != a) neighbors.Add(g[i]);
            }
        }

        void QueueGeometryEdge(int vertexA, int vertexB)
        {
            bool cannotCollapseEdge = !GeometryFaces.ContainsKey(vertexA) || !GeometryFaces.ContainsKey(vertexB) ||
                (GeometryLocked[vertexA] != 0 && GeometryLocked[vertexB] != 0);
            if (cannotCollapseEdge) return;
            if (GeometryLocked[vertexB] != 0) (vertexA, vertexB) = (vertexB, vertexA);

            var quadric = VertexErrorQuadrics[vertexA] + VertexErrorQuadrics[vertexB];
            var position = VertexPositionBuffer[vertexA];
            float error = GeometryLocked[vertexA] != 0
                ? quadric.ComputeError(position)
                : MergeFactory.SolveQuadric(quadric, position, VertexPositionBuffer[vertexB], out position);
            float cost = math.max(0f, error) + MergeFactory.ComputeBoneWeightCost(new int2(vertexA, vertexB));
            bool hasNonFiniteMergeData = !math.isfinite(error) || !math.all(math.isfinite(position)) || !math.isfinite(cost);
            if (hasNonFiniteMergeData) return;
            VertexMerges.Enqueue(new VertexMerge
            {
                VertexAIndex = vertexA, VertexBIndex = vertexB,
                VertexAVersion = GeometryVersions[vertexA], VertexBVersion = GeometryVersions[vertexB],
                Position = position, Cost = cost,
            });
        }

        // Build the directed incidence of the local fan around a geometry vertex.
        // Each neighbor must have one occurrence per direction at most.
        readonly bool ReadGeometryFan(int v, NativeHashMap<int, int> fan)
        {
            using var seenRawFaces = new NativeHashSet<int3>(16, Allocator.Temp);
            foreach (int t in GeometryFaces.GetValuesForKey(v))
            {
                var raw = Triangles[t];
                var faceKey = raw.x <= raw.y && raw.x <= raw.z ? raw
                    : raw.y <= raw.z ? raw.yzx : raw.zxy;
                if (!seenRawFaces.Add(faceKey)) continue;
                var g = GeometryTriangle(t);
                bool hasRepeatedVertex = g.x == g.y || g.y == g.z || g.z == g.x;
                if (hasRepeatedVertex) return false;
                int i = g.x == v ? 0 : g.y == v ? 1 : 2;
                bool hasDuplicateFanDirection = !AddFanEdge(fan, g[(i + 1) % 3], 1) ||
                    !AddFanEdge(fan, g[(i + 2) % 3], 2);
                if (hasDuplicateFanDirection) return false;
            }
            return true;
        }

        static bool AddFanEdge(NativeHashMap<int, int> fan, int neighbor, int direction)
        {
            fan.TryGetValue(neighbor, out int incidence);
            if ((incidence & direction) != 0) return false;
            fan[neighbor] = incidence | direction;
            return true;
        }

        readonly bool IsValidGeometryMerge(VertexMerge merge)
        {
            int a = merge.VertexAIndex, b = merge.VertexBIndex;
            bool mergeIsStaleOrSourceIsLocked = GeometryVersions[a] != merge.VertexAVersion ||
                GeometryVersions[b] != merge.VertexBVersion || GeometryLocked[b] != 0;
            if (mergeIsStaleOrSourceIsLocked) return false;
            using var fanA = new NativeHashMap<int, int>(16, Allocator.Temp);
            using var fanB = new NativeHashMap<int, int>(16, Allocator.Temp);
            bool hasInvalidEndpointFan = !GeometryFaces.ContainsKey(a) || !GeometryFaces.ContainsKey(b) ||
                !ReadGeometryFan(a, fanA) || !ReadGeometryFan(b, fanB);
            if (hasInvalidEndpointFan) return false;
            if (!fanA.TryGetValue(b, out int incidence)) return false;
            int boundaryA = 0, boundaryB = 0, common = 0;
            foreach (var entry in fanA)
            {
                if (entry.Value != 3) boundaryA++;
                if (fanB.ContainsKey(entry.Key)) common++;
            }
            foreach (var entry in fanB)
                if (entry.Value != 3) boundaryB++;
            bool isInteriorEdge = incidence == 3;
            bool joinsBoundaryVerticesAcrossInterior = isInteriorEdge && boundaryA != 0 && boundaryB != 0;
            bool hasUnexpectedSharedNeighborCount = common != (isInteriorEdge ? 2 : 1);
            if (joinsBoundaryVerticesAcrossInterior || hasUnexpectedSharedNeighborCount) return false;

            // The full link condition also excludes a shared *edge* of the links
            // (e.g. collapsing an edge of a tetrahedron).
            foreach (int t in GeometryFaces.GetValuesForKey(b))
            {
                var g = GeometryTriangle(t);
                if (math.any(g == a)) continue;
                int i = g.x == b ? 0 : g.y == b ? 1 : 2;
                int x = g[(i + 1) % 3], y = g[(i + 2) % 3];
                if (!fanA.ContainsKey(x) || !fanA.ContainsKey(y)) continue;
                foreach (int other in GeometryFaces.GetValuesForKey(a))
                {
                    var h = GeometryTriangle(other);
                    bool sharesLinkEdge = math.any(h == x) && math.any(h == y);
                    if (sharesLinkEdge) return false;
                }
            }
            return GeometryNormalsValid(a, b, merge.Position) &&
                   GeometryNormalsValid(b, a, merge.Position);
        }

        readonly bool GeometryNormalsValid(int v, int other, float3 position)
        {
            foreach (int t in GeometryFaces.GetValuesForKey(v))
            {
                var g = GeometryTriangle(t);
                if (math.any(g == other)) continue;
                int i = g.x == v ? 0 : g.y == v ? 1 : 2;
                if (!IsTriangleNormalValid(t, position,
                    VertexPositionBuffer[g[(i + 1) % 3]], VertexPositionBuffer[g[(i + 2) % 3]]))
                    return false;
            }
            return true;
        }

        void ApplyGeometryMerge(VertexMerge merge)
        {
            int vertexA = merge.VertexAIndex, vertexB = merge.VertexBIndex;
            using var faces = new UnsafeList<int>(16, Allocator.Temp);
            using var touched = new NativeHashSet<int>(16, Allocator.Temp);
            using var survivors = new NativeHashSet<int>(16, Allocator.Temp);
            var matches = new WedgeMatcher(Triangles.AsReadOnlySpan(), GeometryParents.AsArray().AsReadOnlySpan(), GeometryFaces).FindMatches(vertexA, vertexB);
            var firstMatch = matches.First;
            var secondMatch = matches.Second;
            foreach (int triangle in GeometryFaces.GetValuesForKey(vertexB)) faces.Add(triangle);

            var change = merge.Position != VertexPositionBuffer[vertexA];
            float lengthSquared = math.lengthsq(VertexPositionBuffer[vertexB] - VertexPositionBuffer[vertexA]);
            float lerpFactor = lengthSquared > 0f ? ComputeLerpFactor(vertexA, vertexB, merge.Position) : 0f;
            bool canUpdateTargetAttributes = GeometryLocked[vertexA] == 0;
            bool needsWedgeInterpolation = canUpdateTargetAttributes && (math.any(change) || lerpFactor != 0f);
            if (needsWedgeInterpolation)
            {
                if (firstMatch.x >= 0)
                    MergeVertexAttributeData(firstMatch.y, firstMatch.x, merge.Position, geometryOwnsDeformation: true);
                if (secondMatch.x >= 0)
                    MergeVertexAttributeData(secondMatch.y, secondMatch.x, merge.Position, geometryOwnsDeformation: true);
            }
            bool needsBoneWeightInterpolation = canUpdateTargetAttributes && lerpFactor > 0f;
            if (needsBoneWeightInterpolation)
                MergeBlendWeightAndIndices(vertexA, vertexB, lerpFactor);

            foreach (int triangle in faces)
            {
                var wedges = Triangles[triangle];
                var geometry = GeometryTriangle(triangle);
                if (math.any(geometry == vertexA))
                {
                    for (int i = 0; i < 3; i++)
                    {
                        GeometryFaces.Remove(geometry[i], triangle);
                        VertexContainingTriangles.Remove(wedges[i], triangle);
                        touched.Add(wedges[i]);
                    }
                    DiscardTriangle(triangle);
                    continue;
                }
                int corner = geometry.x == vertexB ? 0 : geometry.y == vertexB ? 1 : 2;
                int source = wedges[corner];
                if (matches.TryGetTarget(source, out int target))
                {
                    VertexContainingTriangles.Remove(source, triangle);
                    touched.Add(source);
                    wedges[corner] = target;
                    VertexContainingTriangles.Add(target, triangle);
                    Triangles[triangle] = wedges;
                }
                GeometryFaces.Add(vertexA, triangle);
            }

            foreach (int triangle in GeometryFaces.GetValuesForKey(vertexA))
            {
                var wedges = Triangles[triangle];
                for (int i = 0; i < 3; i++)
                {
                    int wedge = wedges[i];
                    int parent = GeometryParents[wedge];
                    if (parent != vertexA && parent != vertexB) continue;
                    survivors.Add(wedge);
                }
            }
            foreach (int wedge in survivors)
            {
                GeometryParents[wedge] = vertexA;
                VertexPositionBuffer[wedge] = merge.Position;
                CopyGeometryBoneWeights(vertexA, wedge);
            }
            foreach (int wedge in touched)
                if (!VertexContainingTriangles.ContainsKey(wedge)) DiscardVertex(wedge);

            VertexPositionBuffer[vertexA] = merge.Position;
            GeometryParents[vertexB] = vertexA;
            GeometryFaces.Remove(vertexB);
            VertexErrorQuadrics[vertexA] += VertexErrorQuadrics[vertexB];
            VertexErrorQuadrics[vertexB] = default;
            GeometryVersions[vertexA]++;
            GeometryVersions[vertexB]++;
            using var neighbors = new NativeHashSet<int>(16, Allocator.Temp);
            GeometryNeighbors(vertexA, neighbors);
            foreach (int neighbor in neighbors) QueueGeometryEdge(vertexA, neighbor);
        }

        void CopyGeometryBoneWeights(int source, int wedge)
        {
            int stride = VertexBlendIndicesBuffer.Length / VertexPositionBuffer.Length;
            for (int i = 0; i < stride; i++)
            {
                VertexBlendIndicesBuffer[wedge * stride + i] = VertexBlendIndicesBuffer[source * stride + i];
                VertexBlendWeightBuffer[wedge * stride + i] = VertexBlendWeightBuffer[source * stride + i];
            }
        }
    }
}

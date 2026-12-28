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
        public NativeList<int> GeometryVersions;
        public NativeBitArray GeometryLocked;
        public NativeParallelMultiHashMap<int, int> GeometryFaces;

        // A nonempty version buffer marks initialized geometry state for this load.
        readonly bool HasGeometryState => GeometryVersions.Length != 0;

        readonly int3 GeometryTriangle(int t) =>
            WedgeMatcher.GetGeometryTriangle(Triangles[t], GeometryParents.AsArray().AsReadOnlySpan());

        readonly GeometryMergeQueue GeometryMergeQueue => new()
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
                GeometryVersions[b] != merge.VertexBVersion || GeometryLocked.IsSet(b);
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
            var matches = new WedgeMatcher(Triangles.AsReadOnlySpan(), GeometryParents.AsArray().AsReadOnlySpan(), GeometryFaces.AsReadOnly()).FindMatches(vertexA, vertexB);
            var firstMatch = matches.First;
            var secondMatch = matches.Second;
            foreach (int triangle in GeometryFaces.GetValuesForKey(vertexB)) faces.Add(triangle);

            var change = merge.Position != VertexPositionBuffer[vertexA];
            float lengthSquared = math.lengthsq(VertexPositionBuffer[vertexB] - VertexPositionBuffer[vertexA]);
            float lerpFactor = lengthSquared > 0f ? ComputeLerpFactor(vertexA, vertexB, merge.Position) : 0f;
            bool canUpdateTargetAttributes = !GeometryLocked.IsSet(vertexA);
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
            // Use surviving faces before moving any of their vertices.
            foreach (int wedge in survivors)
            {
                bool isMatchedTarget = wedge == firstMatch.y || wedge == secondMatch.y;
                if (isMatchedTarget) continue;

                if (Options.UseBarycentricCoordinateInterpolation)
                    ExtrapolateWedgeAttributes(wedge, merge.Position);
                else
                    ExtrapolateWedgeAttributesAlongEdge(wedge, merge.Position);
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
            GeometryVersions[vertexB]++;
            RefreshGeometryCandidates(vertexA, touched);
        }

        void ExtrapolateWedgeAttributes(int wedge, float3 position)
        {
            var origin = VertexPositionBuffer[wedge];
            var displacement = position - origin;
            if (!math.any(displacement != 0f)) return;

            int bestFace = -1;
            float bestScore = float.PositiveInfinity;
            float3 bestWeights = default;
            foreach (int face in VertexContainingTriangles.GetValuesForKey(wedge))
            {
                var triangle = Triangles[face];
                int corner = triangle.x == wedge ? 0 : triangle.y == wedge ? 1 : 2;
                int next = (corner + 1) % 3, last = (corner + 2) % 3;
                var edge1 = VertexPositionBuffer[triangle[next]] - origin;
                var edge2 = VertexPositionBuffer[triangle[last]] - origin;
                if (!TryGetWedgeExtrapolation(edge1, edge2, displacement, out float score, out float2 weights))
                    continue;
                bool isBetterFace = score < bestScore || (score == bestScore && face < bestFace);
                if (!isBetterFace) continue;

                bestFace = face;
                bestScore = score;
                bestWeights[corner] = 1f - weights.x - weights.y;
                bestWeights[next] = weights.x;
                bestWeights[last] = weights.y;
            }
            if (bestFace >= 0)
                MergeTriangleAttributes(Triangles[bestFace], wedge, bestWeights);
        }

        void ExtrapolateWedgeAttributesAlongEdge(int wedge, float3 position)
        {
            var origin = VertexPositionBuffer[wedge];
            var displacement = position - origin;
            if (!math.any(displacement != 0f)) return;

            int bestNeighbor = -1;
            float bestScore = float.NegativeInfinity;
            float bestFactor = 0f;
            foreach (int face in VertexContainingTriangles.GetValuesForKey(wedge))
            {
                var triangle = Triangles[face];
                for (int corner = 0; corner < 3; corner++)
                {
                    int neighbor = triangle[corner];
                    if (neighbor == wedge) continue;

                    var edge = VertexPositionBuffer[neighbor] - origin;
                    if (!TryGetWedgeEdgeExtrapolation(edge, displacement, out float score, out float factor))
                        continue;
                    bool isBetterEdge = score > bestScore || (score == bestScore && neighbor < bestNeighbor);
                    if (!isBetterEdge) continue;

                    bestNeighbor = neighbor;
                    bestScore = score;
                    bestFactor = factor;
                }
            }

            if (bestNeighbor >= 0)
            {
                MergeEdgeVectorAttributes(wedge, bestNeighbor, bestFactor);
                MergeBlendShapes(wedge, bestNeighbor, bestFactor);
            }
        }

        internal static bool TryGetWedgeEdgeExtrapolation(float3 edge, float3 displacement,
            out float score, out float factor)
        {
            score = default;
            factor = default;
            float lengthSquared = math.lengthsq(edge);
            if (!(lengthSquared > 0f) || !math.isfinite(lengthSquared)) return false;

            float projection = math.dot(displacement, edge);
            // Compare alignment in either direction. Keep the signed factor for extrapolation.
            score = math.abs(projection) * math.rsqrt(lengthSquared);
            factor = projection / lengthSquared;
            return math.isfinite(score) && math.isfinite(factor);
        }

        internal static bool TryGetWedgeExtrapolation(float3 edge1, float3 edge2, float3 displacement,
            out float score, out float2 weights)
        {
            score = default;
            weights = default;
            var normal = math.cross(edge1, edge2);
            float areaSquared = math.lengthsq(normal);
            float maxEdgeSquared = math.max(math.lengthsq(edge1),
                math.max(math.lengthsq(edge2), math.lengthsq(edge2 - edge1)));
            // Skip degenerate and nearly flat triangles.
            if (!(areaSquared > 1e-12f * maxEdgeSquared * maxEdgeSquared)) return false;

            // A smaller normal component means the move is more parallel to this face.
            score = math.abs(math.dot(displacement, normal)) * math.rsqrt(areaSquared);
            // These weights also work outside the triangle. Do not clamp them.
            weights = new float2(math.dot(math.cross(displacement, edge2), normal),
                math.dot(math.cross(edge1, displacement), normal)) / areaSquared;
            return math.isfinite(score) && math.all(math.isfinite(weights)) &&
                math.isfinite(1f - weights.x - weights.y);
        }

        void RefreshGeometryCandidates(int vertexA, NativeHashSet<int> touched)
        {
            using var dirty = new NativeHashSet<int>(16, Allocator.Temp);
            using var neighbors = new NativeHashSet<int>(16, Allocator.Temp);
            var queue = GeometryMergeQueue;
            dirty.Add(vertexA);
            // A changed wedge can affect the cost per vertex of any edge in its faces.
            AddGeometryFaceVertices(vertexA, dirty);
            foreach (int wedge in touched)
                AddGeometryFaceVertices(GeometryParents[wedge], dirty);

            foreach (int vertex in dirty) GeometryVersions[vertex]++;
            foreach (int vertex in dirty)
            {
                queue.GetNeighbors(vertex, neighbors);
                foreach (int neighbor in neighbors)
                {
                    if (neighbor == vertexA) continue; // Enqueue from the surviving endpoint.
                    if (vertex != vertexA && neighbor < vertex && dirty.Contains(neighbor)) continue;
                    queue.Enqueue(vertex, neighbor);
                }
            }
        }

        readonly void AddGeometryFaceVertices(int vertex, NativeHashSet<int> vertices)
        {
            foreach (int face in GeometryFaces.GetValuesForKey(vertex))
            {
                var geometry = GeometryTriangle(face);
                vertices.Add(geometry.x);
                vertices.Add(geometry.y);
                vertices.Add(geometry.z);
            }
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

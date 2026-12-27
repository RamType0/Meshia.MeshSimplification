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
        private UnsafeParallelMultiHashMap<int, int> GeometrySmartLinks;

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
            using var links = new UnsafeParallelMultiHashMap<int, int>(SmartLinks.Count * 2, Allocator.Temp);
            GeometrySmartLinks = links;
            GeometryVersions = versions;
            GeometryLocked = locked;
            GeometryFaces = faces;
            GeometryVersions.Resize(count, NativeArrayOptions.ClearMemory);
            GeometryLocked.Resize(count, NativeArrayOptions.ClearMemory);
            BuildGeometry();
            foreach (var link in SmartLinks)
            {
                int vertexA = GeometryParents[link.x], vertexB = GeometryParents[link.y];
                AddGeometrySmartLink(vertexA, vertexB);
            }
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
            GeometrySmartLinks = default;
        }

        void AddGeometrySmartLink(int vertexA, int vertexB)
        {
            if (vertexA == vertexB) return;
            foreach (int existing in GeometrySmartLinks.GetValuesForKey(vertexA))
                if (existing == vertexB) return;
            GeometrySmartLinks.Add(vertexA, vertexB);
            GeometrySmartLinks.Add(vertexB, vertexA);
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

        readonly int3 GeometryTriangle(int t)
        {
            var w = Triangles[t];
            return new int3(GeometryParents[w.x], GeometryParents[w.y], GeometryParents[w.z]);
        }

        readonly void GeometryNeighbors(int a, NativeHashSet<int> neighbors)
        {
            neighbors.Clear();
            foreach (int t in GeometryFaces.GetValuesForKey(a))
            {
                var g = GeometryTriangle(t);
                for (int i = 0; i < 3; i++)
                    if (g[i] != a) neighbors.Add(g[i]);
            }
            foreach (int linked in GeometrySmartLinks.GetValuesForKey(a)) neighbors.Add(linked);
        }

        void QueueGeometryEdge(int vertexA, int vertexB)
        {
            if (!GeometryFaces.ContainsKey(vertexA) || !GeometryFaces.ContainsKey(vertexB) ||
                (GeometryLocked[vertexA] != 0 && GeometryLocked[vertexB] != 0)) return;
            if (GeometryLocked[vertexB] != 0) (vertexA, vertexB) = (vertexB, vertexA);

            var quadric = VertexErrorQuadrics[vertexA] + VertexErrorQuadrics[vertexB];
            var position = VertexPositionBuffer[vertexA];
            float error = GeometryLocked[vertexA] != 0
                ? quadric.ComputeError(position)
                : MergeFactory.SolveQuadric(quadric, position, VertexPositionBuffer[vertexB], out position);
            float cost = math.max(0f, error) + MergeFactory.ComputeBoneWeightCost(new int2(vertexA, vertexB));
            if (Options.PreserveSurfaceCurvature) cost += GeometryCurvatureCost(vertexA, vertexB);
            if (!math.isfinite(error) || !math.all(math.isfinite(position)) || !math.isfinite(cost)) return;
            VertexMerges.Enqueue(new VertexMerge
            {
                VertexAIndex = vertexA, VertexBIndex = vertexB,
                VertexAVersion = GeometryVersions[vertexA], VertexBVersion = GeometryVersions[vertexB],
                Position = position, Cost = cost,
            });
        }

        readonly float GeometryCurvatureCost(int vertexA, int vertexB)
        {
            float maxDot = 0f;
            foreach (int triangle in GeometryFaces.GetValuesForKey(vertexA))
            {
                if (!math.any(GeometryTriangle(triangle) == vertexB)) continue;
                var normal = TriangleNormals[triangle];
                foreach (int adjacent in GeometryFaces.GetValuesForKey(vertexA))
                    maxDot = math.max(maxDot, math.dot(normal, TriangleNormals[adjacent]));
                foreach (int adjacent in GeometryFaces.GetValuesForKey(vertexB))
                    maxDot = math.max(maxDot, math.dot(normal, TriangleNormals[adjacent]));
            }
            return math.distance(VertexPositionBuffer[vertexA], VertexPositionBuffer[vertexB]) * maxDot;
        }

        // Build the directed incidence of the local fan around a geometry vertex.
        // Each neighbor must have one occurrence per direction at most.
        readonly bool ReadGeometryFan(int v, NativeHashMap<int, int> fan)
        {
            foreach (int t in GeometryFaces.GetValuesForKey(v))
            {
                var g = GeometryTriangle(t);
                if (g.x == g.y || g.y == g.z || g.z == g.x) return false;
                int i = g.x == v ? 0 : g.y == v ? 1 : 2;
                if (!AddFanEdge(fan, g[(i + 1) % 3], 1) ||
                    !AddFanEdge(fan, g[(i + 2) % 3], 2)) return false;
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
            if (GeometryVersions[a] != merge.VertexAVersion ||
                GeometryVersions[b] != merge.VertexBVersion || GeometryLocked[b] != 0) return false;
            using var fanA = new NativeHashMap<int, int>(16, Allocator.Temp);
            using var fanB = new NativeHashMap<int, int>(16, Allocator.Temp);
            if (!GeometryFaces.ContainsKey(a) || !GeometryFaces.ContainsKey(b) ||
                !ReadGeometryFan(a, fanA) || !ReadGeometryFan(b, fanB)) return false;
            bool isEdge = fanA.TryGetValue(b, out int incidence);
            int boundaryA = 0, boundaryB = 0, common = 0;
            foreach (var entry in fanA)
            {
                if (entry.Value != 3) boundaryA++;
                if (!fanB.TryGetValue(entry.Key, out int opposite)) continue;
                if (!isEdge && (entry.Value & opposite) != 0) return false;
                common++;
            }
            foreach (var entry in fanB)
                if (entry.Value != 3) boundaryB++;
            // A non-edge SmartLink may join boundary fans at compatible ends,
            // but must not join disjoint fans into a bow-tie vertex.
            if (!isEdge)
            {
                if (boundaryA != 2 || boundaryB != 2 || common < 1 || common > 2) return false;
            }
            else if (incidence == 3 ? (common != 2 || (boundaryA != 0 && boundaryB != 0)) : common != 1)
                return false;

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
                    if (math.any(h == x) && math.any(h == y)) return false;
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
                var x = VertexPositionBuffer[g[(i + 1) % 3]] - position;
                var y = VertexPositionBuffer[g[(i + 2) % 3]] - position;
                var original = TriangleNormals[t];
                if (!math.any(original != float3.zero)) continue;
                var normal = math.normalize(math.cross(x, y));
                if (!(math.dot(normal, original) >= Options.MinNormalDot)) return false;
            }
            return true;
        }

        static int WedgeAt(int3 triangle, int3 geometry, int vertex) =>
            triangle[geometry.x == vertex ? 0 : geometry.y == vertex ? 1 : 2];

        // Only weld a wedge when the removed edge faces give an unambiguous
        // one-to-one chart correspondence. A junction can keep all its wedges.
        readonly void FindWedgeMatches(int vertexA, int vertexB, NativeHashMap<int, int> sourceToTarget,
            NativeHashMap<int, int> targetToSource)
        {
            foreach (int triangle in GeometryFaces.GetValuesForKey(vertexB))
            {
                var geometry = GeometryTriangle(triangle);
                if (!math.any(geometry == vertexA)) continue;
                var wedges = Triangles[triangle];
                int target = WedgeAt(wedges, geometry, vertexA);
                int source = WedgeAt(wedges, geometry, vertexB);
                AddWedgeMatch(sourceToTarget, source, target);
                AddWedgeMatch(targetToSource, target, source);
            }
        }

        static void AddWedgeMatch(NativeHashMap<int, int> map, int from, int to)
        {
            if (map.TryGetValue(from, out int previous))
            {
                if (previous != to) map[from] = -1;
            }
            else map.Add(from, to);
        }

        readonly int GetOnlyWedge(int vertex)
        {
            int wedge = -1;
            foreach (int triangle in GeometryFaces.GetValuesForKey(vertex))
            {
                int current = WedgeAt(Triangles[triangle], GeometryTriangle(triangle), vertex);
                if (wedge >= 0 && current != wedge) return -1;
                wedge = current;
            }
            return wedge;
        }

        void ApplyGeometryMerge(VertexMerge merge)
        {
            int vertexA = merge.VertexAIndex, vertexB = merge.VertexBIndex;
            using var faces = new UnsafeList<int>(16, Allocator.Temp);
            using var touched = new NativeHashSet<int>(16, Allocator.Temp);
            using var survivors = new NativeHashSet<int>(16, Allocator.Temp);
            using var sourceToTarget = new NativeHashMap<int, int>(2, Allocator.Temp);
            using var targetToSource = new NativeHashMap<int, int>(2, Allocator.Temp);
            FindWedgeMatches(vertexA, vertexB, sourceToTarget, targetToSource);
            if (sourceToTarget.Count == 0)
            {
                // For an allowed non-edge SmartLink with no split attributes,
                // keep the ordinary vertex merge; otherwise retain the wedges.
                int source = GetOnlyWedge(vertexB), target = GetOnlyWedge(vertexA);
                if (source >= 0 && target >= 0)
                {
                    sourceToTarget.Add(source, target);
                    targetToSource.Add(target, source);
                }
            }
            foreach (int triangle in GeometryFaces.GetValuesForKey(vertexB)) faces.Add(triangle);

            var change = merge.Position != VertexPositionBuffer[vertexA];
            float lengthSquared = math.lengthsq(VertexPositionBuffer[vertexB] - VertexPositionBuffer[vertexA]);
            float lerpFactor = lengthSquared > 0f ? ComputeLerpFactor(vertexA, vertexB, merge.Position) : 0f;
            foreach (var pair in sourceToTarget)
            {
                if (pair.Value < 0 || targetToSource[pair.Value] != pair.Key) continue;
                if (GeometryLocked[vertexA] == 0 && (math.any(change) || lerpFactor != 0f))
                    MergeVertexAttributeData(pair.Value, pair.Key, merge.Position, geometryOwnsDeformation: true);
            }
            if (GeometryLocked[vertexA] == 0 && lerpFactor > 0f)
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
                if (sourceToTarget.TryGetValue(source, out int target) && target >= 0 && targetToSource[target] == source)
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
            using var links = new UnsafeList<int>(16, Allocator.Temp);
            foreach (int linked in GeometrySmartLinks.GetValuesForKey(vertexB)) links.Add(linked);
            GeometrySmartLinks.Remove(vertexB);
            foreach (int linked in links)
            {
                GeometrySmartLinks.Remove(linked, vertexB);
                AddGeometrySmartLink(vertexA, linked);
            }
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

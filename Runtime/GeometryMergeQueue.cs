using Unity.Collections;
using Unity.Mathematics;

namespace Meshia.MeshSimplification
{
    /// <summary>
    /// Builds and enqueues collapse candidates for edges between shared geometry vertices.
    /// </summary>
    /// <remarks>
    /// This type does not apply collapses. The caller validates candidates after dequeueing.
    /// </remarks>
    struct GeometryMergeQueue
    {
        // Triangles and VertexContainingTriangles use wedge indices.
        public NativeArray<int3> Triangles;
        public NativeParallelMultiHashMap<int, int> VertexContainingTriangles;

        // Maps each wedge to its shared geometry vertex.
        public NativeList<int> GeometryParents;

        public NativeList<int> GeometryVersions;
        public NativeBitArray GeometryLocked;

        // Unlike VertexContainingTriangles, this index uses shared geometry vertices as keys.
        public NativeParallelMultiHashMap<int, int> GeometryFaces;

        public NativeMinPriorityQueue<VertexMerge> VertexMerges;
        public MergeFactory Factory;

        /// <summary>Maps a triangle's wedge indices to shared geometry vertex indices.</summary>
        /// <param name="triangleIndex">Index of the triangle to map.</param>
        /// <returns>The shared geometry vertex index at each corner, in the original corner order.</returns>
        readonly int3 GetGeometryTriangle(int triangleIndex) =>
            WedgeMatcher.GetGeometryTriangle(Triangles[triangleIndex], GeometryParents.AsArray().AsReadOnlySpan());

        /// <summary>Collects the distinct shared geometry vertices adjacent to a vertex.</summary>
        /// <param name="geometryVertex">Shared geometry vertex used to find the triangles that contain it.</param>
        /// <param name="neighbors">Output set. Its previous contents are cleared.</param>
        public readonly void GetNeighbors(int geometryVertex, NativeHashSet<int> neighbors)
        {
            neighbors.Clear();
            foreach (int triangleIndex in GeometryFaces.GetValuesForKey(geometryVertex))
            {
                var geometryVertices = GetGeometryTriangle(triangleIndex);
                for (int cornerIndex = 0; cornerIndex < 3; cornerIndex++)
                {
                    int cornerGeometryVertex = geometryVertices[cornerIndex];
                    if (cornerGeometryVertex != geometryVertex) neighbors.Add(cornerGeometryVertex);
                }
            }
        }

        /// <summary>
        /// Counts wedges on the disappearing edge faces that would have no references after the collapse.
        /// </summary>
        /// <param name="survivingGeometryVertex">Shared geometry vertex that remains.</param>
        /// <param name="absorbedGeometryVertex">Shared geometry vertex that is absorbed.</param>
        /// <returns>The wedge count used to normalize the candidate's queue priority.</returns>
        internal readonly int CountRemovedVertices(int survivingGeometryVertex, int absorbedGeometryVertex)
        {
            var wedgeMatcher = new WedgeMatcher(Triangles.AsReadOnlySpan(),
                GeometryParents.AsArray().AsReadOnlySpan(), GeometryFaces.AsReadOnly());
            var wedgeReplacements = wedgeMatcher.FindWedgeReplacements(survivingGeometryVertex, absorbedGeometryVertex);
            int removedWedgeCount = 0;
            foreach (int removedTriangleIndex in GeometryFaces.GetValuesForKey(absorbedGeometryVertex))
            {
                // Only faces containing both endpoints disappear.
                if (!math.any(GetGeometryTriangle(removedTriangleIndex) == survivingGeometryVertex)) continue;
                var triangleWedges = Triangles[removedTriangleIndex];
                for (int cornerIndex = 0; cornerIndex < 3; cornerIndex++)
                {
                    int wedge = triangleWedges[cornerIndex];
                    // A triangle can list the same wedge at more than one corner.
                    bool isRepeatedCorner = (cornerIndex > 0 && wedge == triangleWedges.x) ||
                        (cornerIndex > 1 && wedge == triangleWedges.y);
                    if (isRepeatedCorner) continue;
                    if (!LosesAllExistingFacesOnFirstRemovedFace(
                        wedge, removedTriangleIndex, survivingGeometryVertex, absorbedGeometryVertex, wedgeReplacements)) continue;

                    // A replacement wedge can stay alive through faces transferred from the replaced wedge.
                    bool gainsSurvivingFaces = false;
                    for (int replacementIndex = 0; replacementIndex < wedgeReplacements.Count; replacementIndex++)
                    {
                        var replacementPair = wedgeReplacements[replacementIndex];
                        if (replacementPair.y != wedge) continue;
                        gainsSurvivingFaces = HasSurvivingFace(replacementPair.x, survivingGeometryVertex);
                        break;
                    }
                    if (!gainsSurvivingFaces) removedWedgeCount++;
                }
            }
            return removedWedgeCount;
        }

        /// <summary>
        /// Checks whether a wedge loses all of its current face references and this is its
        /// lowest-index disappearing face. This gives each counted wedge exactly one face.
        /// </summary>
        /// <param name="wedge">Wedge whose current face references are checked.</param>
        /// <param name="removedTriangleIndex">Index of the disappearing triangle being counted.</param>
        /// <param name="survivingGeometryVertex">Shared geometry vertex that remains.</param>
        /// <param name="absorbedGeometryVertex">Shared geometry vertex that is absorbed.</param>
        /// <param name="wedgeReplacements">One-to-one wedge replacements for this collapse.</param>
        /// <returns>Whether this triangle can count the loss of the wedge's current references.</returns>
        readonly bool LosesAllExistingFacesOnFirstRemovedFace(int wedge, int removedTriangleIndex,
            int survivingGeometryVertex, int absorbedGeometryVertex, WedgeMatches wedgeReplacements)
        {
            bool isReplaced = wedgeReplacements.TryGetReplacement(wedge, out _);
            foreach (int wedgeContainingTriangleIndex in VertexContainingTriangles.GetValuesForKey(wedge))
            {
                var wedgeContainingTriangleGeometryVertices = GetGeometryTriangle(wedgeContainingTriangleIndex);
                bool wedgeContainingTriangleIsRemoved = math.any(wedgeContainingTriangleGeometryVertices == survivingGeometryVertex) &&
                    math.any(wedgeContainingTriangleGeometryVertices == absorbedGeometryVertex);

                // A removed face counts only at the lowest index.
                // A surviving face keeps this wedge unless the face switches to its replacement.
                if (wedgeContainingTriangleIsRemoved ? wedgeContainingTriangleIndex < removedTriangleIndex : !isReplaced)
                    return false;
            }
            return true;
        }

        /// <summary>Checks whether a replaced wedge can transfer a surviving face to its replacement.</summary>
        /// <param name="replacedWedge">Wedge on the absorbed endpoint.</param>
        /// <param name="survivingGeometryVertex">Shared geometry vertex that remains.</param>
        /// <returns>Whether any face of the replaced wedge survives the collapse.</returns>
        readonly bool HasSurvivingFace(int replacedWedge, int survivingGeometryVertex)
        {
            foreach (int wedgeContainingTriangleIndex in VertexContainingTriangles.GetValuesForKey(replacedWedge))
            {
                // The replaced wedge is already on the absorbed endpoint.
                // Its face disappears only if it also contains the surviving endpoint.
                if (!math.any(GetGeometryTriangle(wedgeContainingTriangleIndex) == survivingGeometryVertex)) return true;
            }
            return false;
        }

        /// <summary>
        /// Computes and enqueues a collapse candidate, skipping missing endpoints,
        /// pairs with two locked endpoints, and candidates with non-finite data.
        /// </summary>
        /// <param name="firstGeometryVertex">Shared geometry vertex that survives unless only the second is locked.</param>
        /// <param name="secondGeometryVertex">Other shared geometry vertex on the edge.</param>
        public void Enqueue(int firstGeometryVertex, int secondGeometryVertex)
        {
            bool cannotCollapseEdge = !GeometryFaces.ContainsKey(firstGeometryVertex) ||
                !GeometryFaces.ContainsKey(secondGeometryVertex) ||
                (GeometryLocked.IsSet(firstGeometryVertex) && GeometryLocked.IsSet(secondGeometryVertex));
            if (cannotCollapseEdge) return;

            // If one endpoint is locked, keep it and leave its position unchanged.
            int survivingGeometryVertex = firstGeometryVertex;
            int absorbedGeometryVertex = secondGeometryVertex;
            if (GeometryLocked.IsSet(absorbedGeometryVertex))
                (survivingGeometryVertex, absorbedGeometryVertex) = (absorbedGeometryVertex, survivingGeometryVertex);

            var combinedQuadric = Factory.VertexErrorQuadrics[survivingGeometryVertex] +
                Factory.VertexErrorQuadrics[absorbedGeometryVertex];
            var collapsePosition = Factory.VertexPositionBuffer[survivingGeometryVertex];
            float quadricError = GeometryLocked.IsSet(survivingGeometryVertex)
                ? combinedQuadric.ComputeError(collapsePosition)
                : combinedQuadric.SolveOptimalPosition(
                    collapsePosition, Factory.VertexPositionBuffer[absorbedGeometryVertex], out collapsePosition);
            float collapseCost = math.max(0f, quadricError) +
                Factory.ComputeBoneWeightCost(new int2(survivingGeometryVertex, absorbedGeometryVertex));
            bool hasNonFiniteMergeData = !math.isfinite(quadricError) ||
                !math.all(math.isfinite(collapsePosition)) || !math.isfinite(collapseCost);
            if (hasNonFiniteMergeData) return;

            // Keep the raw cost for the error budget. VertexMerge uses the wedge count for priority.
            // The endpoint versions let the caller reject stale candidates after dequeueing.
            VertexMerges.Enqueue(new VertexMerge
            {
                VertexAIndex = survivingGeometryVertex,
                VertexBIndex = absorbedGeometryVertex,
                VertexAVersion = GeometryVersions[survivingGeometryVertex],
                VertexBVersion = GeometryVersions[absorbedGeometryVertex],
                Position = collapsePosition,
                Cost = collapseCost,
                RemovedVertexCount = CountRemovedVertices(survivingGeometryVertex, absorbedGeometryVertex),
            });
        }
    }
}

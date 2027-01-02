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
                    if (cornerGeometryVertex != geometryVertex)
                    {
                        neighbors.Add(cornerGeometryVertex);
                    }
                }
            }
        }

        /// <summary>
        /// Counts wedges on the disappearing edge faces that would have no references after the collapse.
        /// </summary>
        /// <param name="survivingGeometryVertex">Shared geometry vertex that remains.</param>
        /// <param name="absorbedGeometryVertex">Shared geometry vertex that is absorbed.</param>
        /// <returns>The wedge count used to normalize the candidate's queue priority.</returns>

        /// <summary>Counts lost wedges using the collected edge faces, with the original path for unusual edges.</summary>
        internal readonly int CountRemovedVertices(int survivingGeometryVertex, int absorbedGeometryVertex)
        {
            if (!TryCollectDisappearingEdgeData(survivingGeometryVertex, absorbedGeometryVertex,
                out var disappearingTriangleIndices, out var wedgesOnDisappearingTriangles,
                out var wedgeReplacements))
            {
                return CountBaseline(survivingGeometryVertex, absorbedGeometryVertex);
            }

            if (disappearingTriangleIndices.Length == 0)
            {
                return 0;
            }

            int firstDisappearingTriangleIndex = disappearingTriangleIndices[0];
            int secondDisappearingTriangleIndex = disappearingTriangleIndices.Length == 2 ? disappearingTriangleIndices[1] : -1;
            var wedgeMatches = new WedgeMatches(wedgeReplacements);
            int removedWedgeCount = 0;
            for (int wedgeListIndex = 0; wedgeListIndex < wedgesOnDisappearingTriangles.Length; wedgeListIndex++)
            {
                int wedgeIndex = wedgesOnDisappearingTriangles[wedgeListIndex];
                FindWedgeReplacementRoles(wedgeIndex, in wedgeMatches, out bool isReplacedWedge, out int incomingReplacedWedgeIndex);
                if (!WedgeKeepsFaceReference(wedgeIndex, isReplacedWedge, incomingReplacedWedgeIndex,
                    firstDisappearingTriangleIndex, secondDisappearingTriangleIndex))
                {
                    removedWedgeCount++;
                }
            }
            return removedWedgeCount;
        }

        /// <summary>Collects disappearing face indices, unique wedges, and accepted wedge replacements.</summary>
        /// <param name="survivingGeometryVertex">Shared geometry vertex that remains.</param>
        /// <param name="absorbedGeometryVertex">Shared geometry vertex that is absorbed.</param>
        /// <param name="disappearingTriangleIndices">Indices of the faces that disappear.</param>
        /// <param name="wedgesOnDisappearingTriangles">Unique wedges referenced by those faces.</param>
        /// <param name="wedgeReplacements">Accepted pairs from absorbed wedges to surviving wedges.</param>
        /// <returns>False if more than two faces disappear or a disappearing face repeats a geometry vertex. Ignore the outputs on failure.</returns>
        readonly bool TryCollectDisappearingEdgeData(int survivingGeometryVertex, int absorbedGeometryVertex,
            out FixedList32Bytes<int> disappearingTriangleIndices, out FixedList32Bytes<int> wedgesOnDisappearingTriangles,
            out FixedList32Bytes<int2> wedgeReplacements)
        {
            var geometryVertexByWedge = GeometryParents.AsArray().AsReadOnlySpan();
            disappearingTriangleIndices = default;
            wedgesOnDisappearingTriangles = default;
            wedgeReplacements = default;
            foreach (int absorbedVertexTriangleIndex in GeometryFaces.GetValuesForKey(absorbedGeometryVertex))
            {
                var triangleWedgeIndices = Triangles[absorbedVertexTriangleIndex];
                var triangleGeometryVertices = WedgeMatcher.GetGeometryTriangle(triangleWedgeIndices, geometryVertexByWedge);
                if (math.all(triangleGeometryVertices != survivingGeometryVertex))
                {
                    continue;
                }
                if (disappearingTriangleIndices.Length == 2 || MeshDataHelpers.HasRepeatedTriangleVertex(triangleGeometryVertices))
                {
                    return false;
                }
                disappearingTriangleIndices.Add(absorbedVertexTriangleIndex);
                var candidateReplacementPair = new int2(triangleWedgeIndices[triangleGeometryVertices.IndexOf(absorbedGeometryVertex)],
                    triangleWedgeIndices[triangleGeometryVertices.IndexOf(survivingGeometryVertex)]);
                if (disappearingTriangleIndices.Length == 1)
                {
                    wedgeReplacements.Add(candidateReplacementPair);
                }
                else
                {
                    var replacementEndpointDifferences = wedgeReplacements[0] != candidateReplacementPair;
                    if (math.all(replacementEndpointDifferences))
                    {
                        wedgeReplacements.Add(candidateReplacementPair);
                    }
                    else if (math.any(replacementEndpointDifferences))
                    {
                        wedgeReplacements.Clear();
                    }
                }

                for (int cornerIndex = 0; cornerIndex < 3; cornerIndex++)
                {
                    int wedgeIndex = triangleWedgeIndices[cornerIndex];
                    bool isWedgeAlreadyCollected = false;
                    for (int collectedWedgeIndex = 0; collectedWedgeIndex < wedgesOnDisappearingTriangles.Length; collectedWedgeIndex++)
                    {
                        isWedgeAlreadyCollected |= wedgesOnDisappearingTriangles[collectedWedgeIndex] == wedgeIndex;
                    }

                    if (!isWedgeAlreadyCollected)
                    {
                        wedgesOnDisappearingTriangles.Add(wedgeIndex);
                    }
                }
            }
            return true;
        }

        /// <summary>Finds whether the wedge is replaced and which replaced wedge, if any, transfers faces to it.</summary>
        static void FindWedgeReplacementRoles(int wedgeIndex, in WedgeMatches wedgeReplacements,
            out bool isReplacedWedge, out int incomingReplacedWedgeIndex)
        {
            isReplacedWedge = false;
            incomingReplacedWedgeIndex = -1;
            for (int replacementIndex = 0; replacementIndex < wedgeReplacements.Count; replacementIndex++)
            {
                var replacementPair = wedgeReplacements[replacementIndex];
                isReplacedWedge |= replacementPair.x == wedgeIndex;
                if (replacementPair.y == wedgeIndex)
                {
                    incomingReplacedWedgeIndex = replacementPair.x;
                }
            }
        }

        /// <summary>Checks whether a face will still reference this wedge after the collapse.</summary>
        readonly bool WedgeKeepsFaceReference(int wedgeIndex, bool isReplacedWedge, int incomingReplacedWedgeIndex,
            int firstDisappearingTriangleIndex, int secondDisappearingTriangleIndex)
        {
            // A replaced wedge gives up all of its references to its replacement.
            if (isReplacedWedge)
            {
                return false;
            }

            bool keepsExistingFace = HasFaceOutsideEdge(
                wedgeIndex, firstDisappearingTriangleIndex, secondDisappearingTriangleIndex);
            if (keepsExistingFace)
            {
                return true;
            }

            // A wedge with no remaining faces of its own can inherit one from the replaced wedge.
            return incomingReplacedWedgeIndex >= 0 && HasFaceOutsideEdge(
                incomingReplacedWedgeIndex, firstDisappearingTriangleIndex, secondDisappearingTriangleIndex);
        }

        /// <summary>Checks whether the wedge has a face outside the disappearing edge faces.</summary>
        readonly bool HasFaceOutsideEdge(int wedge, int firstFace, int secondFace)
        {
            foreach (int triangleIndex in VertexContainingTriangles.GetValuesForKey(wedge))
            {
                if (triangleIndex != firstFace && triangleIndex != secondFace)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Counts wedges that lose every face reference without assuming at most two disappearing triangles.</summary>
        readonly int CountBaseline(int survivingGeometryVertex, int absorbedGeometryVertex)
        {
            var wedgeMatcher = new WedgeMatcher(Triangles.AsReadOnlySpan(),
                GeometryParents.AsArray().AsReadOnlySpan(), GeometryFaces.AsReadOnly());
            var wedgeReplacements = wedgeMatcher.FindWedgeReplacements(survivingGeometryVertex, absorbedGeometryVertex);
            int removedWedgeCount = 0;
            foreach (int disappearingTriangleIndex in GeometryFaces.GetValuesForKey(absorbedGeometryVertex))
            {
                // Only triangles containing both endpoints disappear.
                if (math.all(GetGeometryTriangle(disappearingTriangleIndex) != survivingGeometryVertex))
                {
                    continue;
                }

                var triangleWedgeIndices = Triangles[disappearingTriangleIndex];
                for (int cornerIndex = 0; cornerIndex < 3; cornerIndex++)
                {
                    int wedgeIndex = triangleWedgeIndices[cornerIndex];
                    FindWedgeReplacementRoles(wedgeIndex, in wedgeReplacements,
                        out bool isReplacedWedge, out int incomingReplacedWedgeIndex);
                    if (!CanCountWedgeOnDisappearingTriangle(wedgeIndex, disappearingTriangleIndex, isReplacedWedge,
                        survivingGeometryVertex, absorbedGeometryVertex))
                    {
                        continue;
                    }

                    // A wedge can stay referenced by inheriting a surviving face from its replacement source.
                    bool inheritsSurvivingFace = incomingReplacedWedgeIndex >= 0 &&
                        ReplacedWedgeHasSurvivingFace(incomingReplacedWedgeIndex, survivingGeometryVertex);
                    if (!inheritsSurvivingFace)
                    {
                        removedWedgeCount++;
                    }
                }
            }
            return removedWedgeCount;
        }

        /// <summary>
        /// Checks that the wedge keeps none of its current face references and that this is its
        /// lowest-index disappearing triangle, so it is not counted on multiple triangles.
        /// </summary>
        readonly bool CanCountWedgeOnDisappearingTriangle(int wedgeIndex, int disappearingTriangleIndex,
            bool isReplacedWedge, int survivingGeometryVertex, int absorbedGeometryVertex)
        {
            foreach (int containingTriangleIndex in VertexContainingTriangles.GetValuesForKey(wedgeIndex))
            {
                var triangleGeometryVertices = GetGeometryTriangle(containingTriangleIndex);
                bool triangleDisappears = math.any(triangleGeometryVertices == survivingGeometryVertex) &&
                    math.any(triangleGeometryVertices == absorbedGeometryVertex);

                if (triangleDisappears)
                {
                    if (containingTriangleIndex < disappearingTriangleIndex)
                    {
                        return false;
                    }
                }
                else if (!isReplacedWedge)
                {
                    // A surviving triangle keeps this wedge unless it switches to a replacement.
                    return false;
                }
            }
            return true;
        }

        /// <summary>Checks whether a replaced wedge can transfer a surviving face to its replacement.</summary>
        readonly bool ReplacedWedgeHasSurvivingFace(int replacedWedgeIndex, int survivingGeometryVertex)
        {
            foreach (int containingTriangleIndex in VertexContainingTriangles.GetValuesForKey(replacedWedgeIndex))
            {
                // The replaced wedge is already on the absorbed endpoint.
                // Its triangle disappears only if it also contains the surviving endpoint.
                if (math.all(GetGeometryTriangle(containingTriangleIndex) != survivingGeometryVertex))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>Adds the reduced attribute cost once per output wedge at either collapse endpoint.</summary>
        internal readonly ErrorQuadric AddSurvivingAppearanceError(ErrorQuadric quadric,
            int survivingGeometryVertex, int absorbedGeometryVertex, NativeHashSet<int> seenOutputWedges)
        {
            seenOutputWedges.Clear();
            var pairs = new WedgeMatcher(Triangles.AsReadOnlySpan(), GeometryParents.AsArray().AsReadOnlySpan(),
                GeometryFaces.AsReadOnly()).FindWedgeReplacements(survivingGeometryVertex, absorbedGeometryVertex);
            quadric = AddEndpointAppearanceError(quadric, survivingGeometryVertex, absorbedGeometryVertex, in pairs, seenOutputWedges);
            return AddEndpointAppearanceError(quadric, absorbedGeometryVertex, survivingGeometryVertex, in pairs, seenOutputWedges);
        }

        /// <summary>Maps surviving face corners to output wedges without changing the mesh.</summary>
        readonly ErrorQuadric AddEndpointAppearanceError(ErrorQuadric quadric, int endpoint, int otherEndpoint,
            in WedgeMatches pairs, NativeHashSet<int> seenOutputWedges)
        {
            foreach (int face in GeometryFaces.GetValuesForKey(endpoint))
            {
                var geometry = GetGeometryTriangle(face);
                if (math.any(geometry == otherEndpoint))
                {
                    continue;
                }

                int wedge = Triangles[face][geometry.IndexOf(endpoint)];
                int outputWedge = pairs.TryGetReplacement(wedge, out int replacement) ? replacement : wedge;
                if (!seenOutputWedges.Add(outputWedge))
                {
                    continue;
                }

                FindWedgeReplacementRoles(outputWedge, in pairs, out _, out int incomingWedge);
                quadric = Factory.AddAppearanceError(quadric, outputWedge, incomingWedge);
            }
            return quadric;
        }

        /// <summary>
        /// Computes and enqueues a collapse candidate for endpoints found by <see cref="GetNeighbors"/>.
        /// Skips pairs with two locked endpoints and candidates with non-finite data.
        /// </summary>
        /// <param name="firstGeometryVertex">Shared geometry vertex that survives unless only the second is locked.</param>
        /// <param name="secondGeometryVertex">Other shared geometry vertex on the edge.</param>
        /// <param name="appearanceScratch">Reusable set, cleared when attribute costs are enabled.</param>
        public void Enqueue(int firstGeometryVertex, int secondGeometryVertex, NativeHashSet<int> appearanceScratch)
        {
            if (GeometryLocked.IsSet(firstGeometryVertex) && GeometryLocked.IsSet(secondGeometryVertex))
            {
                return;
            }

            // If one endpoint is locked, keep it and leave its position unchanged.
            int survivingGeometryVertex = firstGeometryVertex;
            int absorbedGeometryVertex = secondGeometryVertex;
            if (GeometryLocked.IsSet(absorbedGeometryVertex))
            {
                (survivingGeometryVertex, absorbedGeometryVertex) = (absorbedGeometryVertex, survivingGeometryVertex);
            }

            var combinedQuadric = Factory.VertexErrorQuadrics[survivingGeometryVertex] +
                Factory.VertexErrorQuadrics[absorbedGeometryVertex];
            if (Factory.AppearanceComponentCount != 0)
            {
                combinedQuadric = AddSurvivingAppearanceError(combinedQuadric,
                    survivingGeometryVertex, absorbedGeometryVertex, appearanceScratch);
            }
            var collapsePosition = Factory.VertexPositionBuffer[survivingGeometryVertex];
            float quadricError = GeometryLocked.IsSet(survivingGeometryVertex)
                ? combinedQuadric.ComputeError(collapsePosition)
                : combinedQuadric.SolveOptimalPosition(
                    collapsePosition, Factory.VertexPositionBuffer[absorbedGeometryVertex], out collapsePosition);
            float collapseCost = math.max(0f, quadricError) +
                Factory.ComputeBoneWeightCost(new int2(survivingGeometryVertex, absorbedGeometryVertex));
            bool hasFiniteMergeData = math.isfinite(quadricError) &&
                math.all(math.isfinite(collapsePosition)) && math.isfinite(collapseCost);
            if (!hasFiniteMergeData)
            {
                return;
            }

            // Keep the raw cost for the error budget. VertexMerge uses the wedge count for priority.
            // The endpoint versions let the caller reject stale candidates after dequeueing.
            var merge = new VertexMerge
            {
                VertexA = new VersionedVertex(survivingGeometryVertex, GeometryVersions[survivingGeometryVertex]),
                VertexB = new VersionedVertex(absorbedGeometryVertex, GeometryVersions[absorbedGeometryVertex]),
                Position = collapsePosition,
            };
            merge.SetCost(collapseCost, CountRemovedVertices(survivingGeometryVertex, absorbedGeometryVertex));
            VertexMerges.Enqueue(merge);
        }
    }
}

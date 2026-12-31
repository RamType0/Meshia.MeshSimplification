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

        /// <summary>Whether geometry state has been initialized for this load.</summary>
        readonly bool HasGeometryState => GeometryVersions.Length != 0;

        /// <summary>
        /// Maps the three wedge indices of a face to shared geometry vertex indices.
        /// </summary>
        readonly int3 GeometryTriangle(int triangleIndex) =>
            WedgeMatcher.GetGeometryTriangle(Triangles[triangleIndex], GeometryParents.AsArray().AsReadOnlySpan());

        /// <summary>Creates a queue view over the current simplification state.</summary>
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

        /// <summary>Edge directions relative to the shared vertex being checked.</summary>
        [System.Flags]
        enum GeometryEdgeDirections
        {
            None = 0,
            FromCenter = 1,
            ToCenter = 2,
            Both = FromCenter | ToCenter,
        }

        /// <summary>
        /// Collects edge directions from triangles containing a shared vertex.
        /// Returns false if a triangle has repeated geometry vertices or an edge repeats a direction.
        /// </summary>
        readonly bool TryCollectGeometryVertexEdgeDirections(int geometryVertex, NativeHashMap<int, GeometryEdgeDirections> edgeDirectionsByNeighbor, NativeHashSet<int3> seenWedgeTriangles)
        {
            seenWedgeTriangles.Clear();
            foreach (int triangleIndex in GeometryFaces.GetValuesForKey(geometryVertex))
            {
                var wedgeTriangle = Triangles[triangleIndex];
                // Rotate the corners to detect duplicates without reversing winding.
                var orientedFaceKey = wedgeTriangle.x <= wedgeTriangle.y &&
                    wedgeTriangle.x <= wedgeTriangle.z ? wedgeTriangle
                    : wedgeTriangle.y <= wedgeTriangle.z ? wedgeTriangle.yzx : wedgeTriangle.zxy;
                if (!seenWedgeTriangles.Add(orientedFaceKey))
                {
                    continue;
                }
                var geometryTriangle = GeometryTriangle(triangleIndex);
                bool hasRepeatedVertex = geometryTriangle.x == geometryTriangle.y ||
                    geometryTriangle.y == geometryTriangle.z || geometryTriangle.z == geometryTriangle.x;
                if (hasRepeatedVertex)
                {
                    return false;
                }
                int centerCornerIndex = MeshDataHelpers.GetTriangleCornerIndex(geometryTriangle, geometryVertex);
                bool hasRepeatedEdgeDirection = !TryRecordGeometryEdgeDirection(
                    edgeDirectionsByNeighbor, geometryTriangle[(centerCornerIndex + 1) % 3], GeometryEdgeDirections.FromCenter) ||
                    !TryRecordGeometryEdgeDirection(
                        edgeDirectionsByNeighbor, geometryTriangle[(centerCornerIndex + 2) % 3], GeometryEdgeDirections.ToCenter);
                if (hasRepeatedEdgeDirection)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Records an edge direction relative to the shared vertex.
        /// Returns false if the direction is already recorded for that neighbor.
        /// </summary>
        static bool TryRecordGeometryEdgeDirection(
            NativeHashMap<int, GeometryEdgeDirections> edgeDirectionsByNeighbor,
            int neighborGeometryVertex,
            GeometryEdgeDirections direction)
        {
            edgeDirectionsByNeighbor.TryGetValue(neighborGeometryVertex, out GeometryEdgeDirections recordedDirections);
            if ((recordedDirections & direction) != GeometryEdgeDirections.None)
            {
                return false;
            }
            edgeDirectionsByNeighbor[neighborGeometryVertex] = recordedDirections | direction;
            return true;
        }

        /// <summary>Checks both endpoint versions in the shared geometry vertex space.</summary>
        private readonly bool HasValidGeometryVersion(VertexMerge merge)
        {
            return merge.IsCurrent(GeometryVersions[merge.VertexA.Index], GeometryVersions[merge.VertexB.Index]);
        }

        /// <summary>
        /// Checks candidate freshness, the topology of the collapsed edge, and the normals of faces
        /// that will survive.
        /// </summary>
        readonly bool IsValidGeometryMerge(VertexMerge merge, in GeometryTopologyScratch topology)
        {
            int survivingGeometryVertex = merge.VertexA.Index, absorbedGeometryVertex = merge.VertexB.Index;
            bool mergeIsStaleOrAbsorbedVertexIsLocked = !HasValidGeometryVersion(merge) ||
                GeometryLocked.IsSet(absorbedGeometryVertex);
            if (mergeIsStaleOrAbsorbedVertexIsLocked)
            {
                return false;
            }
            return IsGeometryMergeTopologyValid(survivingGeometryVertex, absorbedGeometryVertex, topology) &&
                   GeometryNormalsValid(survivingGeometryVertex, absorbedGeometryVertex, merge.Position) &&
                   GeometryNormalsValid(absorbedGeometryVertex, survivingGeometryVertex, merge.Position);
        }

        /// <summary>Holds temporary collections reused across topology checks in one simplification run.</summary>
        struct GeometryTopologyScratch : System.IDisposable
        {
            internal NativeHashMap<int, GeometryEdgeDirections> SurvivingDirections;
            internal NativeHashMap<int, GeometryEdgeDirections> AbsorbedDirections;
            internal NativeHashSet<int3> SeenWedgeTriangles;

            /// <summary>Allocates temporary collections only when shared geometry is active.</summary>
            internal GeometryTopologyScratch(bool enabled)
            {
                SurvivingDirections = enabled ? new NativeHashMap<int, GeometryEdgeDirections>(16, Allocator.Temp) : default;
                AbsorbedDirections = enabled ? new NativeHashMap<int, GeometryEdgeDirections>(16, Allocator.Temp) : default;
                SeenWedgeTriangles = enabled ? new NativeHashSet<int3>(16, Allocator.Temp) : default;
            }

            /// <summary>Disposes the topology scratch collections if they were allocated.</summary>
            public void Dispose()
            {
                if (!SurvivingDirections.IsCreated)
                {
                    return;
                }
                SurvivingDirections.Dispose();
                AbsorbedDirections.Dispose();
                SeenWedgeTriangles.Dispose();
            }
        }

        /// <summary>Checks that the edge collapse preserves the local mesh connectivity.</summary>
        readonly bool IsGeometryMergeTopologyValid(int survivingGeometryVertex, int absorbedGeometryVertex, in GeometryTopologyScratch topology)
        {
            var survivingVertexEdgeDirections = topology.SurvivingDirections;
            var absorbedVertexEdgeDirections = topology.AbsorbedDirections;
            survivingVertexEdgeDirections.Clear();
            absorbedVertexEdgeDirections.Clear();
            bool hasInvalidEndpointEdgeDirections = !GeometryFaces.ContainsKey(survivingGeometryVertex) ||
                !GeometryFaces.ContainsKey(absorbedGeometryVertex) ||
                !TryCollectGeometryVertexEdgeDirections(survivingGeometryVertex, survivingVertexEdgeDirections, topology.SeenWedgeTriangles) ||
                    !TryCollectGeometryVertexEdgeDirections(absorbedGeometryVertex, absorbedVertexEdgeDirections, topology.SeenWedgeTriangles);
            if (hasInvalidEndpointEdgeDirections)
            {
                return false;
            }
            if (!survivingVertexEdgeDirections.TryGetValue(absorbedGeometryVertex, out GeometryEdgeDirections collapseEdgeDirections))
            {
                return false;
            }
            int survivingBoundaryEdgeCount = 0, absorbedBoundaryEdgeCount = 0, sharedNeighborCount = 0;
            foreach (var entry in survivingVertexEdgeDirections)
            {
                // An interior edge has both direction bits set.
                if (entry.Value != GeometryEdgeDirections.Both)
                {
                    survivingBoundaryEdgeCount++;
                }
                if (absorbedVertexEdgeDirections.ContainsKey(entry.Key))
                {
                    sharedNeighborCount++;
                }
            }
            foreach (var entry in absorbedVertexEdgeDirections)
                if (entry.Value != GeometryEdgeDirections.Both)
                {
                    absorbedBoundaryEdgeCount++;
                }
            bool isInteriorEdge = collapseEdgeDirections == GeometryEdgeDirections.Both;
            bool joinsBoundaryVerticesAcrossInterior = isInteriorEdge &&
                survivingBoundaryEdgeCount != 0 && absorbedBoundaryEdgeCount != 0;
            bool hasUnexpectedSharedNeighborCount = sharedNeighborCount != (isInteriorEdge ? 2 : 1);
            if (joinsBoundaryVerticesAcrossInterior || hasUnexpectedSharedNeighborCount)
            {
                return false;
            }

            return !HasSharedGeometryLinkEdge(
                survivingGeometryVertex, absorbedGeometryVertex, survivingVertexEdgeDirections);
        }

        /// <summary>Checks whether the endpoints share an edge opposite them in their triangles.</summary>
        readonly bool HasSharedGeometryLinkEdge(int survivingGeometryVertex, int absorbedGeometryVertex,
            NativeHashMap<int, GeometryEdgeDirections> survivingVertexEdgeDirections)
        {
            // The full link condition also excludes a shared *edge* of the links
            // (e.g. collapsing an edge of a tetrahedron).
            foreach (int absorbedTriangleIndex in GeometryFaces.GetValuesForKey(absorbedGeometryVertex))
            {
                var absorbedGeometryTriangle = GeometryTriangle(absorbedTriangleIndex);
                if (math.any(absorbedGeometryTriangle == survivingGeometryVertex))
                {
                    continue;
                }
                int absorbedCornerIndex = MeshDataHelpers.GetTriangleCornerIndex(absorbedGeometryTriangle, absorbedGeometryVertex);
                int firstLinkVertex = absorbedGeometryTriangle[(absorbedCornerIndex + 1) % 3], secondLinkVertex = absorbedGeometryTriangle[(absorbedCornerIndex + 2) % 3];
                if (!survivingVertexEdgeDirections.ContainsKey(firstLinkVertex) ||
                    !survivingVertexEdgeDirections.ContainsKey(secondLinkVertex))
                {
                    continue;
                }
                foreach (int survivingTriangleIndex in GeometryFaces.GetValuesForKey(survivingGeometryVertex))
                {
                    var survivingGeometryTriangle = GeometryTriangle(survivingTriangleIndex);
                    bool sharesLinkEdge = math.any(survivingGeometryTriangle == firstLinkVertex) &&
                        math.any(survivingGeometryTriangle == secondLinkVertex);
                    if (sharesLinkEdge)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Checks the face normals after moving one endpoint. Faces containing both endpoints are
        /// skipped because they will be removed.
        /// </summary>
        readonly bool GeometryNormalsValid(int movingGeometryVertex, int otherGeometryVertex, float3 collapsePosition)
        {
            foreach (int triangleIndex in GeometryFaces.GetValuesForKey(movingGeometryVertex))
            {
                var geometryTriangle = GeometryTriangle(triangleIndex);
                if (math.any(geometryTriangle == otherGeometryVertex))
                {
                    continue;
                }
                int movingCornerIndex = MeshDataHelpers.GetTriangleCornerIndex(geometryTriangle, movingGeometryVertex);
                if (!IsTriangleNormalValid(triangleIndex, collapsePosition,
                    VertexPositionBuffer[geometryTriangle[(movingCornerIndex + 1) % 3]], VertexPositionBuffer[geometryTriangle[(movingCornerIndex + 2) % 3]]))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Applies an accepted collapse. Transfers face references, updates wedge attributes and
        /// shared deformation, and refreshes affected candidates.
        /// </summary>
        void ApplyGeometryMerge(VertexMerge merge)
        {
            int survivingGeometryVertex = merge.VertexA.Index, absorbedGeometryVertex = merge.VertexB.Index;
            using var absorbedFaceIndices = new UnsafeList<int>(16, Allocator.Temp);
            using var wedgesWithRemovedReferences = new NativeHashSet<int>(16, Allocator.Temp);
            using var survivingWedges = new NativeHashSet<int>(16, Allocator.Temp);
            var wedgeReplacements = new WedgeMatcher(Triangles.AsReadOnlySpan(), GeometryParents.AsArray().AsReadOnlySpan(), GeometryFaces.AsReadOnly())
                .FindWedgeReplacements(survivingGeometryVertex: survivingGeometryVertex, absorbedGeometryVertex: absorbedGeometryVertex);
            // Copy the face indices before changing the reverse lookup.
            foreach (int triangleIndex in GeometryFaces.GetValuesForKey(absorbedGeometryVertex))
                absorbedFaceIndices.Add(triangleIndex);

            InterpolateGeometryMergeAttributes(survivingGeometryVertex, absorbedGeometryVertex, merge.Position, wedgeReplacements);
            UpdateGeometryMergeFaces(survivingGeometryVertex, absorbedGeometryVertex, absorbedFaceIndices,
                wedgeReplacements, wedgesWithRemovedReferences);
            CollectSurvivingGeometryWedges(survivingGeometryVertex, absorbedGeometryVertex, survivingWedges);

            // Use the updated face references, but keep the old positions until all extrapolation is done.
            ExtrapolateSurvivingGeometryWedges(survivingWedges, wedgeReplacements, merge.Position);
            UpdateSurvivingGeometryWedges(survivingGeometryVertex, survivingWedges, merge.Position);
            foreach (int wedge in wedgesWithRemovedReferences)
                if (!VertexContainingTriangles.ContainsKey(wedge))
                {
                    DiscardVertex(wedge);
                }

            UpdateMergedGeometryState(survivingGeometryVertex, absorbedGeometryVertex, merge.Position);
            RefreshGeometryCandidates(survivingGeometryVertex, wedgesWithRemovedReferences);
        }

        /// <summary>Interpolates matched wedge attributes and shared bone weights before changing faces.</summary>
        void InterpolateGeometryMergeAttributes(int survivingGeometryVertex, int absorbedGeometryVertex,
            float3 collapsePosition, WedgeMatches wedgeReplacements)
        {
            // Interpolate matched wedges while the original faces are still available.
            var survivingPositionChanged = collapsePosition != VertexPositionBuffer[survivingGeometryVertex];
            float edgeLengthSquared = math.lengthsq(VertexPositionBuffer[absorbedGeometryVertex] - VertexPositionBuffer[survivingGeometryVertex]);
            float edgeLerpFactor = edgeLengthSquared > 0f ? ComputeLerpFactor(survivingGeometryVertex, absorbedGeometryVertex, collapsePosition) : 0f;
            bool canUpdateSurvivingAttributes = !GeometryLocked.IsSet(survivingGeometryVertex);
            bool collapseChangesAttributes = math.any(survivingPositionChanged) || edgeLerpFactor != 0f;
            bool needsWedgeInterpolation = canUpdateSurvivingAttributes && collapseChangesAttributes;
            if (needsWedgeInterpolation)
            {
                for (int cornerIndex = 0; cornerIndex < wedgeReplacements.Count; cornerIndex++)
                {
                    var replacementPair = wedgeReplacements[cornerIndex];
                    MergeVertexAttributeData(replacementPair.y, replacementPair.x, collapsePosition, geometryOwnsDeformation: true);
                }
            }
            // Update bone weights once at the shared vertex, then copy them to its wedges.
            bool needsBoneWeightInterpolation = canUpdateSurvivingAttributes && edgeLerpFactor > 0f;
            if (needsBoneWeightInterpolation)
            {
                MergeBlendWeightAndIndices(survivingGeometryVertex, absorbedGeometryVertex, edgeLerpFactor);
            }
        }

        /// <summary>Removes faces on the collapsed edge and transfers the remaining faces to the surviving vertex.</summary>
        void UpdateGeometryMergeFaces(int survivingGeometryVertex, int absorbedGeometryVertex, UnsafeList<int> absorbedFaceIndices,
            WedgeMatches wedgeReplacements, NativeHashSet<int> wedgesWithRemovedReferences)
        {
            // Remove faces on the collapsed edge. Transfer the other faces to the surviving vertex.
            foreach (int triangleIndex in absorbedFaceIndices)
            {
                var triangleWedges = Triangles[triangleIndex];
                var geometryTriangle = GeometryTriangle(triangleIndex);
                if (math.any(geometryTriangle == survivingGeometryVertex))
                {
                    for (int cornerIndex = 0; cornerIndex < 3; cornerIndex++)
                    {
                        GeometryFaces.Remove(geometryTriangle[cornerIndex], triangleIndex);
                        VertexContainingTriangles.Remove(triangleWedges[cornerIndex], triangleIndex);
                        wedgesWithRemovedReferences.Add(triangleWedges[cornerIndex]);
                    }
                    DiscardTriangle(triangleIndex);
                    continue;
                }
                int absorbedCornerIndex = MeshDataHelpers.GetTriangleCornerIndex(geometryTriangle, absorbedGeometryVertex);
                int replacedWedge = triangleWedges[absorbedCornerIndex];
                if (wedgeReplacements.TryGetReplacement(replacedWedge, out int replacementWedge))
                {
                    VertexContainingTriangles.Remove(replacedWedge, triangleIndex);
                    wedgesWithRemovedReferences.Add(replacedWedge);
                    triangleWedges[absorbedCornerIndex] = replacementWedge;
                    VertexContainingTriangles.Add(replacementWedge, triangleIndex);
                    Triangles[triangleIndex] = triangleWedges;
                }
                GeometryFaces.Add(survivingGeometryVertex, triangleIndex);
            }
        }

        /// <summary>Collects wedges at either endpoint that are still referenced after the face update.</summary>
        readonly void CollectSurvivingGeometryWedges(int survivingGeometryVertex, int absorbedGeometryVertex,
            NativeHashSet<int> survivingWedges)
        {
            foreach (int triangleIndex in GeometryFaces.GetValuesForKey(survivingGeometryVertex))
            {
                var triangleWedges = Triangles[triangleIndex];
                for (int cornerIndex = 0; cornerIndex < 3; cornerIndex++)
                {
                    int wedge = triangleWedges[cornerIndex];
                    int wedgeGeometryVertex = GeometryParents[wedge];
                    if (wedgeGeometryVertex != survivingGeometryVertex &&
                        wedgeGeometryVertex != absorbedGeometryVertex)
                    {
                        continue;
                    }
                    survivingWedges.Add(wedge);
                }
            }
        }

        /// <summary>Extrapolates attributes for surviving wedges not handled by the matched pairs.</summary>
        void ExtrapolateSurvivingGeometryWedges(NativeHashSet<int> survivingWedges, WedgeMatches wedgeReplacements,
            float3 collapsePosition)
        {
            // Extrapolate wedges not handled by the matched pairs. Use pre-move positions.
            foreach (int wedge in survivingWedges)
            {
                if (wedgeReplacements.IsReplacementWedge(wedge))
                {
                    continue;
                }

                if (Options.UseBarycentricCoordinateInterpolation)
                {
                    ExtrapolateWedgeAttributes(wedge, collapsePosition);
                }
                else
                {
                    ExtrapolateWedgeAttributesAlongEdge(wedge, collapsePosition);
                }
            }
        }

        /// <summary>Applies the shared parent, position, and bone weights to the surviving wedges.</summary>
        void UpdateSurvivingGeometryWedges(int survivingGeometryVertex, NativeHashSet<int> survivingWedges, float3 collapsePosition)
        {
            foreach (int wedge in survivingWedges)
            {
                GeometryParents[wedge] = survivingGeometryVertex;
                VertexPositionBuffer[wedge] = collapsePosition;
                CopyGeometryBoneWeights(survivingGeometryVertex, wedge);
            }
        }

        /// <summary>Updates the representative state after face and wedge references have been changed.</summary>
        void UpdateMergedGeometryState(int survivingGeometryVertex, int absorbedGeometryVertex, float3 collapsePosition)
        {
            VertexPositionBuffer[survivingGeometryVertex] = collapsePosition;
            GeometryParents[absorbedGeometryVertex] = survivingGeometryVertex;
            GeometryFaces.Remove(absorbedGeometryVertex);
            VertexErrorQuadrics[survivingGeometryVertex] += VertexErrorQuadrics[absorbedGeometryVertex];
            VertexErrorQuadrics[absorbedGeometryVertex] = default;
            GeometryVersions[absorbedGeometryVertex]++;
        }

        /// <summary>
        /// Among triangles containing the wedge, uses the one most parallel to the displacement
        /// to extrapolate attributes. Breaks ties by triangle index.
        /// </summary>
        void ExtrapolateWedgeAttributes(int wedge, float3 collapsePosition)
        {
            var wedgePosition = VertexPositionBuffer[wedge];
            var displacement = collapsePosition - wedgePosition;
            if (!math.any(displacement != 0f))
            {
                return;
            }

            int bestTriangleIndex = -1;
            float smallestNormalComponent = float.PositiveInfinity;
            float3 bestBarycentricWeights = default;
            foreach (int triangleIndex in VertexContainingTriangles.GetValuesForKey(wedge))
            {
                var triangleWedges = Triangles[triangleIndex];
                int wedgeCornerIndex = MeshDataHelpers.GetTriangleCornerIndex(triangleWedges, wedge);
                int firstOtherCornerIndex = (wedgeCornerIndex + 1) % 3, secondOtherCornerIndex = (wedgeCornerIndex + 2) % 3;
                var firstEdge = VertexPositionBuffer[triangleWedges[firstOtherCornerIndex]] - wedgePosition;
                var secondEdge = VertexPositionBuffer[triangleWedges[secondOtherCornerIndex]] - wedgePosition;
                if (!TryGetWedgeExtrapolation(firstEdge, secondEdge, displacement, out float normalComponent, out float2 otherCornerWeights))
                {
                    continue;
                }
                bool isBetterFace = normalComponent < smallestNormalComponent ||
                    (normalComponent == smallestNormalComponent && triangleIndex < bestTriangleIndex);
                if (!isBetterFace)
                {
                    continue;
                }

                bestTriangleIndex = triangleIndex;
                smallestNormalComponent = normalComponent;
                bestBarycentricWeights[wedgeCornerIndex] = 1f - otherCornerWeights.x - otherCornerWeights.y;
                bestBarycentricWeights[firstOtherCornerIndex] = otherCornerWeights.x;
                bestBarycentricWeights[secondOtherCornerIndex] = otherCornerWeights.y;
            }
            if (bestTriangleIndex >= 0)
            {
                MergeTriangleAttributes(Triangles[bestTriangleIndex], wedge, bestBarycentricWeights);
            }
        }

        /// <summary>
        /// Among edges with the wedge as an endpoint, uses the one most aligned with the displacement
        /// to extrapolate attributes. Breaks ties by neighbor wedge index.
        /// </summary>
        void ExtrapolateWedgeAttributesAlongEdge(int wedge, float3 collapsePosition)
        {
            var wedgePosition = VertexPositionBuffer[wedge];
            var displacement = collapsePosition - wedgePosition;
            if (!math.any(displacement != 0f))
            {
                return;
            }

            int bestNeighborWedge = -1;
            float greatestAlignment = float.NegativeInfinity;
            float bestLerpFactor = 0f;
            foreach (int triangleIndex in VertexContainingTriangles.GetValuesForKey(wedge))
            {
                var triangleWedges = Triangles[triangleIndex];
                for (int cornerIndex = 0; cornerIndex < 3; cornerIndex++)
                {
                    int neighborWedge = triangleWedges[cornerIndex];
                    if (neighborWedge == wedge)
                    {
                        continue;
                    }

                    var edge = VertexPositionBuffer[neighborWedge] - wedgePosition;
                    if (!TryGetWedgeEdgeExtrapolation(edge, displacement, out float alignment, out float lerpFactor))
                    {
                        continue;
                    }
                    bool isBetterEdge = alignment > greatestAlignment ||
                        (alignment == greatestAlignment && neighborWedge < bestNeighborWedge);
                    if (!isBetterEdge)
                    {
                        continue;
                    }

                    bestNeighborWedge = neighborWedge;
                    greatestAlignment = alignment;
                    bestLerpFactor = lerpFactor;
                }
            }

            if (bestNeighborWedge >= 0)
            {
                MergeEdgeVectorAttributes(wedge, bestNeighborWedge, bestLerpFactor);
                MergeBlendShapes(wedge, bestNeighborWedge, bestLerpFactor);
            }
        }

        /// <summary>
        /// Computes the unsigned alignment score and signed interpolation factor for projection
        /// onto an edge. Returns false for unusable data.
        /// </summary>
        internal static bool TryGetWedgeEdgeExtrapolation(float3 edge, float3 displacement,
            out float alignment, out float lerpFactor)
        {
            alignment = default;
            lerpFactor = default;
            float edgeLengthSquared = math.lengthsq(edge);
            // A non-positive or non-finite length cannot be used as a divisor.
            if (!(edgeLengthSquared > 0f) || !math.isfinite(edgeLengthSquared))
            {
                return false;
            }

            float displacementEdgeDot = math.dot(displacement, edge);
            // Compare alignment in either direction. Keep the signed factor for extrapolation.
            alignment = math.abs(displacementEdgeDot) * math.rsqrt(edgeLengthSquared);
            lerpFactor = displacementEdgeDot / edgeLengthSquared;
            return math.isfinite(alignment) && math.isfinite(lerpFactor);
        }

        /// <summary>
        /// Projects displacement onto the triangle plane. Returns the absolute normal component and
        /// weights for the two non-origin corners when valid.
        /// </summary>
        internal static bool TryGetWedgeExtrapolation(float3 firstEdge, float3 secondEdge, float3 displacement,
            out float normalComponent, out float2 otherCornerWeights)
        {
            normalComponent = default;
            otherCornerWeights = default;
            var normal = math.cross(firstEdge, secondEdge);
            float normalLengthSquared = math.lengthsq(normal);
            float longestEdgeLengthSquared = math.max(math.lengthsq(firstEdge),
                math.max(math.lengthsq(secondEdge), math.lengthsq(secondEdge - firstEdge)));
            // Require a normal above the threshold; a NaN on either side must fail.
            if (!(normalLengthSquared > 1e-12f * longestEdgeLengthSquared * longestEdgeLengthSquared))
            {
                return false;
            }

            // A smaller normal component means the move is more parallel to this face.
            normalComponent = math.abs(math.dot(displacement, normal)) * math.rsqrt(normalLengthSquared);
            // These weights also work outside the triangle. Do not clamp them.
            otherCornerWeights = new float2(math.dot(math.cross(displacement, secondEdge), normal),
                math.dot(math.cross(firstEdge, displacement), normal)) / normalLengthSquared;
            return math.isfinite(normalComponent) && math.all(math.isfinite(otherCornerWeights)) &&
                math.isfinite(1f - otherCornerWeights.x - otherCornerWeights.y);
        }

        /// <summary>
        /// Invalidates old candidates for affected geometry vertices and enqueues a fresh candidate
        /// for each affected edge.
        /// </summary>
        void RefreshGeometryCandidates(int survivingGeometryVertex, NativeHashSet<int> wedgesWithRemovedReferences)
        {
            using var affectedGeometryVertices = new NativeHashSet<int>(16, Allocator.Temp);
            using var neighborGeometryVertices = new NativeHashSet<int>(16, Allocator.Temp);
            var mergeQueue = GeometryMergeQueue;
            affectedGeometryVertices.Add(survivingGeometryVertex);
            // A changed wedge can affect the cost per vertex of any edge in its faces.
            AddGeometryFaceVertices(survivingGeometryVertex, affectedGeometryVertices);
            foreach (int wedge in wedgesWithRemovedReferences)
                AddGeometryFaceVertices(GeometryParents[wedge], affectedGeometryVertices);

            foreach (int geometryVertex in affectedGeometryVertices) GeometryVersions[geometryVertex]++;
            foreach (int geometryVertex in affectedGeometryVertices)
            {
                mergeQueue.GetNeighbors(geometryVertex, neighborGeometryVertices);
                foreach (int neighborGeometryVertex in neighborGeometryVertices)
                {
                    if (neighborGeometryVertex == survivingGeometryVertex)
                    {
                        continue; // Enqueue from the surviving endpoint.
                    }
                    if (geometryVertex != survivingGeometryVertex &&
                        neighborGeometryVertex < geometryVertex && affectedGeometryVertices.Contains(neighborGeometryVertex))
                    {
                        continue;
                    }
                    mergeQueue.Enqueue(geometryVertex, neighborGeometryVertex);
                }
            }
        }

        /// <summary>
        /// Adds all shared vertex indices from triangles containing the given shared vertex.
        /// </summary>
        readonly void AddGeometryFaceVertices(int geometryVertex, NativeHashSet<int> faceGeometryVertices)
        {
            foreach (int triangleIndex in GeometryFaces.GetValuesForKey(geometryVertex))
            {
                var geometryTriangle = GeometryTriangle(triangleIndex);
                faceGeometryVertices.Add(geometryTriangle.x);
                faceGeometryVertices.Add(geometryTriangle.y);
                faceGeometryVertices.Add(geometryTriangle.z);
            }
        }

        /// <summary>
        /// Copies the shared vertex's bone indices and weights to a wedge.
        /// </summary>
        void CopyGeometryBoneWeights(int representativeGeometryVertex, int destinationWedge)
        {
            if (representativeGeometryVertex == destinationWedge || VertexBlendIndicesBuffer.Length == 0)
            {
                return;
            }

            int boneInfluencesPerVertex = VertexBlendIndicesBuffer.Length / VertexPositionBuffer.Length;
            int sourceOffset = representativeGeometryVertex * boneInfluencesPerVertex;
            int destinationOffset = destinationWedge * boneInfluencesPerVertex;

            var blendIndices = VertexBlendIndicesBuffer.AsSpan();
            var blendWeights = VertexBlendWeightBuffer.AsSpan();
            blendIndices.Slice(sourceOffset, boneInfluencesPerVertex).CopyTo(blendIndices.Slice(destinationOffset, boneInfluencesPerVertex));
            blendWeights.Slice(sourceOffset, boneInfluencesPerVertex).CopyTo(blendWeights.Slice(destinationOffset, boneInfluencesPerVertex));
        }
    }
}

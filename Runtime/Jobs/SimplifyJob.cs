using System;
using Unity.Burst;
using Unity.Burst.CompilerServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Mathematics.Geometry;
using Unity.Profiling;
using UnityEngine;
namespace Meshia.MeshSimplification
{
    [BurstCompile(DisableSafetyChecks = true, OptimizeFor = OptimizeFor.Performance)]
    partial struct SimplifyJob : IJob
    {
        [BurstCompile]
        internal static class ProfilerMarkers
        {
            public static readonly ProfilerMarker MergeVertexAttributeData = new(nameof(MergeVertexAttributeData));
            public static readonly ProfilerMarker ResolveMergedVertexReferences = new(nameof(ResolveMergedVertexReferences));
            public static readonly ProfilerMarker CollectMergedVertexContainingTriangles = new(nameof(CollectMergedVertexContainingTriangles));
            public static readonly ProfilerMarker RecomputeMerges = new(nameof(RecomputeMerges));
            public static readonly ProfilerMarker ApplySingleMerge = new(nameof(ApplySingleMerge));
            public static readonly ProfilerMarker DiscardNonReferencedVertices = new(nameof(DiscardNonReferencedVertices));
        }
        public NativeArray<float3> VertexPositionBuffer;
        public NativeArray<float4> VertexNormalBuffer;
        public NativeArray<float4> VertexTangentBuffer;
        public NativeArray<float4> VertexColorBuffer;
        public NativeArray<float4> VertexTexCoord0Buffer;
        public NativeArray<float4> VertexTexCoord1Buffer;
        public NativeArray<float4> VertexTexCoord2Buffer;
        public NativeArray<float4> VertexTexCoord3Buffer;
        public NativeArray<float4> VertexTexCoord4Buffer;
        public NativeArray<float4> VertexTexCoord5Buffer;
        public NativeArray<float4> VertexTexCoord6Buffer;
        public NativeArray<float4> VertexTexCoord7Buffer;

        public NativeArray<float> VertexBlendWeightBuffer;
        public NativeArray<uint> VertexBlendIndicesBuffer;

        public NativeArray<uint> VertexContainingSubMeshIndices;


        public NativeList<BlendShapeData> BlendShapes;

        public NativeArray<int3> Triangles;
        public NativeArray<int> VertexVersions;
        public NativeArray<ErrorQuadric> VertexErrorQuadrics;
        public NativeParallelMultiHashMap<int, int> VertexContainingTriangles;
        public NativeParallelMultiHashMap<int, int> VertexMergeOpponentVertices;
        public NativeBitArray VertexIsBorderEdgeBits;
        public NativeMinPriorityQueue<VertexMerge> VertexMerges;
        public MeshSimplifierOptions Options;

        public NativeBitArray DiscardedVertex;

        public NativeBitArray DiscardedTriangle;
        public NativeBitArray PreserveBorderEdgesBoneIndices;

        public NativeArray<float3> TriangleNormals;
        public NativeHashSet<int2> SmartLinks;
        [ReadOnly]

        public Mesh.MeshData Mesh;

        public MeshSimplificationTarget SimplificationTarget;
        [ReadOnly]
        public NativeList<int> SeamVertexPartners;
        private int VertexCount;
        private int TriangleCount;
        readonly MergeFactory MergeFactory => new()
        {
            VertexPositionBuffer = VertexPositionBuffer,
            VertexBlendIndicesBuffer = VertexBlendIndicesBuffer,
            VertexErrorQuadrics = VertexErrorQuadrics,
            TriangleNormals = TriangleNormals,
            VertexContainingTriangles = VertexContainingTriangles,

            VertexIsBorderEdgeBits = VertexIsBorderEdgeBits,
            PreserveBorderEdgesBoneIndices = PreserveBorderEdgesBoneIndices,
            PreserveBorderEdges = Options.PreserveBorderEdges,
            PreserveSurfaceCurvature = Options.PreserveSurfaceCurvature,
            VertexBlendWeightBuffer = VertexBlendWeightBuffer,
            BoneWeightDifferenceCost = Options.BoneWeightDifferenceCost,
            StitchSeamEdges = Options.StitchSeamEdges,
            SeamVertexPartners = SeamVertexPartners,
            Triangles = Triangles,

        };

        public void Execute()
        {
            VertexCount = DiscardedVertex.Length - DiscardedVertex.CountBits(0, DiscardedVertex.Length);
            TriangleCount = DiscardedTriangle.Length - DiscardedTriangle.CountBits(0, DiscardedTriangle.Length);
            if (Options.StitchSeamEdges && HasSharedGeometry())
                ExecuteGeometry();
            else
                Simplify();
        }

        void Simplify()
        {
            switch (SimplificationTarget.Kind)
            {
                case MeshSimplificationTargetKind.RelativeVertexCount:
                    {
                        var targetVertexCount = (int)(Mesh.vertexCount * SimplificationTarget.Value);
                        while (targetVertexCount < VertexCount && VertexMerges.TryDequeue(out var merge))
                        {
                            if (GeometryFaces.IsCreated ? IsValidGeometryMerge(merge) : IsValidMerge(merge))
                            {
                                ApplyMerge(merge);
                            }
                        }
                    }
                    break;
                case MeshSimplificationTargetKind.AbsoluteVertexCount:
                    {
                        var targetVertexCount = (int)SimplificationTarget.Value;
                        while (targetVertexCount < VertexCount && VertexMerges.TryDequeue(out var merge))
                        {
                            if (GeometryFaces.IsCreated ? IsValidGeometryMerge(merge) : IsValidMerge(merge))
                            {
                                ApplyMerge(merge);
                            }
                        }
                    }
                    break;
                case MeshSimplificationTargetKind.ScaledTotalError:
                    {

                        var vertexPositions = Mesh.GetVertexPositions();

                        MinMaxAABB bounds = new()
                        {
                            Max = float.NegativeInfinity,
                            Min = float.PositiveInfinity,
                        };

                        for (int vertexIndex = 0; vertexIndex < vertexPositions.Length; vertexIndex++)
                        {
                            if (DiscardedVertex.IsSet(vertexIndex))
                            {
                                continue;
                            }
                            bounds.Encapsulate(vertexPositions[vertexIndex]);
                        }

                        if (!bounds.IsValid)
                        {
                            return;
                        }

                        var boundsScale = math.lengthsq(bounds.Extents);
                        var vertexCountScale = Mesh.vertexCount;
                        var maxTotalError = SimplificationTarget.Value * boundsScale * vertexCountScale;
                        var totalError = 0f;

                        while (VertexMerges.TryPeek(out var merge) && totalError + merge.Cost < maxTotalError)
                        {
                            VertexMerges.Dequeue();
                            if (GeometryFaces.IsCreated ? IsValidGeometryMerge(merge) : IsValidMerge(merge))
                            {
                                ApplyMerge(merge);
                                totalError += merge.Cost;
                            }
                        }
                    }
                    break;
                case MeshSimplificationTargetKind.AbsoluteTotalError:
                    {
                        var maxTotalError = SimplificationTarget.Value;
                        var totalError = 0f;

                        while (VertexMerges.TryPeek(out var merge) && totalError + merge.Cost < maxTotalError)
                        {
                            VertexMerges.Dequeue();
                            if (GeometryFaces.IsCreated ? IsValidGeometryMerge(merge) : IsValidMerge(merge))
                            {
                                ApplyMerge(merge);
                                totalError += merge.Cost;
                            }
                        }
                    }
                    break;

                case MeshSimplificationTargetKind.RelativeTriangleCount:
                    {
                        var targetTriangleCount = (int)(Triangles.Length * SimplificationTarget.Value);
                        while (targetTriangleCount < TriangleCount && VertexMerges.TryDequeue(out var merge))
                        {
                            if (GeometryFaces.IsCreated ? IsValidGeometryMerge(merge) : IsValidMerge(merge))
                            {
                                ApplyMerge(merge);
                            }
                        }
                    }
                    break;
                case MeshSimplificationTargetKind.AbsoluteTriangleCount:
                    {
                        var targetTriangleCount = (int)SimplificationTarget.Value;
                        while (targetTriangleCount < TriangleCount && VertexMerges.TryDequeue(out var merge))
                        {
                            if (GeometryFaces.IsCreated ? IsValidGeometryMerge(merge) : IsValidMerge(merge))
                            {
                                ApplyMerge(merge);
                            }
                        }
                    }
                    break;
            }
        }

        readonly bool IsSeamVertex(int vertex) => Options.StitchSeamEdges && SeamVertexPartners[vertex] != -1;

        /// <summary>
        /// Checks whether collapsing the edge removes a seam vertex other than either endpoint.
        /// </summary>
        /// <param name="vertexA">The surviving endpoint.</param>
        /// <param name="vertexB">The endpoint merged into <paramref name="vertexA"/>.</param>
        /// <returns><see langword="true"/> if another seam vertex loses all its incident faces; otherwise, <see langword="false"/>.</returns>
        readonly bool WillRemoveOtherSeamVertices(int vertexA, int vertexB)
        {
            foreach (int t in VertexContainingTriangles.GetValuesForKey(vertexA))
            {
                var tri = Triangles[t];
                if (!math.any(tri == vertexB)) continue;
                for (int i = 0; i < 3; ++i)
                {
                    int v = tri[i];
                    if (v == vertexA || v == vertexB || !IsSeamVertex(v)) continue;
                    bool remains = false;
                    foreach (int other in VertexContainingTriangles.GetValuesForKey(v))
                    {
                        var face = Triangles[other];
                        if (!(math.any(face == vertexA) && math.any(face == vertexB)))
                        {
                            remains = true;
                            break;
                        }
                    }
                    if (!remains) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Checks the current boundary orientation and the one-common-neighbor link condition.
        /// </summary>
        /// <param name="vertexA">The first endpoint of the boundary edge.</param>
        /// <param name="vertexB">The second endpoint of the boundary edge.</param>
        /// <param name="partnerA">The seam partner of <paramref name="vertexA"/>.</param>
        /// <param name="partnerB">The seam partner of <paramref name="vertexB"/>.</param>
        /// <returns>1 if the incident triangle traverses the edge from <paramref name="vertexA"/> to <paramref name="vertexB"/>,
        /// -1 for the reverse direction, or 0 if the edge fails validation.</returns>
        readonly int BoundaryDirection(int vertexA, int vertexB, int partnerA, int partnerB)
        {
            int direction = 0, opposite = -1;
            foreach (int t in VertexContainingTriangles.GetValuesForKey(vertexA))
            {
                var tri = Triangles[t];
                if (math.any(tri == partnerA) || math.any(tri == partnerB)) return 0;
                for (int i = 0; i < 3; ++i)
                {
                    if (tri[i] != vertexA) continue;
                    if (tri[(i + 1) % 3] == vertexB || tri[(i + 2) % 3] == vertexB)
                    {
                        if (direction != 0) return 0;
                        direction = tri[(i + 1) % 3] == vertexB ? 1 : -1;
                        opposite = tri[(i + (direction == 1 ? 2 : 1)) % 3];
                    }
                }
            }
            if (direction == 0) return 0;
            foreach (int t in VertexContainingTriangles.GetValuesForKey(vertexB))
            {
                var tri = Triangles[t];
                if (math.any(tri == partnerA) || math.any(tri == partnerB)) return 0;
                for (int i = 0; i < 3; ++i)
                {
                    int v = tri[i];
                    if (v == vertexA || v == vertexB || v == opposite) continue;
                    foreach (int other in VertexContainingTriangles.GetValuesForKey(vertexA))
                        if (math.any(Triangles[other] == v)) return 0;
                }
            }
            return direction;
        }

        readonly bool IsValidMerge(VertexMerge merge)
        {
            if (!Options.StitchSeamEdges) return IsValidSingleMerge(merge);
            int a = merge.VertexAIndex, b = merge.VertexBIndex;
            if (!IsSeamVertex(a) && !IsSeamVertex(b))
                return IsValidSingleMerge(merge);
            if (!merge.IsSynchronizedSeamCollapse || !HasValidVersion(merge) || IsDiscardedVertex(a) || IsDiscardedVertex(b))
                return false;

            int c = SeamVertexPartners[a], d = SeamVertexPartners[b];
            if (c < 0 || d < 0 || c == b || d == a || IsDiscardedVertex(c) || IsDiscardedVertex(d))
                return false;
            var factory = MergeFactory;
            if (factory.IsVertexPreserved(a) || factory.IsVertexPreserved(b) ||
                factory.IsVertexPreserved(c) || factory.IsVertexPreserved(d))
                return false;
            int direction = BoundaryDirection(a, b, c, d);
            if (direction == 0 || BoundaryDirection(c, d, a, b) != -direction)
                return false;

            return IsValidSingleMerge(merge) && IsValidSingleMerge(GetPartnerMerge(merge));
        }

        readonly VertexMerge GetPartnerMerge(VertexMerge merge)
        {
            merge.VertexAIndex = SeamVertexPartners[merge.VertexAIndex];
            merge.VertexBIndex = SeamVertexPartners[merge.VertexBIndex];
            merge.VertexAVersion = merge.PartnerVertexAVersion;
            merge.VertexBVersion = merge.PartnerVertexBVersion;
            return merge;
        }

        void ApplyMerge(VertexMerge merge)
        {
            if (GeometryFaces.IsCreated)
            {
                ApplyGeometryMerge(merge);
            }
            else if (merge.IsSynchronizedSeamCollapse)
            {
                var other = GetPartnerMerge(merge);
                // Refresh candidates only after both sides have their new geometry, skinning and versions.
                using var seamEdges = new NativeList<int2>(Allocator.Temp);
                ApplySingleMerge(merge, seamEdges);
                ApplySingleMerge(other, seamEdges);
                AverageSeamBoneWeights(merge.VertexAIndex, other.VertexAIndex);
                using var queued = new NativeHashSet<int2>(seamEdges.Length, Allocator.Temp);
                foreach (var edge in seamEdges)
                {
                    if (IsDiscardedVertex(edge.x) || IsDiscardedVertex(edge.y) ||
                        !MergeFactory.TryComputeMerge(edge, out var candidate)) continue;
                    if (queued.Add(new int2(candidate.VertexAIndex, candidate.VertexBIndex)))
                        EnqueueCandidate(candidate);
                }
            }
            else
                ApplySingleMerge(merge);
        }

        readonly bool IsValidSingleMerge(VertexMerge merge)
        {
            var vertexA = merge.VertexAIndex;
            var vertexB = merge.VertexBIndex;
            bool versionCheck = HasValidVersion(merge);
            if (!versionCheck)
            {
                return false;
            }
            if (WillMakeContainingTriangleFlipped(merge, vertexA, vertexB))
            {
                return false;
            }
            if (WillMakeContainingTriangleFlipped(merge, vertexB, vertexA))
            {
                return false;
            }
            return !Options.StitchSeamEdges || !WillRemoveOtherSeamVertices(vertexA, vertexB);
        }

        private readonly bool HasValidVersion(VertexMerge merge)
        {
            return merge.VertexAVersion == VertexVersions[merge.VertexAIndex] & merge.VertexBVersion == VertexVersions[merge.VertexBIndex];
        }

        readonly bool WillMakeContainingTriangleFlipped(VertexMerge merge, int vertex, int opponentVertex)
        {
            foreach (var vertexAContainingTriangleIndex in VertexContainingTriangles.GetValuesForKey(vertex))
            {
                var triangle = Triangles[vertexAContainingTriangleIndex];

                if (math.any(triangle == opponentVertex))
                {
                    continue;
                }
                int vertex1, vertex2;

                if (triangle.x == vertex)
                {
                    vertex1 = triangle.y;
                    vertex2 = triangle.z;
                }
                else if (triangle.y == vertex)
                {
                    vertex1 = triangle.z;
                    vertex2 = triangle.x;
                }
                else
                {
                    vertex1 = triangle.x;
                    vertex2 = triangle.y;
                }
                var originalTriangleNormal = TriangleNormals[vertexAContainingTriangleIndex];
                // No reference orientation exists for a face with an invalid original plane.
                if (!math.any(originalTriangleNormal != float3.zero)) continue;

                var triangleVertexPositions = new float3x3
                {
                    c0 = merge.Position,
                    c1 = VertexPositionBuffer[vertex1],
                    c2 = VertexPositionBuffer[vertex2],
                };


                var triangleNormalAfterMerge = math.cross(triangleVertexPositions.c1 - triangleVertexPositions.c0, triangleVertexPositions.c2 - triangleVertexPositions.c0);
                triangleNormalAfterMerge = math.normalize(triangleNormalAfterMerge);
                var dot = math.dot(originalTriangleNormal, triangleNormalAfterMerge);

                if (!(dot >= Options.MinNormalDot))
                {
                    return true;
                }
            }
            return false;
        }

        readonly bool IsDiscardedVertex(int vertex) => DiscardedVertex.IsSet(vertex);
        
        void DiscardVertex(int vertex)
        {
            if (!IsDiscardedVertex(vertex))
            {
                DiscardedVertex.Set(vertex, true);
                VertexCount--;
                VertexVersions[vertex]++;
            }

        }
        readonly bool IsDiscardedTriangle(int triangleIndex) => DiscardedTriangle.IsSet(triangleIndex);
        void DiscardTriangle(int triangleIndex)
        {
            if (!IsDiscardedTriangle(triangleIndex))
            {
                DiscardedTriangle.Set(triangleIndex, true);
                TriangleCount--;
            }

        }
        void ApplySingleMerge(VertexMerge merge, NativeList<int2> seamEdges = default)
        {
            using (ProfilerMarkers.ApplySingleMerge.Auto())
            {

                var vertexA = merge.VertexAIndex;
                var vertexB = merge.VertexBIndex;
                int2 vertexPair = new(math.min(vertexA, vertexB), math.max(vertexA, vertexB));

                var isSmartLink = SmartLinks.Contains(vertexPair);

                var vertexAIsBorderEdge = VertexIsBorderEdgeBits.IsSet(vertexA);
                var vertexBIsBorderEdge = VertexIsBorderEdgeBits.IsSet(vertexB);

                var containsBorderEdge = vertexAIsBorderEdge | vertexBIsBorderEdge;

                var mergeFactory = MergeFactory;
                var shouldPreserveVertexA = mergeFactory.IsVertexPreserved(vertexA);
                var shouldPreserveVertexB = mergeFactory.IsVertexPreserved(vertexB);

                if (shouldPreserveVertexB)
                {
                    (vertexA, vertexB) = (vertexB, vertexA);
                }

                if (!(shouldPreserveVertexA | shouldPreserveVertexB))
                {
                    MergeVertexAttributeData(vertexA, vertexB, merge.Position);
                }

                VertexIsBorderEdgeBits.Set(vertexA, containsBorderEdge);
                VertexIsBorderEdgeBits.Set(vertexB, containsBorderEdge);



                VertexErrorQuadrics.ElementAt(vertexA) += VertexErrorQuadrics[vertexB];

                VertexVersions.ElementAt(vertexA)++;

                using var nonReferencedVertices = new UnsafeList<int>(16, Allocator.Temp);

                using var vertexBContainingTriangles = new UnsafeList<int>(16, Allocator.Temp);
                foreach (var triangleIndex in VertexContainingTriangles.GetValuesForKey(vertexB))
                {
                    vertexBContainingTriangles.Add(triangleIndex);
                }

                VertexContainingTriangles.Remove(vertexB);
                nonReferencedVertices.Add(vertexB);

                // Replace reference to vertexB in triangles to vertexA.
                using (ProfilerMarkers.ResolveMergedVertexReferences.Auto())
                {
                    using var discardingTriangles = new UnsafeList<int>(vertexBContainingTriangles.Length, Allocator.Temp);
                    using (ProfilerMarkers.CollectMergedVertexContainingTriangles.Auto())
                    {
                        foreach (var triangleIndex in vertexBContainingTriangles)
                        {
                            ref var triangleVertices = ref GetTriangleVertices(triangleIndex);


                            // Replace vertexB in triangle to vertexA.
                            if (math.any(triangleVertices == vertexA))
                            {
                                // Triangle vertices (a, b, ?) => (a, a, ?)
                                // The triangle has only 2 vertices... discarding it
                                discardingTriangles.Add(triangleIndex);
                            }
                            else
                            {
                                // Triangle vertices (b, ?, ?) => (a, ?, ?)
                                triangleVertices = math.select(triangleVertices, vertexA, triangleVertices == vertexB);
                                VertexContainingTriangles.Add(vertexA, triangleIndex);
                            }
                        }
                    }


                    foreach (var triangleIndex in discardingTriangles)
                    {
                        // Discard vertex which doesn't belong to any triangle.

                        // We need to collect them to discardingTriangles temporary
                        // because the vertex potentially gets new belonging triangle
                        // while iterating.
                        var triangleVertices = GetTriangleVertices(triangleIndex);
                        for (int i = 0; i < 3; i++)
                        {
                            var vertex = triangleVertices[i];
                            if (vertex == vertexB)
                            {
                                continue;
                            }
                            VertexContainingTriangles.Remove(vertex, triangleIndex);
                            if (!VertexContainingTriangles.ContainsKey(vertex))
                            {

                                nonReferencedVertices.Add(vertex);
                            }
                        }
                        DiscardTriangle(triangleIndex);
                    }
                }


                // Replace all reference to vertexB in merge opponents lookup.
                // Also, we need to recompute merges.

                if (!nonReferencedVertices.Contains(vertexA))
                {
                    using (ProfilerMarkers.RecomputeMerges.Auto())
                    {
                        foreach (var vertexAOpponentVertex in VertexMergeOpponentVertices.GetValuesForKey(vertexA))
                        {
                            RefreshMergeCandidate(new int2(vertexA, vertexAOpponentVertex), seamEdges);

                        }

                        // Recompute merge with vertexB since it was merged into vertexA
                        {
                            using var vertexBOpponentVertices = new UnsafeList<int>(16, Allocator.Temp);
                            foreach (var vertexBOpponentVertex in VertexMergeOpponentVertices.GetValuesForKey(vertexB))
                            {
                                vertexBOpponentVertices.Add(vertexBOpponentVertex);
                            }
                            foreach (var vertexBOpponentVertex in vertexBOpponentVertices)
                            {
                                if (vertexBOpponentVertex == vertexA)
                                {
                                    continue;
                                }

                                foreach (var vertexAOpponentVertex in VertexMergeOpponentVertices.GetValuesForKey(vertexA))
                                {
                                    if (vertexBOpponentVertex == vertexAOpponentVertex)
                                    {
                                        goto NextVertexBOpponent;
                                    }
                                }

                                if (RefreshMergeCandidate(new int2(vertexA, vertexBOpponentVertex), seamEdges))
                                {
                                    VertexMergeOpponentVertices.Add(vertexA, vertexBOpponentVertex);
                                    VertexMergeOpponentVertices.Add(vertexBOpponentVertex, vertexA);
                                }
                            NextVertexBOpponent:;
                            }
                        }
                    }

                }
                using (ProfilerMarkers.DiscardNonReferencedVertices.Auto())
                {

                    foreach (var nonReferencedVertex in nonReferencedVertices)
                    {
                        if (IsDiscardedVertex(nonReferencedVertex))
                        {
                            continue;
                        }
                        using var opponentVertices = new UnsafeList<int>(16, Allocator.Temp);
                        foreach (var opponentVertex in VertexMergeOpponentVertices.GetValuesForKey(nonReferencedVertex))
                        {
                            opponentVertices.Add(opponentVertex);
                        }
                        VertexMergeOpponentVertices.Remove(nonReferencedVertex);
                        foreach (var opponentVertex in opponentVertices)
                        {

                            VertexMergeOpponentVertices.Remove(opponentVertex, nonReferencedVertex);
                        }
                        DiscardVertex(nonReferencedVertex);
                    }
                }
            }
        }
        bool RefreshMergeCandidate(int2 edge, NativeList<int2> seamEdges)
        {
            var factory = MergeFactory;
            if (factory.TouchesSeam(edge))
            {
                // Keep the adjacency even when a seam candidate isn't currently possible.
                if (seamEdges.IsCreated) seamEdges.Add(edge);
                return true;
            }
            if (!factory.TryComputeMerge(edge, out var merge)) return false;
            EnqueueCandidate(merge);
            return true;
        }

        void EnqueueCandidate(VertexMerge merge)
        {
            merge.VertexAVersion = VertexVersions[merge.VertexAIndex];
            merge.VertexBVersion = VertexVersions[merge.VertexBIndex];
            if (merge.IsSynchronizedSeamCollapse)
            {
                merge.PartnerVertexAVersion = VertexVersions[SeamVertexPartners[merge.VertexAIndex]];
                merge.PartnerVertexBVersion = VertexVersions[SeamVertexPartners[merge.VertexBIndex]];
            }
            VertexMerges.Enqueue(merge);
        }

        readonly ref int3 GetTriangleVertices(int triangleIndex)
        {
            return ref Triangles.ElementAt(triangleIndex);
        }
        void MergeVertexAttributeData(int vertexA, int vertexB, float3 mergePosition, bool geometryOwnsDeformation = false)
        {
            using (ProfilerMarkers.MergeVertexAttributeData.Auto())
            {
                if (Options.UseBarycentricCoordinateInterpolation)
                {

                    foreach (var vertexAContainingTriangleIndex in VertexContainingTriangles.GetValuesForKey(vertexA))
                    {
                        var triangle = Triangles[vertexAContainingTriangleIndex];
                        if (math.any(triangle == vertexB))
                        {
                            float3x3 triangleVertexPositions = new()
                            {
                                c0 = VertexPositionBuffer[triangle.x],
                                c1 = VertexPositionBuffer[triangle.y],
                                c2 = VertexPositionBuffer[triangle.z],
                            };


                            float lerpFactor = ComputeLerpFactor(vertexA, vertexB, mergePosition);
                            var barycentricCoordinate = ComputeBarycentricCoordinate(triangleVertexPositions, mergePosition);


                            if (!geometryOwnsDeformation) VertexPositionBuffer[vertexA] = mergePosition;
                            MergeNormalVertexAttribute(VertexNormalBuffer, triangle, vertexA, barycentricCoordinate);
                            MergeNormalVertexAttribute(VertexTangentBuffer, triangle, vertexA, barycentricCoordinate);

                            MergeVectorVertexAttribute(VertexColorBuffer, triangle, vertexA, barycentricCoordinate);
                            MergeVectorVertexAttribute(VertexTexCoord0Buffer, triangle, vertexA, barycentricCoordinate);
                            MergeVectorVertexAttribute(VertexTexCoord1Buffer, triangle, vertexA, barycentricCoordinate);
                            MergeVectorVertexAttribute(VertexTexCoord2Buffer, triangle, vertexA, barycentricCoordinate);
                            MergeVectorVertexAttribute(VertexTexCoord3Buffer, triangle, vertexA, barycentricCoordinate);
                            MergeVectorVertexAttribute(VertexTexCoord4Buffer, triangle, vertexA, barycentricCoordinate);
                            MergeVectorVertexAttribute(VertexTexCoord5Buffer, triangle, vertexA, barycentricCoordinate);
                            MergeVectorVertexAttribute(VertexTexCoord6Buffer, triangle, vertexA, barycentricCoordinate);
                            MergeVectorVertexAttribute(VertexTexCoord7Buffer, triangle, vertexA, barycentricCoordinate);


                            if (!geometryOwnsDeformation) MergeBlendWeightAndIndices(vertexA, vertexB, lerpFactor);

                            MergeBlendShapes(triangle, vertexA, barycentricCoordinate);
                            return;
                        }
                    }
                }
                if (!Options.UseBarycentricCoordinateInterpolation || geometryOwnsDeformation)
                {
                    float lerpFactor = ComputeLerpFactor(vertexA, vertexB, mergePosition);

                    if (!geometryOwnsDeformation) VertexPositionBuffer[vertexA] = mergePosition;

                    MergeNormalVertexAttribute(VertexNormalBuffer, vertexA, vertexB, lerpFactor);
                    MergeNormalVertexAttribute(VertexTangentBuffer, vertexA, vertexB, lerpFactor);

                    MergeVectorVertexAttribute(VertexColorBuffer, vertexA, vertexB, lerpFactor);
                    MergeVectorVertexAttribute(VertexTexCoord0Buffer, vertexA, vertexB, lerpFactor);
                    MergeVectorVertexAttribute(VertexTexCoord1Buffer, vertexA, vertexB, lerpFactor);
                    MergeVectorVertexAttribute(VertexTexCoord2Buffer, vertexA, vertexB, lerpFactor);
                    MergeVectorVertexAttribute(VertexTexCoord3Buffer, vertexA, vertexB, lerpFactor);
                    MergeVectorVertexAttribute(VertexTexCoord4Buffer, vertexA, vertexB, lerpFactor);
                    MergeVectorVertexAttribute(VertexTexCoord5Buffer, vertexA, vertexB, lerpFactor);
                    MergeVectorVertexAttribute(VertexTexCoord6Buffer, vertexA, vertexB, lerpFactor);
                    MergeVectorVertexAttribute(VertexTexCoord7Buffer, vertexA, vertexB, lerpFactor);

                    if (!geometryOwnsDeformation) MergeBlendWeightAndIndices(vertexA, vertexB, lerpFactor);

                    MergeBlendShapes(vertexA, vertexB, lerpFactor);
                }
            }



        }
        readonly float ComputeLerpFactor(int vertexA, int vertexB, float3 mergePosition)
        {
            var a = VertexPositionBuffer[vertexA];
            var b = VertexPositionBuffer[vertexB];
            var c = mergePosition;
            var ab = b - a;
            var ac = c - a;
            return math.saturate(math.dot(ab, ac) / math.lengthsq(ab));
        }

        readonly float3 ComputeBarycentricCoordinate(float3x3 triangleVertexPositions, float3 position)
        {
            var AB = triangleVertexPositions.c1 - triangleVertexPositions.c0;
            var AC = triangleVertexPositions.c2 - triangleVertexPositions.c0;
            var AP = position - triangleVertexPositions.c0;

            var dotABAB = math.dot(AB, AB);
            var dotABAC = math.dot(AB, AC);
            var dotACAC = math.dot(AC, AC);
            var dotAPAB = math.dot(AP, AB);
            var dotAPAC = math.dot(AP, AC);
            var denom = dotABAB * dotACAC - dotABAC * dotABAC;

            // Make sure the denominator is not too small to cause math problems
            const float DenomEpilson = 0.00000001f;
            if (math.abs(denom) < DenomEpilson)
            {
                denom = DenomEpilson;
            }

            var y = (dotACAC * dotAPAB - dotABAC * dotAPAC) / denom;
            var z = (dotABAB * dotAPAC - dotABAC * dotAPAB) / denom;
            var x = 1 - y - z;
            return new(x, y, z);
        }

        static void MergeVectorVertexAttribute(Span<float4> vertexAttributeData, int vertexA, int vertexB, float lerpFactor)
        {
            if (!vertexAttributeData.IsEmpty)
            {
                vertexAttributeData[vertexA] = math.lerp(vertexAttributeData[vertexA], vertexAttributeData[vertexB], lerpFactor);
            }
        }
        static void MergeVectorVertexAttribute(Span<float4> vertexAttributeData, int3 triangle, int destinationVertex, float3 barycentricCoordinate)
        {
            if (!vertexAttributeData.IsEmpty)
            {
                vertexAttributeData[destinationVertex] = vertexAttributeData[triangle.x] * barycentricCoordinate.x + vertexAttributeData[triangle.y] * barycentricCoordinate.y + vertexAttributeData[triangle.z] * barycentricCoordinate.z;
            }
        }
        static void MergeNormalVertexAttribute(Span<float4> vertexAttributeData, int vertexA, int vertexB, float lerpFactor)
        {
            if (!vertexAttributeData.IsEmpty)
            {
                vertexAttributeData[vertexA].xyz = math.normalizesafe(math.lerp(vertexAttributeData[vertexA].xyz, vertexAttributeData[vertexB].xyz, lerpFactor));
            }
        }
        static void MergeNormalVertexAttribute(Span<float4> vertexAttributeData, int3 triangle, int destinationVertex, float3 barycentricCoordinate)
        {
            if (!vertexAttributeData.IsEmpty)
            {
                vertexAttributeData[destinationVertex].xyz = math.normalizesafe(vertexAttributeData[triangle.x].xyz * barycentricCoordinate.x + vertexAttributeData[triangle.y].xyz * barycentricCoordinate.y + vertexAttributeData[triangle.z].xyz * barycentricCoordinate.z);
            }
        }

        void MergeBlendShapes(int vertexA, int vertexB, float lerpFactor)
        {
            for (int shapeIndex = 0; shapeIndex < BlendShapes.Length; shapeIndex++)
            {
                var frames = BlendShapes[shapeIndex].Frames;
                for (int frameIndex = 0; frameIndex < frames.Length; frameIndex++)
                {
                    var frame = frames[frameIndex];
                    var deltaVertices = frame.DeltaVertices;
                    var deltaNormals = frame.DeltaNormals;
                    var deltaTangents = frame.DeltaTangents;
                    deltaVertices[vertexA] = math.lerp(deltaVertices[vertexA], deltaVertices[vertexB], lerpFactor);


                    deltaNormals[vertexA] = math.normalizesafe(math.lerp(deltaNormals[vertexA], deltaNormals[vertexB], lerpFactor));

                    deltaTangents[vertexA] = math.normalizesafe(math.lerp(deltaTangents[vertexA], deltaTangents[vertexB], lerpFactor));
                }
            }
        }


        void MergeBlendShapes(int3 triangle, int destinationVertex, float3 barycentricCoordinate)
        {
            for (int shapeIndex = 0; shapeIndex < BlendShapes.Length; shapeIndex++)
            {
                var frames = BlendShapes[shapeIndex].Frames;
                for (int frameIndex = 0; frameIndex < frames.Length; frameIndex++)
                {
                    var frame = frames[frameIndex];
                    var deltaVertices = frame.DeltaVertices;
                    var deltaNormals = frame.DeltaNormals;
                    var deltaTangents = frame.DeltaTangents;
                    deltaVertices[destinationVertex] = deltaVertices[triangle.x] * barycentricCoordinate.x + deltaVertices[triangle.y] * barycentricCoordinate.y + deltaVertices[triangle.z] * barycentricCoordinate.z;
                    deltaNormals[destinationVertex] = math.normalizesafe(deltaNormals[triangle.x] * barycentricCoordinate.x + deltaNormals[triangle.y] * barycentricCoordinate.y + deltaNormals[triangle.z] * barycentricCoordinate.z);
                    deltaTangents[destinationVertex] = math.normalizesafe(deltaTangents[triangle.x] * barycentricCoordinate.x + deltaTangents[triangle.y] * barycentricCoordinate.y + deltaTangents[triangle.z] * barycentricCoordinate.z);


                }
            }
        }

        [SkipLocalsInit]
        internal void AverageSeamBoneWeights(int vertexA, int vertexB)
        {
            MergeBlendWeightAndIndices(vertexA, vertexB, 0.5f, synchronize: true);
        }

        internal void MergeBlendWeightAndIndices(int vertexA, int vertexB, float lerpFactor)
        {
            MergeBlendWeightAndIndices(vertexA, vertexB, lerpFactor, synchronize: false);
        }

        void MergeBlendWeightAndIndices(int vertexA, int vertexB, float lerpFactor, bool synchronize)
        {
            if (VertexBlendWeightBuffer.Length != 0 && VertexBlendIndicesBuffer.Length != 0)
            {
                var vertexBlendWeights = VertexBlendWeightBuffer.AsSpan();
                var vertexBlendIndices = VertexBlendIndicesBuffer.AsSpan();

                var dimension = VertexBlendIndicesBuffer.Length / VertexPositionBuffer.Length;

                Span<float> blendWeightsAB = stackalloc float[dimension * 2];
                Span<uint> blendIndicesAB = stackalloc uint[dimension * 2];

                var blendWeightsA = blendWeightsAB[..dimension];
                vertexBlendWeights.Slice(vertexA * dimension, dimension).CopyTo(blendWeightsA);
                var blendWeightsB = blendWeightsAB.Slice(dimension, dimension);
                vertexBlendWeights.Slice(vertexB * dimension, dimension).CopyTo(blendWeightsB);

                var blendIndicesA = blendIndicesAB[..dimension];
                vertexBlendIndices.Slice(vertexA * dimension, dimension).CopyTo(blendIndicesA);
                var blendIndicesB = blendIndicesAB.Slice(dimension, dimension);
                vertexBlendIndices.Slice(vertexB * dimension, dimension).CopyTo(blendIndicesB);

                foreach (ref var weightA in blendWeightsA)
                {
                    weightA *= 1 - lerpFactor;
                }
                foreach (ref var weightB in blendWeightsB)
                {
                    weightB *= lerpFactor;
                }

                // Treat NaN as an empty influence before matching or ranking weights.
                foreach (ref var weight in blendWeightsAB)
                {
                    if (math.isnan(weight))
                        weight = 0f;
                }

                // Preprocessing makes positive influences unique per vertex.
                // Ignore padding and already consumed influences when matching IDs.
                for (int a = 0; a < blendIndicesA.Length; a++)
                {
                    ref var weightA = ref blendWeightsA[a];
                    if (!(weightA > 0f))
                        continue;

                    var indexA = blendIndicesA[a];

                    for (int b = 0; b < blendIndicesB.Length; b++)
                    {
                        if (indexA != blendIndicesB[b])
                            continue;

                        ref var weightB = ref blendWeightsB[b];
                        if (!(weightB > 0f))
                            continue;

                        weightA += weightB;
                        weightB = float.NegativeInfinity;
                        break;
                    }
                }

                var mergedBlendWeights = vertexBlendWeights.Slice(vertexA * dimension, dimension);
                var mergedBlendIndices = vertexBlendIndices.Slice(vertexA * dimension, dimension);

                for (int mergedBlendWeightIndex = 0; mergedBlendWeightIndex < dimension; mergedBlendWeightIndex++)
                {
                    var maxBlendWeightIndex = 0;
                    var maxBlendWeight = blendWeightsAB[maxBlendWeightIndex];
                    for (int i = 1; i < blendWeightsAB.Length; i++)
                    {
                        var blendWeight = blendWeightsAB[i];

                        if (blendWeight > maxBlendWeight ||
                            (synchronize && blendWeight == maxBlendWeight && blendIndicesAB[i] < blendIndicesAB[maxBlendWeightIndex]))
                        {
                            maxBlendWeight = blendWeight;
                            maxBlendWeightIndex = i;
                        }
                    }
                    mergedBlendWeights[mergedBlendWeightIndex] = maxBlendWeight;
                    mergedBlendIndices[mergedBlendWeightIndex] = synchronize && maxBlendWeight == 0f
                        ? 0u : blendIndicesAB[maxBlendWeightIndex];

                    blendWeightsAB[maxBlendWeightIndex] = float.NegativeInfinity;
                }

                var mergedBlendWeightSum = 0f;
                foreach (var weight in mergedBlendWeights)
                {
                    mergedBlendWeightSum += weight;
                }

                if (mergedBlendWeightSum > 0f)
                {
                    foreach (ref var weight in mergedBlendWeights)
                    {
                        weight /= mergedBlendWeightSum;
                    }
                }

                if (synchronize)
                {
                    mergedBlendWeights.CopyTo(vertexBlendWeights.Slice(vertexB * dimension, dimension));
                    mergedBlendIndices.CopyTo(vertexBlendIndices.Slice(vertexB * dimension, dimension));
                }
            }
        }
    }
}
